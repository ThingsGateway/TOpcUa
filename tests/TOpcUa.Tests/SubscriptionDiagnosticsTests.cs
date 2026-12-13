using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 可推进时钟下核对订阅诊断与真实队列、重传、开关和生命周期，所有状态通过业务入口建立。
/// </summary>
public sealed class SubscriptionDiagnosticsTests
{
    /// <summary>
    /// 内部可信宿主的逻辑拥有者与业务变量使用独立字符串身份，不借用标准节点编号。
    /// </summary>
    private static readonly UaNodeId Owner = new("diagnostic-owner"), ValueId = new("diagnostic-value", 1);
    /// <summary>
    /// 每例拥有的时钟只推进测试服务器，不调整操作系统时间。
    /// </summary>
    private HandshakeClock _clock = null!;
    /// <summary>
    /// 服务器拥有当前管理器、模型与后台调度，清理时一起释放。
    /// </summary>
    private UaServer _server = null!;
    /// <summary>
    /// 监控读取真实节点状态，测试不改写队列或私有计数。
    /// </summary>
    private UaNode _value = null!;

    /// <summary>
    /// 小容量重传缓存让逐出分支在三个真实消息内可达，周期保持固定以免实际TimerX影响边界。
    /// </summary>
    [SetUp]
    public void CreateState()
    {
        _clock = new HandshakeClock();
        _server = new UaServer(timeProvider: _clock) { SubscriptionOptions = new UaSubscriptionOptions { MaximumRetransmissionMessages = 2 } };
        _value = new UaNode(ValueId, NodeClass.Variable, new(1, "Value"), new("Value"), UaNodeIds.Int32, new(UaVariant.FromInt32(1)));
        _server.AddressSpace.AddNode(_value);
    }

    /// <summary>
    /// 仅释放本用例的服务器与定时器，尚在等待的发布由管理器正常终止。
    /// </summary>
    [TearDown]
    public async Task ReleaseState() => await _server.DisposeAsync();

    /// <summary>
    /// 摘要按实际修订后的周期去重，失败请求、同周期修改与重复删除不能污染引用数量。
    /// </summary>
    [Test]
    public void PublishingIntervalSummaryTracksRevisedBucketsAndRejectedChanges()
    {
        using var manager = new UaSubscriptionManager(_server.AddressSpace, _clock,
            new UaSubscriptionOptions { MaximumSubscriptions = 4, MaximumSubscriptionsPerSession = 4 });
        RequireSummary(manager, 0, 0, 0);
        var first = CreateSummarySubscription(manager, 11);
        var second = CreateSummarySubscription(manager, 19);
        var third = CreateSummarySubscription(manager, 29);
        var fourth = CreateSummarySubscription(manager, double.PositiveInfinity);
        Assert.That(first.RevisedPublishingInterval, Is.EqualTo(20));
        Assert.That(second.RevisedPublishingInterval, Is.EqualTo(20));
        Assert.That(third.RevisedPublishingInterval, Is.EqualTo(30));
        Assert.That(fourth.RevisedPublishingInterval, Is.EqualTo(10));
        RequireSummary(manager, 4, 4, 3);
        var full = Assert.Throws<UaException>(() => CreateSummarySubscription(manager, 41));
        Assert.That(full!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManySubscriptions));
        var denied = Assert.Throws<UaException>(() => manager.Modify(new ModifySubscriptionRequest
        {
            RequestHeader = new() { AuthenticationToken = new UaNodeId("summary-foreign-owner") },
            SubscriptionId = third.SubscriptionId,
            RequestedPublishingInterval = 70
        }));
        Assert.That(denied!.StatusCode, Is.EqualTo(UaStatusCodes.BadSubscriptionIdInvalid));
        RequireSummary(manager, 4, 4, 3);
        var unchanged = manager.Modify(new ModifySubscriptionRequest
        {
            RequestHeader = Header(),
            SubscriptionId = first.SubscriptionId,
            RequestedPublishingInterval = 19,
            RequestedLifetimeCount = 100,
            RequestedMaxKeepAliveCount = 2
        });
        Assert.That(unchanged.RevisedPublishingInterval, Is.EqualTo(20));
        RequireSummary(manager, 4, 4, 3);
        manager.Modify(new ModifySubscriptionRequest
        {
            RequestHeader = Header(),
            SubscriptionId = third.SubscriptionId,
            RequestedPublishingInterval = 11,
            RequestedLifetimeCount = 100,
            RequestedMaxKeepAliveCount = 2
        });
        RequireSummary(manager, 4, 4, 2);
        manager.Modify(new ModifySubscriptionRequest
        {
            RequestHeader = Header(),
            SubscriptionId = first.SubscriptionId,
            RequestedPublishingInterval = 31,
            RequestedLifetimeCount = 100,
            RequestedMaxKeepAliveCount = 2
        });
        RequireSummary(manager, 4, 4, 3);
        var removed = manager.Delete(new DeleteSubscriptionsRequest
        {
            RequestHeader = Header(),
            SubscriptionIds = new[] { first.SubscriptionId, first.SubscriptionId }
        });
        Assert.That(removed.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadSubscriptionIdInvalid }));
        RequireSummary(manager, 3, 4, 2);
        Assert.That(manager.Delete(new DeleteSubscriptionsRequest
        {
            RequestHeader = Header(),
            SubscriptionIds = new[] { second.SubscriptionId, third.SubscriptionId }
        }).Results,
            Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good }));
        RequireSummary(manager, 1, 4, 1);
        Assert.That(manager.Delete(new DeleteSubscriptionsRequest
        {
            RequestHeader = Header(),
            SubscriptionIds = new[] { fourth.SubscriptionId }
        }).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        RequireSummary(manager, 0, 4, 0);
        Assert.That(CreateSummarySubscription(manager, 41).RevisedPublishingInterval, Is.EqualTo(50));
        RequireSummary(manager, 1, 5, 1);
        manager.Dispose();
        RequireSummary(manager, 0, 5, 0);
    }

    /// <summary>
    /// 转移和孤立只改变所有权，同周期最后一个引用按真实删除或到期边界退出摘要。
    /// </summary>
    [Test]
    public void PublishingIntervalSummarySurvivesTransferDetachAndExactExpiry()
    {
        using var manager = new UaSubscriptionManager(_server.AddressSpace, _clock, new UaSubscriptionOptions());
        var principal = new UaSubscriptionOwner(UserTokenType.UserName, "summary-operator", true);
        var first = CreateSummarySubscription(manager, 20, 3, principal);
        CreateSummarySubscription(manager, 20, 3, principal);
        CreateSummarySubscription(manager, 40, 3, principal);
        RequireSummary(manager, 3, 3, 2);
        var target = new UaNodeId("summary-transfer-target");
        var transfer = new TransferSubscriptionsRequest
        {
            RequestHeader = new() { AuthenticationToken = target },
            SubscriptionIds = new[] { first.SubscriptionId }
        };
        Assert.That(manager.Transfer(transfer, principal with { Key = "foreign" }).Results!.Single().StatusCode,
            Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        RequireSummary(manager, 3, 3, 2);
        Assert.That(manager.Transfer(transfer, principal).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(manager.Transfer(transfer, principal).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
        manager.RemoveSession(Owner, false);
        RequireSummary(manager, 3, 3, 2);
        manager.RemoveSession(target, true);
        RequireSummary(manager, 2, 3, 2);
        _clock.Advance(TimeSpan.FromMilliseconds(59)); manager.ProcessDueWork();
        RequireSummary(manager, 2, 3, 2);
        _clock.Advance(TimeSpan.FromMilliseconds(1)); manager.ProcessDueWork();
        RequireSummary(manager, 1, 3, 1);
        _clock.Advance(TimeSpan.FromMilliseconds(59)); manager.ProcessDueWork();
        RequireSummary(manager, 1, 3, 1);
        _clock.Advance(TimeSpan.FromMilliseconds(1)); manager.ProcessDueWork();
        RequireSummary(manager, 0, 3, 0);
    }

    /// <summary>
    /// 恢复失败不提交周期目录，成功恢复只统计尚存活的持久订阅并保持重复周期引用。
    /// </summary>
    [TestCase(false, TestName = "PublishingIntervalSummary_RestoreRepeatedLiveIntervals")]
    [TestCase(true, TestName = "PublishingIntervalSummary_RestoreSkipsExpiredIntervals")]
    public async Task PublishingIntervalSummaryRestoresOnlyCommittedLiveSubscriptions(bool expireFirstInterval)
    {
        var store = new UaMemoryDurableSubscriptionStore();
        var options = new UaSubscriptionOptions();
        var durable = new UaDurableSubscriptionOptions { Store = store, CheckpointInterval = int.MaxValue };
        var principal = new UaSubscriptionOwner(UserTokenType.UserName, "summary-durable-operator", true);
        using var source = new UaSubscriptionManager(_server.AddressSpace, _clock, options, durableOptions: durable);
        await source.RestoreAsync();
        var first = CreateSummarySubscription(source, 20, 100, principal);
        var second = CreateSummarySubscription(source, 20, 100, principal);
        var third = CreateSummarySubscription(source, 40, 100, principal);
        CreateSummarySubscription(source, 60, 100, principal);
        Assert.That(source.SetDurable(Owner, first.SubscriptionId, 1), Is.EqualTo(1));
        Assert.That(source.SetDurable(Owner, second.SubscriptionId, 1), Is.EqualTo(1));
        Assert.That(source.SetDurable(Owner, third.SubscriptionId, 2), Is.EqualTo(2));
        RequireSummary(source, 4, 4, 3);
        await source.SaveCheckpointAsync();
        var saved = (await store.LoadAsync()).ToArray();
        source.Dispose();
        var malformed = new byte[saved.Length + 1];
        saved.CopyTo(malformed, 0);
        await store.SaveAsync(malformed);
        using var recovered = new UaSubscriptionManager(_server.AddressSpace, _clock, options, durableOptions: durable);
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await recovered.RestoreAsync());
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        RequireSummary(recovered, 0, 0, 0);
        await store.SaveAsync(saved);
        if (expireFirstInterval) _clock.Advance(TimeSpan.FromHours(1));
        await recovered.RestoreAsync();
        await recovered.RestoreAsync();
        RequireSummary(recovered, expireFirstInterval ? 1u : 3u, expireFirstInterval ? 1u : 3u, expireFirstInterval ? 1u : 2u);
        var restoredIds = recovered.CaptureDiagnosticTopology().Items.Select(item => item.State.Id).ToArray();
        Assert.That(restoredIds, Is.EquivalentTo(expireFirstInterval ? new[] { third.SubscriptionId }
            : new[] { first.SubscriptionId, second.SubscriptionId, third.SubscriptionId }));
        var target = new UaNodeId("summary-durable-target");
        Assert.That(recovered.Transfer(new TransferSubscriptionsRequest
        {
            RequestHeader = new() { AuthenticationToken = target },
            SubscriptionIds = restoredIds
        }, principal).Results!.Select(item => item.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        if (!expireFirstInterval)
        {
            Assert.That(recovered.Delete(new DeleteSubscriptionsRequest
            {
                RequestHeader = new() { AuthenticationToken = target },
                SubscriptionIds = new[] { first.SubscriptionId }
            }).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            RequireSummary(recovered, 2, 3, 2);
            Assert.That(recovered.Delete(new DeleteSubscriptionsRequest
            {
                RequestHeader = new() { AuthenticationToken = target },
                SubscriptionIds = new[] { second.SubscriptionId }
            }).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            RequireSummary(recovered, 1, 3, 1);
        }
        recovered.Dispose();
        RequireSummary(recovered, 0, expireFirstInterval ? 1u : 3u, 0);
    }

    /// <summary>
    /// 创建不是修改或启用，重复相同开关也不累计；外会话失败不污染真实订阅配置和统计。
    /// </summary>
    [Test]
    public void SuccessfulModificationsAndActualPublishingTransitionsAreCounted()
    {
        var id = Subscribe();
        var state = State(id);
        Assert.That(Capture(state).ModifyCount, Is.Zero);
        _server.Subscriptions.Modify(new ModifySubscriptionRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            RequestedPublishingInterval = 31,
            RequestedLifetimeCount = 90,
            RequestedMaxKeepAliveCount = 3,
            MaxNotificationsPerPublish = 5,
            Priority = 7
        });
        var failed = Assert.Throws<UaException>(() => _server.Subscriptions.Modify(new ModifySubscriptionRequest
        {
            RequestHeader = new() { AuthenticationToken = new UaNodeId("other") },
            SubscriptionId = id
        }));
        Assert.That(failed!.StatusCode, Is.EqualTo(UaStatusCodes.BadSubscriptionIdInvalid));
        SetPublishing(id, false); SetPublishing(id, false); SetPublishing(id, true); SetPublishing(id, true);
        var value = Capture(state);
        Assert.That(value.ModifyCount, Is.EqualTo(1)); Assert.That(value.EnableCount, Is.EqualTo(1)); Assert.That(value.DisableCount, Is.EqualTo(1));
        Assert.That(value.PublishingInterval, Is.EqualTo(40)); Assert.That(value.MaxLifetimeCount, Is.EqualTo(90));
        Assert.That(value.MaxKeepAliveCount, Is.EqualTo(3)); Assert.That(value.MaxNotificationsPerPublish, Is.EqualTo(5));
        Assert.That(value.Priority, Is.EqualTo(7)); Assert.That(value.PublishingEnabled, Is.True);
        value.ModifyCount = uint.MaxValue;
        Assert.That(Capture(state).ModifyCount, Is.EqualTo(1));
    }

    /// <summary>
    /// 诊断必须对应实际消息：缺失重传只增加请求，缓存逐出、确认、保活及下一序号分别保持独立语义。
    /// </summary>
    [Test]
    public async Task PublishRepublishAcknowledgementAndEvictionFollowActualMessages()
    {
        var id = Subscribe(); var state = State(id); Monitor(id);
        for (var index = 1; index <= 3; index++)
        {
            _value.UpdateValue(new(UaVariant.FromInt32(index))); Advance(20);
            var published = await _server.Subscriptions.Publish(new PublishRequest { RequestHeader = Header() }, default);
            Assert.That(published.NotificationMessage.SequenceNumber, Is.EqualTo(index));
            var change = (DataChangeNotification)UaMessageEncoding.DecodeExtension(published.NotificationMessage.NotificationData!.Single())!;
            Assert.That(change.MonitoredItems!.Single().Value.Value!.Value.GetInt32(), Is.EqualTo(index));
        }
        var initial = Capture(state);
        Assert.That(initial.PublishRequestCount, Is.EqualTo(3)); Assert.That(initial.NotificationsCount, Is.EqualTo(3));
        Assert.That(initial.DataChangeNotificationsCount, Is.EqualTo(3)); Assert.That(initial.EventNotificationsCount, Is.Zero);
        Assert.That(initial.DiscardedMessageCount, Is.EqualTo(1)); Assert.That(initial.UnacknowledgedMessageCount, Is.EqualTo(2));
        Assert.That(initial.NextSequenceNumber, Is.EqualTo(4));
        var unavailable = Assert.Throws<UaException>(() => _server.Subscriptions.Republish(new RepublishRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            RetransmitSequenceNumber = 1
        }));
        Assert.That(unavailable!.StatusCode, Is.EqualTo(UaStatusCodes.BadMessageNotAvailable));
        var replay = _server.Subscriptions.Republish(new RepublishRequest { RequestHeader = Header(), SubscriptionId = id, RetransmitSequenceNumber = 3 });
        Assert.That(replay.NotificationMessage.SequenceNumber, Is.EqualTo(3));
        var acknowledged = _server.Subscriptions.Publish(new PublishRequest
        {
            RequestHeader = Header(),
            SubscriptionAcknowledgements = new[] {
            new SubscriptionAcknowledgement { SubscriptionId = id, SequenceNumber = 2 } }
        }, default).AsTask();
        Advance(40); var keepAlive = await acknowledged;
        Assert.That(keepAlive.Results, Is.EqualTo(new[] { UaStatusCodes.Good })); Assert.That(keepAlive.NotificationMessage.NotificationData, Is.Empty);
        Assert.That(keepAlive.NotificationMessage.SequenceNumber, Is.EqualTo(4));
        var final = Capture(state);
        Assert.That(final.RepublishRequestCount, Is.EqualTo(2)); Assert.That(final.RepublishMessageRequestCount, Is.EqualTo(2));
        Assert.That(final.RepublishMessageCount, Is.EqualTo(1)); Assert.That(final.PublishRequestCount, Is.EqualTo(4));
        Assert.That(final.UnacknowledgedMessageCount, Is.EqualTo(1)); Assert.That(final.NextSequenceNumber, Is.EqualTo(4));
        Assert.That(final.CurrentKeepAliveCount, Is.Zero); Assert.That(final.CurrentLifetimeCount, Is.Zero);
        Assert.That(final.NotificationsCount, Is.EqualTo(3));
    }

    /// <summary>
    /// 第二发布周期前、精确边界与边界后分别断言迟到入口，持续迟到不按周期重复累加。
    /// </summary>
    [TestCase(19, 0u, TestName = "SubscriptionDiagnostics_LateBeforeBoundary")]
    [TestCase(20, 1u, TestName = "SubscriptionDiagnostics_LateAtBoundary")]
    [TestCase(21, 1u, TestName = "SubscriptionDiagnostics_LateAfterBoundary")]
    public async Task LateCountTracksEpisodesAndResetsOnlyAfterPublishing(int elapsed, uint expected)
    {
        var id = Subscribe(); var state = State(id); Advance(20); Advance(elapsed);
        Assert.That(Capture(state).LatePublishRequestCount, Is.EqualTo(expected));
        Advance(200);
        var waiting = Capture(state);
        Assert.That(waiting.LatePublishRequestCount, Is.EqualTo(1)); Assert.That(waiting.PublishRequestCount, Is.Zero);
        Assert.That(waiting.CurrentLifetimeCount, Is.GreaterThan(1));
        var response = await _server.Subscriptions.Publish(new PublishRequest { RequestHeader = Header() }, default);
        Assert.That(response.NotificationMessage.NotificationData, Is.Empty); Assert.That(Capture(state).CurrentLifetimeCount, Is.Zero);
        Advance(20); Advance(20); Advance(20);
        Assert.That(Capture(state).LatePublishRequestCount, Is.EqualTo(2)); Assert.That(Capture(state).PublishRequestCount, Is.EqualTo(1));
    }

    /// <summary>
    /// 满队列的真实丢失按两种丢弃方向累计，删除监控项只归还当前数量，不抹掉历史损失。
    /// </summary>
    [TestCase(true, TestName = "SubscriptionDiagnostics_DataDropOldest")]
    [TestCase(false, TestName = "SubscriptionDiagnostics_DataDropNewest")]
    public void DataQueueLossSurvivesItemDeletion(bool discardOldest)
    {
        var id = Subscribe(); var state = State(id); var item = Monitor(id, discardOldest: discardOldest);
        for (var index = 2; index <= 4; index++) { _value.UpdateValue(new(UaVariant.FromInt32(index))); Advance(20); }
        var value = Capture(state);
        Assert.That(value.MonitoringQueueOverflowCount, Is.EqualTo(2)); Assert.That(value.EventQueueOverflowCount, Is.Zero);
        Assert.That(value.MonitoredItemCount, Is.EqualTo(1)); Assert.That(value.DisabledMonitoredItemCount, Is.Zero);
        var disabled = _server.Subscriptions.SetMonitoring(new SetMonitoringModeRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            MonitoringMode = MonitoringMode.Disabled,
            MonitoredItemIds = new[] { item }
        });
        Assert.That(disabled.Results, Is.EqualTo(new[] { UaStatusCodes.Good })); Assert.That(Capture(state).DisabledMonitoredItemCount, Is.EqualTo(1));
        _server.Subscriptions.DeleteItems(new DeleteMonitoredItemsRequest { RequestHeader = Header(), SubscriptionId = id, MonitoredItemIds = new[] { item } });
        Assert.That(Capture(state).MonitoredItemCount, Is.Zero); Assert.That(Capture(state).DisabledMonitoredItemCount, Is.Zero);
        Assert.That(Capture(state).MonitoringQueueOverflowCount, Is.EqualTo(2));
    }

    /// <summary>
    /// 合并的一个溢出事件不能掩盖两次实际事件丢失；发布计数包括实际输出的标准溢出通知。
    /// </summary>
    [TestCase(true, TestName = "SubscriptionDiagnostics_EventDropOldest")]
    [TestCase(false, TestName = "SubscriptionDiagnostics_EventDropNewest")]
    public async Task EventQueueLossAndPublishedEventsHaveIndependentCounts(bool discardOldest)
    {
        var id = Subscribe(); var state = State(id); var origin = new UaNodeId("diagnostic-origin", 1);
        _server.AddressSpace.AddNode(new UaNode(origin, NodeClass.Object, new(1, "Origin"), new("Origin"), eventNotifier: EventNotifierType.SubscribeToEvents));
        var created = _server.Subscriptions.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = origin, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { QueueSize = 2, DiscardOldest = discardOldest,
                    Filter = UaMessageEncoding.EncodeExtension(new EventFilter { SelectClauses = new[] { new SimpleAttributeOperand {
                        TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, "EventType") } } } }) } } }
        });
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        for (var index = 0; index < 4; index++)
            _server.Subscriptions.ReportEvent(new UaEvent(UaNodeIds.BaseEventType, origin, "Origin", _clock.GetUtcNow().UtcDateTime, new("Event sample"), 1));
        Assert.That(Capture(state).EventQueueOverflowCount, Is.EqualTo(2)); Assert.That(Capture(state).MonitoringQueueOverflowCount, Is.Zero);
        Advance(20); var response = await _server.Subscriptions.Publish(new PublishRequest { RequestHeader = Header() }, default);
        var events = (EventNotificationList)UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData!.Single())!;
        Assert.That(events.Events, Has.Length.EqualTo(3));
        Assert.That(events.Events!.Count(value => value.EventFields![0].Value is UaNodeId type && type == UaNodeIds.EventQueueOverflowEventType), Is.EqualTo(1));
        Assert.That(Capture(state).EventNotificationsCount, Is.EqualTo(3)); Assert.That(Capture(state).NotificationsCount, Is.EqualTo(3));
        Assert.That(Capture(state).DataChangeNotificationsCount, Is.Zero);
    }

    /// <summary>
    /// 停采不影响真实配置或发布状态；恢复相同节点身份并保留停采前计数，原节点对象必须退休。
    /// </summary>
    [Test]
    public void CollectionRestoresStableSubscriptionNodesAndKeepsPausedCounters()
    {
        var id = Subscribe(); var state = State(id); _server.Diagnostics.SynchronizeSubscriptions();
        var old = DiagnosticNode(); SetPublishing(id, false); var before = Capture(state);
        _server.Diagnostics.Enabled = false;
        Assert.That(old.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        SetPublishing(id, true);
        _server.Subscriptions.Modify(new ModifySubscriptionRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            RequestedPublishingInterval = 40,
            RequestedLifetimeCount = 100,
            RequestedMaxKeepAliveCount = 2
        });
        _server.Diagnostics.Enabled = true;
        var current = DiagnosticNode(); var after = Capture(state);
        Assert.That(current.NodeId, Is.EqualTo(old.NodeId)); Assert.That(current, Is.Not.SameAs(old));
        Assert.That(after.EnableCount, Is.EqualTo(before.EnableCount)); Assert.That(after.DisableCount, Is.EqualTo(before.DisableCount));
        Assert.That(after.ModifyCount, Is.EqualTo(before.ModifyCount)); Assert.That(after.PublishingInterval, Is.EqualTo(40));
        SetPublishing(id, false); Assert.That(Capture(state).DisableCount, Is.EqualTo(before.DisableCount + 1));
    }

    /// <summary>
    /// 真正到期后数组和节点一起退场；同句柄的旧状态不能再通过本地诊断入口读取。
    /// </summary>
    [TestCase(59, true, TestName = "SubscriptionDiagnostics_ExpiryBeforeBoundary")]
    [TestCase(60, false, TestName = "SubscriptionDiagnostics_ExpiryAtBoundary")]
    [TestCase(61, false, TestName = "SubscriptionDiagnostics_ExpiryAfterBoundary")]
    public void LifetimeBoundaryRetiresTheWholeDiagnosticTopology(int elapsed, bool alive)
    {
        var id = Subscribe(lifetime: 3, keepAlive: 1); var state = State(id); _server.Diagnostics.SynchronizeSubscriptions();
        var node = DiagnosticNode(); Advance(elapsed);
        Assert.That(_server.Subscriptions.CaptureDiagnosticArray(null).Length, Is.EqualTo(alive ? 1 : 0));
        Assert.That(_server.AddressSpace.TryGetNode(node.NodeId, out _), Is.EqualTo(alive));
        if (!alive)
        {
            Assert.That(node.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
            Assert.That(Assert.Throws<UaException>(() => Capture(state))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        }
    }

    /// <summary>
    /// 不采集的标准数组在创建订阅和监控项后仍为空，停采时返回准确品质，恢复不遗留假统计。
    /// </summary>
    [Test]
    public void UncollectedSamplingArrayMatchesTheFrozenServerContract()
    {
        var id = Subscribe(); Monitor(id); Advance(20);
        Assert.That(_server.AddressSpace.TryGetNode(UaNodeIds.SamplingIntervalDiagnosticsArray, out var node), Is.True);
        var enabled = node!.Read(UaAttributeIds.Value);
        Assert.That(enabled.StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(enabled.Value!.Value.IsArray, Is.True);
        Assert.That(enabled.Value.Value.Type, Is.EqualTo(UaBuiltInType.ExtensionObject)); Assert.That(enabled.Value.Value.Value, Is.Empty);
        _server.Diagnostics.Enabled = false;
        Assert.That(node.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNotReadable));
        _server.Diagnostics.Enabled = true;
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.Value, Is.Empty);
    }

    /// <summary>
    /// 拥有者应用身份需跨孤立与检查点保留，失败转移只计请求，成功后只对当前目标会话开放诊断。
    /// </summary>
    [TestCase(false, false, TestName = "SubscriptionDiagnostics_LiveTransferSameApplication")]
    [TestCase(false, true, TestName = "SubscriptionDiagnostics_LiveTransferAlternateApplication")]
    [TestCase(true, false, TestName = "SubscriptionDiagnostics_RestoredTransferSameApplication")]
    [TestCase(true, true, TestName = "SubscriptionDiagnostics_RestoredTransferAlternateApplication")]
    public async Task TransferClassificationUsesTheActualClientApplicationAcrossRestarts(bool restore, bool alternate)
    {
        var store = new UaMemoryDurableSubscriptionStore();
        var options = new UaSubscriptionOptions();
        var durable = new UaDurableSubscriptionOptions { Store = store, CheckpointInterval = int.MaxValue };
        using var source = new UaSubscriptionManager(_server.AddressSpace, _clock, options, durableOptions: durable);
        await source.RestoreAsync();
        var principal = new UaSubscriptionOwner(UserTokenType.UserName, "operator", true);
        var original = Context(Owner, "urn:diagnostic:original");
        var id = source.Create(new CreateSubscriptionRequest
        {
            RequestHeader = Header(),
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 100,
            RequestedMaxKeepAliveCount = 2,
            PublishingEnabled = true
        }, principal, original).SubscriptionId;
        source.SetDurable(Owner, id, 1);
        using var recovered = new UaSubscriptionManager(_server.AddressSpace, _clock, options, durableOptions: durable);
        var manager = source;
        if (restore)
        {
            await source.SaveCheckpointAsync(); source.Dispose(); await recovered.RestoreAsync(); manager = recovered;
        }
        var state = manager.CaptureDiagnosticTopology().Items.Single().State;
        var targetToken = new UaNodeId("diagnostic-target");
        var target = Context(targetToken, alternate ? "urn:diagnostic:alternate" : "urn:diagnostic:original");
        var denied = manager.Transfer(new TransferSubscriptionsRequest { RequestHeader = new() { AuthenticationToken = targetToken }, SubscriptionIds = new[] { id } },
            new UaSubscriptionOwner(UserTokenType.UserName, "foreign", true), target);
        Assert.That(denied.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var rejected = manager.CaptureDiagnostic(state, null);
        Assert.That(rejected.TransferRequestCount, Is.EqualTo(1)); Assert.That(rejected.TransferredToSameClientCount, Is.Zero);
        Assert.That(rejected.TransferredToAltClientCount, Is.Zero);
        if (!restore) manager.RemoveSession(Owner, false);
        var accepted = manager.Transfer(new TransferSubscriptionsRequest { RequestHeader = new() { AuthenticationToken = targetToken }, SubscriptionIds = new[] { id } }, principal, target);
        Assert.That(accepted.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var snapshot = manager.CaptureDiagnostic(state, target);
        Assert.That(snapshot.TransferRequestCount, Is.EqualTo(2));
        Assert.That(snapshot.TransferredToSameClientCount, Is.EqualTo(alternate ? 0 : 1));
        Assert.That(snapshot.TransferredToAltClientCount, Is.EqualTo(alternate ? 1 : 0));
        Assert.That(manager.CheckDiagnosticAccess(state, original), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(manager.CaptureDiagnosticArray(original), Is.Empty); Assert.That(manager.CaptureDiagnosticArray(target), Has.Length.EqualTo(1));
        Assert.That(state.Session, Is.EqualTo(targetToken)); Assert.That(state.ClientApplicationUri, Is.EqualTo(target.User.ApplicationUri));
    }

    /// <summary>
    /// 一个恢复根冲突必须拒绝整个订阅候选目录，宿主对象不能被覆盖，消除冲突后可恢复全部原身份。
    /// </summary>
    [Test]
    public void ConflictingSubscriptionRestorationRollsBackTheWholeDirectory()
    {
        Subscribe(); Subscribe(); _server.Diagnostics.SynchronizeSubscriptions();
        var old = _server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = UaNodeIds.SubscriptionDiagnosticsArray,
            BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = UaNodeIds.HasComponent,
            ResultMask = UaBrowseResultMasks.All
        }).Select(value => value.NodeId.NodeId).ToArray();
        Assert.That(old, Has.Length.EqualTo(2)); _server.Diagnostics.Enabled = false;
        var foreign = new UaNode(old[0], NodeClass.Variable, new(1, "Foreign"), new("Foreign"), UaNodeIds.String, new(new UaVariant(UaBuiltInType.String, "host-owned")));
        _server.AddressSpace.AddNode(foreign);
        Assert.That(Assert.Throws<UaException>(() => _server.Diagnostics.Enabled = true)!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(_server.Diagnostics.Enabled, Is.False); Assert.That(_server.AddressSpace.TryGetNode(old[1], out _), Is.False);
        Assert.That(_server.AddressSpace.TryGetNode(old[0], out var kept), Is.True); Assert.That(kept, Is.SameAs(foreign));
        Assert.That(foreign.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo("host-owned"));
        Assert.That(_server.AddressSpace.DeleteNode(new DeleteNodesItem { NodeId = old[0], DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        _server.Diagnostics.Enabled = true;
        foreach (var id in old) Assert.That(_server.AddressSpace.TryGetNode(id, out _), Is.True);
        Assert.That(_server.Subscriptions.CaptureDiagnosticArray(null), Has.Length.EqualTo(2));
    }

    /// <summary>
    /// 内部授权入口使用与线上相同的已认证主体合同，不伪造节点的权限结果或运行时状态。
    /// </summary>
    private UaAuthorizationContext Context(UaNodeId token, string applicationUri) => new(_server.AddressSpace, null,
        new UaAuthenticatedUser(UserTokenType.UserName, "operator", applicationUri, token), MessageSecurityMode.SignAndEncrypt, _clock);

    /// <summary>
    /// 请求只建立真实订阅配置，创建详细计数不预加启用或修改次数。
    /// </summary>
    private uint Subscribe(uint lifetime = 100, uint keepAlive = 2) => _server.Subscriptions.Create(new CreateSubscriptionRequest
    {
        RequestHeader = Header(),
        RequestedPublishingInterval = 20,
        RequestedMaxKeepAliveCount = keepAlive,
        RequestedLifetimeCount = lifetime,
        PublishingEnabled = true
    }).SubscriptionId;

    /// <summary>
    /// 标准创建服务完成后才返回有效监控项句柄，初始值参与真实队列容量。
    /// </summary>
    private uint Monitor(uint subscription, bool discardOldest = true)
    {
        var response = _server.Subscriptions.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = ValueId, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { SamplingInterval = 20, QueueSize = 2, DiscardOldest = discardOldest } } }
        });
        Assert.That(response.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good)); return response.Results![0].MonitoredItemId;
    }

    /// <summary>
    /// 从诊断拓扑快照取得指定编号的订阅实例，供测试在目录变化后继续观察同一对象。
    /// </summary>
    private UaSubscriptionState State(uint id) => _server.Subscriptions.CaptureDiagnosticTopology().Items.Single(item => item.State.Id == id).State;

    /// <summary>
    /// 与线上节点读取相同的诊断入口返回独占结构，后续断言不能污染累计状态。
    /// </summary>
    private SubscriptionDiagnosticsDataType Capture(UaSubscriptionState state) => _server.Subscriptions.CaptureDiagnostic(state, null);

    /// <summary>
    /// 只从标准数组的真实引用解析动态身份，测试不推算私有NodeId布局。
    /// </summary>
    private UaNode DiagnosticNode()
    {
        var reference = _server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = UaNodeIds.SubscriptionDiagnosticsArray,
            BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = UaNodeIds.HasComponent,
            ResultMask = UaBrowseResultMasks.All
        }).Single();
        Assert.That(_server.AddressSpace.TryGetNode(reference.NodeId.NodeId, out var node), Is.True); return node!;
    }

    /// <summary>
    /// 每次服务使用独立请求头，不在相邻调用之间共享可变身份字段。
    /// </summary>
    private static RequestHeader Header() => new() { AuthenticationToken = Owner };

    /// <summary>
    /// 周期摘要用真实创建和修订结果建立状态，短寿命用例保留三个保活周期的规范下界。
    /// </summary>
    private static CreateSubscriptionResponse CreateSummarySubscription(UaSubscriptionManager manager, double interval,
        uint lifetime = 100, UaSubscriptionOwner principal = default) => manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = Header(),
            RequestedPublishingInterval = interval,
            RequestedMaxKeepAliveCount = 1,
            RequestedLifetimeCount = lifetime,
            PublishingEnabled = true
        }, principal);

    /// <summary>
    /// 三个计数按每个生命周期阶段的明确期望核对，不从被测目录重新计算期望值。
    /// </summary>
    private static void RequireSummary(UaSubscriptionManager manager, uint current, uint cumulative, uint intervals)
        => Assert.That(manager.CaptureSummary(), Is.EqualTo((current, cumulative, intervals)));

    /// <summary>
    /// 重复开关也走真实服务准入，以区分成功调用与实际状态转换。
    /// </summary>
    private void SetPublishing(uint id, bool enabled) => Assert.That(_server.Subscriptions.SetPublishing(new SetPublishingModeRequest
    {
        RequestHeader = Header(),
        SubscriptionIds = new[] { id },
        PublishingEnabled = enabled
    }).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));

    /// <summary>
    /// 同一时钟与调度入口驱动精确周期，真实TimerX重复进入不会再消费已经推进的时间。
    /// </summary>
    private void Advance(int milliseconds) { _clock.Advance(TimeSpan.FromMilliseconds(milliseconds)); _server.Subscriptions.ProcessDueWork(); }
}
