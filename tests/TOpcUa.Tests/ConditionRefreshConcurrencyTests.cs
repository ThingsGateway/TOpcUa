using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>验证一致刷新在持续状态变化、取消及异步宿主报告下的准入、回滚和后继恢复。</summary>
public sealed class ConditionRefreshConcurrencyTests
{
    /// <summary>每例的真实时间、会话及订阅均由本夹具独占。</summary>
    private HandshakeClock _clock = null!;
    /// <summary>服务器的实际目录和TCP生命周期随用例释放。</summary>
    private UaServer _server = null!;
    /// <summary>真实会话令牌用于刷新权限和后续线上发布。</summary>
    private UaClient _client = null!;
    /// <summary>全部网络等待共享有界期限。</summary>
    private CancellationTokenSource _timeout = null!;
    /// <summary>真实条件状态变化同时产生普通事件，不注入假的刷新正文。</summary>
    private UaCondition _condition = null!;
    /// <summary>本例已通过网络创建的订阅身份。</summary>
    private uint _subscription;
    /// <summary>只在主动刷新线程上安排角色交错，不让真实TimerX后台检查消耗屏障。</summary>
    private int _refreshThread;
    /// <summary>角色回调报告事件时会再次授权，用例阻止自身递归而不屏蔽生产权限检查。</summary>
    private bool _insideAuthorization;
    /// <summary>角色解析时执行的回调，用于控制刷新与授权变更的先后顺序。</summary>
    private Action? _authorize;

    /// <summary>事件来源显式声明角色权限，所有刷新目标均经过实际生产角色检查。</summary>
    [SetUp]
    public async Task CreateServerAndSession()
    {
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _clock = new HandshakeClock();
        var reader = new UaNodeId("refresh-concurrency-reader", 1);
        var source = new UaNodeId("refresh-concurrency-source", 1);
        _server = new UaServer(timeProvider: _clock)
        {
            Authorization = new UaAuthorizationOptions
            {
                ResolveRoles = _ =>
        {
            if (Environment.CurrentManagedThreadId == Volatile.Read(ref _refreshThread) && !_insideAuthorization)
            {
                _insideAuthorization = true;
                try { _authorize?.Invoke(); }
                finally { _insideAuthorization = false; }
            }
            return new[] { reader };
        }
            }
        };
        _server.AddressSpace.AddNode(new UaNode(source, NodeClass.Object, new UaQualifiedName(1, "Source"), new UaLocalizedText("Source"),
            eventNotifier: EventNotifierType.SubscribeToEvents, options: new UaNodeOptions
            {
                RolePermissions = new[]
            { new RolePermissionType { RoleId = reader, Permissions = PermissionType.Browse | PermissionType.ReceiveEvents } }
            }));
        _condition = _server.Conditions.Create(new UaConditionOptions { NodeId = new("refresh-concurrency-alarm", 1), Name = "refresh-concurrency-alarm", SourceNode = source });
        _condition.SetActive(true, severity: 600);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await _server.StartAsync(endpoint, _timeout.Token);
        _client = new UaClient();
        await _client.ConnectAsync(endpoint, _timeout.Token);
        await _client.OpenSessionAsync(_timeout.Token);
        _subscription = (await _client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 10,
            PublishingEnabled = true
        }, _timeout.Token)).SubscriptionId;
        var created = await _client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = _subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = source, AttributeId = UaAttributeIds.EventNotifier }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = 47, QueueSize = 64, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(UaConditionCache.CreateFilter()) }
            } }
        }, _timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>失败用例也解除回调动作和会话等待，不能将状态泄漏到后继用例。</summary>
    [TearDown]
    public async Task ReleaseSession()
    {
        _authorize = null;
        _refreshThread = 0;
        _timeout.Cancel();
        if (_client != null) await _client.DisposeAsync();
        if (_server != null) await _server.DisposeAsync();
        _timeout.Dispose();
    }

    /// <summary>每次提交都遇到新状态时必须有界拒绝，全部未提交标记不进入普通队列，静稳后同一订阅能再次完成刷新。</summary>
    [Test]
    public async Task ContinuallyChangingSnapshotsRejectWithoutPartialMarkersAndRecover()
    {
        var checks = 0;
        _authorize = () =>
        {
            if (++checks > 1) _condition.SetActive(true, severity: checked((ushort)(600 + checks)));
        };
        var failure = Assert.Throws<UaException>(() => Refresh(_timeout.Token));
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(checks, Is.GreaterThan(1).And.LessThan(32));
        _authorize = null;
        var live = await Publish();
        Assert.That(live, Is.Not.Empty);
        Assert.That(live.Select(value => value.EventFields![UaConditionEventLayout.EventType].Value), Is.All.EqualTo(UaNodeIds.OffNormalAlarmType));
        Assert.That(live.Last().EventFields![UaConditionEventLayout.Severity].GetUInt16(), Is.EqualTo(_condition.Current.Severity));
        await new UaConditionClient(_client).ConditionRefreshAsync(_subscription, _timeout.Token);
        var refreshed = await Publish();
        Assert.That(refreshed.Select(value => value.EventFields![UaConditionEventLayout.EventType].Value),
            Is.EqualTo(new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.OffNormalAlarmType, UaNodeIds.RefreshEndEventType }));
        Assert.That(refreshed[1].EventFields![UaConditionEventLayout.Severity].GetUInt16(), Is.EqualTo(_condition.Current.Severity));
    }

    /// <summary>捕获后或准备正文时取消必须在提交前退出，不能留下RefreshInProgress或占用刷新预算。</summary>
    [TestCase(2)]
    [TestCase(4)]
    public async Task CancellationDuringRefreshAuthorizationLeavesNoPendingRefresh(int atCheck)
    {
        using var cancelled = new CancellationTokenSource();
        var checks = 0;
        _authorize = () => { if (++checks == atCheck) cancelled.Cancel(); };
        Assert.Throws<OperationCanceledException>(() => Refresh(cancelled.Token));
        Assert.That(checks, Is.GreaterThanOrEqualTo(atCheck));
        _authorize = null;
        await new UaConditionClient(_client).ConditionRefreshAsync(_subscription, _timeout.Token);
        var events = await Publish();
        Assert.That(events.Select(value => value.EventFields![UaConditionEventLayout.EventType].Value),
            Is.EqualTo(new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.OffNormalAlarmType, UaNodeIds.RefreshEndEventType }));
    }

    /// <summary>捕获后另一线程改变条件时即使普通事件已出队，旧快照也不能获得提交资格。</summary>
    [Test]
    public async Task CrossThreadStateChangesInvalidateACapturedSnapshotEvenAfterLiveDelivery()
    {
        var capture = _server.Conditions.CaptureRetained();
        var current = await Task.Run(() => _condition.SetActive(true, severity: 750));
        var live = await Publish();
        Assert.That(live.Last().EventFields![UaConditionEventLayout.EventId].Value, Is.EqualTo(current.EventId.ToArray()));
        Assert.That(_server.Subscriptions.RefreshConditions(_client.AuthenticationToken, _subscription, null,
            capture.Events, _server.Conditions, capture.Revision), Is.False);
        var latest = _server.Conditions.CaptureRetained();
        Assert.That(_server.Subscriptions.RefreshConditions(_client.AuthenticationToken, _subscription, null,
            latest.Events, _server.Conditions, latest.Revision), Is.True);
        var events = await Publish();
        Assert.That(events, Has.Length.EqualTo(3));
        Assert.That(events[1].EventFields![UaConditionEventLayout.EventId].Value, Is.EqualTo(current.EventId.ToArray()));
        Assert.That(events[1].EventFields![UaConditionEventLayout.Severity].GetUInt16(), Is.EqualTo(750));
    }

    /// <summary>使用真实已激活会话调用同步生产刷新入口，角色回调的精确交错不受网络线程和后台定时器影响。</summary>
    private void Refresh(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _refreshThread, Environment.CurrentManagedThreadId);
        try
        {
            var pending = _server.RefreshConditions(new UaMethodContext
            {
                ObjectId = UaNodeIds.ConditionType,
                MethodId = UaNodeIds.ConditionTypeConditionRefresh,
                InputArguments = new[] { UaVariant.FromUInt32(_subscription) },
                User = new UaAuthenticatedUser(UserTokenType.Anonymous, "anonymous", "urn:refresh-concurrency-client", _client.AuthenticationToken)
            }, cancellationToken);
            Assert.That(pending.IsCompletedSuccessfully, Is.True);
            Assert.That(pending.Result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        }
        finally { Volatile.Write(ref _refreshThread, 0); }
    }

    /// <summary>通过线上Publish验证实际标记和正文，明确推进时钟而不以空保活冒充事件。</summary>
    private async Task<EventFieldList[]> Publish()
    {
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        _server.Subscriptions.ProcessDueWork();
        var response = await _client.PublishAsync(new PublishRequest(), _timeout.Token);
        return ((EventNotificationList)UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData!.Single())!).Events!;
    }
}
