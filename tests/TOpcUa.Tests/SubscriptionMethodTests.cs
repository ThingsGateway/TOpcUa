using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 直接驱动真实订阅和监控项状态，核对句柄所有权及重发对队列、基线、模式和聚合的影响。
/// </summary>
public sealed class SubscriptionMethodTests
{
    /// <summary>
    /// 独立逻辑身份防止把相同用户与相同Session混为同一订阅所有者。
    /// </summary>
    private static readonly UaNodeId Session = new("method-session"), Other = new("other-method-session");

    /// <summary>
    /// 实例模型与时钟只属于当前测试，真实调度器与主动推进共享相同刻度。
    /// </summary>
    private UaAddressSpace _space = null!;

    /// <summary>
    /// 生产状态机使用的可推进时间来源，不以墙钟等待控制发布。
    /// </summary>
    private HandshakeClock _clock = null!;

    /// <summary>
    /// 订阅监视的数值节点，用于在两次发布间更新源值。
    /// </summary>
    private UaNode _node = null!;

    /// <summary>
    /// 管理器拥有监控目录及唯一TimerX，测试结束时统一释放。
    /// </summary>
    private UaSubscriptionManager _manager = null!;

    /// <summary>
    /// 从独立数据源和空订阅目录开始，不借用其它用例的队列或重传缓存。
    /// </summary>
    [SetUp]
    public void CreateState()
    {
        _clock = new HandshakeClock();
        _space = new UaAddressSpace("urn:subscription-method-tests");
        _node = new UaNode(new UaNodeId("method-value", 1), NodeClass.Variable, new UaQualifiedName(1, "Value"), default,
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(10), SourceTimestamp: _clock.GetUtcNow().UtcDateTime));
        _space.AddNode(_node);
        _manager = new UaSubscriptionManager(_space, _clock, new UaSubscriptionOptions());
    }

    /// <summary>
    /// 清理仅停止本例自有调度及在途请求。
    /// </summary>
    [TearDown]
    public void ReleaseState() => _manager.Dispose();

    /// <summary>
    /// 混合模式、事件、重复客户端句柄和失败创建均保持精确对应，外部修改返回数组不污染内部目录。
    /// </summary>
    [Test]
    public void HandleSnapshotsIncludeEveryModeAndRemainIndependentAfterMutation()
    {
        var subscription = Subscribe();
        var empty = _manager.GetMonitoredItems(Session, subscription);
        Assert.That(empty.ServerHandles, Is.Empty);
        Assert.That(empty.ClientHandles, Is.Empty);
        var created = _manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[]
            {
                Request(11), Request(11, MonitoringMode.Sampling), Request(13, MonitoringMode.Disabled), EventRequest(14),
                new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = new UaNodeId("absent", 1), AttributeId = UaAttributeIds.Value },
                    RequestedParameters = Parameters(15) }
            }
        }).Results!;
        Assert.That(created.Select(item => item.StatusCode), Is.EqualTo(new[]
            { UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.BadNodeIdUnknown }));
        var handles = _manager.GetMonitoredItems(Session, subscription);
        Assert.That(handles.ServerHandles, Is.EqualTo(created.Take(4).Select(item => item.MonitoredItemId)));
        Assert.That(handles.ClientHandles, Is.EqualTo(new uint[] { 11, 11, 13, 14 }));
        var original = handles.ServerHandles.ToArray();
        Assert.That(_manager.ModifyItems(new ModifyMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToModify = new[] { new MonitoredItemModifyRequest { MonitoredItemId = original[1], RequestedParameters = Parameters(91) } }
        }).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_manager.DeleteItems(new DeleteMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            MonitoredItemIds = new[] { original[2] }
        }).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(handles.ClientHandles, Is.EqualTo(new uint[] { 11, 11, 13, 14 }));
        handles.ServerHandles[0] = 0;
        handles.ClientHandles[0] = 0;
        var after = _manager.GetMonitoredItems(Session, subscription);
        Assert.That(after.ServerHandles, Is.EqualTo(new[] { original[0], original[1], original[3] }));
        Assert.That(after.ClientHandles, Is.EqualTo(new uint[] { 11, 91, 14 }));
    }

    /// <summary>
    /// 未知、跨会话、孤立和转移前的旧会话都被拒绝；成功转移后只有新会话可查询和请求重发。
    /// </summary>
    [Test]
    public void OwnershipTracksOrphaningAndTransferWithoutLeakingHandles()
    {
        var owner = new UaSubscriptionOwner(UserTokenType.UserName, "operator", true);
        var subscription = Subscribe(owner: owner);
        var monitored = _manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            ItemsToCreate = new[] { Request(17) }
        }).Results!.Single();
        Assert.That(monitored.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        RequireStatus(() => _manager.GetMonitoredItems(Other, subscription), UaStatusCodes.BadUserAccessDenied);
        RequireStatus(() => _manager.ResendData(Other, subscription), UaStatusCodes.BadUserAccessDenied);
        RequireStatus(() => _manager.GetMonitoredItems(Session, 0));
        RequireStatus(() => _manager.ResendData(Session, uint.MaxValue));
        _manager.RemoveSession(Session, false);
        RequireStatus(() => _manager.GetMonitoredItems(Session, subscription), UaStatusCodes.BadUserAccessDenied);
        RequireStatus(() => _manager.ResendData(Session, subscription), UaStatusCodes.BadUserAccessDenied);
        var transfer = _manager.Transfer(new TransferSubscriptionsRequest
        {
            RequestHeader = Header(Other),
            SubscriptionIds = new[] { subscription }
        }, owner);
        Assert.That(transfer.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        RequireStatus(() => _manager.GetMonitoredItems(Session, subscription), UaStatusCodes.BadUserAccessDenied);
        RequireStatus(() => _manager.ResendData(Session, subscription), UaStatusCodes.BadUserAccessDenied);
        var handles = _manager.GetMonitoredItems(Other, subscription);
        Assert.That(handles.ServerHandles, Is.EqualTo(new[] { monitored.MonitoredItemId }));
        Assert.That(handles.ClientHandles, Is.EqualTo(new uint[] { 17 }));
        _manager.ResendData(Other, subscription);
        Assert.That(_manager.Delete(new DeleteSubscriptionsRequest
        {
            RequestHeader = Header(Other),
            SubscriptionIds = new[] { subscription }
        }).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        RequireStatus(() => _manager.GetMonitoredItems(Other, subscription));
        RequireStatus(() => _manager.ResendData(Other, subscription));
    }

    /// <summary>
    /// 重复请求只重发一次原值，保留请求时标裁剪及死区基线，后继变化仍与上次入队值比较。
    /// </summary>
    [TestCase(TimestampsToReturn.Both)]
    [TestCase(TimestampsToReturn.Source)]
    [TestCase(TimestampsToReturn.Server)]
    [TestCase(TimestampsToReturn.Neither)]
    public void ResendPreservesTheLastValueTimestampsAndDeadbandBaseline(TimestampsToReturn timestamps)
    {
        var item = Item(timestamps: timestamps, filter: new DataChangeFilter
        { Trigger = DataChangeTrigger.StatusValue, DeadbandType = (uint)DeadbandType.Absolute, DeadbandValue = 5 });
        Assert.That(item.Sample(_clock, _clock.GetTimestamp()), Is.True);
        var original = item.Take().Value;
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(11), SourceTimestamp: _clock.GetUtcNow().UtcDateTime));
        Assert.That(item.Sample(_clock, _clock.GetTimestamp()), Is.False);
        item.ResendData();
        item.ResendData();
        Assert.That(item.Take().Value, Is.EqualTo(original));
        Assert.That(item.HasNotifications, Is.False);
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(16), SourceTimestamp: _clock.GetUtcNow().UtcDateTime));
        Assert.That(item.Sample(_clock, _clock.GetTimestamp()), Is.True);
        Assert.That(item.Take().Value.Value!.Value.GetInt32(), Is.EqualTo(16));
        Assert.That(item.HasNotifications, Is.False);
    }

    /// <summary>
    /// 有队列时不插入重复末值、不覆盖溢出位置；排空后才允许再次显式重发最新值。
    /// </summary>
    [TestCase(true, TestName = "ResendQueue_DiscardOldest")]
    [TestCase(false, TestName = "ResendQueue_ReplaceNewest")]
    public void ResendKeepsQueuedOrderAndOverflowWithoutAddingDuplicates(bool discardOldest)
    {
        var item = Item(queueSize: 2, discardOldest: discardOldest);
        item.Sample(_clock, _clock.GetTimestamp());
        Assert.That(item.Take().Value.Value!.Value.GetInt32(), Is.EqualTo(10));
        foreach (var value in new[] { 20, 30, 40 })
        {
            _clock.Advance(TimeSpan.FromMilliseconds(20));
            _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(value)));
            Assert.That(item.Sample(_clock, _clock.GetTimestamp()), Is.True);
        }
        item.ResendData();
        item.ResendData();
        var first = item.Take().Value;
        var second = item.Take().Value;
        Assert.That(first.Value!.Value.GetInt32(), Is.EqualTo(discardOldest ? 30 : 20));
        Assert.That(second.Value!.Value.GetInt32(), Is.EqualTo(40));
        var overflow = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.Overflow;
        Assert.That(first.StatusCode, Is.EqualTo(discardOldest ? overflow : UaStatusCodes.Good));
        Assert.That(second.StatusCode, Is.EqualTo(discardOldest ? UaStatusCodes.Good : overflow));
        Assert.That(item.HasNotifications, Is.False);
        item.ResendData();
        Assert.That(item.Take().Value.Value!.Value.GetInt32(), Is.EqualTo(40));
        Assert.That(item.HasNotifications, Is.False);
    }

    /// <summary>
    /// 聚合无输出时不制造默认值，完成后重发相同计算结果而非原始值，下一网格继续准确计算。
    /// </summary>
    [Test]
    public void AggregateResendUsesTheCompletedOutputAndPreservesTheNextInterval()
    {
        _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(0), SourceTimestamp: _clock.GetUtcNow().UtcDateTime));
        var item = Item(filter: new AggregateFilter
        {
            AggregateType = UaNodeIds.AggregateFunctionAverage,
            StartTime = _clock.GetUtcNow().UtcDateTime,
            ProcessingInterval = 40,
            AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
        }, options: new UaSubscriptionOptions { MinimumProcessingInterval = 40 });
        item.Sample(_clock, _clock.GetTimestamp());
        item.ResendData();
        Assert.That(item.HasNotifications, Is.False);
        for (var value = 2; value <= 4; value += 2)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(20));
            _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(value), SourceTimestamp: _clock.GetUtcNow().UtcDateTime));
            item.Sample(_clock, _clock.GetTimestamp());
        }
        var initial = item.Take().Value;
        Assert.That(initial.Value!.Value.GetDouble(), Is.EqualTo(1));
        Assert.That(item.HasNotifications, Is.False);
        item.ResendData();
        Assert.That(item.Take().Value, Is.EqualTo(initial));
        Assert.That(item.HasNotifications, Is.False);
        for (var value = 6; value <= 8; value += 2)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(20));
            _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(value), SourceTimestamp: _clock.GetUtcNow().UtcDateTime));
            item.Sample(_clock, _clock.GetTimestamp());
        }
        var next = item.Take().Value;
        Assert.That(next.Value!.Value.GetDouble(), Is.EqualTo(5));
        Assert.That(next.SourceTimestamp, Is.EqualTo(initial.SourceTimestamp!.Value.AddMilliseconds(40)));
        Assert.That(next.ServerTimestamp, Is.EqualTo(initial.ServerTimestamp!.Value.AddMilliseconds(40)));
    }

    /// <summary>
    /// Sampling与Disabled都不因重发取得报告资格，已挂起重发在离开Reporting时撤销。
    /// </summary>
    [TestCase(MonitoringMode.Sampling)]
    [TestCase(MonitoringMode.Disabled)]
    public void ResendNeverReleasesOtherModesOrSurvivesLeavingReporting(MonitoringMode mode)
    {
        var item = Item();
        item.Sample(_clock, _clock.GetTimestamp());
        item.Take();
        item.ResendData();
        item.SetMode(mode);
        item.ResendData();
        Assert.That(item.HasNotifications, Is.False);
        item.SetMode(MonitoringMode.Reporting);
        if (mode == MonitoringMode.Disabled)
        {
            Assert.That(item.Sample(_clock, _clock.GetTimestamp()), Is.True);
            item.Take();
        }
        Assert.That(item.HasNotifications, Is.False);
    }

    /// <summary>
    /// 只采样的真实队列仍需模式切换才可报告；事件消费后不因数据重发重新交付旧事件。
    /// </summary>
    [Test]
    public void ResendDoesNotTriggerSamplingQueuesOrReplayEvents()
    {
        var sampling = Item();
        sampling.SetMode(MonitoringMode.Sampling);
        Assert.That(sampling.Sample(_clock, _clock.GetTimestamp()), Is.True);
        sampling.ResendData();
        Assert.That(sampling.HasNotifications, Is.False);
        sampling.SetMode(MonitoringMode.Reporting);
        Assert.That(sampling.Take().Value.Value!.Value.GetInt32(), Is.EqualTo(10));
        Assert.That(sampling.HasNotifications, Is.False);
        Assert.That(_space.TryGetNode(UaNodeIds.Server, out var notifier), Is.True);
        var events = new UaMonitoredItemState(2, notifier!, _space, EventRequest(29), TimestampsToReturn.Both, 20,
            new UaSubscriptionOptions(), _clock);
        var value = new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "Server", _clock.GetUtcNow().UtcDateTime, default, 1);
        Assert.That(events.QueueEvent(value), Is.True);
        Assert.That(events.TakeEvent().EventFields!.Single().Value, Is.EqualTo(UaNodeIds.BaseEventType));
        events.ResendData();
        Assert.That(events.HasNotifications, Is.False);
    }

    /// <summary>
    /// 单槽队列保持最新值且不设置溢出位，重发不额外占用槽位或重复插入已排队值。
    /// </summary>
    [Test]
    public void ResendKeepsSingleSlotReplacementWithoutOverflowOrDuplicate()
    {
        var item = Item(queueSize: 1);
        item.Sample(_clock, _clock.GetTimestamp());
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(20)));
        Assert.That(item.Sample(_clock, _clock.GetTimestamp()), Is.True);
        item.ResendData();
        var value = item.Take().Value;
        Assert.That(value.Value!.Value.GetInt32(), Is.EqualTo(20));
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(item.HasNotifications, Is.False);
        item.ResendData();
        Assert.That(item.Take().Value, Is.EqualTo(value));
        Assert.That(item.HasNotifications, Is.False);
    }

    /// <summary>
    /// 有效重发唤醒已有Publish并产生独立可重传序号；暂停发布只返回保活，恢复后交付同一旧值。
    /// </summary>
    [Test]
    public async Task ResendWakesPublishAndRespectsPauseAndRetransmissionOwnership()
    {
        var subscription = Subscribe();
        Assert.That(_manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { Request(31) }
        }).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Advance();
        var first = await Publish();
        var pending = _manager.Publish(new PublishRequest { RequestHeader = Header() }, default).AsTask();
        Assert.That(pending.IsCompleted, Is.False);
        _manager.ResendData(Session, subscription);
        var resent = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(resent.NotificationMessage.SequenceNumber, Is.EqualTo(first.NotificationMessage.SequenceNumber + 1));
        Assert.That(resent.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(first.NotificationMessage.NotificationData!.Single().Body));
        var replay = _manager.Republish(new RepublishRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            RetransmitSequenceNumber = resent.NotificationMessage.SequenceNumber
        });
        Assert.That(replay.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(resent.NotificationMessage.NotificationData!.Single().Body));
        Assert.That(_manager.SetPublishing(new SetPublishingModeRequest
        {
            RequestHeader = Header(),
            SubscriptionIds = new[] { subscription },
            PublishingEnabled = false
        }).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        _manager.ResendData(Session, subscription);
        Advance(40);
        var keepAlive = await Publish();
        Assert.That(keepAlive.NotificationMessage.NotificationData, Is.Empty);
        Assert.That(_manager.SetPublishing(new SetPublishingModeRequest
        {
            RequestHeader = Header(),
            SubscriptionIds = new[] { subscription },
            PublishingEnabled = true
        }).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Advance();
        var resumed = await Publish();
        Assert.That(resumed.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(first.NotificationMessage.NotificationData!.Single().Body));
        Assert.That(resumed.MoreNotifications, Is.False);
    }

    /// <summary>
    /// 显式重发只运行本会话通知派发；其它主体的角色provider只由正常调度调用，不增加无关采样工作。
    /// </summary>
    [Test]
    public async Task ResendDoesNotRunUnrelatedSamplingWhileDispatchingOwnedPublish()
    {
        var reader = new UaNodeId("unrelated-reader", 1);
        var otherNode = new UaNode(new UaNodeId("unrelated-source", 1), NodeClass.Variable, new UaQualifiedName(1, "Other"), default,
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(99)), options: new UaNodeOptions
            { RolePermissions = new[] { new RolePermissionType { RoleId = reader, Permissions = PermissionType.Read } } });
        _space.AddNode(otherNode);
        var callingThread = Environment.CurrentManagedThreadId;
        var reads = 0;
        var context = new UaAuthorizationContext(_space, new UaAuthorizationPolicy(new UaAuthorizationOptions
        {
            ResolveRoles = _ =>
            {
                if (Environment.CurrentManagedThreadId == callingThread) reads++;
                return new[] { reader };
            }
        }), new UaAuthenticatedUser(UserTokenType.UserName, "other", "urn:unrelated-client", Other), MessageSecurityMode.SignAndEncrypt, _clock);
        var other = _manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = Header(Other),
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 1000,
            RequestedMaxKeepAliveCount = 2,
            PublishingEnabled = true
        }, authorization: context).SubscriptionId;
        var request = Request(47);
        request.ItemToMonitor.NodeId = otherNode.NodeId;
        Assert.That(_manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(Other),
            SubscriptionId = other,
            ItemsToCreate = new[] { request }
        }).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(reads, Is.GreaterThan(0));
        var subscription = Subscribe();
        Assert.That(_manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            ItemsToCreate = new[] { Request(31) }
        }).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Advance();
        await Publish();
        var pending = _manager.Publish(new PublishRequest { RequestHeader = Header() }, default).AsTask();
        Assert.That(pending.IsCompleted, Is.False);
        callingThread = Environment.CurrentManagedThreadId;
        reads = 0;
        _manager.ResendData(Session, subscription);
        Assert.That(reads, Is.Zero);
        Assert.That(pending.IsCompletedSuccessfully, Is.True);
        Assert.That(((DataChangeNotification)UaMessageEncoding.DecodeExtension((await pending).NotificationMessage.NotificationData!.Single())!)
            .MonitoredItems!.Single().Value.Value!.Value.GetInt32(), Is.EqualTo(10));
        callingThread = Environment.CurrentManagedThreadId;
        reads = 0;
        _manager.ProcessDueWork();
        Assert.That(reads, Is.GreaterThan(0));
    }

    /// <summary>
    /// 低层构图安装独立实例方法，初始模型代次保持零；无真实会话不能取得订阅数据。
    /// </summary>
    [TestCase(UaNodeIdValues.ServerGetMonitoredItems, TestName = "StandardSubscriptionMethod_SessionlessHandleQuery")]
    [TestCase(UaNodeIdValues.ServerResendData, TestName = "StandardSubscriptionMethod_SessionlessResend")]
    public async Task StandardInstallationPreservesInitialGenerationAndRejectsLocalSessionlessCalls(uint method)
    {
        await using var server = new UaServer();
        Assert.That(server.AddressSpace.ModelVersion, Is.Zero);
        var result = await server.AddressSpace.CallAsync(new CallMethodRequest
        {
            ObjectId = UaNodeIds.Server,
            MethodId = new UaNodeId(method),
            InputArguments = new[] { UaVariant.FromUInt32(1) }
        });
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        Assert.That(result.OutputArguments, Is.Null.Or.Empty);
    }

    /// <summary>
    /// 订阅保持固定周期与保活，认证所有者仅在需要测试转移时提供。
    /// </summary>
    private uint Subscribe(UaSubscriptionOwner owner = default) => _manager.Create(new CreateSubscriptionRequest
    {
        RequestHeader = Header(),
        RequestedPublishingInterval = 20,
        RequestedLifetimeCount = 1000,
        RequestedMaxKeepAliveCount = 2,
        PublishingEnabled = true
    }, owner).SubscriptionId;

    /// <summary>
    /// 数据监控参数包含真实队列预算，句柄由调用者显式选择。
    /// </summary>
    private static MonitoringParameters Parameters(uint handle) => new() { ClientHandle = handle, SamplingInterval = 20, QueueSize = 4, DiscardOldest = true };

    /// <summary>
    /// 数据项只监控本例业务节点，不使用标准裸编号。
    /// </summary>
    private MonitoredItemCreateRequest Request(uint handle, MonitoringMode mode = MonitoringMode.Reporting) => new()
    {
        ItemToMonitor = new ReadValueId { NodeId = _node.NodeId, AttributeId = UaAttributeIds.Value },
        MonitoringMode = mode,
        RequestedParameters = Parameters(handle)
    };

    /// <summary>
    /// 事件项使用真正的EventNotifier合同与标准字段，句柄查询不能遗漏此类监控。
    /// </summary>
    private static MonitoredItemCreateRequest EventRequest(uint handle) => new()
    {
        ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
        MonitoringMode = MonitoringMode.Reporting,
        RequestedParameters = new MonitoringParameters
        {
            ClientHandle = handle,
            QueueSize = 2,
            Filter = UaMessageEncoding.EncodeExtension(new EventFilter
            {
                SelectClauses = new[]
            {
                new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value,
                    BrowsePath = new[] { new UaQualifiedName(0, "EventType") } }
            }
            })
        }
    };

    /// <summary>
    /// 通过现有监控构造合同测试局部队列，不替换任何业务状态或过滤算法。
    /// </summary>
    private UaMonitoredItemState Item(TimestampsToReturn timestamps = TimestampsToReturn.Both, uint queueSize = 4,
        bool discardOldest = true, IUaEncodable? filter = null, UaSubscriptionOptions? options = null)
    {
        var request = Request(7);
        request.RequestedParameters.QueueSize = queueSize;
        request.RequestedParameters.DiscardOldest = discardOldest;
        request.RequestedParameters.Filter = filter == null ? default : UaMessageEncoding.EncodeExtension(filter);
        return new UaMonitoredItemState(1, _node, _space, request, timestamps, 20, options ?? new UaSubscriptionOptions(), _clock);
    }

    /// <summary>
    /// 正式调度入口与TimerX共享同一实例时间，不依赖测试执行机器快慢。
    /// </summary>
    private void Advance(int milliseconds = 20)
    {
        _clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
        _manager.ProcessDueWork();
    }

    /// <summary>
    /// 等待发布拥有明确期限，状态机停滞会使断言失败并进入清理。
    /// </summary>
    private Task<PublishResponse> Publish() => _manager.Publish(new PublishRequest { RequestHeader = Header() }, default)
        .AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    /// <summary>
    /// 拒绝必须到达真实所有权检查，普通异常不能被算作正确协议结果。
    /// </summary>
    private static void RequireStatus(Action action, uint expected = UaStatusCodes.BadSubscriptionIdInvalid)
        => Assert.That(Assert.Throws<UaException>(action)!.StatusCode, Is.EqualTo(expected));

    /// <summary>
    /// 每次请求使用独立认证头，避免服务模型被后继调用修改。
    /// </summary>
    private static RequestHeader Header(UaNodeId? session = null) => new() { AuthenticationToken = session ?? Session };
}
