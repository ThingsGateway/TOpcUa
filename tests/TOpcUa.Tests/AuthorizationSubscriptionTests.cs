using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 在真实订阅状态机上验证撤权、身份切换、转移、事件和重传，时序只由实例单调时钟推进。
/// </summary>
public sealed class AuthorizationSubscriptionTests
{
    /// <summary>
    /// 业务身份与协议标准编号分开，事件来源和类型使用不同角色验证各自边界。
    /// </summary>
    private static readonly UaNodeId Session = new("authorized-subscription"), OtherSession = new("authorized-transfer"),
        Reader = new("subscription-reader", 1), EventRole = new("event-type-role", 1);
    /// <summary>
    /// 每例独占模型，不让不同服务器或测试共享节点权限与事件引用。
    /// </summary>
    private UaAddressSpace _space = null!;
    /// <summary>
    /// 背景采样与主动调度共享同一可推进时钟。
    /// </summary>
    private HandshakeClock _clock = null!;
    /// <summary>
    /// 本例管理器拥有且负责停止唯一采样调度器。
    /// </summary>
    private UaSubscriptionManager _manager = null!;
    /// <summary>
    /// 以原子替换的角色快照模拟宿主实时授权来源。
    /// </summary>
    private UaNodeId[] _roles = Array.Empty<UaNodeId>();
    /// <summary>
    /// 普通数值来源同时开放静态访问和受测角色读取。
    /// </summary>
    private UaNode _value = null!;

    /// <summary>
    /// 初始授权完整，随后拒绝必须来自实际角色变化，不能来自静态节点能力缺失。
    /// </summary>
    [SetUp]
    public void CreateState()
    {
        _space = new UaAddressSpace("urn:authorized-subscriptions");
        _clock = new HandshakeClock();
        _roles = new[] { Reader, EventRole };
        _value = new UaNode(new UaNodeId("Secret", 1), NodeClass.Variable, new UaQualifiedName(1, "Secret"), default,
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(42)), writable: true, options: new UaNodeOptions
            { RolePermissions = new[] { Grant(Reader, PermissionType.Read | PermissionType.Browse) } });
        _space.AddNode(_value);
        _manager = new UaSubscriptionManager(_space, _clock, new UaSubscriptionOptions());
    }

    /// <summary>
    /// 测试结束归还在途发布和TimerX，不保留跨例的后台主体或事件。
    /// </summary>
    [TearDown]
    public void ReleaseState() => _manager.Dispose();

    /// <summary>
    /// 创建时拒绝不登记半成品监控项，同订阅恢复角色后能够生成真实初值。
    /// </summary>
    [Test]
    public async Task DeniedMonitoringDoesNotCreateAnItemAndCanRecover()
    {
        var subscription = Subscribe();
        Volatile.Write(ref _roles, Array.Empty<UaNodeId>());
        var denied = Monitor(subscription);
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.MonitoredItemId, Is.Zero);
        Volatile.Write(ref _roles, new[] { Reader });
        Assert.That(Monitor(subscription).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Changes(await Publish()).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(42));
    }

    /// <summary>禁用时撤销读取权限，重新启用只交付拒绝状态，授权恢复后取得当前值。</summary>
    [Test]
    public async Task DisabledItemChecksCurrentAccessWhenReenabled()
    {
        var subscription = Subscribe();
        var item = Monitor(subscription);
        Assert.That(Changes(await Publish()).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(42));
        var mode = new SetMonitoringModeRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            MonitoredItemIds = [item.MonitoredItemId],
            MonitoringMode = MonitoringMode.Disabled
        };
        Assert.That(_manager.SetMonitoring(mode).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Volatile.Write(ref _roles, []);
        _value.UpdateValue(new(UaVariant.FromInt32(87)));
        Advance();
        mode.MonitoringMode = MonitoringMode.Reporting;
        Assert.That(_manager.SetMonitoring(mode).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var denied = Changes(await Publish()).Single().Value;
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.Value, Is.Null);
        Volatile.Write(ref _roles, [Reader]);
        Assert.That(Changes(await Publish()).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(87));
    }

    /// <summary>
    /// 撤权时清除已排队秘密并拒绝已发送缓存；重新授予后只交付当前新值，不复活被拒绝正文。
    /// </summary>
    [Test]
    public async Task RevocationClearsQueuedValuesRejectsReplayAndRecoversWithAFreshSample()
    {
        var subscription = Subscribe();
        Assert.That(Monitor(subscription).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var sent = await Publish();
        Assert.That(Changes(sent).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(42));
        _value.UpdateValue(new UaDataValue(UaVariant.FromInt32(77)));
        Advance();
        Volatile.Write(ref _roles, Array.Empty<UaNodeId>());
        var denied = Changes(await Publish()).Single().Value;
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.Value, Is.Null);
        RequireStatus(() => Replay(subscription, sent.NotificationMessage.SequenceNumber), UaStatusCodes.BadUserAccessDenied);
        Volatile.Write(ref _roles, new[] { Reader });
        RequireStatus(() => Replay(subscription, sent.NotificationMessage.SequenceNumber), UaStatusCodes.BadMessageNotAvailable);
        _value.UpdateValue(new UaDataValue(UaVariant.FromInt32(99)));
        var restored = Changes(await Publish()).Single().Value;
        Assert.That(restored.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(restored.Value!.Value.GetInt32(), Is.EqualTo(99));
    }

    /// <summary>
    /// 成功切换主体使旧Publish等待及缓存退休，新主体无权时只取得状态，不继承前一主体秘密。
    /// </summary>
    [Test]
    public async Task IdentityChangesEndOldPublishesAndRetireOldPayloads()
    {
        var subscription = Subscribe();
        Assert.That(Monitor(subscription).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var sent = await Publish();
        var waiting = _manager.Publish(new PublishRequest { RequestHeader = Header() }, default).AsTask();
        Assert.That(waiting.IsCompleted, Is.False);
        var next = Context(Session, "guest", _ => Array.Empty<UaNodeId>());
        _manager.UpdateSessionIdentity(Session, Owner("guest"), next);
        var failure = await Assert.ThrowsAsync<UaException>(async () => await waiting);
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionNotActivated));
        RequireStatus(() => Replay(subscription, sent.NotificationMessage.SequenceNumber), UaStatusCodes.BadMessageNotAvailable);
        var denied = Changes(await Publish()).Single().Value;
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.Value, Is.Null);
        _manager.UpdateSessionIdentity(Session, Owner(), Context(Session));
        Assert.That(Changes(await Publish()).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(42));
    }

    /// <summary>
    /// 同一主体重新激活保留可重传消息，原连接上下文退休不会停止保留订阅的合法采样。
    /// </summary>
    [Test]
    public async Task SameIdentityReactivationAndDetachedSamplingPreserveAuthorizedMessages()
    {
        var authorization = Context(Session);
        var subscription = Subscribe(authorization);
        Assert.That(Monitor(subscription).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var sent = await Publish();
        authorization.Retire();
        _manager.UpdateSessionIdentity(Session, Owner(), Context(Session));
        Assert.That(Replay(subscription, sent.NotificationMessage.SequenceNumber).NotificationMessage.NotificationData![0].Body,
            Is.EqualTo(sent.NotificationMessage.NotificationData![0].Body));
        _manager.RemoveSession(Session, false);
        _value.UpdateValue(new UaDataValue(UaVariant.FromInt32(88)));
        Advance();
        var moved = _manager.Transfer(new TransferSubscriptionsRequest
        {
            RequestHeader = Header(OtherSession),
            SubscriptionIds = new[] { subscription },
            SendInitialValues = false
        }, Owner(), Context(OtherSession));
        Assert.That(moved.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var pending = _manager.Publish(new PublishRequest { RequestHeader = Header(OtherSession) }, default);
        Advance();
        Assert.That(Changes(await pending).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(88));
    }

    /// <summary>
    /// 相同账号转移仍必须通过目标节点授权，失败不夺走原所有权，恢复后重传保持原消息。
    /// </summary>
    [Test]
    public async Task TransferRequiresCurrentPermissionsAndFailurePreservesTheOriginalOwner()
    {
        var subscription = Subscribe();
        Assert.That(Monitor(subscription).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var sent = await Publish();
        var transfer = new TransferSubscriptionsRequest { RequestHeader = Header(OtherSession), SubscriptionIds = new[] { subscription } };
        var denied = _manager.Transfer(transfer, Owner(), Context(OtherSession, roles: _ => Array.Empty<UaNodeId>()));
        Assert.That(denied.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(Replay(subscription, sent.NotificationMessage.SequenceNumber).NotificationMessage.NotificationData![0].Body,
            Is.EqualTo(sent.NotificationMessage.NotificationData![0].Body));
        RequireStatus(() => _manager.Republish(new RepublishRequest
        {
            RequestHeader = Header(OtherSession),
            SubscriptionId = subscription,
            RetransmitSequenceNumber = sent.NotificationMessage.SequenceNumber
        }), UaStatusCodes.BadSubscriptionIdInvalid);
        var accepted = _manager.Transfer(transfer, Owner(), Context(OtherSession));
        Assert.That(accepted.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(accepted.Results[0].AvailableSequenceNumbers, Does.Contain(sent.NotificationMessage.SequenceNumber));
    }

    /// <summary>
    /// 同会话转移也先执行当前权限，不能用无需转移的快捷分支掩盖撤权；失败后原订阅仍可恢复。
    /// </summary>
    [Test]
    public async Task SameSessionTransferRechecksPermissionsBeforeReportingNoChange()
    {
        var subscription = Subscribe();
        Assert.That(Monitor(subscription).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Changes(await Publish()).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(42));
        var request = new TransferSubscriptionsRequest { RequestHeader = Header(), SubscriptionIds = new[] { subscription } };
        var denied = _manager.Transfer(request, Owner(), Context(Session, roles: _ => Array.Empty<UaNodeId>()));
        Assert.That(denied.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var unchanged = _manager.Transfer(request, Owner(), Context(Session));
        Assert.That(unchanged.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
        _value.UpdateValue(new UaDataValue(UaVariant.FromInt32(88)));
        Assert.That(Changes(await Publish()).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(88));
    }

    /// <summary>
    /// 百分比死区不能借助被撤权的工程范围继续报告或重传，恢复范围权限后必须重建当前采样基线。
    /// </summary>
    [Test]
    public async Task EngineeringRangeRevocationRetiresQueuedValuesAndReplayDependencies()
    {
        var range = new UaNode(new UaNodeId("AuthorizedRange", 1), NodeClass.Variable, new UaQualifiedName(0, "EURange"), default,
            UaNodeIds.Structure, new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject,
                UaMessageEncoding.EncodeExtension(new Protocol.Range { Low = 0, High = 100 }))),
            options: new UaNodeOptions { RolePermissions = new[] { Grant(EventRole, PermissionType.Read) } });
        _space.AddNode(range);
        _space.AddReference(_value.NodeId, UaNodeIds.HasProperty, range.NodeId);
        var subscription = Subscribe();
        Assert.That(Monitor(subscription, new DataChangeFilter
        {
            Trigger = DataChangeTrigger.StatusValue,
            DeadbandType = (uint)DeadbandType.Percent,
            DeadbandValue = 10
        }).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var sent = await Publish();
        Assert.That(Changes(sent).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(42));
        _value.UpdateValue(new UaDataValue(UaVariant.FromInt32(77)));
        Advance();
        Volatile.Write(ref _roles, new[] { Reader });
        var denied = Changes(await Publish()).Single().Value;
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.Value, Is.Null);
        RequireStatus(() => Replay(subscription, sent.NotificationMessage.SequenceNumber), UaStatusCodes.BadUserAccessDenied);
        Volatile.Write(ref _roles, new[] { Reader, EventRole });
        RequireStatus(() => Replay(subscription, sent.NotificationMessage.SequenceNumber), UaStatusCodes.BadMessageNotAvailable);
        var recovered = Changes(await Publish()).Single().Value;
        Assert.That(recovered.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(recovered.Value!.Value.GetInt32(), Is.EqualTo(77));
    }

    /// <summary>
    /// Server汇聚订阅也要检查真实来源与事件类型，撤权后已排队和重传的事件字段都不能返回。
    /// </summary>
    [TestCase(false, TestName = "AuthorizationEvents_SourceRevoked")]
    [TestCase(true, TestName = "AuthorizationEvents_TypeRevoked")]
    public async Task EventSourcesAndTypesAreAuthorizedAtQueuePublishAndReplay(bool revokeType)
    {
        var source = new UaNodeId("EventSource", 1);
        var type = new UaNodeId("RestrictedEventType", 1);
        _space.AddNode(new UaNode(source, NodeClass.Object, new UaQualifiedName(1, "EventSource"), default,
            options: new UaNodeOptions { RolePermissions = new[] { Grant(Reader, PermissionType.ReceiveEvents) } }));
        _space.AddNode(new UaNode(type, NodeClass.ObjectType, new UaQualifiedName(1, "RestrictedEventType"), default,
            options: new UaNodeOptions { RolePermissions = new[] { Grant(EventRole, PermissionType.ReceiveEvents) } }));
        _space.AddReference(UaNodeIds.BaseEventType, UaNodeIds.HasSubtype, type);
        var subscription = Subscribe();
        var monitored = _manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = 9, QueueSize = 4, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(new EventFilter { SelectClauses = new[] { new SimpleAttributeOperand
                    { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, "Message") } } } })
                }
            } }
        });
        Assert.That(monitored.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var value = new UaEvent(type, source, "Source", _clock.GetUtcNow().UtcDateTime, new UaLocalizedText("private-event"), 500);
        Assert.That(_manager.ReportEvent(value), Is.EqualTo(1));
        Volatile.Write(ref _roles, new[] { revokeType ? Reader : EventRole });
        Assert.That(_manager.ReportEvent(value), Is.Zero);
        Assert.That((await Publish()).NotificationMessage.NotificationData, Is.Empty);
        Volatile.Write(ref _roles, new[] { Reader, EventRole });
        Assert.That(_manager.ReportEvent(value), Is.EqualTo(1));
        var restored = await Publish();
        var events = (EventNotificationList)UaMessageEncoding.DecodeExtension(restored.NotificationMessage.NotificationData!.Single())!;
        Assert.That(events.Events!.Single().EventFields!.Single().Value, Is.EqualTo(new UaLocalizedText("private-event")));
        Volatile.Write(ref _roles, new[] { revokeType ? Reader : EventRole });
        RequireStatus(() => Replay(subscription, restored.NotificationMessage.SequenceNumber), UaStatusCodes.BadUserAccessDenied);
    }

    /// <summary>
    /// 订阅公开创建合同绑定真实会话和认证主体，队列及调度仍由生产管理器负责。
    /// </summary>
    private uint Subscribe(UaAuthorizationContext? authorization = null) => _manager.Create(new CreateSubscriptionRequest
    {
        RequestHeader = Header(),
        RequestedPublishingInterval = 20,
        RequestedMaxKeepAliveCount = 10,
        RequestedLifetimeCount = 300,
        PublishingEnabled = true
    }, Owner(), authorization ?? Context(Session)).SubscriptionId;

    /// <summary>
    /// 普通监控的队列容量足以保留旧值，撤权测试确实覆盖清除已有正文而非空队列。
    /// </summary>
    private MonitoredItemCreateResult Monitor(uint subscription, DataChangeFilter? filter = null) => _manager.CreateItems(new CreateMonitoredItemsRequest
    {
        RequestHeader = Header(),
        SubscriptionId = subscription,
        TimestampsToReturn = TimestampsToReturn.Both,
        ItemsToCreate = new[] { new MonitoredItemCreateRequest
        {
            ItemToMonitor = new ReadValueId { NodeId = _value.NodeId, AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
            RequestedParameters = new MonitoringParameters { ClientHandle = 1, QueueSize = 4, SamplingInterval = 20, DiscardOldest = true,
                Filter = filter == null ? default : UaMessageEncoding.EncodeExtension(filter) }
        } }
    }).Results!.Single();

    /// <summary>
    /// 用户名主体由测试正常构造已认证上下文，动态角色来源每次读取当前原子快照。
    /// </summary>
    private UaAuthorizationContext Context(UaNodeId session, string subject = "operator",
        Func<UaAuthenticatedUser, ReadOnlyMemory<UaNodeId>>? roles = null)
        => new(_space, new UaAuthorizationPolicy(new UaAuthorizationOptions { ResolveRoles = roles ?? (_ => Volatile.Read(ref _roles)) }),
            new UaAuthenticatedUser(UserTokenType.UserName, subject, "urn:subscription-client", session), MessageSecurityMode.SignAndEncrypt, _clock);

    /// <summary>
    /// 相同账号比较使用生产所有者合同，安全模式不混入用户名或应用URI。
    /// </summary>
    private static UaSubscriptionOwner Owner(string subject = "operator") => new(UserTokenType.UserName, subject, true);

    /// <summary>
    /// 统一推进一个真实发布周期，TimerX早到回调不能凭墙钟产生额外采样。
    /// </summary>
    private void Advance()
    {
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        _manager.ProcessDueWork();
    }

    /// <summary>
    /// 发布请求有界等待，状态机停滞时按明确超时失败而不是挂住测试进程。
    /// </summary>
    private async Task<PublishResponse> Publish()
    {
        Advance();
        return await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// 同一生产Republish路径检查授权失败以及缓存实际退休，不能直接读取内部字典。
    /// </summary>
    private RepublishResponse Replay(uint subscription, uint sequence) => _manager.Republish(new RepublishRequest
    { RequestHeader = Header(), SubscriptionId = subscription, RetransmitSequenceNumber = sequence });

    /// <summary>
    /// 精确验证通知扩展类型和字段，保活不能冒充数据变化通知。
    /// </summary>
    private static MonitoredItemNotification[] Changes(PublishResponse response)
    {
        Assert.That(response.NotificationMessage.NotificationData, Has.Length.EqualTo(1));
        var body = UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData![0]);
        Assert.That(body, Is.TypeOf<DataChangeNotification>());
        return ((DataChangeNotification)body!).MonitoredItems!;
    }

    /// <summary>
    /// 每次服务构造自己的认证头，不能由其它请求修改当前测试身份。
    /// </summary>
    private static RequestHeader Header(UaNodeId? session = null) => new() { AuthenticationToken = session ?? Session };

    /// <summary>
    /// 单条角色声明使用生成的标准模型，位运算仍由实际节点编译和求交。
    /// </summary>
    private static RolePermissionType Grant(UaNodeId role, PermissionType permission) => new() { RoleId = role, Permissions = permission };

    /// <summary>
    /// 拒绝必须是准确协议状态，普通异常、取消或空操作不能被当作访问控制成功。
    /// </summary>
    private static void RequireStatus(Action action, uint expected)
        => Assert.That(Assert.Throws<UaException>(action)!.StatusCode, Is.EqualTo(expected));
}
