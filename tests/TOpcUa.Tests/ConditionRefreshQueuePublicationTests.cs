using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过真实授权回调重入发布，检查原通知所有权、后继事件和编码失败的清理。</summary>
public sealed class ConditionRefreshQueuePublicationTests
{
    /// <summary>来源、会话和监控身份属于测试业务，不复用协议内置编号。</summary>
    private static readonly UaNodeId Source = new("queue-publication-source", 1), Session = new("queue-publication-session");
    /// <summary>普通项与编码故障项使用不同客户端句柄。</summary>
    private const uint EventItemId = 1, PoisonItemId = 2, EventHandle = 17, PoisonHandle = 18;
    /// <summary>两槽用于重入淘汰，完整刷新准备预算独立于普通队列容量。</summary>
    private const int SmallCapacity = 2, RefreshBudget = 32;
    /// <summary>每例拥有独立时钟、地址空间和条件目录。</summary>
    private HandshakeClock _clock = null!;
    /// <summary>服务器只提供真实模型和条件身份，不启动后台网络。</summary>
    private UaServer _server = null!;
    /// <summary>真实发布状态执行与服务端相同的游标、编码和重传路径。</summary>
    private UaSubscriptionState _state = null!;
    /// <summary>业务项的真实事件队列由生产监控状态管理。</summary>
    private UaMonitoredItemState _item = null!;
    /// <summary>当前用例明确选择共享模式及队列淘汰方向。</summary>
    private UaSubscriptionOptions _options = null!;
    /// <summary>一次性动作在真实节点授权中执行，嵌套授权不能再次调用同一动作。</summary>
    private Action? _onAuthorize;
    /// <summary>条件实例权限单独控制，不影响同来源的其他事件。</summary>
    private bool _allowCondition;
    /// <summary>条件正文和访问证明由实际条件目录产生。</summary>
    private UaCondition _condition = null!;

    /// <summary>授权回调由来源节点持有，准备阶段没有安排任何重入动作。</summary>
    [SetUp]
    public void CreateSource()
    {
        _clock = new HandshakeClock();
        _server = new UaServer("urn:queue-publication", _clock);
        _allowCondition = true;
        _server.AddressSpace.AddNode(new UaNode(Source, NodeClass.Object, new UaQualifiedName(1, "Source"), default,
            eventNotifier: EventNotifierType.SubscribeToEvents, options: new UaNodeOptions
            {
                ContextAccess = (_, _) =>
                {
                    var action = _onAuthorize;
                    _onAuthorize = null;
                    action?.Invoke();
                    return UaStatusCodes.Good;
                }
            }));
        _condition = _server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("queue-publication-alarm", 1),
            Name = "queue-publication-alarm",
            SourceNode = Source,
            NodeOptions = new UaNodeOptions { ContextAccess = (_, _) => _allowCondition ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied }
        });
    }

    /// <summary>失败后也解除动作及模型所有权，不把条件和回调留给其他用例。</summary>
    [TearDown]
    public async Task DisposeSource()
    {
        _onAuthorize = null;
        await _server.DisposeAsync();
    }

    /// <summary>实际发布授权中刷新或实时入队，原批次不能换成新值，提交不能多消费新事件。</summary>
    [TestCase(false, false, false)]
    [TestCase(false, true, false)]
    [TestCase(true, false, false)]
    [TestCase(true, true, false)]
    [TestCase(false, false, true)]
    [TestCase(false, true, true)]
    [TestCase(true, false, true)]
    [TestCase(true, true, true)]
    public void AuthorizationReentryKeepsOriginalPublication(bool shared, bool discardOldest, bool refresh)
    {
        Initialize(shared, discardOldest);
        var original = new[] { Event("before-a"), Event("before-b") };
        foreach (var value in original) Assert.That(_item.QueueEvent(value), Is.True);
        var current = Event("after");
        var retained = _condition.SetActive(true).Event;
        var invoked = 0;
        _onAuthorize = () =>
        {
            invoked++;
            if (refresh) _item.BeginConditionRefresh(_item.PrepareConditionRefresh(new[] { retained }, RefreshBudget));
            else _item.QueueEvent(current);
        };
        var first = _state.Publish(_clock.GetUtcNow().UtcDateTime, _options);
        Assert.That(invoked, Is.EqualTo(1));
        Assert.That(first.SequenceNumber, Is.EqualTo(1));
        Assert.That(Events(first).Select(static value => value.EventFields![ConditionRefreshQueueTests.IdColumn].Value),
            Is.EqualTo(original.Select(static value => ConditionRefreshQueueTests.Identity(value))));
        AssertMessageEqual(_state.Republish(first.SequenceNumber), first);
        var second = _state.Publish(_clock.GetUtcNow().UtcDateTime, _options);
        var values = Events(second);
        Assert.That(second.SequenceNumber, Is.EqualTo(2));
        var expectedTypes = refresh && !shared
            ? new[] { UaNodeIds.RefreshStartEventType, retained.EventType, UaNodeIds.RefreshEndEventType }
            : refresh && discardOldest
                ? new[] { UaNodeIds.EventQueueOverflowEventType, retained.EventType, UaNodeIds.RefreshEndEventType }
                : !refresh && discardOldest
                    ? new[] { UaNodeIds.EventQueueOverflowEventType, current.EventType }
                    : new[] { UaNodeIds.EventQueueOverflowEventType };
        Assert.That(values.Select(ConditionRefreshQueueTests.Type), Is.EqualTo(expectedTypes));
        if (refresh && (!shared || discardOldest))
            Assert.That(values.Single(value => ConditionRefreshQueueTests.Type(value) == retained.EventType)
                .EventFields![ConditionRefreshQueueTests.IdColumn].Value, Is.EqualTo(ConditionRefreshQueueTests.Identity(retained)));
        if (!refresh && discardOldest)
            Assert.That(values[^1].EventFields![ConditionRefreshQueueTests.IdColumn].Value, Is.EqualTo(ConditionRefreshQueueTests.Identity(current)));
        AssertMessageEqual(_state.Republish(second.SequenceNumber), second);
        Assert.That(_state.HasNotifications(), Is.False);
    }

    /// <summary>限额只提交原批次首条时，其余仍在当前队列的事件不能被旧逻辑计数一起消费。</summary>
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void PartialPublicationPreservesUnconsumedAndNewEvents(bool shared, bool refresh)
    {
        Initialize(shared, true);
        _state.Revise(20, 300, 1, 1, 0, _options, _clock.GetTimestamp());
        var original = new[] { Event("before-a"), Event("before-b") };
        foreach (var value in original) Assert.That(_item.QueueEvent(value), Is.True);
        var current = Event("after");
        var retained = _condition.SetActive(true).Event;
        _onAuthorize = () =>
        {
            if (refresh) _item.BeginConditionRefresh(_item.PrepareConditionRefresh(new[] { retained }, RefreshBudget));
            else Assert.That(_item.QueueEvent(current), Is.True);
        };
        var first = _state.Publish(_clock.GetUtcNow().UtcDateTime, _options);
        Assert.That(Events(first).Single().EventFields![ConditionRefreshQueueTests.IdColumn].Value,
            Is.EqualTo(ConditionRefreshQueueTests.Identity(original[0])));
        _state.Revise(20, 300, 1, RefreshBudget, 0, _options, _clock.GetTimestamp());
        var second = _state.Publish(_clock.GetUtcNow().UtcDateTime, _options);
        var values = Events(second);
        var expectedNames = !refresh ? new[] { "EventQueue", "before-b", "after" }
            : shared ? new[] { "EventQueue", "queue-publication-alarm", "ConditionRefresh" }
                : new[] { "before-b", "ConditionRefresh", "queue-publication-alarm", "ConditionRefresh" };
        Assert.That(values.Select(static value => value.EventFields![ConditionRefreshQueueTests.NameColumn].Value), Is.EqualTo(expectedNames));
        Assert.That(second.SequenceNumber, Is.EqualTo(2));
        AssertMessageEqual(_state.Republish(first.SequenceNumber), first);
        AssertMessageEqual(_state.Republish(second.SequenceNumber), second);
        Assert.That(_state.HasNotifications(), Is.False);
    }

    /// <summary>新刷新已经按容量提交后发生真实UTF-8编码失败，重试读取当前队列且不保留旧发布快照。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void EncodingFailureReleasesTheOriginalPublication(bool shared, bool discardOldest)
    {
        Initialize(shared, discardOldest);
        var original = new[] { Event("before-a"), Event("before-b") };
        foreach (var value in original) Assert.That(_item.QueueEvent(value), Is.True);
        var retained = _condition.SetActive(true).Event;
        var poison = AddPoison();
        var invoked = 0;
        _onAuthorize = () =>
        {
            invoked++;
            _item.BeginConditionRefresh(_item.PrepareConditionRefresh(new[] { retained }, RefreshBudget));
        };
        Assert.Throws<EncoderFallbackException>(() => _state.Publish(_clock.GetUtcNow().UtcDateTime, _options));
        Assert.That(invoked, Is.EqualTo(1));
        Assert.That(_state.AvailableSequences(), Is.Empty);
        poison.SetMode(MonitoringMode.Disabled);
        var retried = _state.Publish(_clock.GetUtcNow().UtcDateTime, _options);
        Assert.That(retried.SequenceNumber, Is.EqualTo(1));
        var values = Events(retried);
        var expectedNames = !shared
            ? new[] { "before-a", "before-b", "ConditionRefresh", "queue-publication-alarm", "ConditionRefresh" }
            : discardOldest
                ? new[] { "EventQueue", "queue-publication-alarm", "ConditionRefresh" }
                : new[] { "before-a", "before-b", "EventQueue" };
        Assert.That(values.Select(static value => value.EventFields![ConditionRefreshQueueTests.NameColumn].Value), Is.EqualTo(expectedNames));
        if (!shared || discardOldest)
            Assert.That(values.Single(value => ConditionRefreshQueueTests.Type(value) == retained.EventType)
                .EventFields![ConditionRefreshQueueTests.IdColumn].Value, Is.EqualTo(ConditionRefreshQueueTests.Identity(retained)));
        AssertMessageEqual(_state.Republish(retried.SequenceNumber), retried);
        Assert.That(_state.HasNotifications(), Is.False);
    }

    /// <summary>失败批次已经拒绝的原实例必须永久出队，后续恢复权限不能重新发布它或误删新事件。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void FailedPublicationKeepsNewEventsButDropsRejectedOriginal(bool shared)
    {
        Initialize(shared, true, 4);
        var original = Event("before");
        var denied = _condition.SetActive(true).Event;
        var current = Event("after");
        Assert.That(_item.QueueEvent(original), Is.True);
        Assert.That(_item.QueueEvent(denied), Is.True);
        var poison = AddPoison();
        _onAuthorize = () =>
        {
            Assert.That(_item.QueueEvent(current), Is.True);
            _allowCondition = false;
        };
        Assert.Throws<EncoderFallbackException>(() => _state.Publish(_clock.GetUtcNow().UtcDateTime, _options));
        _allowCondition = true;
        poison.SetMode(MonitoringMode.Disabled);
        var result = _state.Publish(_clock.GetUtcNow().UtcDateTime, _options);
        Assert.That(result.SequenceNumber, Is.EqualTo(1));
        Assert.That(Events(result).Select(static value => value.EventFields![ConditionRefreshQueueTests.IdColumn].Value),
            Is.EqualTo(new[] { ConditionRefreshQueueTests.Identity(original), ConditionRefreshQueueTests.Identity(current) }));
        Assert.That(_state.HasNotifications(), Is.False);
    }

    /// <summary>两项目标仍先完整准备，最后一个目标超预算时共用环也不能留下前一个目标的刷新。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task GlobalPreparationFailureKeepsEveryTargetUnchanged(bool shared)
    {
        var options = new UaSubscriptionOptions { UseEventQueueForConditionRefresh = shared, MaximumConditionRefreshEvents = 3 };
        using var manager = new UaSubscriptionManager(_server.AddressSpace, _clock, options);
        var subscription = manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = Header(),
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }).SubscriptionId;
        var created = manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { Item(EventHandle, 4), Item(PoisonHandle, 4) }
        }).Results!;
        Assert.That(created.Select(static value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        var before = Event("before");
        Assert.That(manager.ReportEvent(before), Is.EqualTo(2));
        Assert.That(Assert.Throws<UaException>(() => manager.RefreshConditions(Session, subscription, null, Array.Empty<UaEvent>()))!
            .StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        manager.ProcessDueWork();
        var response = await manager.Publish(new PublishRequest { RequestHeader = Header() }, CancellationToken.None);
        var first = Events(response.NotificationMessage);
        Assert.That(first.Select(static value => value.ClientHandle), Is.EqualTo(new[] { EventHandle, PoisonHandle }));
        Assert.That(first.Select(static value => value.EventFields![ConditionRefreshQueueTests.IdColumn].Value),
            Is.EqualTo(new[] { ConditionRefreshQueueTests.Identity(before), ConditionRefreshQueueTests.Identity(before) }));
        Assert.That(manager.RefreshConditions(Session, subscription, created[0].MonitoredItemId, Array.Empty<UaEvent>()), Is.True);
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        manager.ProcessDueWork();
        var second = Events((await manager.Publish(new PublishRequest { RequestHeader = Header() }, CancellationToken.None)).NotificationMessage);
        Assert.That(second.Select(static value => value.ClientHandle), Is.All.EqualTo(EventHandle));
        Assert.That(second.Select(ConditionRefreshQueueTests.Type),
            Is.EqualTo(new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.RefreshEndEventType }));
    }

    /// <summary>真实失败批次清除的条件正文不进入v5检查点，恢复权限和会话后仍只保留原标记及合法事件。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CheckpointAfterFailedEncodingCannotReviveRejectedCondition(bool shared)
    {
        var poisonSource = new UaNodeId("queue-checkpoint-poison", 1);
        _server.AddressSpace.AddNode(new UaNode(poisonSource, NodeClass.Object, new UaQualifiedName(1, "Poison"), default,
            eventNotifier: EventNotifierType.SubscribeToEvents));
        var owner = new UaSubscriptionOwner(UserTokenType.UserName, "queue-publication-user", true);
        var options = new UaSubscriptionOptions { UseEventQueueForConditionRefresh = shared };
        var store = new UaMemoryDurableSubscriptionStore();
        var durable = new UaDurableSubscriptionOptions { Store = store, CheckpointInterval = int.MaxValue };
        var condition = _condition.SetActive(true).Event;
        var before = Event("before");
        var after = Event("after");
        uint subscription, target;
        using (var manager = new UaSubscriptionManager(_server.AddressSpace, _clock, options, durableOptions: durable))
        {
            await manager.RestoreAsync();
            subscription = manager.Create(new CreateSubscriptionRequest
            {
                RequestHeader = Header(),
                RequestedPublishingInterval = 20,
                RequestedLifetimeCount = 300,
                RequestedMaxKeepAliveCount = 1,
                PublishingEnabled = true
            }, owner, Authorization(Session)).SubscriptionId;
            manager.SetDurable(Session, subscription, 1);
            var poisonRequest = Item(PoisonHandle, 1);
            poisonRequest.ItemToMonitor.NodeId = poisonSource;
            var created = manager.CreateItems(new CreateMonitoredItemsRequest
            {
                RequestHeader = Header(),
                SubscriptionId = subscription,
                TimestampsToReturn = TimestampsToReturn.Neither,
                ItemsToCreate = new[] { Item(EventHandle, 8), poisonRequest }
            }).Results!;
            Assert.That(created.Select(static value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
            target = created[0].MonitoredItemId;
            Assert.That(manager.ReportEvent(before), Is.EqualTo(1));
            Assert.That(manager.RefreshConditions(Session, subscription, target, new[] { condition }), Is.True);
            Assert.That(manager.ReportEvent(after), Is.EqualTo(1));
            var poison = new UaEvent(UaNodeIds.BaseEventType, poisonSource, "\ud800", _clock.GetUtcNow().UtcDateTime,
                new UaLocalizedText("Poison"), UaEvent.MinimumSeverity);
            Assert.That(manager.ReportEvent(poison), Is.EqualTo(1));
            _allowCondition = false;
            await Assert.ThrowsAsync<EncoderFallbackException>(async () => await Publish(manager, Session));
            Assert.That(manager.DeleteItems(new DeleteMonitoredItemsRequest
            {
                RequestHeader = Header(),
                SubscriptionId = subscription,
                MonitoredItemIds = new[] { created[1].MonitoredItemId }
            }).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            _allowCondition = true;
            await manager.SaveCheckpointAsync();
        }
        var checkpoint = await store.LoadAsync(default);
        Assert.That(checkpoint.Span.IndexOf(Encoding.UTF8.GetBytes("queue-publication-alarm")), Is.LessThan(0));
        using var restored = new UaSubscriptionManager(_server.AddressSpace, _clock, options, durableOptions: durable);
        await restored.RestoreAsync();
        var restoredSession = new UaNodeId("queue-checkpoint-restored");
        Assert.That(restored.Transfer(new TransferSubscriptionsRequest
        {
            RequestHeader = new RequestHeader { AuthenticationToken = restoredSession },
            SubscriptionIds = new[] { subscription }
        }, owner, Authorization(restoredSession)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var result = await Publish(restored, restoredSession);
        Assert.That(result.NotificationMessage.SequenceNumber, Is.EqualTo(1));
        var values = Events(result.NotificationMessage);
        Assert.That(values.Select(static value => value.EventFields![ConditionRefreshQueueTests.NameColumn].Value),
            Is.EqualTo(new[] { "before", "ConditionRefresh", "ConditionRefresh", "after" }));
        Assert.That(values[0].EventFields![ConditionRefreshQueueTests.IdColumn].Value, Is.EqualTo(ConditionRefreshQueueTests.Identity(before)));
        Assert.That(values[^1].EventFields![ConditionRefreshQueueTests.IdColumn].Value, Is.EqualTo(ConditionRefreshQueueTests.Identity(after)));
        Assert.That(restored.RefreshConditions(restoredSession, subscription, target, new[] { condition }), Is.True);
        Assert.That(Events((await Publish(restored, restoredSession)).NotificationMessage)
            .Select(ConditionRefreshQueueTests.Type),
            Is.EqualTo(new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.OffNormalAlarmType, UaNodeIds.RefreshEndEventType }));
    }

    /// <summary>创建同一生产状态链，授权回调在发布已经取得游标后才由测试单次启用。</summary>
    private void Initialize(bool shared, bool discardOldest, uint capacity = SmallCapacity)
    {
        _options = new UaSubscriptionOptions { UseEventQueueForConditionRefresh = shared };
        var authorization = Authorization(Session);
        _state = new UaSubscriptionState(1, Session, new CreateSubscriptionRequest
        { PublishingEnabled = true, RequestedPublishingInterval = 20, MaxNotificationsPerPublish = RefreshBudget }, _options, _clock.GetTimestamp())
        { Authorization = authorization };
        Assert.That(_server.AddressSpace.TryGetNode(Source, out var source), Is.True);
        var request = Item(EventHandle, capacity);
        request.RequestedParameters.DiscardOldest = discardOldest;
        _item = new UaMonitoredItemState(EventItemId, source!, _server.AddressSpace, request, TimestampsToReturn.Neither,
            _state.PublishingInterval, _options, _clock, authorization: authorization, subscription: _state);
        _state.Items.Add(_item.Id, _item);
    }

    /// <summary>无效代理字符只进入故障项的正文投影，避免伪造编码器或扩大正文配额。</summary>
    private UaMonitoredItemState AddPoison()
    {
        Assert.That(_server.AddressSpace.TryGetNode(Source, out var source), Is.True);
        var request = Item(PoisonHandle, 1);
        var poison = new UaMonitoredItemState(PoisonItemId, source!, _server.AddressSpace, request, TimestampsToReturn.Neither,
            _state.PublishingInterval, _options, _clock, subscription: _state);
        _state.Items.Add(poison.Id, poison);
        Assert.That(poison.QueueEvent(Event("\ud800")), Is.True);
        return poison;
    }

    /// <summary>共同监控请求保留标准四字段布局及实际来源。</summary>
    private static MonitoredItemCreateRequest Item(uint handle, uint capacity) => new()
    {
        ItemToMonitor = new ReadValueId { NodeId = Source, AttributeId = UaAttributeIds.EventNotifier },
        MonitoringMode = MonitoringMode.Reporting,
        RequestedParameters = new MonitoringParameters
        {
            ClientHandle = handle,
            QueueSize = capacity,
            DiscardOldest = true,
            Filter = UaMessageEncoding.EncodeExtension(ConditionRefreshQueueTests.CreateFilter())
        }
    };

    /// <summary>普通事件使用真实来源和独立身份，能够区分新旧正文。</summary>
    private UaEvent Event(string name) => new(UaNodeIds.BaseEventType, Source, name, _clock.GetUtcNow().UtcDateTime,
        new UaLocalizedText("Queue publication"), UaEvent.MinimumSeverity);

    /// <summary>所有管理器请求绑定同一个真实逻辑会话。</summary>
    private static RequestHeader Header() => new() { AuthenticationToken = Session };

    /// <summary>恢复前后保留同一用户和应用身份，仅替换实际逻辑会话。</summary>
    private UaAuthorizationContext Authorization(UaNodeId session) => new(_server.AddressSpace, null,
        new UaAuthenticatedUser(UserTokenType.UserName, "queue-publication-user", "urn:queue-publication-client", session),
        MessageSecurityMode.SignAndEncrypt, _clock);

    /// <summary>管理器实际推进周期并发送待验证消息，五秒限额防止测试等待丢失通知。</summary>
    private async Task<PublishResponse> Publish(UaSubscriptionManager manager, UaNodeId session)
    {
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        manager.ProcessDueWork();
        return await manager.Publish(new PublishRequest { RequestHeader = new RequestHeader { AuthenticationToken = session } }, CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>读取正式生成编码器产生的通知正文，不绕过发布序列。</summary>
    private static EventFieldList[] Events(NotificationMessage message)
        => ((EventNotificationList)UaMessageEncoding.DecodeExtension(message.NotificationData!.Single())!).Events!;

    /// <summary>重传比较完整编码正文及序号，不能以事件数量代替所有权验证。</summary>
    private static void AssertMessageEqual(NotificationMessage actual, NotificationMessage expected)
    {
        Assert.That(actual.SequenceNumber, Is.EqualTo(expected.SequenceNumber));
        Assert.That(actual.NotificationData!.Single().Body, Is.EqualTo(expected.NotificationData!.Single().Body));
    }
}
