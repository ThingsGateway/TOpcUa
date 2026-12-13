using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 用可推进单调时钟验证真实订阅状态机，不以实际等待或日志内容控制发布、取消和队列边界。
/// </summary>
public sealed class SubscriptionStateTests
{
    /// <summary>
    /// 两个互不相同的会话身份用于验证服务器订阅目录的访问边界。
    /// </summary>
    private static readonly UaNodeId Session = new("subscription-session"), OtherSession = new("other-session");
    /// <summary>
    /// 每项测试独占的节点模型和单调时钟。
    /// </summary>
    private UaAddressSpace _space = null!;
    /// <summary>
    /// 不修改系统时间，调度回调与测试主动驱动使用相同刻度。
    /// </summary>
    private HandshakeClock _clock = null!;
    /// <summary>
    /// 本次用例拥有的生产管理器及其唯一共享 TimerX。
    /// </summary>
    private UaSubscriptionManager _manager = null!;
    /// <summary>
    /// 默认变化源使用独立字符串节点，不引入标准裸编号。
    /// </summary>
    private UaNode _node = null!;

    /// <summary>
    /// 每个用例都从独立模型、时间和队列开始，不能消费前一个用例遗留的通知。
    /// </summary>
    [SetUp]
    public void CreateState()
    {
        _clock = new HandshakeClock();
        _space = new UaAddressSpace("urn:subscription-tests");
        _node = Source("number", UaNodeIds.Int32, UaVariant.FromInt32(10));
        _manager = new UaSubscriptionManager(_space, _clock, new UaSubscriptionOptions());
    }

    /// <summary>
    /// 停止自有调度并完成全部等待请求，测试不留下后台任务。
    /// </summary>
    [TearDown]
    public void ReleaseState()
    {
        _manager.Dispose();
    }

    /// <summary>
    /// 同时检出周期向上修订、三倍生存期、总容量和会话容量，以及跨会话身份猜测。
    /// </summary>
    [Test]
    public void RevisionCapacityAndOwnershipAreEnforced()
    {
        _manager.Dispose();
        _manager = new UaSubscriptionManager(_space, _clock, new UaSubscriptionOptions
        {
            MaximumSubscriptions = 2,
            MaximumSubscriptionsPerSession = 1
        });
        var created = _manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = Header(),
            RequestedPublishingInterval = 11,
            RequestedLifetimeCount = 1,
            RequestedMaxKeepAliveCount = 7
        });
        Assert.That(created.RevisedPublishingInterval, Is.EqualTo(20));
        Assert.That(created.RevisedMaxKeepAliveCount, Is.EqualTo(7));
        Assert.That(created.RevisedLifetimeCount, Is.EqualTo(21));
        RequireStatus(() => Subscribe(), UaStatusCodes.BadTooManySubscriptions);
        var other = _manager.Create(new CreateSubscriptionRequest { RequestHeader = Header(OtherSession) });
        RequireStatus(() => _manager.Modify(new ModifySubscriptionRequest
        {
            RequestHeader = Header(OtherSession),
            SubscriptionId = created.SubscriptionId
        }), UaStatusCodes.BadSubscriptionIdInvalid);
        var removed = _manager.Delete(new DeleteSubscriptionsRequest
        {
            RequestHeader = Header(),
            SubscriptionIds = new[] { created.SubscriptionId, created.SubscriptionId, other.SubscriptionId }
        });
        Assert.That(removed.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadSubscriptionIdInvalid, UaStatusCodes.BadSubscriptionIdInvalid }));
        Assert.That(Subscribe(), Is.Not.EqualTo(created.SubscriptionId));
    }

    /// <summary>批量关闭或保留订阅都必须清空原会话目录，回收后重建不占用旧配额，也不影响另一会话。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void BulkSessionRemovalPreservesOtherSessionsAndReleasesCapacity(bool deleteSubscriptions)
    {
        for (var index = 0; index < 96; index++) Subscribe();
        var other = _manager.Create(new CreateSubscriptionRequest { RequestHeader = Header(OtherSession) }).SubscriptionId;

        _manager.RemoveSession(Session, deleteSubscriptions);

        Assert.That(_manager.CaptureSessionSummary(Session).Subscriptions, Is.Zero);
        Assert.That(_manager.CaptureSessionSummary(OtherSession).Subscriptions, Is.EqualTo(1));
        Assert.That(_manager.CaptureSummary().Current, Is.EqualTo(deleteSubscriptions ? 1 : 97));
        if (!deleteSubscriptions)
        {
            Assert.That(_manager.CaptureSessionSummary(default).Subscriptions, Is.EqualTo(96));
            _manager.RemoveSession(default, true);
        }
        for (var index = 0; index < 96; index++) Subscribe();
        _manager.RemoveSession(Session, true);
        Assert.That(_manager.CaptureSummary().Current, Is.EqualTo(1));
        Assert.That(_manager.Delete(new DeleteSubscriptionsRequest
        {
            RequestHeader = Header(OtherSession),
            SubscriptionIds = new[] { other }
        }).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(_manager.CaptureSummary().Current, Is.Zero);
    }

    /// <summary>
    /// 保活不推进序号，确认只删除对应消息，修改返回正文不能污染缓存，后继数据继续使用正确序号。
    /// </summary>
    [Test]
    public async Task PublishAcknowledgementAndRepublishPreserveExactMessages()
    {
        var subscription = Subscribe();
        AddItem(subscription, _node, queueSize: 3);
        var waiting = _manager.Publish(new PublishRequest { RequestHeader = Header() }, default).AsTask();
        Assert.That(waiting.IsCompleted, Is.False);
        Advance(20);
        var initial = await waiting;
        Assert.That(initial.SubscriptionId, Is.EqualTo(subscription));
        Assert.That(initial.NotificationMessage.SequenceNumber, Is.EqualTo(1));
        Assert.That(Changes(initial).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(10));
        var original = initial.NotificationMessage.NotificationData![0].Body!.AsSpan().ToArray();
        initial.NotificationMessage.NotificationData[0].Body![0] ^= 1;
        var replay = _manager.Republish(new RepublishRequest { RequestHeader = Header(), SubscriptionId = subscription, RetransmitSequenceNumber = 1 });
        Assert.That(replay.NotificationMessage.NotificationData![0].Body, Is.EqualTo(original));
        _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(20)));
        Advance(20);
        var changed = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
        Assert.That(changed.NotificationMessage.SequenceNumber, Is.EqualTo(2));
        Assert.That(changed.AvailableSequenceNumbers, Is.EqualTo(new uint[] { 1, 2 }));
        var acknowledgements = _manager.Publish(new PublishRequest
        {
            RequestHeader = Header(),
            SubscriptionAcknowledgements = new[]
            {
                new SubscriptionAcknowledgement { SubscriptionId = subscription, SequenceNumber = 1 },
                new SubscriptionAcknowledgement { SubscriptionId = subscription, SequenceNumber = 1 }
            }
        }, default).AsTask();
        Advance(20);
        Assert.That(acknowledgements.IsCompleted, Is.False);
        Advance(20);
        var keepAlive = await acknowledgements;
        Assert.That(keepAlive.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadSequenceNumberUnknown }));
        Assert.That(keepAlive.NotificationMessage.SequenceNumber, Is.EqualTo(3));
        Assert.That(keepAlive.NotificationMessage.NotificationData, Is.Empty);
        Assert.That(keepAlive.AvailableSequenceNumbers, Is.EqualTo(new uint[] { 2 }));
        RequireStatus(() => _manager.Republish(new RepublishRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            RetransmitSequenceNumber = 1
        }), UaStatusCodes.BadMessageNotAvailable);
        _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(30)));
        Advance(20);
        var next = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
        Assert.That(next.NotificationMessage.SequenceNumber, Is.EqualTo(3));
        Assert.That(Changes(next).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(30));
    }

    /// <summary>
    /// 两种溢出方向均保留最新数据，拆分发布的 MoreNotifications、顺序与溢出位精确对应被保留值。
    /// </summary>
    [TestCase(true, TestName = "SubscriptionOverflow_DiscardOldest")]
    [TestCase(false, TestName = "SubscriptionOverflow_ReplaceNewest")]
    public async Task OverflowAndNotificationBudgetPreserveOrderedValues(bool discardOldest)
    {
        var subscription = Subscribe(maximumNotifications: 1);
        AddItem(subscription, _node, queueSize: 2, discardOldest: discardOldest);
        _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(20)));
        Advance(20);
        _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(30)));
        Advance(20);
        var first = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
        var second = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
        Assert.That(first.MoreNotifications, Is.True);
        Assert.That(second.MoreNotifications, Is.False);
        var a = Changes(first).Single().Value;
        var b = Changes(second).Single().Value;
        Assert.That(a.Value!.Value.GetInt32(), Is.EqualTo(discardOldest ? 20 : 10));
        Assert.That(b.Value!.Value.GetInt32(), Is.EqualTo(30));
        var overflow = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.Overflow;
        Assert.That(a.StatusCode, Is.EqualTo(discardOldest ? overflow : UaStatusCodes.Good));
        Assert.That(b.StatusCode, Is.EqualTo(discardOldest ? UaStatusCodes.Good : overflow));
    }

    /// <summary>
    /// Sampling 项单独变化不能报告；触发源报告后释放其队列，禁用后重新启用仅交付新初始值。
    /// </summary>
    [Test]
    public async Task SamplingModesAndTriggerLinksKeepTheirOwnQueues()
    {
        var subscription = Subscribe();
        var target = Source("sampled", UaNodeIds.Int32, UaVariant.FromInt32(100));
        var sourceId = AddItem(subscription, _node);
        var targetId = AddItem(subscription, target, mode: MonitoringMode.Sampling, handle: 2, queueSize: 2);
        var links = _manager.SetTriggering(new SetTriggeringRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TriggeringItemId = sourceId,
            LinksToAdd = new[] { targetId, targetId }
        });
        Assert.That(links.AddResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadEntryExists }));
        Advance(20);
        var initial = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
        Assert.That(Changes(initial).Select(value => value.ClientHandle), Is.EquivalentTo(new uint[] { 1, 2 }));
        target.UpdateValue(new UaDataValue(UaVariant.FromInt32(200)));
        Advance(40);
        var keepAlive = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
        Assert.That(keepAlive.NotificationMessage.NotificationData, Is.Empty);
        _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(11)));
        Advance(20);
        var triggered = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
        Assert.That(Changes(triggered).Single(value => value.ClientHandle == 2).Value.Value!.Value.GetInt32(), Is.EqualTo(200));
        var disabled = _manager.SetMonitoring(new SetMonitoringModeRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            MonitoringMode = MonitoringMode.Disabled,
            MonitoredItemIds = new[] { targetId }
        });
        Assert.That(disabled.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        target.UpdateValue(new UaDataValue(UaVariant.FromInt32(300)));
        Advance(20);
        _manager.SetMonitoring(new SetMonitoringModeRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            MonitoringMode = MonitoringMode.Reporting,
            MonitoredItemIds = new[] { targetId }
        });
        Advance(20);
        var enabled = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
        Assert.That(Changes(enabled).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(300));
    }

    /// <summary>同批重复和缺失身份保留独立结果，清理退役触发目标后存活关联仍可删除。</summary>
    [Test]
    public void BatchItemDeletionCleansOnlyRetiredTriggerLinks()
    {
        var subscription = Subscribe();
        var source = AddItem(subscription, _node);
        var retired = AddItem(subscription, _node, handle: 2);
        var retained = AddItem(subscription, _node, handle: 3);
        var links = _manager.SetTriggering(new SetTriggeringRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TriggeringItemId = source,
            LinksToAdd = new[] { retired, retained }
        });
        Assert.That(links.AddResults, Is.All.EqualTo(UaStatusCodes.Good));
        var removed = _manager.DeleteItems(new DeleteMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            MonitoredItemIds = new[] { retired, retired, uint.MaxValue }
        });
        Assert.That(removed.Results, Is.EqualTo(new[] { UaStatusCodes.Good,
            UaStatusCodes.BadMonitoredItemIdInvalid, UaStatusCodes.BadMonitoredItemIdInvalid }));
        var remaining = _manager.SetTriggering(new SetTriggeringRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TriggeringItemId = source,
            LinksToRemove = new[] { retained }
        });
        Assert.That(remaining.RemoveResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var repeated = _manager.SetTriggering(new SetTriggeringRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TriggeringItemId = source,
            LinksToRemove = new[] { retained }
        });
        Assert.That(repeated.RemoveResults, Is.EqualTo(new[] { UaStatusCodes.BadNoEntryExists }));
        Assert.That(_manager.DeleteItems(new DeleteMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            MonitoredItemIds = new[] { retained, source }
        }).Results,
            Is.All.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 精确请求到期与订阅生存期独立，取消、超时、删除和关闭之后均能正常创建后继订阅。
    /// </summary>
    [Test]
    public async Task RequestAndSubscriptionLifetimesHaveExactBoundaries()
    {
        var subscription = Subscribe();
        using var cancellation = new CancellationTokenSource();
        var cancelled = _manager.Publish(new PublishRequest { RequestHeader = Header() }, cancellation.Token).AsTask();
        cancellation.Cancel();
        _manager.ProcessDueWork();
        await Assert.ThrowsAsync<TaskCanceledException>(async () => await cancelled);
        var timedHeader = Header();
        timedHeader.TimeoutHint = 19;
        var expired = _manager.Publish(new PublishRequest { RequestHeader = timedHeader }, default).AsTask();
        Advance(18);
        Assert.That(expired.IsCompleted, Is.False);
        Advance(1);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await expired))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTimeout));
        var waiting = _manager.Publish(new PublishRequest { RequestHeader = Header() }, default).AsTask();
        _manager.RemoveSession(Session, true);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await waiting))!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        RequireStatus(() => _manager.Publish(new PublishRequest { RequestHeader = Header() }, default), UaStatusCodes.BadNoSubscription);
        subscription = Subscribe(lifetime: 6);
        var beforeBoundary = Subscribe(lifetime: 6);
        Advance(119);
        RequireStatus(() => _manager.Republish(new RepublishRequest { RequestHeader = Header(), SubscriptionId = beforeBoundary, RetransmitSequenceNumber = 1 }),
            UaStatusCodes.BadMessageNotAvailable);
        Advance(1);
        RequireStatus(() => _manager.Republish(new RepublishRequest { RequestHeader = Header(), SubscriptionId = subscription, RetransmitSequenceNumber = 1 }),
            UaStatusCodes.BadSubscriptionIdInvalid);
        Assert.That(Subscribe(), Is.Not.EqualTo(subscription));
    }

    /// <summary>
    /// 不经过 Double 转换的整数相邻变化必须保留，低于死区的采样不能移动最后已报告基线。
    /// </summary>
    [Test]
    public async Task NumericDeadbandPreservesUInt64PrecisionAndBaseline()
    {
        var source = Source("precise", UaNodeIds.UInt64, UaVariant.FromUInt64(ulong.MaxValue - 10));
        var subscription = Subscribe();
        AddItem(subscription, source, filter: new DataChangeFilter { Trigger = DataChangeTrigger.StatusValue, DeadbandType = (uint)DeadbandType.Absolute, DeadbandValue = 2 });
        Advance(20);
        var first = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
        Assert.That(Changes(first).Single().Value.Value!.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue - 10));
        source.UpdateValue(new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue - 9)));
        Advance(20);
        var waiting = _manager.Publish(new PublishRequest { RequestHeader = Header() }, default).AsTask();
        Assert.That(waiting.IsCompleted, Is.False);
        source.UpdateValue(new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue - 7)));
        Advance(20);
        Assert.That(Changes(await waiting).Single().Value.Value!.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue - 7));
        source.UpdateValue(new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue - 7), UaStatusCodes.Uncertain));
        Advance(20);
        Assert.That(Changes(await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default)).Single().Value.StatusCode,
            Is.EqualTo(UaStatusCodes.Uncertain));
    }

    /// <summary>
    /// 坏参数修改不能抢先改变客户端句柄；未知节点和属性逐项失败，后继合法项仍可报告。
    /// </summary>
    [Test]
    public async Task InvalidItemChangesLeaveTheExistingContractUsable()
    {
        var subscription = Subscribe();
        var id = AddItem(subscription, _node);
        var modified = _manager.ModifyItems(new ModifyMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToModify = new[] { new MonitoredItemModifyRequest
            {
                MonitoredItemId = id, RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = 999, Filter = UaMessageEncoding.EncodeExtension(new DataChangeFilter
                    { Trigger = DataChangeTrigger.StatusValue, DeadbandType = (uint)DeadbandType.Absolute, DeadbandValue = -1 })
                }
            } }
        });
        Assert.That(modified.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadDeadbandFilterInvalid));
        Advance(20);
        var first = Changes(await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default)).Single();
        Assert.That(first.ClientHandle, Is.EqualTo(1));
        Assert.That(first.Value.SourceTimestamp, Is.Not.Null);
        Assert.That(first.Value.ServerTimestamp, Is.Not.Null);
    }

    /// <summary>
    /// 过期订阅释放容量后仍交付最终状态；状态只属于原会话且仅消费一次，后续订阅继续正常工作。
    /// </summary>
    [Test]
    public async Task ExpiredSubscriptionsPublishTheirFinalStatusOnce()
    {
        var subscription = Subscribe(lifetime: 6);
        Advance(120);
        RequireStatus(() => _manager.Publish(new PublishRequest { RequestHeader = Header(OtherSession) }, default), UaStatusCodes.BadNoSubscription);
        var expired = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
        Assert.That(expired.SubscriptionId, Is.EqualTo(subscription));
        Assert.That(expired.NotificationMessage.SequenceNumber, Is.EqualTo(1));
        var status = UaMessageEncoding.DecodeExtension(expired.NotificationMessage.NotificationData!.Single());
        Assert.That(status, Is.TypeOf<StatusChangeNotification>());
        Assert.That(((StatusChangeNotification)status!).Status, Is.EqualTo(UaStatusCodes.BadTimeout));
        RequireStatus(() => _manager.Publish(new PublishRequest { RequestHeader = Header() }, default), UaStatusCodes.BadNoSubscription);
        var replacement = Subscribe();
        AddItem(replacement, _node);
        Advance(20);
        Assert.That(Changes(await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default)).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(10));
    }

    /// <summary>一个订阅的字节额度只淘汰自身最旧消息，单条超额仍正常交付，未破坏旧响应正文。</summary>
    [Test]
    public async Task RetransmissionByteLimitEvictsOnlyWhatCanMakeRoom()
    {
        _manager.Dispose();
        _manager = new UaSubscriptionManager(_space, _clock, new UaSubscriptionOptions { MaximumRetransmissionBytesPerSubscription = 3100 });
        var source = Source("limited-body", UaNodeIds.ByteString, new UaVariant(UaBuiltInType.ByteString, new byte[1024]));
        var subscription = Subscribe();
        AddItem(subscription, source);
        Advance(20);
        var first = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
        var original = first.NotificationMessage.NotificationData!.Single().Body!.ToArray();
        foreach (var (size, marker) in new[] { (1024, 2), (4096, 3), (1024, 4) })
        {
            var bytes = new byte[size];
            bytes[0] = (byte)marker;
            source.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ByteString, bytes)));
            Advance(20);
            var response = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
            Assert.That(Changes(response).Single().Value.Value!.Value.Value, Is.EqualTo(bytes));
            Assert.That(response.NotificationMessage.SequenceNumber, Is.EqualTo((uint)marker));
            Assert.That(response.AvailableSequenceNumbers, Is.EqualTo(marker < 4 ? new uint[] { 1, 2 } : new uint[] { 2, 4 }));
        }
        Assert.That(first.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(original));
        foreach (var sequence in new uint[] { 1, 3 })
            RequireStatus(() => _manager.Republish(new RepublishRequest
            {
                RequestHeader = Header(),
                SubscriptionId = subscription,
                RetransmitSequenceNumber = sequence
            }), UaStatusCodes.BadMessageNotAvailable);
        var replay = _manager.Republish(new RepublishRequest { RequestHeader = Header(), SubscriptionId = subscription, RetransmitSequenceNumber = 4 });
        Assert.That(replay.NotificationMessage.SequenceNumber, Is.EqualTo(4));
    }

    /// <summary>同服独立会话共享重传额度，额满时保留其他会话的消息；确认、删除或撤权随旧消息归还额度。</summary>
    [TestCase("ack")]
    [TestCase("delete")]
    [TestCase("revoke")]
    public async Task RetransmissionServerBytesFollowMessageLifetime(string release)
    {
        _manager.Dispose();
        _manager = new UaSubscriptionManager(_space, _clock, new UaSubscriptionOptions { MaximumRetransmissionBytes = 1500 });
        var source = Source("first-body", UaNodeIds.ByteString, new UaVariant(UaBuiltInType.ByteString, new byte[1024]));
        var other = Source("second-body", UaNodeIds.ByteString, new UaVariant(UaBuiltInType.ByteString, new byte[1024]));
        var first = Subscribe();
        AddItem(first, source);
        var second = _manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = Header(OtherSession),
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 1,
            RequestedLifetimeCount = 30,
            PublishingEnabled = true
        }).SubscriptionId;
        var created = _manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(OtherSession),
            SubscriptionId = second,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest {
                ItemToMonitor = new ReadValueId { NodeId = other.NodeId, AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = 2, QueueSize = 1, SamplingInterval = 20 } } }
        });
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Advance(20);
        Assert.That((await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default)).AvailableSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
        var refused = await _manager.Publish(new PublishRequest { RequestHeader = Header(OtherSession) }, default);
        Assert.That(Changes(refused).Single().ClientHandle, Is.EqualTo(2));
        Assert.That(refused.AvailableSequenceNumbers, Is.Empty);
        Assert.That(_manager.Republish(new RepublishRequest { RequestHeader = Header(), SubscriptionId = first, RetransmitSequenceNumber = 1 })
            .NotificationMessage.SequenceNumber, Is.EqualTo(1));
        if (release == "delete")
            Assert.That(_manager.Delete(new DeleteSubscriptionsRequest { RequestHeader = Header(), SubscriptionIds = new[] { first } }).Results,
                Is.EqualTo(new[] { UaStatusCodes.Good }));
        else if (release == "revoke")
        {
            Assert.That(_space.DeleteNode(new DeleteNodesItem { NodeId = source.NodeId, DeleteTargetReferences = true }),
                Is.EqualTo(UaStatusCodes.Good));
            RequireStatus(() => _manager.Republish(new RepublishRequest { RequestHeader = Header(), SubscriptionId = first, RetransmitSequenceNumber = 1 }),
                UaStatusCodes.BadNodeIdUnknown);
        }
        else
        {
            Advance(40);
            var confirmed = await _manager.Publish(new PublishRequest
            {
                RequestHeader = Header(),
                SubscriptionAcknowledgements =
                new[] { new SubscriptionAcknowledgement { SubscriptionId = first, SequenceNumber = 1 } }
            }, default);
            Assert.That(confirmed.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        }
        var changed = new byte[1024];
        changed[^1] = 91;
        other.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ByteString, changed)));
        Advance(20);
        var accepted = await _manager.Publish(new PublishRequest { RequestHeader = Header(OtherSession) }, default);
        Assert.That(accepted.AvailableSequenceNumbers, Is.EqualTo(new uint[] { 2 }));
        Assert.That(Changes(accepted).Single().Value.Value!.Value.Value, Is.EqualTo(changed));
    }

    /// <summary>
    /// 重传缓存满时只淘汰最旧消息，发布容量满只结束最旧请求，关闭后所有剩余等待都完成。
    /// </summary>
    [Test]
    public async Task PublishAndRetransmissionCapacitiesRemainIndependent()
    {
        _manager.Dispose();
        _manager = new UaSubscriptionManager(_space, _clock, new UaSubscriptionOptions
        {
            MaximumPublishRequests = 2,
            MaximumRetransmissionMessages = 2
        });
        var subscription = Subscribe();
        AddItem(subscription, _node);
        for (var index = 0; index < 3; index++)
        {
            _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(index)));
            Advance(20);
            var published = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
            Assert.That(published.NotificationMessage.SequenceNumber, Is.EqualTo(index + 1));
            Assert.That(Changes(published).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(index));
        }
        RequireStatus(() => _manager.Republish(new RepublishRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            RetransmitSequenceNumber = 1
        }), UaStatusCodes.BadMessageNotAvailable);
        Assert.That(_manager.Republish(new RepublishRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            RetransmitSequenceNumber = 2
        }).NotificationMessage.SequenceNumber, Is.EqualTo(2));
        var oldest = _manager.Publish(new PublishRequest { RequestHeader = Header() }, default).AsTask();
        var middle = _manager.Publish(new PublishRequest { RequestHeader = Header() }, default).AsTask();
        var newest = _manager.Publish(new PublishRequest { RequestHeader = Header() }, default).AsTask();
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await oldest))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyPublishRequests));
        Assert.That(middle.IsCompleted, Is.False);
        Assert.That(newest.IsCompleted, Is.False);
        _manager.RemoveSession(Session, true);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await middle))!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await newest))!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
    }

    /// <summary>
    /// 转移保留监控项与未确认正文，原会话取得最终转移状态后失去访问权，目标按请求补发初始值。
    /// </summary>
    [Test]
    public async Task TransferPreservesQueuesAndMovesOwnershipAtomically()
    {
        var owner = new UaSubscriptionOwner(UserTokenType.UserName, "account", true);
        var subscription = _manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = Header(),
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 2,
            RequestedLifetimeCount = 30,
            PublishingEnabled = true
        }, owner).SubscriptionId;
        AddItem(subscription, _node);
        Advance(20);
        var original = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
        var sourcePending = _manager.Publish(new PublishRequest { RequestHeader = Header() }, default).AsTask();
        var rejected = _manager.Transfer(new TransferSubscriptionsRequest
        {
            RequestHeader = Header(OtherSession),
            SubscriptionIds = new[] { subscription }
        }, new UaSubscriptionOwner(UserTokenType.UserName, "different", true));
        Assert.That(rejected.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(sourcePending.IsCompleted, Is.False);
        var transferred = _manager.Transfer(new TransferSubscriptionsRequest
        {
            RequestHeader = Header(OtherSession),
            SubscriptionIds = new[] { subscription, subscription },
            SendInitialValues = true
        }, owner);
        Assert.That(transferred.Results!.Select(item => item.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadNothingToDo }));
        Assert.That(transferred.Results![0].AvailableSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
        var statusMessage = await sourcePending;
        Assert.That(statusMessage.SubscriptionId, Is.EqualTo(subscription));
        var status = (StatusChangeNotification)UaMessageEncoding.DecodeExtension(statusMessage.NotificationMessage.NotificationData!.Single())!;
        Assert.That(status.Status, Is.EqualTo(UaStatusCodes.GoodSubscriptionTransferred));
        RequireStatus(() => _manager.Republish(new RepublishRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            RetransmitSequenceNumber = 1
        }), UaStatusCodes.BadSubscriptionIdInvalid);
        var replay = _manager.Republish(new RepublishRequest
        {
            RequestHeader = Header(OtherSession),
            SubscriptionId = subscription,
            RetransmitSequenceNumber = 1
        });
        Assert.That(replay.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(original.NotificationMessage.NotificationData!.Single().Body));
        var initial = await _manager.Publish(new PublishRequest { RequestHeader = Header(OtherSession) }, default);
        Assert.That(initial.NotificationMessage.SequenceNumber, Is.EqualTo(3));
        Assert.That(Changes(initial).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(10));
    }

    /// <summary>
    /// 保留关闭的订阅只能由相同认证主体恢复；匿名 None 不能接管，启用签名且相同应用才允许恢复。
    /// </summary>
    [TestCase(UserTokenType.UserName, false, TestName = "SubscriptionTransfer_ClosedUser")]
    [TestCase(UserTokenType.Anonymous, true, TestName = "SubscriptionTransfer_ClosedAnonymous")]
    public async Task RetainedSubscriptionsRequireAuthenticatedContinuity(UserTokenType type, bool anonymous)
    {
        var owner = new UaSubscriptionOwner(type, "stable-owner", true);
        var subscription = _manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = Header(),
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 2,
            RequestedLifetimeCount = 30,
            PublishingEnabled = true
        }, owner).SubscriptionId;
        AddItem(subscription, _node);
        _manager.RemoveSession(Session, false);
        var request = new TransferSubscriptionsRequest { RequestHeader = Header(OtherSession), SubscriptionIds = new[] { subscription } };
        if (anonymous)
        {
            var denied = _manager.Transfer(request, owner with { Secure = false });
            Assert.That(denied.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        }
        Assert.That(_manager.Transfer(request, owner).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Advance(20);
        var published = await _manager.Publish(new PublishRequest { RequestHeader = Header(OtherSession) }, default);
        Assert.That(published.SubscriptionId, Is.EqualTo(subscription));
        Assert.That(Changes(published).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(10));
    }

    /// <summary>
    /// 修改原始数组不能改变已采样的排队值，通知正文与后续业务更新始终分离。
    /// </summary>
    [Test]
    public async Task QueuedArrayValuesKeepTheirOwnSnapshots()
    {
        var values = new[] { 1, 2, 3 };
        var source = new UaNode(new UaNodeId("snapshot-array", 1), NodeClass.Variable, new UaQualifiedName(1, "Array"), new UaLocalizedText("Array"),
            UaNodeIds.Int32, new UaDataValue(new UaVariant(UaBuiltInType.Int32, values, true)), valueRank: UaValueRanks.OneDimension);
        _space.AddNode(source);
        var subscription = Subscribe(maximumNotifications: 1);
        AddItem(subscription, source, queueSize: 2);
        values[0] = 100;
        Advance(20);
        var first = Changes(await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default)).Single();
        var second = Changes(await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default)).Single();
        Assert.That(first.Value.Value!.Value.Value, Is.EqualTo(new[] { 1, 2, 3 }));
        Assert.That(second.Value.Value!.Value.Value, Is.EqualTo(new[] { 100, 2, 3 }));
    }

    /// <summary>
    /// 百分比阈值严格大于工程量跨度比例才报告；范围变更立即生效，范围错误只影响本项且可恢复。
    /// </summary>
    [Test]
    public async Task PercentDeadbandUsesTheCurrentEngineeringRange()
    {
        var source = Source("engineering-source", UaNodeIds.Double, UaVariant.FromDouble(10));
        var property = new UaNode(new UaNodeId("engineering-property", 1), NodeClass.Variable, new UaQualifiedName(0, "EURange"),
            new UaLocalizedText("EURange"), UaNodeIds.Structure, new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject,
                UaMessageEncoding.EncodeExtension(new Protocol.Range { Low = 0, High = 100 }))));
        _space.AddNode(property);
        _space.AddReference(source.NodeId, UaNodeIds.HasProperty, property.NodeId);
        var subscription = Subscribe();
        AddItem(subscription, source, filter: new DataChangeFilter
        {
            Trigger = DataChangeTrigger.StatusValueTimestamp,
            DeadbandType = (uint)DeadbandType.Percent,
            DeadbandValue = 10
        });
        Advance(20);
        Assert.That(Changes(await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default)).Single().Value.Value!.Value.GetDouble(), Is.EqualTo(10));
        source.UpdateValue(new UaDataValue(UaVariant.FromDouble(20), SourceTimestamp: _clock.GetUtcNow().UtcDateTime));
        Advance(20);
        var pending = _manager.Publish(new PublishRequest { RequestHeader = Header() }, default).AsTask();
        Assert.That(pending.IsCompleted, Is.False);
        property.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject,
            UaMessageEncoding.EncodeExtension(new Protocol.Range { Low = 0, High = 50 }))));
        Advance(20);
        Assert.That(Changes(await pending).Single().Value.Value!.Value.GetDouble(), Is.EqualTo(20));
        property.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject,
            UaMessageEncoding.EncodeExtension(new Protocol.Range { Low = 100, High = 0 }))));
        Advance(20);
        var invalid = Changes(await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default)).Single();
        Assert.That(invalid.Value.StatusCode, Is.EqualTo(UaStatusCodes.BadDeadbandFilterInvalid));
        property.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject,
            UaMessageEncoding.EncodeExtension(new Protocol.Range { Low = 0, High = 50 }))));
        Advance(20);
        var recovered = Changes(await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default)).Single();
        Assert.That(recovered.Value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(recovered.Value.Value!.Value.GetDouble(), Is.EqualTo(20));
    }

    /// <summary>
    /// 无死区时来源时标独立触发，启用绝对死区后仅时标和不足阈值的数据变化不得报告。
    /// </summary>
    [TestCase(DeadbandType.None, true, TestName = "SubscriptionTrigger_TimestampWithoutDeadband")]
    [TestCase(DeadbandType.Absolute, false, TestName = "SubscriptionTrigger_TimestampSuppressedByDeadband")]
    public async Task TimestampTriggerObeysDeadbandSemantics(DeadbandType deadband, bool expected)
    {
        var subscription = Subscribe();
        AddItem(subscription, _node, filter: new DataChangeFilter
        {
            Trigger = DataChangeTrigger.StatusValueTimestamp,
            DeadbandType = (uint)deadband,
            DeadbandValue = 5
        });
        Advance(20);
        await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
        var sourceTime = _clock.GetUtcNow().UtcDateTime;
        _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(10), SourceTimestamp: sourceTime));
        Advance(20);
        var pending = _manager.Publish(new PublishRequest { RequestHeader = Header() }, default).AsTask();
        Assert.That(pending.IsCompleted, Is.EqualTo(expected));
        if (expected)
            Assert.That(Changes(await pending).Single().Value.SourceTimestamp, Is.EqualTo(sourceTime));
        else
        {
            _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(16)));
            Advance(20);
            Assert.That(Changes(await pending).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(16));
        }
    }

    /// <summary>
    /// 暂停发布继续采样但只返回保活；恢复后一次交付原有有序队列，禁用监控才清除队列。
    /// </summary>
    [Test]
    public async Task PublishingPausePreservesSamplingAndQueuedValues()
    {
        var subscription = Subscribe();
        AddItem(subscription, _node, queueSize: 3);
        Assert.That(_manager.SetPublishing(new SetPublishingModeRequest
        {
            RequestHeader = Header(),
            PublishingEnabled = false,
            SubscriptionIds = new[] { subscription }
        }).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Advance(20);
        Assert.That((await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default)).NotificationMessage.NotificationData, Is.Empty);
        _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(20)));
        Advance(20);
        var waiting = _manager.Publish(new PublishRequest { RequestHeader = Header() }, default).AsTask();
        Assert.That(waiting.IsCompleted, Is.False);
        _manager.SetPublishing(new SetPublishingModeRequest
        {
            RequestHeader = Header(),
            PublishingEnabled = true,
            SubscriptionIds = new[] { subscription }
        });
        Advance(20);
        Assert.That(Changes(await waiting).Select(item => item.Value.Value!.Value.GetInt32()), Is.EqualTo(new[] { 10, 20 }));
    }

    /// <summary>
    /// 多个队列不能绕过总槽位预算；失败修改不占容量，删除和订阅到期分别归还全部已分配槽位。
    /// </summary>
    [Test]
    public async Task AggregateQueueCapacityIsReservedAndReleasedAtomically()
    {
        _manager.Dispose();
        _manager = new UaSubscriptionManager(_space, _clock, new UaSubscriptionOptions { MaximumQueuedValues = 3 });
        var subscription = Subscribe(lifetime: 6);
        var first = AddItem(subscription, _node, queueSize: 2);
        var second = AddItem(subscription, _node, handle: 2);
        var rejected = _manager.ModifyItems(new ModifyMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            ItemsToModify = new[]
            {
                new MonitoredItemModifyRequest { MonitoredItemId = second,
                    RequestedParameters = new MonitoringParameters { ClientHandle = 999, QueueSize = 2, SamplingInterval = 20 } }
            }
        });
        Assert.That(rejected.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfMemory));
        Advance(20);
        var notifications = Changes(await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default));
        Assert.That(notifications.Select(item => item.ClientHandle), Is.EqualTo(new uint[] { 1, 2 }));
        var deleted = _manager.DeleteItems(new DeleteMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            MonitoredItemIds = new[] { first, first }
        });
        Assert.That(deleted.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadMonitoredItemIdInvalid }));
        Assert.That(AddItem(subscription, _node, queueSize: 2), Is.Not.EqualTo(first));
        Advance(120);
        var replacement = Subscribe();
        AddItem(replacement, _node, queueSize: 3);
        Advance(20);
        var pending = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
        Assert.That(pending.SubscriptionId, Is.EqualTo(subscription));
        var resumed = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
        Assert.That(resumed.SubscriptionId, Is.EqualTo(replacement));
        Assert.That(Changes(resumed).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(10));
    }

    /// <summary>
    /// 队列头已回绕时只修改句柄和时标不能重排槽位；缩容严格按新的丢弃方向保留通知。
    /// </summary>
    [TestCase(true, TestName = "SubscriptionResize_RetainNewest")]
    [TestCase(false, TestName = "SubscriptionResize_RetainOldest")]
    public async Task QueueReconfigurationPreservesWrappedOrder(bool discardOldest)
    {
        var subscription = Subscribe(maximumNotifications: 1);
        var item = AddItem(subscription, _node, queueSize: 3);
        Advance(20);
        await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
        foreach (var value in new[] { 20, 30, 40 })
        {
            _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(value)));
            Advance(20);
        }
        var changed = _manager.ModifyItems(new ModifyMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToModify = new[] { new MonitoredItemModifyRequest
            {
                MonitoredItemId = item, RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = 2, QueueSize = 3, SamplingInterval = 20, DiscardOldest = discardOldest
                }
            } }
        });
        Assert.That(changed.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var first = Changes(await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default)).Single();
        Assert.That(first.ClientHandle, Is.EqualTo(2));
        Assert.That(first.Value.Value!.Value.GetInt32(), Is.EqualTo(20));
        Assert.That(first.Value.ServerTimestamp, Is.Null);
        _manager.ModifyItems(new ModifyMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            ItemsToModify = new[] { new MonitoredItemModifyRequest
            {
                MonitoredItemId = item, RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = 2, QueueSize = 1, SamplingInterval = 20, DiscardOldest = discardOldest
                }
            } }
        });
        var retained = Changes(await _manager.Publish(new PublishRequest { RequestHeader = Header() }, default)).Single();
        Assert.That(retained.Value.Value!.Value.GetInt32(), Is.EqualTo(discardOldest ? 40 : 30));
    }

    /// <summary>
    /// 安装具有固定身份的业务源，业务更新可以随后通过同一生产节点入口进行。
    /// </summary>
    private UaNode Source(string name, UaNodeId dataType, UaVariant value)
    {
        var node = new UaNode(new UaNodeId(name, 1), NodeClass.Variable, new UaQualifiedName(1, name), new UaLocalizedText(name),
            dataType, new UaDataValue(value, SourceTimestamp: _clock.GetUtcNow().UtcDateTime), writable: true);
        _space.AddNode(node);
        return node;
    }

    /// <summary>
    /// 使用有界短周期订阅，各测试只修改要检查的参数。
    /// </summary>
    private uint Subscribe(uint maximumNotifications = 0, uint lifetime = 30)
    {
        return _manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = Header(),
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 2,
            RequestedLifetimeCount = lifetime,
            PublishingEnabled = true,
            MaxNotificationsPerPublish = maximumNotifications
        }).SubscriptionId;
    }

    /// <summary>
    /// 标准源生成模型建立监控项，调用成功必须产生非零服务器身份。
    /// </summary>
    private uint AddItem(uint subscription, UaNode node, MonitoringMode mode = MonitoringMode.Reporting, uint queueSize = 1,
        bool discardOldest = true, uint handle = 1, DataChangeFilter? filter = null)
    {
        var response = _manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = node.NodeId, AttributeId = UaAttributeIds.Value }, MonitoringMode = mode,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = handle, SamplingInterval = 20, QueueSize = queueSize, DiscardOldest = discardOldest,
                    Filter = filter == null ? default : UaMessageEncoding.EncodeExtension(filter)
                }
            } }
        });
        Assert.That(response.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results![0].MonitoredItemId, Is.Not.Zero);
        return response.Results![0].MonitoredItemId;
    }

    /// <summary>
    /// 单调推进后驱动同一生产调度入口，真实 TimerX 的早到回调不会改变结果。
    /// </summary>
    private void Advance(int milliseconds)
    {
        _clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
        _manager.ProcessDueWork();
    }

    /// <summary>
    /// 每次创建独立请求头，避免服务执行器或测试之间共享可变身份。
    /// </summary>
    private static RequestHeader Header(UaNodeId? session = null)
    {
        return new RequestHeader { AuthenticationToken = session ?? Session };
    }

    /// <summary>
    /// 以源生成通知解码器检查真实扩展正文，不能仅断言 Publish 正常返回。
    /// </summary>
    private static MonitoredItemNotification[] Changes(PublishResponse response)
    {
        Assert.That(response.NotificationMessage.NotificationData, Has.Length.EqualTo(1));
        var notification = UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData![0]);
        Assert.That(notification, Is.TypeOf<DataChangeNotification>());
        return ((DataChangeNotification)notification!).MonitoredItems!;
    }

    /// <summary>
    /// 只接受精确协议错误，不把普通异常或无操作算作有效拒绝。
    /// </summary>
    private static void RequireStatus(Action operation, uint status)
    {
        Assert.That(Assert.Throws<UaException>(operation)!.StatusCode, Is.EqualTo(status));
    }
}
