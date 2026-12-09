using System;
using System.Collections.Generic;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 一个数据变化或事件监控项的固定合同和有界队列；全部操作由订阅管理器串行拥有。
/// </summary>
internal sealed class UaMonitoredItemState
{
    /// <summary>
    /// 绑定固定节点及读取合同，不保留调用方可修改的服务模型。
    /// </summary>
    private readonly UaNode _node;
    /// <summary>
    /// 队列损失归属于原订阅的累计诊断，项删除后统计不随队列一起消失。
    /// </summary>
    private readonly UaSubscriptionState? _subscription;
    /// <summary>
    /// 恢复时保留旧实例已经退休的事实，同NodeId的新节点不能继承旧队列、死区或访问资格。
    /// </summary>
    private bool _retiredBinding;
    /// <summary>
    /// 仅在安装百分比过滤器时解析本节点的标准 EURange 属性，不对所有节点进行全局扫描。
    /// </summary>
    private readonly UaAddressSpace _addressSpace;
    /// <summary>
    /// 当前已认证身份随成功激活或转移更新，所有排队及采样都受同一上下文约束。
    /// </summary>
    private UaAuthorizationContext? _authorization;
    /// <summary>
    /// 授权状态变化使旧正文及聚合输入退休，拒绝期间只排入一次无正文状态通知。
    /// </summary>
    private uint _accessStatus = UaStatusCodes.Good;
    /// <summary>
    /// 已绑定工程量范围节点；采样读取当前范围，模型中的范围更新不会使用过期阈值。
    /// </summary>
    private UaNode? _engineeringRange;
    /// <summary>
    /// 采样属性和可选范围在创建时解析，周期采样不重复解析字符串。
    /// </summary>
    private readonly uint _attributeId;
    /// <summary>
    /// 可选范围仅由当前监控项持有。
    /// </summary>
    private readonly UaNumericRange? _range;
    /// <summary>
    /// 只有 EventNotifier 监控项拥有事件过滤与队列，不给普通数据项分配事件状态。
    /// </summary>
    private readonly UaEventMonitoredItemState? _events;
    /// <summary>
    /// 聚合项独占原始时间轴，普通数据变化及事件项不分配此状态。
    /// </summary>
    private UaAggregateMonitoredItemState? _aggregate;
    /// <summary>
    /// 历史变量的计算默认值来自实际provider，同一监控项不随外部配置字典变化。
    /// </summary>
    private readonly UaHistoricalDataConfiguration? _historyConfiguration;
    /// <summary>
    /// 只有具备独立注释provider的实例才能接受AnnotationCount，不公布无法提供的输入。
    /// </summary>
    private readonly bool _annotationAvailable;
    /// <summary>
    /// 独立初值代次防止禁用后重启同一过滤器时接收前一次迟到读取。
    /// </summary>
    private UaAggregateInitialHistory? _initialHistory;
    /// <summary>
    /// 当前聚合代次已申请历史输入，排队结果及重传必须继续要求历史读取权限，重置队列不能抹掉该依赖。
    /// </summary>
    private bool _usesHistory;
    /// <summary>
    /// 起点修订和模式切换使用与采样相同的实例时间来源。
    /// </summary>
    private readonly TimeProvider _clock;
    /// <summary>
    /// 数组只存放独占快照，头位置和数量共同描述有效槽位。
    /// </summary>
    private UaDataValue[] _queue = Array.Empty<UaDataValue>();
    /// <summary>
    /// 环形队列最早通知的位置及当前有效数量。
    /// </summary>
    private int _head, _count;
    /// <summary>
    /// 最后实际入队的值作为普通项死区基线及聚合项重发快照，未过阈值的采样不能累计移动基线。
    /// </summary>
    private UaDataValue? _lastValue;
    /// <summary>
    /// 标准ResendData的单次待发送资格，与采样基线分开，空队列也能重发最后输出。
    /// </summary>
    private bool _resendData;

    /// <summary>同步发布保留与内层已提交触发的独立状态位，使用一个字节保存。</summary>
    private const byte PublicationReservedFlag = 1, PublicationTriggeredFlag = 2;

    /// <summary>从授权前到提交后保留本项，内层触发单独合并而不覆盖外层队列归属。</summary>
    private byte _publicationState;

    /// <summary>
    /// 单调采样时间与首次采样标记，不使用墙钟判断周期。
    /// </summary>
    private long _lastSample;
    /// <summary>
    /// 禁用后重新启用必须重新提交初始值。
    /// </summary>
    private bool _sampled;
    /// <summary>
    /// 创建和修改后固定的数据变化判定条件。
    /// </summary>
    private DataChangeTrigger _trigger;
    /// <summary>
    /// 当前死区类型；百分比阈值随每次采样读取的工程范围计算。
    /// </summary>
    private uint _deadbandType;
    /// <summary>
    /// 非负有限的死区大小，整数比较保留完整精度。
    /// </summary>
    private double _deadband;
    /// <summary>
    /// 队列满时的淘汰方向在参数修改成功后才改变。
    /// </summary>
    private bool _discardOldest;

    /// <summary>
    /// 订阅内唯一的服务器监控项身份。
    /// </summary>
    internal uint Id { get; }
    /// <summary>
    /// 通知回送客户端的业务关联句柄。
    /// </summary>
    internal uint ClientHandle { get; private set; }
    /// <summary>
    /// 禁用、只采样或直接报告的当前模式。
    /// </summary>
    internal MonitoringMode Mode { get; private set; }
    /// <summary>
    /// 修订后的采样间隔，单位毫秒。
    /// </summary>
    internal double SamplingInterval { get; private set; }
    /// <summary>
    /// 每项独立保存的时标返回模式。
    /// </summary>
    internal TimestampsToReturn Timestamps { get; private set; }
    /// <summary>
    /// 实际环形队列容量，至少一个槽位。
    /// </summary>
    internal uint QueueSize => _events?.QueueSize ?? (uint)_queue.Length;
    /// <summary>
    /// 事件最坏情况下每个间隙都需要溢出标记，预留总预算包含这些有界辅助槽位。
    /// </summary>
    internal int ReservedQueueSlots => checked((int)(IsEvent ? QueueSize * 2L + 1 : QueueSize));
    /// <summary>
    /// 事件项走事件通知正文，普通项走 DataChangeNotification。
    /// </summary>
    internal bool IsEvent => _events != null;
    /// <summary>
    /// 来源索引用固定节点身份，不保存每次报告的路径快照。
    /// </summary>
    internal UaNodeId NodeId => _node.NodeId;
    /// <summary>
    /// 创建和修改返回的逐事件子句诊断，数据变化过滤器没有结果正文。
    /// </summary>
    internal UaExtensionObject FilterResult => _events?.FilterResult ?? _aggregate?.CreateResult() ?? default;
    /// <summary>
    /// 聚合原始正文的总实例预算独立于输出队列槽位。
    /// </summary>
    internal bool IsAggregate => _aggregate != null;
    /// <summary>
    /// 采样队列通过触发关联临时取得报告资格，排空后撤销。
    /// </summary>
    internal bool Triggered { get; set; }
    /// <summary>
    /// 仅由本项的报告通知触发的目标项集合。
    /// </summary>
    internal HashSet<uint> Links { get; } = new();
    /// <summary>
    /// Reporting 项和已触发的 Sampling 项才向 Publish 提供通知。
    /// </summary>
    internal bool HasNotifications
    {
        get
        {
            RefreshAccess();
            if (_events != null && _authorization != null)
                _events.PruneUnauthorized(_authorization);
            return (_events?.HasNotifications ?? (_count != 0 || _resendData && _lastValue.HasValue))
                && (Mode == MonitoringMode.Reporting || Triggered);
        }
    }

    /// <summary>
    /// 在发布身份前完整验证读取、模式、过滤和容量，失败不向订阅添加半成品。
    /// </summary>
    internal UaMonitoredItemState(uint id, UaNode node, UaAddressSpace addressSpace, MonitoredItemCreateRequest request,
        TimestampsToReturn timestamps, double publishingInterval, UaSubscriptionOptions options, TimeProvider clock,
        UaHistoricalDataConfiguration? historyConfiguration = null, bool annotationAvailable = false,
        UaAuthorizationContext? authorization = null, UaConditionScopeBudget? scopeBudget = null, UaSubscriptionState? subscription = null)
    {
        var read = request.ItemToMonitor ?? throw new UaException(UaStatusCodes.BadInvalidArgument, "A monitored attribute is required.");
        if ((uint)request.MonitoringMode > (uint)MonitoringMode.Reporting)
            throw new UaException(UaStatusCodes.BadMonitoringModeInvalid, "Invalid monitoring mode.");
        if (!string.IsNullOrEmpty(read.DataEncoding.Name))
            throw new UaException(read.AttributeId == UaAttributeIds.Value ? UaStatusCodes.BadDataEncodingUnsupported : UaStatusCodes.BadDataEncodingInvalid,
                "The requested monitored attribute encoding is unsupported.");
        _node = node;
        _subscription = subscription;
        _clock = clock;
        _addressSpace = addressSpace;
        _authorization = authorization;
        _historyConfiguration = historyConfiguration;
        _annotationAvailable = annotationAvailable;
        _attributeId = read.AttributeId;
        _range = string.IsNullOrEmpty(read.IndexRange) ? null : UaNumericRange.Parse(read.IndexRange);
        if (_attributeId == UaAttributeIds.EventNotifier)
        {
            if ((node.EventNotifier & EventNotifierType.SubscribeToEvents) == 0)
                throw new UaException(UaStatusCodes.BadNotSupported, "The source does not support event subscriptions.");
            if (_range != null)
                throw new UaException(UaStatusCodes.BadIndexRangeInvalid, "EventNotifier monitoring does not accept an IndexRange.");
            _events = new UaEventMonitoredItemState(addressSpace, node.NodeId, clock, scopeBudget, subscription);
        }
        var initial = node.Read(_attributeId, _range);
        if (initial.StatusCode == UaStatusCodes.BadAttributeIdInvalid)
            throw new UaException(initial.StatusCode, "The node does not expose the monitored attribute.");
        Id = id;
        Mode = request.MonitoringMode;
        Configure(request.RequestedParameters, timestamps, publishingInterval, options);
    }

    /// <summary>
    /// 参数先解析到局部变量再提交；缩队列依照新的丢弃方向保留通知，死区过滤按标准忽略仅时标变化。
    /// </summary>
    internal void Configure(MonitoringParameters parameters, TimestampsToReturn timestamps, double publishingInterval, UaSubscriptionOptions options,
        bool aggregateAvailable = true)
    {
        if (parameters == null)
            throw new UaException(UaStatusCodes.BadInvalidArgument, "Monitoring parameters are required.");
        if (_events != null)
        {
            _events.Configure(parameters, options);
            ClientHandle = parameters.ClientHandle;
            SamplingInterval = 0;
            Timestamps = timestamps;
            return;
        }
        var trigger = DataChangeTrigger.StatusValue;
        var deadbandType = (uint)DeadbandType.None;
        var deadband = 0d;
        UaNode? engineeringRange = null;
        UaAggregateMonitoredItemState? aggregate = null;
        var capacity = options.ReviseQueueSize(parameters.QueueSize);
        var samplingInterval = options.ReviseInterval(parameters.SamplingInterval < 0 ? publishingInterval : parameters.SamplingInterval);
        var minimum = _attributeId == UaAttributeIds.Value ? _node.MinimumSamplingInterval : 0;
        if (minimum > options.MaximumInterval)
            throw new UaException(UaStatusCodes.BadOutOfRange, "The node minimum sampling interval exceeds the server sampling limit.");
        if (samplingInterval < minimum) samplingInterval = options.ReviseInterval(minimum);
        if (!parameters.Filter.EncodingId.IsNull)
        {
            if (_attributeId != UaAttributeIds.Value)
                throw new UaException(UaStatusCodes.BadFilterNotAllowed, "Data change filters require the Value attribute.");
            IUaEncodable? decoded;
            try
            {
                decoded = UaMessageEncoding.DecodeExtension(parameters.Filter);
            }
            catch (UaException exception) when (exception.StatusCode is UaStatusCodes.BadDecodingError or UaStatusCodes.BadEncodingLimitsExceeded)
            {
                throw new UaException(UaStatusCodes.BadMonitoredItemFilterInvalid, "The monitoring filter encoding is invalid.");
            }
            if (decoded is AggregateFilter aggregateFilter)
            {
                if (aggregateFilter.AggregateType == UaNodeIds.AggregateFunctionAnnotationCount && _range != null)
                    throw new UaException(UaStatusCodes.BadFilterNotAllowed, "AnnotationCount does not accept a parent-value index range.");
                if (!aggregateAvailable && _aggregate == null)
                    throw new UaException(UaStatusCodes.BadTooManyMonitoredItems, "The aggregate monitored item limit has been reached.");
                aggregate = new UaAggregateMonitoredItemState(aggregateFilter, samplingInterval, capacity, parameters.DiscardOldest,
                    options, _clock.GetUtcNow().UtcDateTime, Enqueue, _historyConfiguration, _annotationAvailable);
            }
            else if (decoded is DataChangeFilter filter)
            {
                trigger = filter.Trigger;
                deadbandType = filter.DeadbandType;
                deadband = filter.DeadbandValue;
                if ((uint)trigger > (uint)DataChangeTrigger.StatusValueTimestamp)
                    throw new UaException(UaStatusCodes.BadMonitoredItemFilterInvalid, "The data change trigger is invalid.");
                if (deadbandType > (uint)DeadbandType.Percent || !double.IsFinite(deadband) || deadband < 0)
                    throw new UaException(UaStatusCodes.BadDeadbandFilterInvalid, "The numeric deadband is invalid.");
                if (deadbandType == (uint)DeadbandType.Percent)
                {
                    if (deadband > 100)
                        throw new UaException(UaStatusCodes.BadDeadbandFilterInvalid, "The percent deadband must be between zero and one hundred.");
                    UaNode? rangeNode = null;
                    foreach (var reference in _addressSpace.Browse(new BrowseDescription
                    {
                        NodeId = _node.NodeId, BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = UaNodeIds.HasProperty,
                        IncludeSubtypes = true, ResultMask = UaBrowseResultMasks.BrowseName
                    }))
                        if (reference.BrowseName == new UaQualifiedName(0, "EURange"))
                            _addressSpace.TryGetNode(reference.NodeId.NodeId, out rangeNode);
                    if (rangeNode == null)
                        throw new UaException(UaStatusCodes.BadMonitoredItemFilterUnsupported, "A percent deadband requires an EURange property.");
                    UaEngineeringRange.Read(rangeNode, _authorization);
                    engineeringRange = rangeNode;
                }
                if (deadbandType != (uint)DeadbandType.None && _node.Read(_attributeId, _range).Value is { } value)
                    UaValueOperations.NumericDifferenceExceeds(value, value, deadband);
            }
            else
                throw new UaException(UaStatusCodes.BadMonitoredItemFilterUnsupported, "The monitoring filter is unsupported for this source.");
        }
        var queue = capacity == _queue.Length ? _queue : new UaDataValue[capacity];
        var retained = Math.Min(capacity, _count);
        var offset = parameters.DiscardOldest ? _count - retained : 0;
        if (!ReferenceEquals(queue, _queue))
        {
            for (var index = 0; index < retained; index++)
                queue[index] = _queue[(_head + offset + index) % _queue.Length];
            _head = 0;
        }
        _queue = queue;
        _count = retained;
        ClientHandle = parameters.ClientHandle;
        SamplingInterval = samplingInterval;
        Timestamps = timestamps;
        _trigger = deadbandType != (uint)DeadbandType.None && trigger == DataChangeTrigger.StatusValueTimestamp
            ? DataChangeTrigger.StatusValue : trigger;
        _deadbandType = deadbandType;
        _deadband = deadband;
        _engineeringRange = engineeringRange;
        _discardOldest = parameters.DiscardOldest;
        if (aggregate != null && _aggregate?.Equivalent(aggregate) == true)
            _aggregate.SetQueue(capacity, parameters.DiscardOldest);
        else if (aggregate != null || _aggregate != null)
        {
            _aggregate = aggregate;
            _initialHistory = null;
            _usesHistory = false;
            _lastValue = null;
            _resendData = false;
            _sampled = false;
        }
    }

    /// <summary>
    /// 以单调刻度保留迟到采样的周期余量，读取实际时刻的独占快照并按数据变化条件入队。
    /// </summary>
    internal bool Sample(TimeProvider clock, long now)
    {
        if (RefreshAccess() != UaStatusCodes.Good) return false;
        if (_events != null || Mode == MonitoringMode.Disabled) return false;
        var interval = Math.Max(SamplingInterval, _attributeId == UaAttributeIds.Value ? _node.MinimumSamplingInterval : 0);
        if (_sampled)
        {
            var elapsed = unchecked(now - _lastSample);
            var ticks = Math.Ceiling(interval * clock.TimestampFrequency / UaSubscriptionSnapshot.MillisecondsPerSecond);
            if (ticks >= long.MaxValue) return false;
            var period = (long)ticks;
            if (elapsed < period) return false;
            _lastSample = unchecked(now - elapsed % period);
        }
        else
        {
            _lastSample = now;
            _sampled = true;
        }
        UaDataValue value;
        var threshold = _deadband;
        try
        {
            if (_engineeringRange != null)
                threshold = UaEngineeringRange.Read(_engineeringRange, _authorization) * (_deadband / 100);
            var current = _node.ReadAuthorized(_attributeId, _authorization, _range);
            if (IsAnnotationCount && !CanReadInitialHistory)
                current = new UaDataValue(null, UaStatusCodes.BadUserAccessDenied, SourceTimestamp: clock.GetUtcNow().UtcDateTime);
            value = (_aggregate == null ? UaValueOperations.CloneForComparison(current, _lastValue) : current) with { ServerTimestamp = clock.GetUtcNow().UtcDateTime };
            if (_deadbandType != (uint)DeadbandType.None && value.Value is { } number
                && number.Type is < UaBuiltInType.SByte or > UaBuiltInType.Double)
                throw new UaException(UaStatusCodes.BadTypeMismatch, "The monitored value no longer supports a numeric deadband.");
        }
        catch (UaException exception)
        {
            value = new UaDataValue(null, exception.StatusCode, ServerTimestamp: clock.GetUtcNow().UtcDateTime);
        }
        if (_aggregate != null)
            return _aggregate.Sample(value, clock.GetUtcNow().UtcDateTime);
        if (_lastValue is { } previous && !Changed(previous, value, threshold))
            return false;
        Enqueue(value);
        return true;
    }

    /// <summary>
    /// 初值只能读取当前仍有普通读及历史读权限的原节点，重建后的同身份节点不继承旧监控资格。
    /// </summary>
    internal bool CanReadInitialHistory => !_retiredBinding && !_node.IsDeleted && _node.NodeClass == NodeClass.Variable
        && _addressSpace.TryGetNode(NodeId, out var current) && ReferenceEquals(current, _node)
        && (_authorization?.Check(_node, PermissionType.Read | PermissionType.ReadHistory) ?? UaStatusCodes.Good) == UaStatusCodes.Good
        && _node.Read(UaAttributeIds.UserAccessLevel).Value is { } access
        && (access.GetByte() & (byte)(AccessLevelType.CurrentRead | AccessLevelType.HistoryRead))
            == (byte)(AccessLevelType.CurrentRead | AccessLevelType.HistoryRead);

    /// <summary>
    /// 开读前在订阅锁内挂起聚合输出，实时调度继续采集独占样本。
    /// </summary>
    internal UaAggregateInitialHistory? PrepareInitialHistory(UaSubscriptionState subscription, DateTime now)
    {
        if (Mode == MonitoringMode.Disabled || !CanReadInitialHistory || _aggregate?.BeginInitialHistory(now) != true) return null;
        _usesHistory = true;
        return _initialHistory = new UaAggregateInitialHistory(subscription, this, _aggregate, now, _range);
    }

    /// <summary>
    /// 替换、禁用、节点退休或权限变化都会阻止旧快照进入新的通知代次。
    /// </summary>
    internal void CompleteInitialHistory(UaAggregateInitialHistory initial, UaHistoryRecord[] history, uint failure, DateTime now)
    {
        if (!IsInitialHistoryCurrent(initial)) return;
        _initialHistory = null;
        var authorized = CanReadInitialHistory;
        initial.Filter.CompleteInitialHistory(authorized ? history : Array.Empty<UaHistoryRecord>(),
            authorized ? failure : UaStatusCodes.BadUserAccessDenied, now, authorized ? initial.Annotations : null);
    }

    /// <summary>
    /// 提交后的注释只进入仍绑定原节点且有读取权限的活动过滤器，停用和已退休节点不积累输入。
    /// </summary>
    internal void UpdateAnnotations(ReadOnlySpan<UaHistoryAnnotation> annotations, bool remove)
    {
        if (Mode != MonitoringMode.Disabled && CanReadInitialHistory) _aggregate?.UpdateAnnotations(annotations, remove);
    }

    /// <summary>
    /// 管理器使用真实函数身份维护注释来源索引，普通聚合不进入该目录。
    /// </summary>
    internal bool IsAnnotationCount => _aggregate?.IsAnnotationCount == true;

    /// <summary>
    /// 未知归档提交结果只使注释过滤器失效，不能污染同父变量的普通数据聚合。
    /// </summary>
    internal void InvalidateAnnotations(uint status)
    {
        if (IsAnnotationCount) _aggregate!.InvalidateAnnotations(status);
    }

    /// <summary>
    /// 异步准入和提交使用同一代次判断，不能让已退休的读取占用新的provider预算。
    /// </summary>
    internal bool IsInitialHistoryCurrent(UaAggregateInitialHistory initial) => ReferenceEquals(_initialHistory, initial)
        && ReferenceEquals(initial.Filter, _aggregate) && Mode != MonitoringMode.Disabled && initial.Filter.InitialHistoryPending;

    /// <summary>
    /// 服务器时标不参与数据变化；死区以最后入队值比较，来源时标仅在指定触发条件下参与。
    /// </summary>
    private bool Changed(UaDataValue previous, UaDataValue value, double threshold)
    {
        if (previous.StatusCode != value.StatusCode)
            return true;
        if (_trigger == DataChangeTrigger.Status)
            return false;
        if (previous.Value.HasValue != value.Value.HasValue)
            return true;
        if (previous.Value is { } first && value.Value is { } second
            && (_deadbandType == (uint)DeadbandType.None ? !UaValueOperations.ContentEquals(first, second)
                : UaValueOperations.NumericDifferenceExceeds(first, second, threshold)))
            return true;
        return _trigger == DataChangeTrigger.StatusValueTimestamp
            && (previous.SourceTimestamp != value.SourceTimestamp || previous.SourcePicoseconds != value.SourcePicoseconds);
    }

    /// <summary>
    /// 满队列始终保留最新采样；多槽位的丢失位置附加标准溢出信息，单槽位不设置溢出位。
    /// </summary>
    private void Enqueue(UaDataValue value)
    {
        _lastValue = value;
        if (_count == _queue.Length)
        {
            _subscription?.RecordQueueOverflow(false);
            if (_discardOldest)
            {
                _head = (_head + 1) % _queue.Length;
                _count--;
                if (_queue.Length > 1)
                    _queue[_head] = Overflow(_queue[_head]);
            }
            else
            {
                _queue[(_head + _count - 1) % _queue.Length] = _queue.Length > 1 ? Overflow(value) : value;
                return;
            }
        }
        _queue[(_head + _count) % _queue.Length] = value;
        _count++;
    }

    /// <summary>
    /// 只添加数据值信息与溢出标记，不改变原来的质量严重级别。
    /// </summary>
    private static UaDataValue Overflow(UaDataValue value)
    {
        return value with { StatusCode = value.StatusCode | UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.Overflow };
    }

    /// <summary>
    /// 提取一个具有报告资格的最早通知，归还槽位并按此项合同裁剪时标。
    /// </summary>
    internal MonitoredItemNotification Take()
        => Take(new MonitoredItemNotification());

    /// <summary>将最早通知写入发布批次独占的编码对象；输出正文完成后可清空并复用该对象。</summary>
    internal MonitoredItemNotification Take(MonitoredItemNotification notification)
    {
        if (!HasNotifications)
            throw new InvalidOperationException("No reportable monitored item notification is available.");
        UaDataValue value;
        if (_count != 0)
        {
            value = _queue[_head];
            _queue[_head] = default;
            _head = (_head + 1) % _queue.Length;
            _count--;
        }
        else value = _lastValue!.Value;
        _resendData = false;
        if (_count == 0)
            Triggered = false;
        if (Timestamps is TimestampsToReturn.Server or TimestampsToReturn.Neither)
            value = value with { SourceTimestamp = null, SourcePicoseconds = 0 };
        if (Timestamps is TimestampsToReturn.Source or TimestampsToReturn.Neither)
            value = value with { ServerTimestamp = null, ServerPicoseconds = 0 };
        notification.ClientHandle = ClientHandle;
        notification.Value = value;
        return notification;
    }

    /// <summary>建立本轮局部游标，数据正文与事件引用仍由原队列持有。</summary>
    internal UaMonitoredItemPublication PreparePublication()
        => new(this, _count, _count == 0 && _resendData && _lastValue.HasValue,
            _events?.HasNotifications == true ? _events.PreparePublication() : null);

    /// <summary>授权或事件来源回调执行前取得本项，所有退出路径由本轮发布释放。</summary>
    internal bool TryReservePublication()
    {
        if ((_publicationState & PublicationReservedFlag) != 0) return false;
        _publicationState |= PublicationReservedFlag;
        return true;
    }

    /// <summary>释放同步预览的独占资格，不消费队列，也不撤回内层已经提交的触发。</summary>
    internal void ReleasePublication()
    {
        _events?.ReleasePublication();
        _publicationState = 0;
    }

    /// <summary>继续预览时接收内层新触发，之后正常排空仍可结束该资格。</summary>
    internal bool TakePublicationTrigger()
    {
        var triggered = (_publicationState & PublicationTriggeredFlag) != 0;
        _publicationState &= PublicationReservedFlag;
        return triggered;
    }

    /// <summary>内层成功消息的触发单独合并，外层仍拥有原队列的消费权。</summary>
    internal void TriggerPublication()
    {
        Triggered = true;
        if ((_publicationState & PublicationReservedFlag) != 0) _publicationState |= PublicationTriggeredFlag;
    }

    /// <summary>每轮选择仍复核动态权限；通知代次已被撤权重建时，调用者放弃旧游标。</summary>
    internal bool RefreshPublicationAccess()
    {
        var previous = _accessStatus;
        RefreshAccess();
        return previous != _accessStatus;
    }

    /// <summary>逐个检查当前预览位置的来源、类型和实例权限，拒绝项不产生字段投影。</summary>
    internal int PrunePublication(UaEventPublicationCursor cursor, int consumed, ref List<int>? discarded)
        => _authorization == null ? 0 : _events!.PrunePublication(cursor, _authorization, consumed, ref discarded);

    /// <summary>编码失败仍提交动态拒绝事件的丢弃，保留其它未交付事件和原相对顺序。</summary>
    internal void DiscardPublicationEvents(List<int> discarded) => _events!.DiscardPublication(discarded);

    /// <summary>读取本轮第几个数据通知，直到成功提交前不清空槽位或消费重发资格。</summary>
    internal void PreviewData(int offset, MonitoredItemNotification notification)
    {
        var value = offset < _count ? _queue[(_head + offset) % _queue.Length] : _lastValue!.Value;
        if (Timestamps is TimestampsToReturn.Server or TimestampsToReturn.Neither)
            value = value with { SourceTimestamp = null, SourcePicoseconds = 0 };
        if (Timestamps is TimestampsToReturn.Source or TimestampsToReturn.Neither)
            value = value with { ServerTimestamp = null, ServerPicoseconds = 0 };
        notification.ClientHandle = ClientHandle;
        notification.Value = value;
    }

    /// <summary>事件预览沿原过滤计划投影，访问证明仍绑定原来源与实例。</summary>
    internal EventFieldList PreviewEvent(UaEventPublicationCursor cursor, List<UaNotificationAccess> access)
        => _events!.Preview(cursor, ClientHandle, access);

    /// <summary>提交已成功编码的原通知，保持空队列重发及触发关联的既有结束条件。</summary>
    internal void CommitPublication(int count, bool triggered)
    {
        if (_events != null) _events.CommitPublication(count);
        else if (count != 0)
        {
            for (var index = 0; index < count && _count != 0; index++)
            {
                _queue[_head] = default;
                _head = (_head + 1) % _queue.Length;
                _count--;
            }
            _resendData = false;
        }
        Triggered = triggered || (_publicationState & PublicationTriggeredFlag) != 0;
    }

    /// <summary>
    /// 事件来源已经由管理器索引匹配，禁用项不接收事件，Sampling 项保留到触发后再发布。
    /// </summary>
    internal bool QueueEvent(UaEvent value)
    {
        if (CanReceiveEvent(value)) return _events!.Enqueue(value);
        if (Mode != MonitoringMode.Disabled && value.InstanceAccess is { } instance)
            _events?.DiscardConditionScopes(instance.Node);
        return false;
    }

    /// <summary>目录完成条件删除后释放原实例范围，包括暂停监控期间未交付的最终事件和已终结历史分支。</summary>
    internal void DiscardConditionScopes(UaNode condition) => _events?.DiscardConditionScopes(condition);

    /// <summary>条件实例的接收权限与来源和类型同时检查，不能通过宽权限Server事件项泄漏受限条件。</summary>
    private bool CanReceiveEvent(UaEvent value) => Mode != MonitoringMode.Disabled && _events != null && RefreshAccess() == UaStatusCodes.Good
        && (_authorization == null || value.CheckSource(_authorization, _addressSpace) == UaStatusCodes.Good
            && _authorization.Check(value.EventType, PermissionType.ReceiveEvents) == UaStatusCodes.Good)
        && value.CheckInstance(_authorization, _addressSpace) == UaStatusCodes.Good;

    /// <summary>当前项持有的刷新序列完整计入全服务器独立预算。</summary>
    internal int RefreshSlots => _events?.RefreshSlots ?? 0;
    /// <summary>管理器一次替换全部目标的过滤范围，不能逐项释放/接纳而留下半个刷新。</summary>
    internal int ConditionScopes => _events?.ConditionScopes ?? 0;

    /// <summary>刷新准备复用实时事件的访问检查，目标来源路由已由订阅管理器限定。</summary>
    internal UaConditionRefresh PrepareConditionRefresh(IReadOnlyList<UaEvent> retained, int maximumEvents)
    {
        ValidateConditionRefresh();
        var accessible = new List<UaEvent>();
        foreach (var value in retained) if (CanReceiveEvent(value)) accessible.Add(value);
        return _events!.PrepareRefresh(accessible, maximumEvents);
    }

    /// <summary>昂贵快照捕获前和提交前均复查目标权限、模式及在途状态，失败不生成空刷新标记。</summary>
    internal void ValidateConditionRefresh()
    {
        if (!IsEvent || Mode == MonitoringMode.Disabled) throw new UaException(UaStatusCodes.BadMonitoredItemIdInvalid, "Condition refresh requires an enabled event item.");
        var status = RefreshAccess();
        if (status != UaStatusCodes.Good) throw new UaException(status, "The condition refresh target is no longer accessible.");
        if (RefreshSlots != 0) throw new UaException(UaStatusCodes.BadRefreshInProgress, "The target event item already has a pending condition refresh.");
    }

    /// <summary>所有目标准备成功后由管理器统一提交，普通队列与触发资格保持原有语义。</summary>
    internal void BeginConditionRefresh(UaConditionRefresh refresh, bool scopesReserved = false) => _events!.BeginRefresh(refresh, scopesReserved);

    /// <summary>
    /// 与数据项共用触发资格的生命周期，排空事件及溢出通知后才撤销触发。
    /// </summary>
    internal EventFieldList TakeEvent(List<UaNotificationAccess>? access = null)
    {
        if (!HasNotifications || _events == null)
            throw new InvalidOperationException("No reportable event notification is available.");
        var result = _events.Take(ClientHandle, access);
        if (!_events.HasNotifications)
            Triggered = false;
        return result;
    }

    /// <summary>
    /// 禁用立即清空队列和基线；重新启用允许下次调度产生初始值，模式之间不共享伪采样时间。
    /// </summary>
    internal void SetMode(MonitoringMode mode)
    {
        if (mode == Mode)
            return;
        if (mode == MonitoringMode.Disabled || Mode == MonitoringMode.Disabled)
            ResetNotifications(preserveConditionScopes: true);
        if (mode != MonitoringMode.Reporting) _resendData = false;
        Mode = mode;
    }

    /// <summary>
    /// 转移前只验证新身份而不改变现有队列，百分比和注释依赖同样不能绕过角色限制。
    /// </summary>
    internal uint CheckAccess(UaAuthorizationContext? authorization)
    {
        if (_retiredBinding) return UaStatusCodes.BadNodeIdUnknown;
        var status = new UaNotificationAccess(_node, RequiredPermission, IsEvent ? EventNotifierType.SubscribeToEvents : default).Check(authorization);
        if (status == UaStatusCodes.Good && _engineeringRange != null)
            status = new UaNotificationAccess(_engineeringRange, PermissionType.Read).Check(authorization);
        if (status == UaStatusCodes.Good && (_usesHistory || IsAnnotationCount))
            status = new UaNotificationAccess(_node, PermissionType.ReadHistory).Check(authorization);
        return status;
    }

    /// <summary>
    /// 属性访问与普通Read保持同一权限映射，事件订阅独立要求ReceiveEvents。
    /// </summary>
    private PermissionType RequiredPermission => IsEvent ? PermissionType.ReceiveEvents : _attributeId == UaAttributeIds.Value ? PermissionType.Read
        : _attributeId is UaAttributeIds.RolePermissions or UaAttributeIds.UserRolePermissions ? PermissionType.ReadRolePermissions : PermissionType.Browse;

    /// <summary>
    /// 缓存记录实际用过的原节点和附属读取，动态撤权后不能通过Republish取得旧正文。
    /// </summary>
    internal void AddNotificationAccess(List<UaNotificationAccess>? access)
    {
        if (access == null) return;
        access.Add(new UaNotificationAccess(_node, RequiredPermission, IsEvent ? EventNotifierType.SubscribeToEvents : default));
        if (_engineeringRange != null) access.Add(new UaNotificationAccess(_engineeringRange, PermissionType.Read));
        if (_usesHistory || IsAnnotationCount) access.Add(new UaNotificationAccess(_node, PermissionType.ReadHistory));
    }

    /// <summary>
    /// 同一主体更新上下文保留仍有授权的队列，切换主体必须撤销旧数据、聚合输入和在途初值。
    /// </summary>
    internal void UpdateAuthorization(UaAuthorizationContext? authorization, bool reset)
    {
        _authorization = authorization;
        if (reset) ResetNotifications();
        _accessStatus = UaStatusCodes.Good;
        RefreshAccess();
    }

    /// <summary>
    /// 撤权与恢复都重建采样基线，避免旧秘密正文滞留或恢复后因死区抑制新初值。
    /// </summary>
    private uint RefreshAccess()
    {
        var status = CheckAccess(_authorization);
        if (status == _accessStatus) return status;
        ResetNotifications();
        _accessStatus = status;
        if (status != UaStatusCodes.Good && !IsEvent && Mode != MonitoringMode.Disabled)
            Enqueue(new UaDataValue(null, status, ServerTimestamp: _clock.GetUtcNow().UtcDateTime));
        return status;
    }

    /// <summary>
    /// 通知代次退休统一释放正文、事件、聚合和初值引用，不改变监控模式与队列容量。
    /// </summary>
    private void ResetNotifications(bool preserveConditionScopes = false)
    {
        Array.Clear(_queue);
        _events?.Clear(preserveConditionScopes);
        _aggregate?.Reset(_clock.GetUtcNow().UtcDateTime);
        _initialHistory = null;
        _head = _count = 0;
        _lastValue = null;
        _resendData = false;
        _sampled = false;
        Triggered = false;
        _publicationState &= PublicationReservedFlag;
    }

    /// <summary>监控项删除、订阅退休及服务器停止时释放通知和共享范围预算，外部持有旧项不能继续占用目录。</summary>
    internal void DiscardNotifications() => ResetNotifications();

    /// <summary>
    /// 转移后仅为无排队值的报告项安排新初始采样，不重复插入已保存的通知或释放 Sampling 项。
    /// </summary>
    internal void ResendInitialValue()
    {
        if (_events == null && _aggregate == null && Mode == MonitoringMode.Reporting && _count == 0)
        {
            _lastValue = null;
            _sampled = false;
        }
    }

    /// <summary>
    /// 重发只授予一次报告资格，不读取来源、不改死区或时标；访问变化会先退休旧正文及聚合状态。
    /// </summary>
    internal void ResendData()
    {
        if (_events != null || Mode != MonitoringMode.Reporting) return;
        RefreshAccess();
        _resendData = true;
    }

    /// <summary>
    /// 按原顺序保存完整监控合同、死区基线、触发及待重发资格；普通项不额外缓存一份服务请求。
    /// </summary>
    internal void WriteCheckpoint(ref UaBinaryWriter writer, TimeProvider clock, long now)
    {
        writer.WriteUInt32(Id);
        var filter = _events?.Definition ?? (_aggregate != null ? UaMessageEncoding.EncodeExtension(_aggregate.CreateFilter())
            : _attributeId == UaAttributeIds.Value && (_trigger != DataChangeTrigger.StatusValue || _deadbandType != (uint)DeadbandType.None)
                ? UaMessageEncoding.EncodeExtension(new DataChangeFilter { Trigger = _trigger, DeadbandType = _deadbandType, DeadbandValue = _deadband })
                : default);
        new MonitoredItemCreateRequest
        {
            ItemToMonitor = new ReadValueId { NodeId = NodeId, AttributeId = _attributeId, IndexRange = _range?.ToString() },
            MonitoringMode = Mode, RequestedParameters = new MonitoringParameters
            {
                ClientHandle = ClientHandle, SamplingInterval = SamplingInterval, QueueSize = QueueSize,
                DiscardOldest = _events?.DiscardOldest ?? _discardOldest, Filter = filter
            }
        }.Encode(ref writer);
        writer.WriteNodeId(_node.DataType);
        writer.WriteInt32(_node.ValueRank);
        writer.WriteBoolean(_retiredBinding || _node.IsDeleted);
        writer.WriteInt32((int)Timestamps);
        writer.WriteDouble(_sampled ? clock.GetElapsedTime(_lastSample, now).TotalMilliseconds : 0);
        writer.WriteBoolean(_sampled);
        writer.WriteBoolean(Triggered);
        writer.WriteUInt32(_accessStatus);
        writer.WriteBoolean(_usesHistory);
        writer.WriteBoolean(_resendData);
        writer.WriteBoolean(_lastValue.HasValue);
        if (_lastValue is { } last) writer.WriteDataValue(last);
        writer.WriteInt32(_count);
        for (var index = 0; index < _count; index++) writer.WriteDataValue(_queue[(_head + index) % _queue.Length]);
        writer.WriteInt32(Links.Count);
        foreach (var link in Links) writer.WriteUInt32(link);
        writer.WriteBoolean(_events != null);
        if (_events != null) _events.WriteCheckpoint(ref writer);
        writer.WriteBoolean(_aggregate != null);
        if (_aggregate != null) _aggregate.WriteCheckpoint(ref writer);
    }

    /// <summary>
    /// 使用当前节点与显式过滤定义重新验证配置，恢复正文不重新采样或释放触发项，权限由后继转移重新授予。
    /// </summary>
    internal static UaMonitoredItemState ReadCheckpoint(ref UaBinaryReader reader, UaAddressSpace space, TimeProvider clock,
        UaSubscriptionOptions options, double publishingInterval, double downtime, IUaHistoryStore? historyStore, bool annotationAvailable,
        int remainingSlots, int remainingAggregates, int remainingRefreshSlots, UaConditionScopeBudget? scopeBudget = null,
        UaSubscriptionState? subscription = null)
    {
        var id = reader.ReadUInt32();
        var request = UaProtocolCodec.ReadMonitoredItemCreateRequest(ref reader);
        var dataType = reader.ReadNodeId();
        var rank = reader.ReadInt32();
        var retired = reader.ReadBoolean();
        var timestamps = (TimestampsToReturn)reader.ReadInt32();
        if (id == 0 || !space.TryGetNode(request.ItemToMonitor.NodeId, out var node) || node!.DataType != dataType || node.ValueRank != rank
            || (uint)timestamps > (uint)TimestampsToReturn.Neither || request.RequestedParameters.QueueSize is 0
            || request.RequestedParameters.QueueSize > options.MaximumQueueSize)
            throw UaSubscriptionSnapshot.Invalid();
        if (options.RequiredQueueSlots(request.RequestedParameters.QueueSize, request.ItemToMonitor.AttributeId == UaAttributeIds.EventNotifier) > remainingSlots
            || remainingAggregates == 0 && request.RequestedParameters.Filter.EncodingId == new UaNodeId(UaBinaryEncodingIds.AggregateFilter))
            throw UaSubscriptionSnapshot.Invalid();
        var configuration = node.NodeClass == NodeClass.Variable
            && node.Read(UaAttributeIds.UserAccessLevel).Value is { } access && (access.GetByte() & (byte)AccessLevelType.HistoryRead) != 0
            ? (historyStore as IUaHistoryDataConfigurationProvider)?.GetDataConfiguration(node.NodeId) : null;
        var item = new UaMonitoredItemState(id, node, space, request, timestamps, publishingInterval, options, clock,
            configuration, annotationAvailable, scopeBudget: scopeBudget, subscription: subscription) { _retiredBinding = retired };
        if (item.QueueSize != request.RequestedParameters.QueueSize || item.SamplingInterval != request.RequestedParameters.SamplingInterval
            || item.IsAggregate && remainingAggregates == 0)
            throw UaSubscriptionSnapshot.Invalid();
        var elapsed = UaSubscriptionSnapshot.ReadDuration(ref reader) + downtime;
        item._lastSample = UaSubscriptionSnapshot.TimestampBefore(clock, clock.GetTimestamp(), Math.Min(item.SamplingInterval, elapsed));
        item._sampled = reader.ReadBoolean();
        item.Triggered = reader.ReadBoolean();
        item._accessStatus = reader.ReadUInt32();
        item._usesHistory = reader.ReadBoolean();
        if (item._usesHistory && (!item.IsAggregate || historyStore == null)) throw UaSubscriptionSnapshot.Invalid();
        item._resendData = reader.ReadBoolean();
        item._lastValue = reader.ReadBoolean() ? reader.ReadDataValue() : null;
        item._count = UaSubscriptionSnapshot.ReadCount(ref reader, item._queue.Length);
        for (var index = 0; index < item._count; index++) item._queue[index] = reader.ReadDataValue();
        var links = UaSubscriptionSnapshot.ReadCount(ref reader, options.MaximumMonitoredItemsPerSubscription, sizeof(uint));
        for (var index = 0; index < links; index++)
            if (!item.Links.Add(reader.ReadUInt32())) throw UaSubscriptionSnapshot.Invalid();
        if (reader.ReadBoolean() != item.IsEvent) throw UaSubscriptionSnapshot.Invalid();
        if (item._events != null) item._events.ReadCheckpoint(ref reader, remainingRefreshSlots);
        if (reader.ReadBoolean() != item.IsAggregate) throw UaSubscriptionSnapshot.Invalid();
        if (item._aggregate != null) item._aggregate.ReadCheckpoint(ref reader, downtime);
        if (item._resendData && (item.IsEvent || item.Mode != MonitoringMode.Reporting)
            || item.Mode == MonitoringMode.Disabled && (item._count != 0 || item._lastValue.HasValue || item.Triggered))
            throw UaSubscriptionSnapshot.Invalid();
        return item;
    }
}
