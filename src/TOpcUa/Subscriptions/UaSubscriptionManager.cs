using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

using TUtility;

namespace TOpcUa;

/// <summary>
/// 独立服务器的订阅服务状态机，唯一非重入 TimerX 驱动采样、发布、保活和请求期限。
/// </summary>
internal sealed class UaSubscriptionManager : IDisposable
{
    /// <summary>
    /// 单个服务最多处理的操作数，先检查再分配结果数组。
    /// </summary>
    private readonly int _maximumOperations;
    /// <summary>
    /// 所有状态变更和调度共享此锁，不在锁中执行业务续体或网络发送。
    /// </summary>
    private readonly object _gate = new();
    /// <summary>
    /// 节点与时间来源属于所在服务器，不能从另一个实例取得数据。
    /// </summary>
    private readonly UaAddressSpace _addressSpace;
    /// <summary>
    /// 持续时间只使用同一单调时间来源。
    /// </summary>
    private readonly TimeProvider _clock;
    /// <summary>
    /// 创建时固定并已验证的容量和时间配置。
    /// </summary>
    private readonly UaSubscriptionOptions _options;
    /// <summary>事件项共享实际过滤范围预算；持久恢复完整验证后才替换为暂存目录的预算。</summary>
    private UaConditionScopeBudget _conditionScopes;
    /// <summary>显式配置服务器字节上限时，共用一个重传账本；恢复成功前不替换活动账本。</summary>
    private UaRetransmissionBudget? _retransmissionBudget;
    /// <summary>
    /// 未配置持久模式时保持空引用，普通订阅不创建存储调度或检查点缓冲。
    /// </summary>
    private readonly UaDurableSubscriptionOptions? _durableOptions;
    /// <summary>
    /// 持久化控制器独占保存顺序，状态编码仍由本管理器的短锁拥有。
    /// </summary>
    private readonly UaSubscriptionPersistence? _persistence;
    /// <summary>
    /// 历史provider仍由宿主拥有，订阅仅临时拥有初值读取器。
    /// </summary>
    private readonly IUaHistoryStore? _historyStore;
    /// <summary>
    /// 注释更新与注释初值在独立异步许可下串行，普通数据读取和采样不取得此许可。
    /// </summary>
    private readonly SemaphoreSlim _annotationHistoryGate = new(1, 1);
    /// <summary>
    /// 注释provider由宿主拥有；更新入口不要求同时开放原始数据历史读取能力。
    /// </summary>
    private readonly IUaAnnotationHistoryStore? _annotationStore;
    /// <summary>
    /// 初值页长固定为服务器与已冻结能力声明的共同上限。
    /// </summary>
    private readonly int _historyPageSize;
    /// <summary>
    /// 删除监控项不能提前归还仍在provider中的开读预算，慢读取不能通过删除重建无限叠加。
    /// </summary>
    private int _initialHistoryReads;
    /// <summary>
    /// 全服务器订阅目录，每个访问同时核对会话所有权。
    /// </summary>
    private readonly Dictionary<uint, UaSubscriptionState> _subscriptions = new();
    /// <summary>
    /// 会话目录只保存全局订阅的引用；创建、转移、孤立和删除在同一锁内维护，发布不扫描无关会话。
    /// </summary>
    private readonly Dictionary<UaNodeId, List<UaSubscriptionState>> _sessionSubscriptions = new();
    /// <summary>
    /// 已登记订阅按修订后的发布周期计数，摘要读取不遍历目录；最后一个引用退出时移除键。
    /// </summary>
    private readonly Dictionary<double, int> _publishingIntervals = new();
    /// <summary>
    /// 事件仅访问实际来源对应的监控项，报告一条事件不会扫描全部数据变化项。
    /// </summary>
    private readonly Dictionary<UaNodeId, HashSet<UaMonitoredItemState>> _eventItems = new();
    /// <summary>
    /// 注释仅扇出到实际父变量的计数项，不扫描无关普通监控项。
    /// </summary>
    private readonly Dictionary<UaNodeId, HashSet<UaMonitoredItemState>> _annotationItems = new();
    /// <summary>
    /// 待发布请求按会话分别排队，不能由其他会话的订阅消费。
    /// </summary>
    private readonly Dictionary<UaNodeId, LinkedList<UaPendingPublish>> _publishes = new();
    /// <summary>
    /// 已到期或已转移订阅的最终状态按会话保留，后继 Publish 仍可取得原因；每个队列有独立容量。
    /// </summary>
    private readonly Dictionary<UaNodeId, Queue<PublishResponse>> _statusMessages = new();
    /// <summary>
    /// 只在第一个订阅创建成功后启动，全服务器不为每项创建调度器。
    /// </summary>
    private TimerX? _timer;
    /// <summary>
    /// 独立分配非零订阅和监控项身份。
    /// </summary>
    private uint _subscriptionId, _monitoredItemId;
    /// <summary>当前进程接纳的累计订阅数量，删除与禁用诊断均不清零。</summary>
    private uint _cumulatedSubscriptions;
    /// <summary>
    /// 拓扑版本只在订阅增删或拥有者变化时推进，普通采样与Publish不创建模型快照。
    /// </summary>
    private long _diagnosticVersion;
    /// <summary>
    /// 诊断模型只在订阅锁释放后同步，防止模型回调与采样形成反向锁序。
    /// </summary>
    private readonly UaServerDiagnostics? _diagnostics;
    /// <summary>
    /// 服务器总监控项数和同优先级发布的轮转次序。
    /// </summary>
    private int _monitoredItems;
    /// <summary>
    /// 聚合原始时间轴另计数量，删除、修改与订阅退场必须归还相同预算。
    /// </summary>
    private int _aggregateItems;
    /// <summary>
    /// 已分配的环形队列槽位总数，创建、修改、删除和订阅退场在同一状态锁内记账。
    /// </summary>
    private int _queuedValues;
    /// <summary>
    /// 发布选择次数只用于当前实例内公平调度。
    /// </summary>
    private ulong _selection;
    /// <summary>
    /// 停止在锁内撤销状态，已进入的调度回调看到它后自然退出。
    /// </summary>
    private bool _disposed, _stopping;

    /// <summary>
    /// 固定共享依赖，配置失败时尚未注册任何 TimerX。
    /// </summary>
    internal UaSubscriptionManager(UaAddressSpace addressSpace, TimeProvider clock, UaSubscriptionOptions options,
        IUaHistoryStore? historyStore = null, UaHistoryOptions? historyOptions = null, UaHistoryCapabilities? historyCapabilities = null,
        UaDurableSubscriptionOptions? durableOptions = null, UaServerDiagnostics? diagnostics = null,
        int maximumOperations = UaServerConnection.MaximumServiceOperations)
    {
        options.Validate();
        _addressSpace = addressSpace;
        _clock = clock;
        _options = options;
        _maximumOperations = maximumOperations;
        _diagnostics = diagnostics;
        _conditionScopes = new UaConditionScopeBudget(options.MaximumFilteredRetainEntries);
        if (options.MaximumRetransmissionBytes > 0) _retransmissionBudget = new(options.MaximumRetransmissionBytes);
        _durableOptions = durableOptions;
        if (durableOptions != null)
            _persistence = new UaSubscriptionPersistence(durableOptions, WriteCheckpoint, RestoreCheckpoint, clock);
        _historyStore = historyStore is IUaHistoryCapabilitiesProvider && historyCapabilities is { AccessHistoryData: false } ? null : historyStore;
        _annotationStore = historyStore as IUaAnnotationHistoryStore;
        _historyPageSize = (historyOptions ?? new UaHistoryOptions()).PageSize;
        if (historyCapabilities is { MaxReturnDataValues: > 0 } capabilities)
            _historyPageSize = (int)Math.Min((uint)_historyPageSize, capabilities.MaxReturnDataValues);
    }

    /// <summary>
    /// 创建独占订阅，服务器与会话容量均在分配身份和启动调度前检查。
    /// </summary>
    internal CreateSubscriptionResponse Create(CreateSubscriptionRequest request, UaSubscriptionOwner owner = default,
        UaAuthorizationContext? authorization = null)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var owned = _sessionSubscriptions.TryGetValue(request.RequestHeader.AuthenticationToken, out var subscriptions)
                ? subscriptions.Count : 0;
            if (_subscriptions.Count >= _options.MaximumSubscriptions || owned >= _options.MaximumSubscriptionsPerSession)
                throw new UaException(UaStatusCodes.BadTooManySubscriptions, "The subscription limit has been reached.");
            uint id;
            do
            {
                id = Next(ref _subscriptionId);
            } while (_subscriptions.ContainsKey(id));
            var subscription = new UaSubscriptionState(id, request.RequestHeader.AuthenticationToken, request, _options, _clock.GetTimestamp(),
                _diagnostics, _retransmissionBudget)
            { Owner = owner, Authorization = authorization?.ForSubscription(), ClientApplicationUri = authorization?.User.ApplicationUri };
            _subscriptions.Add(id, subscription);
            AddSessionSubscription(subscription);
            AddPublishingInterval(subscription.PublishingInterval);
            _diagnosticVersion++;
            _timer ??= new TimerX(Tick, null, _options.MinimumInterval, _options.MinimumInterval) { Async = true };
            _cumulatedSubscriptions = UaServerDiagnostics.Increment(_cumulatedSubscriptions);
            return new CreateSubscriptionResponse
            {
                SubscriptionId = id,
                RevisedPublishingInterval = subscription.PublishingInterval,
                RevisedLifetimeCount = subscription.LifetimeCount,
                RevisedMaxKeepAliveCount = subscription.KeepAliveCount
            };
        }
    }

    /// <summary>
    /// 修改周期与通知预算，不覆盖原发布开关和现有监控项。
    /// </summary>
    internal ModifySubscriptionResponse Modify(ModifySubscriptionRequest request)
    {
        lock (_gate)
        {
            var subscription = Require(request.RequestHeader.AuthenticationToken, request.SubscriptionId);
            var previousInterval = subscription.PublishingInterval;
            subscription.Revise(request.RequestedPublishingInterval, request.RequestedLifetimeCount, request.RequestedMaxKeepAliveCount,
                request.MaxNotificationsPerPublish, request.Priority, _options, _clock.GetTimestamp());
            if (previousInterval != subscription.PublishingInterval)
            {
                RemovePublishingInterval(previousInterval);
                AddPublishingInterval(subscription.PublishingInterval);
            }
            if (subscription.CollectDiagnostics) subscription.Counters.ModifyCount = UaServerDiagnostics.Increment(subscription.Counters.ModifyCount);
            return new ModifySubscriptionResponse
            {
                RevisedPublishingInterval = subscription.PublishingInterval,
                RevisedLifetimeCount = subscription.LifetimeCount,
                RevisedMaxKeepAliveCount = subscription.KeepAliveCount
            };
        }
    }

    /// <summary>
    /// 各订阅分别检查所有权，禁用只暂停数据报告，保活和采样仍由原周期驱动。
    /// </summary>
    internal SetPublishingModeResponse SetPublishing(SetPublishingModeRequest request)
    {
        ValidateCount(request.SubscriptionIds);
        lock (_gate)
        {
            ThrowIfDisposed();
            var results = new uint[request.SubscriptionIds!.Length];
            for (var index = 0; index < results.Length; index++)
            {
                if (!TryGet(request.RequestHeader.AuthenticationToken, request.SubscriptionIds[index], out var item))
                    results[index] = UaStatusCodes.BadSubscriptionIdInvalid;
                else
                {
                    if (item!.PublishingEnabled != request.PublishingEnabled && item.CollectDiagnostics)
                    {
                        if (request.PublishingEnabled) item.Counters.EnableCount = UaServerDiagnostics.Increment(item.Counters.EnableCount);
                        else item.Counters.DisableCount = UaServerDiagnostics.Increment(item.Counters.DisableCount);
                    }
                    item!.PublishingEnabled = request.PublishingEnabled;
                    item.Touch();
                }
            }
            return new SetPublishingModeResponse { Results = results };
        }
    }

    /// <summary>
    /// 删除逐项结果后结束失去全部订阅的待发布请求，重复身份不能重复释放容量。
    /// </summary>
    internal DeleteSubscriptionsResponse Delete(DeleteSubscriptionsRequest request)
    {
        ValidateCount(request.SubscriptionIds);
        lock (_gate)
        {
            ThrowIfDisposed();
            var results = new uint[request.SubscriptionIds!.Length];
            var session = request.RequestHeader.AuthenticationToken;
            for (var index = 0; index < results.Length; index++)
            {
                if (!TryGet(session, request.SubscriptionIds[index], out var item))
                    results[index] = UaStatusCodes.BadSubscriptionIdInvalid;
                else
                    Remove(item!);
            }
            if (!HasSubscriptions(session))
                EndPublishes(session, UaStatusCodes.BadNoSubscription);
            return new DeleteSubscriptionsResponse { Results = results };
        }
    }

    /// <summary>
    /// 创建监控项按项隔离读取、过滤和容量错误，每个成功项立即取得独占初始采样。
    /// </summary>
    internal CreateMonitoredItemsResponse CreateItems(CreateMonitoredItemsRequest request) => CreateItems(request, null);

    /// <summary>
    /// 真实服务先安装等待初值的监控项，再于锁外分页；取消时回收本次尚未交付客户端的新监控身份。
    /// </summary>
    internal async ValueTask<CreateMonitoredItemsResponse> CreateItemsAsync(CreateMonitoredItemsRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pending = _historyStore == null ? null : new List<UaAggregateInitialHistory>();
        var session = request.RequestHeader.AuthenticationToken;
        var subscriptionId = request.SubscriptionId;
        var response = CreateItems(request, pending);
        if (pending == null || pending.Count == 0) return response;
        try
        {
            await InitializeHistoryAsync(pending, cancellationToken).ConfigureAwait(false);
            return response;
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
                if (TryGet(session, subscriptionId, out var subscription))
                {
                    foreach (var result in response.Results!)
                        if (result.StatusCode == UaStatusCodes.Good) RemoveItem(subscription!, result.MonitoredItemId);
                    RemoveRetiredItemLinks(subscription!);
                }
            throw;
        }
    }

    /// <summary>
    /// 逐项完成参数和配额验证后才登记初值代次，未请求历史的内部路径保持同步。
    /// </summary>
    private CreateMonitoredItemsResponse CreateItems(CreateMonitoredItemsRequest request, List<UaAggregateInitialHistory>? pending)
    {
        ValidateCount(request.ItemsToCreate);
        ValidateTimestamps(request.TimestampsToReturn);
        lock (_gate)
        {
            var subscription = Require(request.RequestHeader.AuthenticationToken, request.SubscriptionId);
            var results = new MonitoredItemCreateResult[request.ItemsToCreate!.Length];
            for (var index = 0; index < results.Length; index++)
            {
                try
                {
                    var source = request.ItemsToCreate[index];
                    if (source?.ItemToMonitor == null)
                        throw new UaException(UaStatusCodes.BadInvalidArgument, "A monitored attribute is required.");
                    if (source.RequestedParameters == null)
                        throw new UaException(UaStatusCodes.BadInvalidArgument, "Monitoring parameters are required.");
                    if (!_addressSpace.TryGetNode(source.ItemToMonitor.NodeId, out var node))
                        throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The monitored node does not exist.");
                    var permission = source.ItemToMonitor.AttributeId == UaAttributeIds.EventNotifier ? PermissionType.ReceiveEvents
                        : source.ItemToMonitor.AttributeId == UaAttributeIds.Value ? PermissionType.Read
                        : source.ItemToMonitor.AttributeId is UaAttributeIds.RolePermissions or UaAttributeIds.UserRolePermissions
                            ? PermissionType.ReadRolePermissions : PermissionType.Browse;
                    var authorizationStatus = subscription.Authorization?.Check(node!, permission) ?? UaStatusCodes.Good;
                    if (authorizationStatus != UaStatusCodes.Good)
                        throw new UaException(authorizationStatus, "The session cannot monitor the requested attribute.");
                    if (_monitoredItems >= _options.MaximumMonitoredItems || subscription.Items.Count >= _options.MaximumMonitoredItemsPerSubscription)
                        throw new UaException(UaStatusCodes.BadTooManyMonitoredItems, "The monitored item limit has been reached.");
                    if (_options.RequiredQueueSlots(source.RequestedParameters.QueueSize, source.ItemToMonitor.AttributeId == UaAttributeIds.EventNotifier)
                        > _options.MaximumQueuedValues - _queuedValues)
                        throw new UaException(UaStatusCodes.BadOutOfMemory, "The total monitored queue capacity has been reached.");
                    uint id;
                    do
                    {
                        id = Next(ref _monitoredItemId);
                    } while (subscription.Items.ContainsKey(id));
                    var configuration = node!.NodeClass == NodeClass.Variable
                        && node.Read(UaAttributeIds.UserAccessLevel).Value is { } access && (access.GetByte() & (byte)AccessLevelType.HistoryRead) != 0
                        ? (_historyStore as IUaHistoryDataConfigurationProvider)?.GetDataConfiguration(node.NodeId) : null;
                    var item = new UaMonitoredItemState(id, node, _addressSpace, source, request.TimestampsToReturn,
                        subscription.PublishingInterval, _options, _clock, configuration, _annotationStore != null, subscription.Authorization, _conditionScopes, subscription);
                    if (item.IsAggregate && _aggregateItems == _options.MaximumAggregateItems)
                        throw new UaException(UaStatusCodes.BadTooManyMonitoredItems, "The aggregate monitored item limit has been reached.");
                    PrepareInitialHistory(item, subscription, pending);
                    item.Sample(_clock, _clock.GetTimestamp());
                    subscription.Items.Add(id, item);
                    AddAnnotationItem(item);
                    if (item.IsEvent)
                    {
                        if (!_eventItems.TryGetValue(item.NodeId, out var listeners))
                            _eventItems.Add(item.NodeId, listeners = new HashSet<UaMonitoredItemState>());
                        listeners.Add(item);
                    }
                    _monitoredItems++;
                    if (item.IsAggregate) _aggregateItems++;
                    _queuedValues += item.ReservedQueueSlots;
                    results[index] = new MonitoredItemCreateResult
                    {
                        MonitoredItemId = id,
                        RevisedSamplingInterval = item.SamplingInterval,
                        RevisedQueueSize = item.QueueSize,
                        FilterResult = item.FilterResult
                    };
                }
                catch (UaMonitoringFilterException exception)
                {
                    results[index] = new MonitoredItemCreateResult { StatusCode = exception.StatusCode, FilterResult = exception.Result };
                }
                catch (UaException exception)
                {
                    results[index] = new MonitoredItemCreateResult { StatusCode = exception.StatusCode };
                }
            }
            return new CreateMonitoredItemsResponse { Results = results };
        }
    }

    /// <summary>
    /// 一个坏参数不改变该项旧配置，也不阻止同批其他项完成修改。
    /// </summary>
    internal ModifyMonitoredItemsResponse ModifyItems(ModifyMonitoredItemsRequest request) => ModifyItems(request, null);

    /// <summary>
    /// 替换聚合过滤器时完成新的初值代次，等价修改由原过滤器拒绝重复开读。
    /// </summary>
    internal async ValueTask<ModifyMonitoredItemsResponse> ModifyItemsAsync(ModifyMonitoredItemsRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pending = _historyStore == null ? null : new List<UaAggregateInitialHistory>();
        var response = ModifyItems(request, pending);
        if (pending != null && pending.Count != 0)
            await InitializeHistoryAsync(pending, cancellationToken).ConfigureAwait(false);
        return response;
    }

    /// <summary>
    /// 新过滤器提交与初值挂起处于同一状态事务，定时采样不能插入中间缺历史区间。
    /// </summary>
    private ModifyMonitoredItemsResponse ModifyItems(ModifyMonitoredItemsRequest request, List<UaAggregateInitialHistory>? pending)
    {
        ValidateCount(request.ItemsToModify);
        ValidateTimestamps(request.TimestampsToReturn);
        lock (_gate)
        {
            var subscription = Require(request.RequestHeader.AuthenticationToken, request.SubscriptionId);
            var results = new MonitoredItemModifyResult[request.ItemsToModify!.Length];
            for (var index = 0; index < results.Length; index++)
            {
                try
                {
                    var change = request.ItemsToModify[index];
                    if (change == null || !subscription.Items.TryGetValue(change.MonitoredItemId, out var item))
                        throw new UaException(UaStatusCodes.BadMonitoredItemIdInvalid, "The monitored item does not belong to the subscription.");
                    if (change.RequestedParameters == null)
                        throw new UaException(UaStatusCodes.BadInvalidArgument, "Monitoring parameters are required.");
                    var before = item.ReservedQueueSlots;
                    if (_options.RequiredQueueSlots(change.RequestedParameters.QueueSize, item.IsEvent) - before > _options.MaximumQueuedValues - _queuedValues)
                        throw new UaException(UaStatusCodes.BadOutOfMemory, "The total monitored queue capacity has been reached.");
                    var aggregateBefore = item.IsAggregate;
                    var annotationBefore = item.IsAnnotationCount;
                    item.Configure(change.RequestedParameters, request.TimestampsToReturn, subscription.PublishingInterval, _options,
                        aggregateAvailable: _aggregateItems < _options.MaximumAggregateItems);
                    if (annotationBefore && !item.IsAnnotationCount) RemoveAnnotationItem(item);
                    else if (!annotationBefore && item.IsAnnotationCount) AddAnnotationItem(item);
                    if (aggregateBefore != item.IsAggregate) _aggregateItems += item.IsAggregate ? 1 : -1;
                    PrepareInitialHistory(item, subscription, pending);
                    item.Sample(_clock, _clock.GetTimestamp());
                    _queuedValues += item.ReservedQueueSlots - before;
                    results[index] = new MonitoredItemModifyResult
                    {
                        RevisedQueueSize = item.QueueSize,
                        RevisedSamplingInterval = item.SamplingInterval,
                        FilterResult = item.FilterResult
                    };
                }
                catch (UaMonitoringFilterException exception)
                {
                    results[index] = new MonitoredItemModifyResult { StatusCode = exception.StatusCode, FilterResult = exception.Result };
                }
                catch (UaException exception)
                {
                    results[index] = new MonitoredItemModifyResult { StatusCode = exception.StatusCode };
                }
            }
            return new ModifyMonitoredItemsResponse { Results = results };
        }
    }

    /// <summary>
    /// 当前历史变量的初值等待只在真实异步服务中启用，其它内部同步调用不会留下无人完成的等待。
    /// </summary>
    private void PrepareInitialHistory(UaMonitoredItemState item, UaSubscriptionState subscription, List<UaAggregateInitialHistory>? pending)
    {
        if (pending != null && item.PrepareInitialHistory(subscription, _clock.GetUtcNow().UtcDateTime) is { } initial)
            pending.Add(initial);
    }

    /// <summary>
    /// 每次只为实际在途读取占用额度；状态锁只保护准入与提交，不跨provider等待或读取页面。
    /// </summary>
    private async ValueTask InitializeHistoryAsync(List<UaAggregateInitialHistory> pending, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var initial in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    if (!IsInitialHistoryCurrent(initial)) continue;
                    if (_initialHistoryReads == _options.MaximumAggregateItems)
                    {
                        initial.Item.CompleteInitialHistory(initial, Array.Empty<UaHistoryRecord>(), UaStatusCodes.BadTooManyOperations,
                            _clock.GetUtcNow().UtcDateTime);
                        continue;
                    }
                    _initialHistoryReads++;
                }
                var history = Array.Empty<UaHistoryRecord>();
                var failure = UaStatusCodes.BadUnexpectedError;
                var annotationLease = false;
                try
                {
                    if (initial.Filter.IsAnnotationCount)
                    {
                        await _annotationHistoryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                        annotationLease = true;
                        lock (_gate)
                            if (!IsInitialHistoryCurrent(initial)) continue;
                    }
                    history = await initial.ReadAsync(_historyStore!, _historyPageSize, cancellationToken).ConfigureAwait(false);
                    failure = UaStatusCodes.Good;
                }
                catch (UaException exception) { failure = exception.StatusCode; }
                catch (IOException) { failure = UaStatusCodes.BadResourceUnavailable; }
                catch (TimeoutException) { failure = UaStatusCodes.BadTimeout; }
                catch (ObjectDisposedException) { failure = UaStatusCodes.BadResourceUnavailable; }
                catch (OperationCanceledException)
                {
                    failure = UaStatusCodes.BadRequestCancelledByClient;
                    throw;
                }
                finally
                {
                    try
                    {
                        lock (_gate)
                        {
                            _initialHistoryReads--;
                            if (IsInitialHistoryCurrent(initial))
                                initial.Item.CompleteInitialHistory(initial, history, failure, _clock.GetUtcNow().UtcDateTime);
                        }
                    }
                    finally { if (annotationLease) _annotationHistoryGate.Release(); }
                }
            }
        }
        catch (Exception exception)
        {
            var failure = exception is OperationCanceledException ? UaStatusCodes.BadRequestCancelledByClient : UaStatusCodes.BadUnexpectedError;
            lock (_gate)
                foreach (var initial in pending)
                    if (IsInitialHistoryCurrent(initial))
                        initial.Item.CompleteInitialHistory(initial, Array.Empty<UaHistoryRecord>(), failure,
                            _clock.GetUtcNow().UtcDateTime);
            throw;
        }
    }

    /// <summary>
    /// 原订阅和原项引用必须同时仍在目录中，旧操作不能向删除重建的订阅发布初值。
    /// </summary>
    private bool IsInitialHistoryCurrent(UaAggregateInitialHistory initial) => !_disposed && !_stopping
        && _subscriptions.TryGetValue(initial.Subscription.Id, out var subscription) && ReferenceEquals(subscription, initial.Subscription)
        && subscription.Items.TryGetValue(initial.Item.Id, out var item) && ReferenceEquals(item, initial.Item)
        && item.IsInitialHistoryCurrent(initial);

    /// <summary>
    /// 先取得独占更新输入，再串行提交归档与监控身份；取消和停止不能把已提交结果报告成回滚。
    /// </summary>
    internal async ValueTask<HistoryUpdateResult> UpdateAnnotationsAsync(UpdateStructureDataDetails details, UaHistoryUpdateContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(details);
        ValidateCount(details.UpdateValues);
        cancellationToken.ThrowIfCancellationRequested();
        var store = _annotationStore ?? throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "No annotation history provider is configured.");
        var nodeId = details.NodeId;
        var mode = details.PerformInsertReplace;
        var values = new UaDataValue[details.UpdateValues!.Length];
        var captured = new UaHistoryAnnotation?[values.Length];
        for (var index = 0; index < values.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            values[index] = UaValueOperations.Clone(details.UpdateValues[index]);
            try { captured[index] = UaHistoryAnnotation.Capture(values[index]); }
            catch (UaException) { }
        }
        await _annotationHistoryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate) ThrowIfDisposed();
            var result = await store.UpdateAnnotationsAsync(new UpdateStructureDataDetails
            {
                NodeId = nodeId,
                PerformInsertReplace = mode,
                UpdateValues = values
            }, context, cancellationToken).ConfigureAwait(false);
            if ((result.StatusCode & UaStatusCodeMasks.Severity) != UaStatusCodes.Good)
            {
                InvalidateAnnotationItems(nodeId, result.StatusCode);
                return result;
            }
            if (result.OperationResults?.Length != values.Length)
                throw new UaException(UaStatusCodes.BadUnexpectedError, "The annotation provider returned an invalid per-value result list.");
            List<UaHistoryAnnotation>? committed = null;
            for (var index = 0; index < values.Length; index++)
                if ((result.OperationResults[index] & UaStatusCodeMasks.Severity) == UaStatusCodes.Good)
                {
                    var annotation = captured[index] ?? throw new UaException(UaStatusCodes.BadUnexpectedError,
                        "The annotation provider accepted an invalid annotation identity.");
                    (committed ??= new List<UaHistoryAnnotation>()).Add(annotation);
                }
            if (committed != null)
                lock (_gate)
                    if (!_disposed && !_stopping && _annotationItems.TryGetValue(nodeId, out var listeners))
                        foreach (var item in listeners) item.UpdateAnnotations(CollectionsMarshal.AsSpan(committed), mode == PerformUpdateType.Remove);
            return result;
        }
        catch (Exception exception)
        {
            InvalidateAnnotationItems(nodeId, exception is UaException failure ? failure.StatusCode
                : exception is OperationCanceledException ? UaStatusCodes.BadRequestCancelledByClient : UaStatusCodes.BadUnexpectedError);
            throw;
        }
        finally { _annotationHistoryGate.Release(); }
    }

    /// <summary>
    /// 无法确认已提交身份时整组标记故障，重建后的权威初值可以恢复，归档不自动重放。
    /// </summary>
    private void InvalidateAnnotationItems(UaNodeId nodeId, uint status)
    {
        lock (_gate)
            if (_annotationItems.TryGetValue(nodeId, out var listeners))
                foreach (var item in listeners) item.InvalidateAnnotations(status);
    }

    /// <summary>
    /// 过滤器转换和创建共同登记真实注释消费者，空来源不提前分配集合。
    /// </summary>
    private void AddAnnotationItem(UaMonitoredItemState item)
    {
        if (!item.IsAnnotationCount) return;
        if (!_annotationItems.TryGetValue(item.NodeId, out var listeners))
            _annotationItems.Add(item.NodeId, listeners = new HashSet<UaMonitoredItemState>());
        listeners.Add(item);
    }

    /// <summary>
    /// 退场不依赖当前过滤器身份，已转换的旧注释项也必须从反向索引移除。
    /// </summary>
    private void RemoveAnnotationItem(UaMonitoredItemState item)
    {
        if (_annotationItems.TryGetValue(item.NodeId, out var listeners))
        {
            listeners.Remove(item);
            if (listeners.Count == 0) _annotationItems.Remove(item.NodeId);
        }
    }

    /// <summary>
    /// 模式服务先核对整体枚举，再按项变更，重新启用产生初始采样。
    /// </summary>
    internal SetMonitoringModeResponse SetMonitoring(SetMonitoringModeRequest request)
    {
        ValidateCount(request.MonitoredItemIds);
        if ((uint)request.MonitoringMode > (uint)MonitoringMode.Reporting)
            throw new UaException(UaStatusCodes.BadMonitoringModeInvalid, "Invalid monitoring mode.");
        lock (_gate)
        {
            var subscription = Require(request.RequestHeader.AuthenticationToken, request.SubscriptionId);
            var results = new uint[request.MonitoredItemIds!.Length];
            for (var index = 0; index < results.Length; index++)
            {
                if (!subscription.Items.TryGetValue(request.MonitoredItemIds[index], out var item))
                    results[index] = UaStatusCodes.BadMonitoredItemIdInvalid;
                else
                {
                    item.SetMode(request.MonitoringMode);
                    item.Sample(_clock, _clock.GetTimestamp());
                }
            }
            return new SetMonitoringModeResponse { Results = results };
        }
    }

    /// <summary>
    /// 删除项同时解除指向它的触发关联，环形队列随状态对象释放。
    /// </summary>
    internal DeleteMonitoredItemsResponse DeleteItems(DeleteMonitoredItemsRequest request)
    {
        ValidateCount(request.MonitoredItemIds);
        lock (_gate)
        {
            var subscription = Require(request.RequestHeader.AuthenticationToken, request.SubscriptionId);
            var results = new uint[request.MonitoredItemIds!.Length];
            for (var index = 0; index < results.Length; index++)
            {
                var id = request.MonitoredItemIds[index];
                if (!RemoveItem(subscription, id))
                    results[index] = UaStatusCodes.BadMonitoredItemIdInvalid;
            }
            RemoveRetiredItemLinks(subscription);
            return new DeleteMonitoredItemsResponse { Results = results };
        }
    }

    /// <summary>
    /// 同一请求先删除后添加，逐项保留不存在、重复或跨订阅目标的精确错误。
    /// </summary>
    internal SetTriggeringResponse SetTriggering(SetTriggeringRequest request)
    {
        if ((request.LinksToAdd?.Length ?? 0) + (long)(request.LinksToRemove?.Length ?? 0) == 0)
            throw new UaException(UaStatusCodes.BadNothingToDo, "No triggering links were requested.");
        if ((request.LinksToAdd?.Length ?? 0) + (long)(request.LinksToRemove?.Length ?? 0) > _maximumOperations)
            throw new UaException(UaStatusCodes.BadTooManyOperations, "Too many triggering link operations.");
        lock (_gate)
        {
            var subscription = Require(request.RequestHeader.AuthenticationToken, request.SubscriptionId);
            if (!subscription.Items.TryGetValue(request.TriggeringItemId, out var source))
                throw new UaException(UaStatusCodes.BadMonitoredItemIdInvalid, "The triggering item does not belong to the subscription.");
            var removed = Links(subscription, source, request.LinksToRemove, false);
            var added = Links(subscription, source, request.LinksToAdd, true);
            return new SetTriggeringResponse { AddResults = added, RemoveResults = removed };
        }
    }

    /// <summary>
    /// 触发关联不能指向自身或其他订阅；删除和新增各自保留输入位置。
    /// </summary>
    private static uint[] Links(UaSubscriptionState subscription, UaMonitoredItemState source, uint[]? ids, bool add)
    {
        var results = new uint[ids?.Length ?? 0];
        for (var index = 0; index < results.Length; index++)
        {
            var id = ids![index];
            results[index] = id == source.Id || !subscription.Items.ContainsKey(id) ? UaStatusCodes.BadMonitoredItemIdInvalid
                : add ? source.Links.Add(id) ? UaStatusCodes.Good : UaStatusCodes.BadEntryExists
                : source.Links.Remove(id) ? UaStatusCodes.Good : UaStatusCodes.BadNoEntryExists;
        }
        return results;
    }

    /// <summary>
    /// 确认在登记请求时处理；响应异步等待当前会话的就绪订阅，取消和超时由共享调度器清理。
    /// </summary>
    internal ValueTask<PublishResponse> Publish(PublishRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.SubscriptionAcknowledgements is { Length: var acknowledgementCount } && acknowledgementCount > _maximumOperations)
            throw new UaException(UaStatusCodes.BadTooManyOperations, "Too many subscription acknowledgements.");
        lock (_gate)
        {
            ThrowIfDisposed();
            var session = request.RequestHeader.AuthenticationToken;
            if (!HasSubscriptions(session) && !HasStatus(session))
                throw new UaException(UaStatusCodes.BadNoSubscription, "The session has no subscriptions.");
            var acknowledgements = request.SubscriptionAcknowledgements;
            var results = acknowledgements is { Length: > 0 } ? new uint[acknowledgements.Length] : Array.Empty<uint>();
            for (var index = 0; index < results.Length; index++)
            {
                var item = acknowledgements![index];
                results[index] = item == null || !TryGet(session, item.SubscriptionId, out var subscription)
                    ? UaStatusCodes.BadSubscriptionIdInvalid : subscription!.Acknowledge(item.SequenceNumber);
            }
            _publishes.TryGetValue(session, out var queue);
            if (queue == null || queue.Count == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ProcessSessionSubscriptions(session, _clock.GetTimestamp(), true);
                if (TakeResponse(session, results) is { } response)
                    return ValueTask.FromResult(response);
            }
            if (queue == null) _publishes.Add(session, queue = new LinkedList<UaPendingPublish>());
            if (queue.Count == _options.MaximumPublishRequests)
            {
                queue.First!.Value.Completion.TrySetException(new UaException(UaStatusCodes.BadTooManyPublishRequests, "The Publish queue is full."));
                queue.RemoveFirst();
            }
            var pending = new UaPendingPublish(_clock.GetTimestamp(), request.RequestHeader.TimeoutHint == 0
                ? _options.DefaultPublishTimeout : request.RequestHeader.TimeoutHint, results, cancellationToken);
            queue.AddLast(pending);
            ProcessSession(session, queue);
            return new ValueTask<PublishResponse>(pending.Completion.Task);
        }
    }

    /// <summary>
    /// 重传只读取本会话订阅的有界消息缓存，不推进通知序号或消费确认状态。
    /// </summary>
    internal RepublishResponse Republish(RepublishRequest request)
    {
        lock (_gate)
            return new RepublishResponse { NotificationMessage = Require(request.RequestHeader.AuthenticationToken, request.SubscriptionId).Republish(request.RetransmitSequenceNumber) };
    }

    /// <summary>
    /// 同一订阅锁内构造一一对应的独立句柄快照，包含所有监控模式和事件项，不泄露其它会话的目录。
    /// </summary>
    internal (uint[] ServerHandles, uint[] ClientHandles) GetMonitoredItems(UaNodeId session, uint id)
    {
        lock (_gate)
        {
            var subscription = RequireMethodSubscription(session, id);
            if (subscription.Items.Count == 0) return (Array.Empty<uint>(), Array.Empty<uint>());
            var serverHandles = new uint[subscription.Items.Count];
            var clientHandles = new uint[serverHandles.Length];
            var index = 0;
            foreach (var item in subscription.Items.Values)
            {
                serverHandles[index] = item.Id;
                clientHandles[index++] = item.ClientHandle;
            }
            return (serverHandles, clientHandles);
        }
    }

    /// <summary>
    /// 已有通知优先，空队列重发最后数据输出；只派发本会话的就绪Publish，不额外运行其它订阅采样。
    /// </summary>
    internal void ResendData(UaNodeId session, uint id)
    {
        lock (_gate)
        {
            var subscription = RequireMethodSubscription(session, id);
            subscription.ResendData();
            if (_publishes.TryGetValue(session, out var queue) && queue.Count != 0)
            {
                ExpirePublishes(queue, _clock.GetTimestamp());
                DispatchSessionPublishes(session, queue);
            }
        }
    }

    /// <summary>
    /// 标准持久化方法仅允许当前会话在创建监控项之前提交，零或超额小时数修订为宿主明确配置的上限。
    /// </summary>
    internal uint SetDurable(UaNodeId session, uint id, uint lifetimeInHours)
    {
        lock (_gate)
        {
            var subscription = RequireMethodSubscription(session, id);
            if (_persistence == null || _durableOptions == null)
                throw new UaException(UaStatusCodes.BadNotSupported, "The server has no durable subscription store.");
            _persistence.RequireReady();
            if (subscription.Items.Count != 0)
                throw new UaException(UaStatusCodes.BadInvalidState, "Durable mode must be selected before monitored items are created.");
            if (subscription.Owner.Key == null)
                throw new UaException(UaStatusCodes.BadUserAccessDenied, "Durable subscriptions require an authenticated stable owner.");
            var revised = lifetimeInHours == 0 || lifetimeInHours > _durableOptions.MaximumLifetimeInHours
                ? _durableOptions.MaximumLifetimeInHours : lifetimeInHours;
            subscription.SetDurable(revised);
            _persistence.Start();
            return revised;
        }
    }

    /// <summary>
    /// 恢复必须先于监听和首次持久模式请求，失败档案不会被新的空目录覆盖。
    /// </summary>
    internal ValueTask RestoreAsync(CancellationToken cancellationToken = default)
        => _persistence?.RestoreAsync(cancellationToken) ?? ValueTask.CompletedTask;

    /// <summary>
    /// 显式保存完成表示存储已经提交，未配置存储时明确拒绝而不是伪报成功。
    /// </summary>
    internal ValueTask SaveCheckpointAsync(CancellationToken cancellationToken = default)
        => _persistence?.SaveAsync(cancellationToken)
            ?? ValueTask.FromException(new UaException(UaStatusCodes.BadNotSupported, "The server has no durable subscription store."));

    /// <summary>
    /// 最近检查点及后台失败可由宿主查询，状态本身不包含认证秘密。
    /// </summary>
    internal UaDurableSubscriptionStatus? DurableStatus => _persistence?.Status;

    /// <summary>
    /// 诊断转换可以先无锁检查版本，目录未变化的高频服务不进入模型锁或分配快照。
    /// </summary>
    internal long DiagnosticVersion => Volatile.Read(ref _diagnosticVersion);

    /// <summary>
    /// 在原状态锁内捕获拓扑和拥有者，模型安装在锁外完成，旧快照不代表后继读取的访问许可。
    /// </summary>
    internal (long Version, (UaSubscriptionState State, UaNodeId Owner)[] Items) CaptureDiagnosticTopology()
    {
        lock (_gate)
        {
            var items = new (UaSubscriptionState, UaNodeId)[_subscriptions.Count];
            var index = 0;
            foreach (var item in _subscriptions.Values) items[index++] = (item, item.Session);
            return (_diagnosticVersion, items);
        }
    }

    /// <summary>
    /// 动态节点每次按当前目录与拥有者重新授权，转移后旧会话不能继续读取原节点或排队值。
    /// </summary>
    internal uint CheckDiagnosticAccess(UaSubscriptionState expected, UaAuthorizationContext? context)
    {
        var identity = expected.DiagnosticIdentity;
        if (!identity.Active) return UaStatusCodes.BadNodeIdUnknown;
        return context?.CheckDiagnostics(identity.Session, false) ?? UaStatusCodes.Good;
    }

    /// <summary>
    /// 只有仍然登记的同一订阅实例可以生成快照，UInt32句柄回绕后的新订阅不复用旧节点权限。
    /// </summary>
    internal SubscriptionDiagnosticsDataType CaptureDiagnostic(UaSubscriptionState expected, UaAuthorizationContext? context)
    {
        lock (_gate)
        {
            RequireDiagnosticAccess(expected, context);
            return expected.CaptureDiagnostics(_diagnostics?.PublicSessionId(expected.Session) ?? default);
        }
    }

    /// <summary>字段值与当前实例和拥有者在同一状态锁内读取，不为单个字段创建完整诊断结构。</summary>
    internal UaVariant ReadDiagnostic(UaSubscriptionState expected, UaAuthorizationContext? context, string field)
    {
        lock (_gate)
        {
            RequireDiagnosticAccess(expected, context);
            var session = field == nameof(SubscriptionDiagnosticsDataType.SessionId)
                ? _diagnostics?.PublicSessionId(expected.Session) ?? default : default;
            return expected.ReadDiagnostic(session, field);
        }
    }

    /// <summary>调用方持有状态锁，完整结构和单字段共同拒绝已退休实例与旧会话所有者。</summary>
    private void RequireDiagnosticAccess(UaSubscriptionState expected, UaAuthorizationContext? context)
    {
        if (!_subscriptions.TryGetValue(expected.Id, out var current) || !ReferenceEquals(current, expected))
            throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The subscription diagnostic instance has been retired.");
        var status = CheckDiagnosticAccess(expected, context);
        if (status != UaStatusCodes.Good) throw new UaException(status, "The subscription diagnostics are unavailable to this session.");
    }

    /// <summary>
    /// 标准数组先按当前拥有者筛选再编码，孤立订阅仅可信宿主或加密管理员可见。
    /// </summary>
    /// <remarks>空会话和单订阅会话直接使用现有会话目录，多订阅仍保留主目录枚举次序。</remarks>
    internal UaExtensionObject[] CaptureDiagnosticArray(UaAuthorizationContext? context, UaNodeId? session = null)
    {
        lock (_gate)
        {
            if (session.HasValue)
            {
                if (!_sessionSubscriptions.TryGetValue(session.Value, out var owned) || owned.Count == 0)
                    return Array.Empty<UaExtensionObject>();
                if (owned.Count == 1)
                {
                    var subscription = owned[0];
                    if (context != null && context.CheckDiagnostics(subscription.Session, false) != UaStatusCodes.Good)
                        return Array.Empty<UaExtensionObject>();
                    return new[] { UaMessageEncoding.EncodeExtension(subscription.CaptureDiagnostics(
                        _diagnostics?.PublicSessionId(subscription.Session) ?? default)) };
                }
            }
            var values = new List<UaExtensionObject>();
            foreach (var subscription in _subscriptions.Values)
            {
                if (session.HasValue && subscription.Session != session.Value
                    || context != null && context.CheckDiagnostics(subscription.Session, false) != UaStatusCodes.Good) continue;
                values.Add(UaMessageEncoding.EncodeExtension(subscription.CaptureDiagnostics(_diagnostics?.PublicSessionId(subscription.Session) ?? default)));
            }
            return values.ToArray();
        }
    }

    /// <summary>在原订阅锁内直接读取当前数量、累计数量与已登记周期数，不推进采样和发布周期。</summary>
    internal (uint Current, uint Cumulated, uint Intervals) CaptureSummary()
    {
        lock (_gate)
        {
            return ((uint)_subscriptions.Count, _cumulatedSubscriptions, (uint)_publishingIntervals.Count);
        }
    }

    /// <summary>当前会话的资源数量与待发布队列在原订阅锁内读取，孤立订阅不继续计入原会话。</summary>
    internal (uint Subscriptions, uint Items, uint Publishes) CaptureSessionSummary(UaNodeId token)
    {
        lock (_gate)
        {
            uint count = 0, items = 0;
            if (_sessionSubscriptions.TryGetValue(token, out var subscriptions))
            {
                count = (uint)subscriptions.Count;
                foreach (var subscription in subscriptions) items += (uint)subscription.Items.Count;
            }
            return (count, items, _publishes.TryGetValue(token, out var publishes) ? (uint)publishes.Count : 0);
        }
    }

    /// <summary>
    /// 当前格式版本只用于本驱动检查点，不属于标准线上NodeId或状态码。
    /// </summary>
    private const uint CheckpointVersion = 5;

    /// <summary>
    /// 编解码共享实际正文上限，数组和变长字段不能越过整个检查点预算。
    /// </summary>
    private UaEncodingLimits CheckpointLimits => new(_durableOptions!.MaximumSnapshotBytes,
        Math.Min(UaEncodingLimits.Default.MaxByteStringLength, _durableOptions.MaximumSnapshotBytes));

    /// <summary>
    /// 在唯一状态锁内将同一时刻的持久订阅写入本次提交的缓冲，存储等待在锁外完成。
    /// </summary>
    private void WriteCheckpoint(IBufferWriter<byte> output)
    {
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(UaSubscriptionManager));
            var now = _clock.GetTimestamp();
            foreach (var subscription in _subscriptions.Values)
                if (subscription.Durable && !subscription.Advance(_clock, now,
                    _publishes.TryGetValue(subscription.Session, out var requests) && requests.Count != 0))
                {
                    if (!subscription.Session.IsNull) QueueStatus(subscription, UaStatusCodes.BadTimeout);
                    Remove(subscription);
                }
            var count = 0;
            foreach (var subscription in _subscriptions.Values) if (subscription.Durable) count++;
            var limits = CheckpointLimits;
            var writer = new UaBinaryWriter(output, limits);
            writer.WriteUInt32(CheckpointVersion);
            writer.WriteString(_addressSpace.LocalServerUri);
            writer.WriteDateTime(_clock.GetUtcNow().UtcDateTime);
            writer.WriteUInt32(_subscriptionId);
            writer.WriteUInt32(_monitoredItemId);
            writer.WriteUInt64(_selection);
            writer.WriteInt32(count);
            if (count != 0)
            {
                if (!_addressSpace.TryGetNode(UaNodeIds.NamespaceArray, out var namespaces)) throw UaSubscriptionSnapshot.Invalid();
                writer.WriteDataValue(namespaces!.Read(UaAttributeIds.Value));
                writer.WriteByteString(_addressSpace.DurableModelSignature(limits));
                foreach (var subscription in _subscriptions.Values)
                    if (subscription.Durable) subscription.WriteCheckpoint(ref writer, _clock, now);
            }
        }
    }

    /// <summary>
    /// 独立候选完整通过格式、模型、容量及身份验证后一次提交，任何失败不暴露半恢复目录。
    /// </summary>
    private void RestoreCheckpoint(ReadOnlyMemory<byte> checkpoint)
    {
        var limits = CheckpointLimits;
        var reader = new UaBinaryReader(checkpoint.Span, limits);
        if (reader.ReadUInt32() != CheckpointVersion || reader.ReadString() != _addressSpace.LocalServerUri)
            throw UaSubscriptionSnapshot.Invalid();
        var saved = reader.ReadDateTime();
        var now = _clock.GetUtcNow().UtcDateTime;
        if (saved < DateTime.FromFileTimeUtc(0) || saved > now) throw UaSubscriptionSnapshot.Invalid();
        var downtime = (now - saved).TotalMilliseconds;
        var subscriptionId = reader.ReadUInt32();
        var monitoredItemId = reader.ReadUInt32();
        var selection = reader.ReadUInt64();
        var count = UaSubscriptionSnapshot.ReadCount(ref reader, _options.MaximumSubscriptions);
        var restored = new Dictionary<uint, UaSubscriptionState>(count);
        var identities = new HashSet<uint>();
        var items = _options.MaximumMonitoredItems;
        var aggregates = _options.MaximumAggregateItems;
        var slots = _options.MaximumQueuedValues;
        var refreshSlots = _options.MaximumConditionRefreshEvents;
        var conditionScopes = new UaConditionScopeBudget(_options.MaximumFilteredRetainEntries);
        var retransmissionBudget = _options.MaximumRetransmissionBytes > 0 ? new UaRetransmissionBudget(_options.MaximumRetransmissionBytes) : null;
        if (count != 0)
        {
            var namespaces = reader.ReadDataValue();
            if (!_addressSpace.TryGetNode(UaNodeIds.NamespaceArray, out var current)
                || namespaces.Value is not { } previous || current!.Read(UaAttributeIds.Value).Value is not { } actual
                || !UaValueOperations.ContentEquals(previous, actual)) throw UaSubscriptionSnapshot.Invalid();
            var signature = reader.ReadByteString();
            if (signature == null || !CryptographicOperations.FixedTimeEquals(signature, _addressSpace.DurableModelSignature(limits)))
                throw UaSubscriptionSnapshot.Invalid();
            for (var index = 0; index < count; index++)
            {
                var subscription = UaSubscriptionState.ReadCheckpoint(ref reader, _addressSpace, _clock, _options, _durableOptions!,
                    downtime, _historyStore, _annotationStore != null, ref items, ref aggregates, ref slots, ref refreshSlots, conditionScopes,
                    _diagnostics, retransmissionBudget);
                if (subscription.LastSelected > selection || !restored.TryAdd(subscription.Id, subscription)) throw UaSubscriptionSnapshot.Invalid();
                foreach (var item in subscription.Items.Values)
                    if (!identities.Add(item.Id)) throw UaSubscriptionSnapshot.Invalid();
            }
        }
        reader.EnsureEnd();
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_subscriptions.Count != 0) throw new UaException(UaStatusCodes.BadInvalidState, "Checkpoint restoration requires an empty subscription manager.");
            _subscriptionId = subscriptionId;
            _monitoredItemId = monitoredItemId;
            _selection = selection;
            _conditionScopes = conditionScopes;
            _retransmissionBudget = retransmissionBudget;
            foreach (var subscription in restored.Values)
            {
                if (subscription.CheckpointExpired)
                {
                    foreach (var item in subscription.Items.Values) item.DiscardNotifications();
                    continue;
                }
                _subscriptions.Add(subscription.Id, subscription);
                AddSessionSubscription(subscription);
                AddPublishingInterval(subscription.PublishingInterval);
                _diagnosticVersion++;
                _cumulatedSubscriptions = UaServerDiagnostics.Increment(_cumulatedSubscriptions);
                _monitoredItems += subscription.Items.Count;
                foreach (var item in subscription.Items.Values)
                {
                    _queuedValues += item.ReservedQueueSlots;
                    if (item.IsAggregate) _aggregateItems++;
                }
            }
            if (_subscriptions.Count != 0)
                _timer ??= new TimerX(Tick, null, _options.MinimumInterval, _options.MinimumInterval) { Async = true };
        }
    }

    /// <summary>
    /// 同会话无操作仍重验节点权限；跨会话另验身份和配额，失败项不改变队列、缓存或源会话权限。
    /// </summary>
    internal TransferSubscriptionsResponse Transfer(TransferSubscriptionsRequest request, UaSubscriptionOwner owner,
        UaAuthorizationContext? authorization = null)
    {
        ValidateCount(request.SubscriptionIds);
        lock (_gate)
        {
            ThrowIfDisposed();
            ProcessCore();
            var session = request.RequestHeader.AuthenticationToken;
            var count = _sessionSubscriptions.TryGetValue(session, out var subscriptions) ? subscriptions.Count : 0;
            var results = new TransferResult[request.SubscriptionIds!.Length];
            for (var index = 0; index < results.Length; index++)
            {
                if (!_subscriptions.TryGetValue(request.SubscriptionIds[index], out var subscription))
                    results[index] = new TransferResult { StatusCode = UaStatusCodes.BadSubscriptionIdInvalid };
                else
                {
                    if (subscription.CollectDiagnostics) subscription.Counters.TransferRequestCount = UaServerDiagnostics.Increment(subscription.Counters.TransferRequestCount);
                    if (subscription.Session != session && !subscription.Owner.CanTransferTo(owner))
                        results[index] = new TransferResult { StatusCode = UaStatusCodes.BadUserAccessDenied };
                    else if (subscription.CheckTransfer(authorization) is var denied && denied != UaStatusCodes.Good)
                        results[index] = new TransferResult { StatusCode = denied };
                    else if (subscription.Session == session)
                        results[index] = new TransferResult { StatusCode = UaStatusCodes.BadNothingToDo };
                    else if (count >= _options.MaximumSubscriptionsPerSession)
                        results[index] = new TransferResult { StatusCode = UaStatusCodes.BadTooManySubscriptions };
                    else
                    {
                        if (!subscription.Session.IsNull)
                            QueueStatus(subscription, UaStatusCodes.GoodSubscriptionTransferred);
                        var restored = subscription.AwaitingTransfer;
                        RemoveSessionSubscription(subscription);
                        try { subscription.Transfer(session, owner, request.SendInitialValues, _clock, authorization?.ForSubscription()); }
                        finally { AddSessionSubscription(subscription); }
                        _diagnosticVersion++;
                        if (restored)
                            foreach (var item in subscription.Items.Values)
                            {
                                AddAnnotationItem(item);
                                if (!item.IsEvent) continue;
                                if (!_eventItems.TryGetValue(item.NodeId, out var listeners))
                                    _eventItems.Add(item.NodeId, listeners = new HashSet<UaMonitoredItemState>());
                                listeners.Add(item);
                            }
                        count++;
                        results[index] = new TransferResult { AvailableSequenceNumbers = subscription.AvailableSequences() };
                    }
                }
            }
            ProcessCore();
            return new TransferSubscriptionsResponse { Results = results };
        }
    }

    /// <summary>
    /// 成功重新认证后更新现有订阅的稳定身份；失败的认证不调用此入口，也不能取得已有通知。
    /// </summary>
    internal void UpdateSessionIdentity(UaNodeId session, UaSubscriptionOwner owner, UaAuthorizationContext? authorization = null)
    {
        lock (_gate)
        {
            if (_sessionSubscriptions.TryGetValue(session, out var subscriptions))
                foreach (var subscription in subscriptions)
                    subscription.UpdateAuthorization(owner, authorization?.ForSubscription(), _clock);
            _statusMessages.Remove(session);
            EndPublishes(session, UaStatusCodes.BadSessionNotActivated);
        }
    }

    /// <summary>
    /// 共享调度入口也可由宿主的单调时钟驱动，不创建额外工作线程或丢弃异步任务。
    /// </summary>
    internal void ProcessDueWork()
    {
        lock (_gate)
            if (!_disposed && !_stopping)
                ProcessCore();
        _diagnostics?.SynchronizeSubscriptions();
    }

    /// <summary>内部模型通知只在存在事件监控项时创建正文，检查与投递共用状态锁，新增或删除监听者不会穿过采样边界。</summary>
    internal int ReportEvent<TState>(TState state, Func<TState, UaEvent> create)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return _eventItems.Count == 0 ? 0 : ReportEvent(create(state));
        }
    }

    /// <summary>
    /// 来源和事件类型在入队前检查，同一事件在菱形或循环来源图上对每个监控项只投递一次。
    /// </summary>
    internal int ReportEvent(UaEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (_gate)
        {
            ThrowIfDisposed();
            if (!_addressSpace.TryGetNode(value.EventType, out var type) || type!.NodeClass != NodeClass.ObjectType
                || !_addressSpace.IsSubtypeOf(value.EventType, UaNodeIds.BaseEventType))
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "The reported event type is not a BaseEventType subtype.");
            var notifiers = _addressSpace.EventNotifiers(value.SourceNode);
            var accepted = 0;
            foreach (var source in notifiers)
                if (_eventItems.TryGetValue(source, out var listeners))
                    foreach (var item in listeners)
                        if (item.QueueEvent(value))
                            accepted++;
            return accepted;
        }
    }

    /// <summary>条件模型完成移除后统一回收所有项的原实例范围，待转移持久订阅同样不能遗留容量。</summary>
    internal void DiscardConditionScopes(UaNode condition)
    {
        lock (_gate)
            foreach (var subscription in _subscriptions.Values)
                foreach (var item in subscription.Items.Values) item.DiscardConditionScopes(condition);
    }

    /// <summary>状态快照捕获前短锁拒绝无权会话或不可访问目标，不持有订阅锁进入条件目录。</summary>
    internal void ValidateConditionRefresh(UaNodeId session, uint subscriptionId, uint? monitoredItemId)
    {
        lock (_gate) _ = ConditionRefreshTargets(session, subscriptionId, monitoredItemId);
    }

    /// <summary>目标选择由捕获前及提交前共用，每个事件项的权限和在途状态都必须有效。</summary>
    private List<UaMonitoredItemState> ConditionRefreshTargets(UaNodeId session, uint subscriptionId, uint? monitoredItemId)
    {
        var subscription = RequireMethodSubscription(session, subscriptionId);
        var targets = new List<UaMonitoredItemState>();
        if (monitoredItemId is { } identity)
        {
            if (!subscription.Items.TryGetValue(identity, out var item))
                throw new UaException(UaStatusCodes.BadMonitoredItemIdInvalid, "The condition refresh target does not exist.");
            targets.Add(item);
        }
        else
            foreach (var item in subscription.Items.Values)
                if (item.IsEvent && item.Mode != MonitoringMode.Disabled) targets.Add(item);
        foreach (var target in targets) target.ValidateConditionRefresh();
        return targets;
    }

    /// <summary>仅为目标来源保存候选，全部目标准备及权限回调后复查捕获版本；过期准备丢弃，成功时一起开始刷新。</summary>
    internal bool RefreshConditions(UaNodeId session, uint subscriptionId, uint? monitoredItemId, UaEvent[] retained,
        UaConditionManager? conditions = null, long revision = 0, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var targets = ConditionRefreshTargets(session, subscriptionId, monitoredItemId);
            cancellationToken.ThrowIfCancellationRequested();
            if (conditions != null && conditions.RetainedRevision != revision) return false;
            var remaining = _options.MaximumConditionRefreshEvents;
            foreach (var current in _subscriptions.Values)
                foreach (var item in current.Items.Values) remaining -= item.RefreshSlots;
            var candidates = new Dictionary<UaNodeId, List<UaEvent>?>();
            if (retained.Length != 0)
                foreach (var target in targets) candidates.TryAdd(target.NodeId, null);
            foreach (var value in retained)
                foreach (var source in _addressSpace.EventNotifiers(value.SourceNode))
                {
                    if (candidates.TryGetValue(source, out var events))
                    {
                        if (events == null) candidates[source] = events = new List<UaEvent>();
                        events.Add(value);
                    }
                }
            var prepared = new List<(UaMonitoredItemState Item, UaConditionRefresh Refresh)>(targets.Count);
            var previousScopes = 0;
            long nextScopes = 0;
            foreach (var target in targets)
            {
                if (remaining < 2) throw new UaException(UaStatusCodes.BadResourceUnavailable, "The server condition refresh budget has been reached.");
                IReadOnlyList<UaEvent> events = candidates.TryGetValue(target.NodeId, out var matching) && matching != null
                    ? matching : Array.Empty<UaEvent>();
                var refresh = target.PrepareConditionRefresh(events, remaining);
                remaining -= refresh.Events.Length;
                prepared.Add((target, refresh));
                previousScopes += target.ConditionScopes;
                nextScopes += refresh.Scopes?.Count ?? 0;
            }
            if (conditions != null && conditions.RetainedRevision != revision) return false;
            cancellationToken.ThrowIfCancellationRequested();
            if (nextScopes > int.MaxValue || !_conditionScopes.TryReplace(previousScopes, (int)nextScopes))
                throw new UaException(UaStatusCodes.BadResourceUnavailable, "The server filtered retain capacity has been reached.");
            foreach (var (item, refresh) in prepared) item.BeginConditionRefresh(refresh, scopesReserved: true);
            return true;
        }
    }

    /// <summary>
    /// TimerX 保持非重入，回调不访问连接或私钥，停止后进入的回调直接退出。
    /// </summary>
    private void Tick(object? state)
    {
        ProcessDueWork();
    }

    /// <summary>
    /// 先清理请求期限，再采样和推进周期，最后按优先级及轮转次序匹配当前会话的 Publish。
    /// </summary>
    private void ProcessCore()
    {
        var now = _clock.GetTimestamp();
        foreach (var queue in _publishes.Values)
            ExpirePublishes(queue, now);
        foreach (var subscription in _subscriptions.Values)
            ProcessSubscription(subscription, now, _publishes.TryGetValue(subscription.Session, out var queue) && queue.Count != 0);
        foreach (var pair in _publishes)
            DispatchSessionPublishes(pair.Key, pair.Value);
    }

    /// <summary>
    /// 请求入口只推进所属会话；其它会话和孤立订阅仍由共享调度器按同一时钟采样并回收。
    /// </summary>
    private void ProcessSession(UaNodeId session, LinkedList<UaPendingPublish> queue)
    {
        var now = _clock.GetTimestamp();
        ExpirePublishes(queue, now);
        ProcessSessionSubscriptions(session, now, queue.Count != 0);
        DispatchSessionPublishes(session, queue);
    }

    /// <summary>
    /// 同步就绪响应与排队请求共用会话时间推进，不为直接交付分配等待节点或完成源。
    /// </summary>
    private void ProcessSessionSubscriptions(UaNodeId session, long now, bool hasPublishRequest)
    {
        if (_sessionSubscriptions.TryGetValue(session, out var subscriptions))
            for (var index = 0; index < subscriptions.Count;)
            {
                if (ProcessSubscription(subscriptions[index], now, hasPublishRequest)) index++;
            }
    }

    /// <summary>
    /// 全局定时与会话请求共用采样、期限及最终状态语义；到期后同时移除两个目录的引用。
    /// </summary>
    private bool ProcessSubscription(UaSubscriptionState subscription, long now, bool hasPublishRequest)
    {
        if (!subscription.AwaitingTransfer)
            foreach (var item in subscription.Items.Values)
                item.Sample(_clock, now);
        if (subscription.Advance(_clock, now, hasPublishRequest)) return true;
        if (!subscription.Session.IsNull) QueueStatus(subscription, UaStatusCodes.BadTimeout);
        Remove(subscription);
        return false;
    }

    /// <summary>
    /// 定时调度与显式重发共用精确期限和取消检查，过期请求不能取得新的通知正文。
    /// </summary>
    private void ExpirePublishes(LinkedList<UaPendingPublish> queue, long now)
    {
        for (var node = queue.First; node != null;)
        {
            var next = node.Next;
            var request = node.Value;
            if (request.Cancellation.IsCancellationRequested)
            {
                queue.Remove(node);
                request.Completion.TrySetCanceled(request.Cancellation);
            }
            else if (_clock.GetElapsedTime(request.Created, now).TotalMilliseconds >= request.Timeout)
            {
                queue.Remove(node);
                request.Completion.TrySetException(new UaException(UaStatusCodes.BadTimeout, "The Publish request has expired."));
            }
            node = next;
        }
    }

    /// <summary>
    /// 已持有管理器锁时仅派发指定会话的状态和就绪通知，保留优先级轮转，不触发全局采样或周期推进。
    /// </summary>
    private void DispatchSessionPublishes(UaNodeId session, LinkedList<UaPendingPublish> queue)
    {
        while (queue.First is { } first)
        {
            PublishResponse? response;
            try
            {
                response = TakeResponse(session, first.Value.Results);
            }
            catch (Exception exception) when (exception is EncoderFallbackException
                or UaException { StatusCode: UaStatusCodes.BadEncodingLimitsExceeded or UaStatusCodes.BadEncodingError })
            {
                queue.RemoveFirst();
                first.Value.Completion.TrySetException(exception);
                continue;
            }
            if (response == null) break;
            queue.RemoveFirst();
            first.Value.Completion.TrySetResult(response);
        }
        if (!HasSubscriptions(session) && !HasStatus(session))
        {
            EndPublishes(session, UaStatusCodes.BadNoSubscription);
            return;
        }
        if (queue.Count == 0) _publishes.Remove(session);
        if (!HasStatus(session)) _statusMessages.Remove(session);
    }

    /// <summary>
    /// 最终状态优先于正常通知；按优先级轮转发布，响应使用本次提交后重新授权得到的就绪状态。
    /// </summary>
    private PublishResponse? TakeResponse(UaNodeId session, uint[] results)
    {
        if (_statusMessages.TryGetValue(session, out var statuses) && statuses.TryDequeue(out var status))
        {
            if (statuses.Count == 0) _statusMessages.Remove(session);
            status.Results = results;
            return status;
        }
        if (!_sessionSubscriptions.TryGetValue(session, out var subscriptions)) return null;
        UaSubscriptionState? selected = null;
        foreach (var item in subscriptions)
        {
            if (!item.Ready) continue;
            if (selected == null || item.Priority > selected.Priority
                || item.Priority == selected.Priority && item.LastSelected < selected.LastSelected)
                selected = item;
        }
        if (selected == null) return null;
        var message = selected.Publish(_clock.GetUtcNow().UtcDateTime, _options);
        selected.LastSelected = ++_selection;
        return new PublishResponse
        {
            SubscriptionId = selected.Id,
            NotificationMessage = message,
            MoreNotifications = selected.Ready,
            AvailableSequenceNumbers = selected.AvailableSequences(),
            Results = results
        };
    }

    /// <summary>
    /// 会话关闭立即结束其等待请求；显式保留订阅时仅解除请求，剩余生存期继续计时。
    /// </summary>
    internal void RemoveSession(UaNodeId session, bool deleteSubscriptions)
    {
        lock (_gate)
        {
            if (_sessionSubscriptions.TryGetValue(session, out var subscriptions))
                for (var index = subscriptions.Count - 1; index >= 0; index--)
                {
                    var item = subscriptions[index];
                    if (deleteSubscriptions)
                        Remove(item);
                    else if (!session.IsNull)
                    {
                        RemoveSessionSubscription(item);
                        item.Session = default;
                        AddSessionSubscription(item);
                        _diagnosticVersion++;
                    }
                }
            _statusMessages.Remove(session);
            EndPublishes(session, UaStatusCodes.BadSessionClosed);
        }
    }

    /// <summary>删除账户同时回收脱离逻辑会话的保留订阅，凭据重建不接管旧账户的消息与监控容量。</summary>
    internal void RemoveManagedUser(object account)
    {
        lock (_gate)
        {
            foreach (var subscription in _subscriptions.Values)
                if (ReferenceEquals(subscription.Authorization?.ManagedUser?.Record?.Account, account))
                {
                    Remove(subscription);
                    if (!subscription.Session.IsNull) EndPublishes(subscription.Session, UaStatusCodes.BadSessionClosed);
                }
        }
    }

    /// <summary>
    /// 状态队列只保留本会话有界的最终原因，避免不断创建和到期的订阅遗留无限消息。
    /// </summary>
    private void QueueStatus(UaSubscriptionState subscription, uint status)
    {
        if (!_statusMessages.TryGetValue(subscription.Session, out var queue))
            _statusMessages.Add(subscription.Session, queue = new Queue<PublishResponse>());
        if (queue.Count == _options.MaximumSubscriptionsPerSession)
            queue.Dequeue();
        queue.Enqueue(new PublishResponse
        {
            SubscriptionId = subscription.Id,
            NotificationMessage = subscription.Status(_clock.GetUtcNow().UtcDateTime, status),
            AvailableSequenceNumbers = Array.Empty<uint>()
        });
    }

    /// <summary>
    /// 最后一个活动订阅已删除后，尚未交付的到期或转移状态仍然允许一次合法 Publish。
    /// </summary>
    private bool HasStatus(UaNodeId session)
    {
        return _statusMessages.TryGetValue(session, out var queue) && queue.Count != 0;
    }

    /// <summary>
    /// 显式删除和创建取消共享配额归还，仍在provider中的独立开读额度由其finally负责释放。
    /// </summary>
    private bool RemoveItem(UaSubscriptionState subscription, uint id)
    {
        if (!subscription.Items.Remove(id, out var removed)) return false;
        _monitoredItems--;
        if (removed.IsAggregate) _aggregateItems--;
        _queuedValues -= removed.ReservedQueueSlots;
        RemoveEventItem(removed);
        return true;
    }

    /// <summary>同批删除完成后仅遍历一次存活触发链；已移除目标不再占用关联，重复输入仍由逐项结果报告。</summary>
    private static void RemoveRetiredItemLinks(UaSubscriptionState subscription)
    {
        foreach (var item in subscription.Items.Values)
            foreach (var target in item.Links)
                if (!subscription.Items.ContainsKey(target)) item.Links.Remove(target);
    }

    /// <summary>
    /// 删除消息与项后同步归还服务器容量，不留下可由其他会话复用的旧身份。
    /// </summary>
    private void Remove(UaSubscriptionState subscription)
    {
        if (_subscriptions.Remove(subscription.Id))
        {
            RemoveSessionSubscription(subscription);
            RemovePublishingInterval(subscription.PublishingInterval);
            subscription.RetireDiagnostics();
            _diagnosticVersion++;
            _monitoredItems -= subscription.Items.Count;
            foreach (var item in subscription.Items.Values)
            {
                _queuedValues -= item.ReservedQueueSlots;
                if (item.IsAggregate) _aggregateItems--;
                RemoveEventItem(item);
            }
            subscription.ReleaseRetiredResources();
        }
    }

    /// <summary>
    /// 创建、恢复和周期修改共用实际周期引用计数；同周期订阅不会增加摘要的不同周期数。
    /// </summary>
    private void AddPublishingInterval(double interval)
    {
        _publishingIntervals.TryGetValue(interval, out var count);
        _publishingIntervals[interval] = count + 1;
    }

    /// <summary>
    /// 只有已登记订阅才能归还周期引用，删除最后一个引用后不保留已失效的周期键。
    /// </summary>
    private void RemovePublishingInterval(double interval)
    {
        var count = _publishingIntervals[interval];
        if (count == 1) _publishingIntervals.Remove(interval);
        else _publishingIntervals[interval] = count - 1;
    }

    /// <summary>
    /// 新目录只在首个订阅进入时创建，孤立订阅使用空会话键保留相同的生命周期管理。
    /// </summary>
    private void AddSessionSubscription(UaSubscriptionState subscription)
    {
        if (!_sessionSubscriptions.TryGetValue(subscription.Session, out var subscriptions))
            _sessionSubscriptions.Add(subscription.Session, subscriptions = new List<UaSubscriptionState>());
        subscriptions.Add(subscription);
    }

    /// <summary>
    /// 倒序清理直接移除末项，其它删除保持相对顺序；最后一个引用离开时立即删除会话键。
    /// </summary>
    private void RemoveSessionSubscription(UaSubscriptionState subscription)
    {
        if (!_sessionSubscriptions.TryGetValue(subscription.Session, out var subscriptions)) return;
        var last = subscriptions.Count - 1;
        if (last >= 0 && ReferenceEquals(subscriptions[last], subscription)) subscriptions.RemoveAt(last);
        else subscriptions.Remove(subscription);
        if (subscriptions.Count == 0) _sessionSubscriptions.Remove(subscription.Session);
    }

    /// <summary>
    /// 删除、会话结束和生存期回收共用来源索引归还，空来源不会常驻保存旧监控项。
    /// </summary>
    private void RemoveEventItem(UaMonitoredItemState item)
    {
        item.DiscardNotifications();
        RemoveAnnotationItem(item);
        if (item.IsEvent && _eventItems.TryGetValue(item.NodeId, out var listeners))
        {
            listeners.Remove(item);
            if (listeners.Count == 0)
                _eventItems.Remove(item.NodeId);
        }
    }

    /// <summary>
    /// 单个会话的待发布请求全部完成后删除队列，异步续体不会在当前锁内重入。
    /// </summary>
    private void EndPublishes(UaNodeId session, uint status)
    {
        if (!_publishes.Remove(session, out var queue))
            return;
        foreach (var item in queue)
            item.Completion.TrySetException(new UaException(status, "The pending Publish request cannot continue."));
    }

    /// <summary>
    /// 有界目录的会话所有权检查，不以物理连接或猜中的订阅数字授予访问。
    /// </summary>
    private bool TryGet(UaNodeId session, uint id, out UaSubscriptionState? subscription)
    {
        if (_subscriptions.TryGetValue(id, out subscription) && subscription.Session == session)
            return true;
        subscription = null;
        return false;
    }

    /// <summary>
    /// 所有非批量订阅操作共用明确的未知身份拒绝，并恢复有效订阅的生存计数。
    /// </summary>
    private UaSubscriptionState Require(UaNodeId session, uint id)
    {
        ThrowIfDisposed();
        if (!TryGet(session, id, out var subscription))
            throw new UaException(UaStatusCodes.BadSubscriptionIdInvalid, "The subscription does not belong to this session.");
        subscription!.Touch();
        return subscription;
    }

    /// <summary>
    /// 标准方法区分不存在的订阅与其它会话的现存订阅，孤立订阅同样不授予旧会话访问资格。
    /// </summary>
    private UaSubscriptionState RequireMethodSubscription(UaNodeId session, uint id)
    {
        ThrowIfDisposed();
        if (!_subscriptions.TryGetValue(id, out var subscription))
            throw new UaException(UaStatusCodes.BadSubscriptionIdInvalid, "The subscription does not exist.");
        if (session.IsNull || subscription.Session.IsNull || subscription.Session != session)
            throw new UaException(UaStatusCodes.BadUserAccessDenied, "The subscription belongs to a different session.");
        subscription.Touch();
        return subscription;
    }

    /// <summary>
    /// 保留只有孤立订阅的会话，Publish 请求不能借用其他会话的目录。
    /// </summary>
    private bool HasSubscriptions(UaNodeId session)
    {
        return _sessionSubscriptions.ContainsKey(session);
    }

    /// <summary>
    /// 无符号身份回绕时跳过协议空标识。
    /// </summary>
    private static uint Next(ref uint counter)
    {
        counter = counter == uint.MaxValue ? 1 : counter + 1;
        return counter;
    }

    /// <summary>
    /// 服务数组预算在遍历与结果分配前执行。
    /// </summary>
    private void ValidateCount(Array? values)
    {
        if (values == null || values.Length == 0)
            throw new UaException(UaStatusCodes.BadNothingToDo, "The subscription service has no operations.");
        if (values.Length > _maximumOperations)
            throw new UaException(UaStatusCodes.BadTooManyOperations, "The subscription service operation limit was exceeded.");
    }

    /// <summary>
    /// 时标是整个请求的合同，不能将非法枚举默认为 Both。
    /// </summary>
    private static void ValidateTimestamps(TimestampsToReturn timestamps)
    {
        if ((uint)timestamps > (uint)TimestampsToReturn.Neither)
            throw new UaException(UaStatusCodes.BadTimestampsToReturnInvalid, "Invalid monitored item timestamp selection.");
    }

    /// <summary>
    /// 停止后服务统一返回会话关闭，不能重新启动调度器。
    /// </summary>
    private void ThrowIfDisposed()
    {
        if (_disposed || _stopping)
            throw new UaException(UaStatusCodes.BadSessionClosed, "The subscription manager has stopped.");
    }

    /// <summary>
    /// 停机先撤销新操作和采样，再等待已接纳的保存并强制提交，失败也必须完成状态与调度资源清理。
    /// </summary>
    internal async ValueTask StopAsync()
    {
        TimerX? timer;
        lock (_gate)
        {
            if (_disposed) return;
            _stopping = true;
            timer = _timer;
            _timer = null;
            foreach (var session in _publishes.Keys) EndPublishes(session, UaStatusCodes.BadSessionClosed);
        }
        timer?.Dispose();
        try
        {
            if (_persistence != null) await _persistence.StopAsync().ConfigureAwait(false);
        }
        finally { Dispose(); }
    }

    /// <summary>
    /// 先在锁内撤销全部状态与待发布请求，再移除后续调度；在途回调遵守同一状态锁退出。
    /// </summary>
    public void Dispose()
    {
        TimerX? timer;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var session in _publishes.Keys)
                EndPublishes(session, UaStatusCodes.BadSessionClosed);
            foreach (var subscription in _subscriptions.Values)
            {
                subscription.RetireDiagnostics();
                foreach (var item in subscription.Items.Values) item.DiscardNotifications();
                subscription.ReleaseRetiredResources();
            }
            _subscriptions.Clear();
            _sessionSubscriptions.Clear();
            _publishingIntervals.Clear();
            _diagnosticVersion++;
            _eventItems.Clear();
            _annotationItems.Clear();
            _statusMessages.Clear();
            _monitoredItems = 0;
            _aggregateItems = 0;
            _queuedValues = 0;
            timer = _timer;
            _timer = null;
        }
        timer?.Dispose();
        _persistence?.Dispose();
        _diagnostics?.SynchronizeSubscriptions();
    }
}
