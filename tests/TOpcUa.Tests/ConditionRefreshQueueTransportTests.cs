using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过真实TCP、会话、条件客户端和发布响应验证共用刷新队列的可观察合同。</summary>
public sealed class ConditionRefreshQueueTransportTests
{
    /// <summary>与产品既定事件项相同的容量用于比较百条和千条刷新。</summary>
    private const uint EventCapacity = 256, EventHandle = 41;
    /// <summary>单响应允许容纳千条独立刷新，避免将分页当成队列丢失。</summary>
    private const uint MaximumNotifications = 2048;
    /// <summary>初始化大量真实条件也受单次有界期限约束。</summary>
    private CancellationTokenSource _timeout = null!;
    /// <summary>协议周期由测试时钟推进，网络本身仍使用真实TCP。</summary>
    private HandshakeClock _clock = null!;
    /// <summary>每个用例拥有独立服务及其资源。</summary>
    private UaServer _server = null!;
    /// <summary>真实客户端持有本用例的活动会话。</summary>
    private UaClient _client = null!;
    /// <summary>创建结果的真实订阅和监控身份用于后续控制请求。</summary>
    private uint _subscription, _item;
    /// <summary>条件实例权限可在排队后改变，来源节点权限始终可用。</summary>
    private bool _allowCondition;
    /// <summary>生命周期用例使用原实例进行删除或后续刷新。</summary>
    private UaCondition[] _conditions = Array.Empty<UaCondition>();

    /// <summary>单个用例不复用网络状态或条件目录。</summary>
    [SetUp]
    public void CreateClock()
    {
        _timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        _clock = new HandshakeClock();
        _allowCondition = true;
    }

    /// <summary>初始化或断言失败也关闭已创建的真实网络和模型资源。</summary>
    [TearDown]
    public async Task DisposeConnection()
    {
        _timeout.Cancel();
        if (_client != null) await _client.DisposeAsync();
        if (_server != null) await _server.DisposeAsync();
        _timeout.Dispose();
    }

    /// <summary>默认模式保留完整刷新；共用模式在真实256槽上保留最后255条条件、End及独立溢出标记。</summary>
    [TestCase(false, 100)]
    [TestCase(true, 100)]
    [TestCase(false, 1000)]
    [TestCase(true, 1000)]
    public async Task PublicRefreshPreservesCapacityAndExactIdentities(bool shared, int count)
    {
        var identities = await Start(shared, count);
        await new UaConditionClient(_client).ConditionRefreshAsync(_subscription, _timeout.Token);
        var response = await Publish();
        var values = Events(response.NotificationMessage);
        var overflowed = shared && count + 2 > EventCapacity;
        Assert.That(response.NotificationMessage.SequenceNumber, Is.EqualTo(1));
        Assert.That(response.MoreNotifications, Is.False);
        Assert.That(values.Length, Is.EqualTo(overflowed ? (int)EventCapacity + 1 : count + 2));
        Assert.That(ConditionRefreshQueueTests.Type(values[0]),
            Is.EqualTo(overflowed ? UaNodeIds.EventQueueOverflowEventType : UaNodeIds.RefreshStartEventType));
        Assert.That(ConditionRefreshQueueTests.Type(values[^1]), Is.EqualTo(UaNodeIds.RefreshEndEventType));
        var alarms = values.Where(static value => ConditionRefreshQueueTests.Type(value) == UaNodeIds.OffNormalAlarmType).ToArray();
        var expected = overflowed ? identities.TakeLast((int)EventCapacity - 1).ToArray() : identities;
        Assert.That(alarms.Select(static value => value.EventFields![ConditionRefreshQueueTests.IdColumn].Value),
            Is.EqualTo(expected.Select(static value => value.EventId.ToArray())));
        Assert.That(values.Select(static value => value.ClientHandle), Is.All.EqualTo(EventHandle));
        var replay = await _client.RepublishAsync(new RepublishRequest
        { SubscriptionId = _subscription, RetransmitSequenceNumber = response.NotificationMessage.SequenceNumber }, _timeout.Token);
        Assert.That(replay.NotificationMessage.NotificationData!.Single().Body,
            Is.EqualTo(response.NotificationMessage.NotificationData!.Single().Body));
        Assert.That(Events((await Publish()).NotificationMessage), Is.Empty);
    }

    /// <summary>共用模式完成入队即允许下一次刷新，默认模式仍在End交付前拒绝重复刷新。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task RepeatedRefreshFollowsTheSelectedOwnership(bool shared)
    {
        var identities = await Start(shared, 1);
        var client = new UaConditionClient(_client);
        await client.ConditionRefreshAsync(_subscription, _timeout.Token);
        if (shared) await client.ConditionRefreshAsync(_subscription, _timeout.Token);
        else
        {
            var failure = await Assert.ThrowsAsync<UaException>(async () =>
                await client.ConditionRefreshAsync(_subscription, _timeout.Token));
            Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadRefreshInProgress));
        }
        var values = Events((await Publish()).NotificationMessage);
        var oneRefresh = new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.OffNormalAlarmType, UaNodeIds.RefreshEndEventType };
        Assert.That(values.Select(ConditionRefreshQueueTests.Type),
            Is.EqualTo(shared ? oneRefresh.Concat(oneRefresh) : oneRefresh));
        Assert.That(values.Where(static value => ConditionRefreshQueueTests.Type(value) == UaNodeIds.OffNormalAlarmType)
            .Select(static value => value.EventFields![ConditionRefreshQueueTests.IdColumn].Value),
            Is.All.EqualTo(identities[0].EventId.ToArray()));
        await client.ConditionRefreshAsync(_subscription, _timeout.Token);
        Assert.That(Events((await Publish()).NotificationMessage).Select(ConditionRefreshQueueTests.Type), Is.EqualTo(oneRefresh));
    }

    /// <summary>排队后实例撤权或删除不能泄漏旧正文，标记及后续合法刷新仍走原协议入口。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task QueuedRefreshRechecksConditionOwnership(bool shared, bool remove)
    {
        var identities = await Start(shared, 1);
        var client = new UaConditionClient(_client);
        await client.ConditionRefreshAsync(_subscription, _timeout.Token);
        if (remove) Assert.That(_server.Conditions.Remove(_conditions[0].NodeId), Is.True);
        else _allowCondition = false;
        var values = Events((await Publish()).NotificationMessage);
        Assert.That(values.Select(static value => value.EventFields![ConditionRefreshQueueTests.IdColumn].Value),
            Does.Not.Contain(identities[0].EventId.ToArray()));
        Assert.That(values.Select(ConditionRefreshQueueTests.Type), Does.Contain(UaNodeIds.RefreshStartEventType));
        Assert.That(values.Select(ConditionRefreshQueueTests.Type), Does.Contain(UaNodeIds.RefreshEndEventType));
        _allowCondition = true;
        await client.ConditionRefreshAsync(_subscription, _timeout.Token);
        var next = Events((await Publish()).NotificationMessage);
        Assert.That(next.Select(ConditionRefreshQueueTests.Type), Is.EqualTo(remove
            ? new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.RefreshEndEventType }
            : new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.OffNormalAlarmType, UaNodeIds.RefreshEndEventType }));
        if (!remove) Assert.That(next[1].EventFields![ConditionRefreshQueueTests.IdColumn].Value, Is.EqualTo(identities[0].EventId.ToArray()));
    }

    /// <summary>禁用立即释放已排队刷新，重新启用只在新刷新请求后交付当前条件。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task MonitoringDisableClearsBothRefreshModes(bool shared)
    {
        var identities = await Start(shared, 1);
        var client = new UaConditionClient(_client);
        await client.ConditionRefreshAsync(_subscription, _timeout.Token);
        foreach (var mode in new[] { MonitoringMode.Disabled, MonitoringMode.Reporting })
        {
            var changed = await _client.SetMonitoringModeAsync(new SetMonitoringModeRequest
            { SubscriptionId = _subscription, MonitoringMode = mode, MonitoredItemIds = new[] { _item } }, _timeout.Token);
            Assert.That(changed.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        }
        Assert.That(Events((await Publish()).NotificationMessage), Is.Empty);
        await client.ConditionRefreshAsync(_subscription, _timeout.Token);
        var values = Events((await Publish()).NotificationMessage);
        Assert.That(values.Select(ConditionRefreshQueueTests.Type),
            Is.EqualTo(new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.OffNormalAlarmType, UaNodeIds.RefreshEndEventType }));
        Assert.That(values[1].EventFields![ConditionRefreshQueueTests.IdColumn].Value, Is.EqualTo(identities[0].EventId.ToArray()));
    }

    /// <summary>真实条件先建模再创建监控项，所有观测事件仅由后续标准刷新产生。</summary>
    private async Task<UaConditionSnapshot[]> Start(bool shared, int count)
    {
        _server = new UaServer("urn:queue-refresh-transport", _clock)
        { SubscriptionOptions = new UaSubscriptionOptions { UseEventQueueForConditionRefresh = shared } };
        _conditions = new UaCondition[count];
        var identities = new UaConditionSnapshot[count];
        for (var index = 0; index < count; index++)
        {
            var name = "queue-transport-alarm-" + index;
            var condition = _server.Conditions.Create(new UaConditionOptions
            {
                NodeId = new(name, 1),
                Name = name,
                NodeOptions = new UaNodeOptions { ContextAccess = (_, _) => _allowCondition ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied }
            });
            _conditions[index] = condition;
            identities[index] = condition.SetActive(true);
        }
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await _server.StartAsync(endpoint, _timeout.Token);
        _client = new UaClient();
        await _client.ConnectAsync(endpoint, _timeout.Token);
        await _client.OpenSessionAsync(_timeout.Token);
        _subscription = (await _client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true,
            MaxNotificationsPerPublish = MaximumNotifications
        }, _timeout.Token)).SubscriptionId;
        var created = (await _client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = _subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = EventHandle, QueueSize = EventCapacity,
                    DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(ConditionRefreshQueueTests.CreateFilter()) }
            } }
        }, _timeout.Token)).Results!.Single();
        Assert.That(created.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(created.RevisedQueueSize, Is.EqualTo(EventCapacity));
        _item = created.MonitoredItemId;
        return identities;
    }

    /// <summary>每次推进一个真实发布周期，空保活与事件通知在断言中显式区分。</summary>
    private async Task<PublishResponse> Publish()
    {
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        _server.Subscriptions.ProcessDueWork();
        return await _client.PublishAsync(new PublishRequest(), _timeout.Token);
    }

    /// <summary>正式消息为空时返回空集合，非空时要求单个真实事件通知正文。</summary>
    private static EventFieldList[] Events(NotificationMessage message)
        => message.NotificationData is not { Length: > 0 } ? Array.Empty<EventFieldList>()
            : ((EventNotificationList)UaMessageEncoding.DecodeExtension(message.NotificationData.Single())!).Events!;
}
