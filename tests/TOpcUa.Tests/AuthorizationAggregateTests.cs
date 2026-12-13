using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 历史初值参与实时聚合后仍携带ReadHistory依赖，动态撤权必须覆盖等待、队列和重传。
/// </summary>
public sealed class AuthorizationAggregateTests
{
    /// <summary>
    /// 普通读与历史读分属两个角色，撤销历史角色时当前值读取仍合法。
    /// </summary>
    private static readonly UaNodeId Reader = new("aggregate-reader", 1), Historian = new("aggregate-historian", 1),
        Signal = new("AuthorizedAggregate", 1), Session = new("authorization-aggregate-session");
    /// <summary>
    /// 存储、状态机、时钟和取消源均由当前用例独占。
    /// </summary>
    private UaMemoryHistoryStore _store = null!;
    /// <summary>
    /// 真实快照装饰器负责暴露异步边界和资源归还次数。
    /// </summary>
    private HistoryProviderProbe _probe = null!;
    /// <summary>
    /// 订阅采样和UTC历史网格使用同一实例时间来源。
    /// </summary>
    private HandshakeClock _clock = null!;
    /// <summary>
    /// 所有生产调度和队列均属于当前管理器，结束时统一释放。
    /// </summary>
    private UaSubscriptionManager _manager = null!;
    /// <summary>
    /// 有界等待能在失败时退出真实provider和发布请求。
    /// </summary>
    private CancellationTokenSource _timeout = null!;
    /// <summary>
    /// 角色快照的原子替换保留普通读权限，只收回历史输入权限。
    /// </summary>
    private bool _historyAllowed;
    /// <summary>
    /// 实际创建返回的订阅身份不能由测试猜测。
    /// </summary>
    private uint _subscription;
    /// <summary>
    /// 固定两个完整两秒区间，独立手算平均值为5和25。
    /// </summary>
    private DateTime _origin;

    /// <summary>
    /// 真实生产存储提供0至4秒数据，当前值999用于检出历史泄漏和历史/实时混合错误。
    /// </summary>
    [SetUp]
    public async Task CreateState()
    {
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _clock = new HandshakeClock();
        _origin = _clock.GetUtcNow().UtcDateTime;
        _store = new UaMemoryHistoryStore();
        var inserted = await _store.UpdateAsync(new UpdateDataDetails
        {
            NodeId = Signal,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = Enumerable.Range(0, 5).Select(second => new UaDataValue(UaVariant.FromInt32(second * 10),
                SourceTimestamp: _origin.AddSeconds(second))).ToArray()
        }, HistoryStoreTests.Context);
        Assert.That(inserted.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        _clock.Advance(TimeSpan.FromSeconds(4));
        var space = new UaAddressSpace("urn:authorized-aggregate");
        space.AddNode(new UaNode(Signal, NodeClass.Variable, new UaQualifiedName(1, "Signal"), default, UaNodeIds.Int32,
            new UaDataValue(UaVariant.FromInt32(999), SourceTimestamp: _clock.GetUtcNow().UtcDateTime), options: new UaNodeOptions
            {
                AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead,
                RolePermissions = new[] { new RolePermissionType { RoleId = Reader, Permissions = PermissionType.Read },
                    new RolePermissionType { RoleId = Historian, Permissions = PermissionType.ReadHistory } }
            }));
        _probe = new HistoryProviderProbe(_store, pauseFirstRead: true);
        _manager = new UaSubscriptionManager(space, _clock, new UaSubscriptionOptions(), _probe, new UaHistoryOptions { PageSize = 1 });
        _historyAllowed = true;
        var authorization = new UaAuthorizationContext(space, new UaAuthorizationPolicy(new UaAuthorizationOptions
        { ResolveRoles = _ => Volatile.Read(ref _historyAllowed) ? new[] { Reader, Historian } : new[] { Reader } }),
            new UaAuthenticatedUser(UserTokenType.UserName, "operator", "urn:aggregate-client", Session), MessageSecurityMode.SignAndEncrypt, _clock);
        _subscription = _manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = Header(),
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 1000,
            RequestedLifetimeCount = 10000,
            PublishingEnabled = true
        },
            new UaSubscriptionOwner(UserTokenType.UserName, "operator", true), authorization).SubscriptionId;
    }

    /// <summary>
    /// 暂停点始终放行，取消在途任务后停止TimerX并释放真实存储。
    /// </summary>
    [TearDown]
    public void ReleaseState()
    {
        _probe.Resume();
        _timeout.Cancel();
        _manager.Dispose();
        _store.Dispose();
        _timeout.Dispose();
    }

    /// <summary>
    /// 初值已经合并到聚合队列或重传后，撤销历史权限仍必须禁止交付包含历史秘密的计算结果。
    /// </summary>
    [TestCase(false, TestName = "AuthorizationAggregate_QueuedHistoryRevoked")]
    [TestCase(true, TestName = "AuthorizationAggregate_ReplayHistoryRevoked")]
    public async Task HistoricalInputsKeepTheirPermissionUntilQueuedAndReplayedResultsRetire(bool replay)
    {
        _probe.Resume();
        Assert.That((await _manager.CreateItemsAsync(Request(), _timeout.Token)).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        PublishResponse? sent = replay ? await Publish() : null;
        if (sent != null)
            Assert.That(Changes(sent).Select(value => value.Value!.Value.GetDouble()), Is.EqualTo(new[] { 5.0, 25.0 }));
        Volatile.Write(ref _historyAllowed, false);
        if (sent != null)
        {
            var error = Assert.Throws<UaException>(() => _manager.Republish(new RepublishRequest
            {
                RequestHeader = Header(),
                SubscriptionId = _subscription,
                RetransmitSequenceNumber = sent.NotificationMessage.SequenceNumber
            }));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        }
        else
        {
            var denied = Changes(await Publish());
            Assert.That(denied.Select(value => value.StatusCode), Is.EqualTo(new[] { UaStatusCodes.BadUserAccessDenied }));
            Assert.That(denied.Select(value => value.Value), Is.All.Null);
        }
        Assert.That(_probe.Opened, Is.EqualTo(1));
        Assert.That(_probe.Released, Is.EqualTo(1));
    }

    /// <summary>
    /// 实际provider读取期间撤销历史角色，迟到快照只能产生无正文拒绝，并由本次初始化释放读取器。
    /// </summary>
    [Test]
    public async Task RevocationDuringInitialHistoryCannotCommitTheLateSnapshot()
    {
        var pending = _manager.CreateItemsAsync(Request(), _timeout.Token).AsTask();
        await _probe.Entered.WaitAsync(_timeout.Token);
        Assert.That(_probe.Opened, Is.EqualTo(1));
        Volatile.Write(ref _historyAllowed, false);
        _probe.Resume();
        Assert.That((await pending).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var denied = Changes(await Publish());
        Assert.That(denied.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.Select(value => value.Value), Is.All.Null);
        Assert.That(_probe.Released, Is.EqualTo(1));
    }

    /// <summary>
    /// 参数使用正式源生成AggregateFilter，队列足以保留两个完整历史区间。
    /// </summary>
    private CreateMonitoredItemsRequest Request() => new()
    {
        RequestHeader = Header(),
        SubscriptionId = _subscription,
        TimestampsToReturn = TimestampsToReturn.Both,
        ItemsToCreate = new[] { new MonitoredItemCreateRequest
        {
            ItemToMonitor = new ReadValueId { NodeId = Signal, AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
            RequestedParameters = new MonitoringParameters { ClientHandle = 1, SamplingInterval = 1000, QueueSize = 4, DiscardOldest = true,
                Filter = UaMessageEncoding.EncodeExtension(new AggregateFilter { StartTime = _origin, ProcessingInterval = 2000,
                    AggregateType = UaNodeIds.AggregateFunctionAverage, AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true } }) }
        } }
    };

    /// <summary>
    /// 发布只推进一个周期，保活不能替代实际聚合正文或授权错误。
    /// </summary>
    private async Task<PublishResponse> Publish()
    {
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        return await _manager.Publish(new PublishRequest { RequestHeader = Header() }, _timeout.Token);
    }

    /// <summary>
    /// 解码必须核对唯一通知类型，防止空保活或其它状态对象通过字段断言。
    /// </summary>
    private static UaDataValue[] Changes(PublishResponse response)
    {
        Assert.That(response.NotificationMessage.NotificationData, Has.Length.EqualTo(1));
        var body = UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData![0]);
        Assert.That(body, Is.TypeOf<DataChangeNotification>());
        return ((DataChangeNotification)body!).MonitoredItems!.Select(item => item.Value).ToArray();
    }

    /// <summary>
    /// 每次请求使用独立协议头并绑定当前会话。
    /// </summary>
    private static RequestHeader Header() => new() { AuthenticationToken = Session };
}
