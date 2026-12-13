using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>刷新必须限定实际会话、订阅和事件项，极小队列及恢复也不能丢失首尾标记。</summary>
public sealed class ConditionRefreshTests
{
    /// <summary>不同会话身份明确分开，不能以相同应用或用户名称代替订阅所有权。</summary>
    private static readonly UaNodeId Session = new("refresh-session"), OtherSession = new("other-refresh-session");
    /// <summary>每例拥有独立完整标准模型和条件目录。</summary>
    private UaServer _server = null!;
    /// <summary>发布边界通过生产时间来源推进，不依赖Thread.Sleep。</summary>
    private HandshakeClock _clock = null!;
    /// <summary>直接服务验收仍使用服务器实际拥有的订阅管理器。</summary>
    private UaSubscriptionManager _manager = null!;

    /// <summary>先建立完整模型，事件产生和订阅创建均进入真实生产路径。</summary>
    [SetUp]
    public void CreateServer()
    {
        _clock = new HandshakeClock();
        _server = new UaServer("urn:condition-refresh-tests", _clock);
        _manager = _server.Subscriptions;
    }

    /// <summary>退出同时清理普通发布和刷新引用，条件与订阅调度均归本例服务器。</summary>
    [TearDown]
    public async Task StopServer() => await _server.DisposeAsync();

    /// <summary>选择普通事件队列时刷新按容量淘汰，并保留标准溢出、首尾标记及现有事件的相对顺序。</summary>
    [TestCase(true, 2u)]
    [TestCase(false, 2u)]
    [TestCase(true, 4u)]
    public void SharedEventQueueRefreshUsesTheConfiguredCapacityAndDiscardDirection(bool discardOldest, uint capacity)
    {
        var condition = Alarm();
        var first = condition.SetActive(true);
        var second = condition.SetActive(true, severity: 750);
        var item = new UaEventMonitoredItemState(_server.AddressSpace, UaNodeIds.Server, _clock);
        item.Configure(new MonitoringParameters
        {
            QueueSize = capacity,
            DiscardOldest = discardOldest,
            Filter = UaMessageEncoding.EncodeExtension(Filter())
        }, new UaSubscriptionOptions { UseEventQueueForConditionRefresh = true });
        Assert.That(item.Enqueue(first.Event), Is.True);
        var prepared = item.PrepareRefresh(new[] { second.Event }, 10);
        item.BeginRefresh(prepared);
        Assert.That(item.RefreshSlots, Is.Zero);
        var events = Drain(item);
        var types = events.Select(value => (UaNodeId)value.EventFields![0].Value!).ToArray();
        var expected = capacity == 4
            ? new[] { UaNodeIds.OffNormalAlarmType, UaNodeIds.RefreshStartEventType, UaNodeIds.OffNormalAlarmType, UaNodeIds.RefreshEndEventType }
            : discardOldest
                ? new[] { UaNodeIds.EventQueueOverflowEventType, UaNodeIds.OffNormalAlarmType, UaNodeIds.RefreshEndEventType }
                : new[] { UaNodeIds.OffNormalAlarmType, UaNodeIds.RefreshStartEventType, UaNodeIds.EventQueueOverflowEventType };
        Assert.That(types, Is.EqualTo(expected));
        Assert.That(events[capacity == 2 && discardOldest ? 1 : 0].EventFields![1].Value,
            Is.EqualTo((capacity == 2 && discardOldest ? second : first).EventId.ToArray()));
    }

    /// <summary>共用队列的刷新经真实发布预览和提交后仍保留容量、丢弃方向及完整事件字段。</summary>
    [TestCase(true, 2u)]
    [TestCase(false, 2u)]
    [TestCase(true, 4u)]
    public async Task SharedQueueRefreshPublishesThroughSubscriptionCommit(bool discardOldest, uint capacity)
    {
        var state = Alarm().SetActive(true);
        using var manager = new UaSubscriptionManager(_server.AddressSpace, _clock,
            new UaSubscriptionOptions { UseEventQueueForConditionRefresh = true });
        var subscription = manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = Header(),
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 10,
            PublishingEnabled = true
        }).SubscriptionId;
        var created = manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = 62, QueueSize = capacity,
                    DiscardOldest = discardOldest, Filter = UaMessageEncoding.EncodeExtension(Filter()) }
            } }
        });
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        manager.RefreshConditions(Session, subscription, null, _server.Conditions.RetainedEvents());
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        manager.ProcessDueWork();
        var response = await manager.Publish(new PublishRequest { RequestHeader = Header() }, CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        var events = Events(response);
        var expected = capacity == 4
            ? new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.OffNormalAlarmType, UaNodeIds.RefreshEndEventType }
            : discardOldest
                ? new[] { UaNodeIds.EventQueueOverflowEventType, UaNodeIds.OffNormalAlarmType, UaNodeIds.RefreshEndEventType }
                : new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.OffNormalAlarmType, UaNodeIds.EventQueueOverflowEventType };
        Assert.That(response.SubscriptionId, Is.EqualTo(subscription));
        Assert.That(events.Select(static value => value.EventFields![0].Value), Is.EqualTo(expected));
        Assert.That(events.Select(static value => value.ClientHandle), Is.All.EqualTo(62));
        Assert.That(events[1].EventFields![1].Value, Is.EqualTo(state.EventId.ToArray()));
    }

    /// <summary>过滤不匹配的保留事件仍必须输出两个标记，容量为一不改变标准刷新顺序。</summary>
    [TestCase(false, TestName = "ConditionRefresh_OneSlotIncludesRetainedState")]
    [TestCase(true, TestName = "ConditionRefresh_OneSlotMarkersBypassWhere")]
    public async Task OneSlotQueuesKeepBothMarkersAndApplyWhereOnlyToConditionEvents(bool excludeCondition)
    {
        var condition = Alarm();
        var state = condition.SetActive(true);
        var subscription = Subscribe();
        CreateItem(subscription, 17, Filter(excludeCondition ? (ushort)900 : (ushort)1));
        _manager.RefreshConditions(Session, subscription, null, _server.Conditions.RetainedEvents());
        var events = Events(await Publish());
        Assert.That(events.Select(value => value.EventFields![0].Value), Is.EqualTo(excludeCondition
            ? new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.RefreshEndEventType }
            : new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.OffNormalAlarmType, UaNodeIds.RefreshEndEventType }));
        Assert.That(events.Select(value => value.ClientHandle), Is.All.EqualTo(17));
        if (!excludeCondition) Assert.That(events[1].EventFields![1].Value, Is.EqualTo(state.EventId.ToArray()));
    }

    /// <summary>Refresh2只影响指定项；同订阅其他项、其他订阅和其他会话均不获得本次刷新。</summary>
    [Test]
    public async Task Refresh2TargetsOneEventItemAndRejectsForeignOrDataItemIdentities()
    {
        Alarm().SetActive(true);
        var subscription = Subscribe();
        var first = CreateItem(subscription, 11, Filter());
        var second = CreateItem(subscription, 12, Filter());
        var anotherSubscription = Subscribe();
        CreateItem(anotherSubscription, 13, Filter());
        var foreign = Assert.Throws<UaException>(() => _manager.RefreshConditions(OtherSession, subscription, first, _server.Conditions.RetainedEvents()));
        Assert.That(foreign!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(Assert.Throws<UaException>(() => _manager.RefreshConditions(Session, subscription, uint.MaxValue, Array.Empty<UaEvent>()))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadMonitoredItemIdInvalid));
        _manager.RefreshConditions(Session, subscription, first, _server.Conditions.RetainedEvents());
        var response = await Publish();
        Assert.That(response.SubscriptionId, Is.EqualTo(subscription));
        Assert.That(Events(response).Select(value => value.ClientHandle), Is.All.EqualTo(11));
        _manager.RefreshConditions(Session, subscription, second, Array.Empty<UaEvent>());
        var following = await Publish();
        if (following.SubscriptionId == anotherSubscription)
        {
            Assert.That(following.NotificationMessage.NotificationData, Is.Empty);
            following = await Publish();
        }
        Assert.That(following.SubscriptionId, Is.EqualTo(subscription));
        Assert.That(Events(following).Select(value => value.ClientHandle), Is.All.EqualTo(12));
    }

    /// <summary>在途刷新明确拒绝重复请求；完整消费后可再次刷新，不能永久锁住目标项。</summary>
    [Test]
    public async Task PendingRefreshRejectsDuplicatesAndReleasesItsBudgetAfterTheEndMarker()
    {
        Alarm().SetActive(true);
        var subscription = Subscribe();
        CreateItem(subscription, 31, Filter());
        _manager.RefreshConditions(Session, subscription, null, _server.Conditions.RetainedEvents());
        Assert.That(Assert.Throws<UaException>(() => _manager.RefreshConditions(Session, subscription, null, Array.Empty<UaEvent>()))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadRefreshInProgress));
        Assert.That(Events(await Publish()), Has.Length.EqualTo(3));
        _manager.RefreshConditions(Session, subscription, null, Array.Empty<UaEvent>());
        Assert.That(Events(await Publish()).Select(value => value.EventFields![0].Value), Is.EqualTo(new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.RefreshEndEventType }));
    }

    /// <summary>刷新前旧事件先交付，刷新期间的新事件只能位于End之后，队列为一的溢出不吞标记。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task LiveEventsNeverOvertakeTheRefreshBoundaryEvenWhenTheRingOverflows(bool overflow)
    {
        var condition = Alarm();
        var subscription = Subscribe();
        CreateItem(subscription, 41, Filter());
        var prior = condition.SetActive(true, severity: 600);
        _manager.RefreshConditions(Session, subscription, null, _server.Conditions.RetainedEvents());
        var next = condition.SetActive(true, severity: 700);
        if (overflow) next = condition.SetActive(true, severity: 800);
        var events = Events(await Publish());
        var types = events.Select(value => (UaNodeId)value.EventFields![0].Value!).ToArray();
        var start = Array.IndexOf(types, UaNodeIds.RefreshStartEventType);
        var end = Array.IndexOf(types, UaNodeIds.RefreshEndEventType);
        Assert.That(start, Is.GreaterThanOrEqualTo(0));
        Assert.That(end, Is.GreaterThan(start));
        Assert.That(events[start + 1].EventFields![1].Value, Is.EqualTo(prior.EventId.ToArray()));
        Assert.That(Array.FindIndex(events, value => value.EventFields![1].Value is byte[] bytes && bytes.SequenceEqual(next.EventId.ToArray())), Is.GreaterThan(end));
    }

    /// <summary>容量不足时全部目标准备回滚，下一次Refresh2仍可正常开始，不能留下半个订阅刷新。</summary>
    [Test]
    public async Task GlobalBudgetFailureLeavesEveryTargetUnmodified()
    {
        using var manager = new UaSubscriptionManager(_server.AddressSpace, _clock, new UaSubscriptionOptions { MaximumConditionRefreshEvents = 3 });
        var subscription = manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = Header(),
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 10,
            PublishingEnabled = true
        }).SubscriptionId;
        var created = manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { RequestItem(51, Filter()), RequestItem(52, Filter()) }
        });
        Assert.That(created.Results!.Select(result => result.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(Assert.Throws<UaException>(() => manager.RefreshConditions(Session, subscription, null, Array.Empty<UaEvent>()))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        manager.RefreshConditions(Session, subscription, created.Results![0].MonitoredItemId, Array.Empty<UaEvent>());
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        manager.ProcessDueWork();
        var response = await manager.Publish(new PublishRequest { RequestHeader = Header() }, CancellationToken.None);
        Assert.That(Events(response).Select(value => value.ClientHandle), Is.All.EqualTo(51));
    }

    /// <summary>部分消费后的检查点保留原始标记、条件EventId、游标和后续普通事件，不从头重刷。</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void RefreshCheckpointRestoresTheExactRemainingSequence(int consumed)
    {
        var condition = Alarm();
        var state = condition.SetActive(true);
        var parameters = new MonitoringParameters { QueueSize = 1, DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(Filter()) };
        var original = new UaEventMonitoredItemState(_server.AddressSpace, UaNodeIds.Server, _clock);
        original.Configure(parameters, new UaSubscriptionOptions());
        original.BeginRefresh(original.PrepareRefresh(new[] { state.Event }, 10));
        for (var index = 0; index < consumed; index++) _ = original.Take(61);
        original.Enqueue(condition.SetActive(true, severity: 750).Event);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        original.WriteCheckpoint(ref writer);
        var restored = new UaEventMonitoredItemState(_server.AddressSpace, UaNodeIds.Server, _clock);
        restored.Configure(parameters, new UaSubscriptionOptions());
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        restored.ReadCheckpoint(ref reader, 10);
        reader.EnsureEnd();
        var expected = Drain(original);
        var actual = Drain(restored);
        Assert.That(actual, Has.Length.EqualTo(4 - consumed));
        Assert.That(actual.Select(value => value.EventFields![0].Value), Is.EqualTo(expected.Select(value => value.EventFields![0].Value)));
        Assert.That(actual.Select(value => value.EventFields![1].Value), Is.EqualTo(expected.Select(value => value.EventFields![1].Value)));
    }

    /// <summary>创建前先激活的条件不会向尚未创建的监控项补发，只有显式刷新会取保留快照。</summary>
    private UaCondition Alarm() => _server.Conditions.Create(new UaConditionOptions { NodeId = new("alarm", 1), Name = "alarm" });
    /// <summary>订阅使用精确可推进的20毫秒周期，保证回归不依赖真实定时器相位。</summary>
    private uint Subscribe() => _manager.Create(new CreateSubscriptionRequest
    {
        RequestHeader = Header(),
        RequestedPublishingInterval = 20,
        RequestedLifetimeCount = 300,
        RequestedMaxKeepAliveCount = 10,
        PublishingEnabled = true
    }).SubscriptionId;
    /// <summary>真实创建结果先验证成功，失败项不能参与后续刷新身份断言。</summary>
    private uint CreateItem(uint subscription, uint handle, EventFilter filter)
    {
        var item = _manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { RequestItem(handle, filter) }
        }).Results!.Single();
        Assert.That(item.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return item.MonitoredItemId;
    }
    /// <summary>固定使用容量一的最小事件环，独立刷新预算必须保证标记与保留正文完整。</summary>
    private static MonitoredItemCreateRequest RequestItem(uint handle, EventFilter filter) => new()
    {
        ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
        MonitoringMode = MonitoringMode.Reporting,
        RequestedParameters = new MonitoringParameters { ClientHandle = handle, QueueSize = 1, DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(filter) }
    };
    /// <summary>只订阅条件正文，模型变更等普通事件不能挤占容量一的条件队列；刷新标记仍绕过where。</summary>
    private static EventFilter Filter(ushort minimum = 1) => new()
    {
        SelectClauses = new[] { Field("EventType"), Field("EventId") },
        WhereClause = new ContentFilter
        {
            Elements = new[]
        {
            new ContentFilterElement { FilterOperator = FilterOperator.And, FilterOperands = new[]
            {
                UaMessageEncoding.EncodeExtension(new ElementOperand { Index = 1 }),
                UaMessageEncoding.EncodeExtension(new ElementOperand { Index = 2 })
            } },
            new ContentFilterElement { FilterOperator = FilterOperator.OfType, FilterOperands = new[]
            {
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new(UaBuiltInType.NodeId, UaNodeIds.ConditionType) })
            } },
            new ContentFilterElement { FilterOperator = FilterOperator.GreaterThanOrEqual, FilterOperands = new[]
            {
                UaMessageEncoding.EncodeExtension(Field("Severity")), UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(minimum) })
            } }
        }
        }
    };
    /// <summary>使用标准BaseEventType选择所有事件，不能因只选ConditionType而丢失刷新标记字段。</summary>
    private static SimpleAttributeOperand Field(string name) => new() { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, name) } };
    /// <summary>只有真实事件正文才算成功，空保活不能代替刷新完成。</summary>
    private static EventFieldList[] Events(PublishResponse response)
        => ((EventNotificationList)UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData!.Single())!).Events!;
    /// <summary>读取当前普通事件和独立刷新序列的实际出队顺序。</summary>
    private static EventFieldList[] Drain(UaEventMonitoredItemState state)
    {
        var result = new List<EventFieldList>();
        while (state.HasNotifications) result.Add(state.Take(61));
        return result.ToArray();
    }
    /// <summary>主动推进一个发布周期，异步方法具有明确期限而不无限等待保活。</summary>
    private async Task<PublishResponse> Publish()
    {
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        _manager.ProcessDueWork();
        return await _manager.Publish(new PublishRequest { RequestHeader = Header() }, CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }
    /// <summary>全部本例服务绑定相同实际逻辑身份，跨会话测试单独传入其他身份。</summary>
    private static RequestHeader Header() => new() { AuthenticationToken = Session };
}
