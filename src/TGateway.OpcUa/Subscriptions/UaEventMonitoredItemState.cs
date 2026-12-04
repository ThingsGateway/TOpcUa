using System;
using System.Collections.Generic;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 事件监控项保存不可变事件引用，发布时才投影独占字段，避免同一事件向多个订阅投递时提前复制全部正文。
/// </summary>
internal sealed class UaEventMonitoredItemState
{
    /// <summary>
    /// 过滤计划的类型解析与来源身份归属当前服务器。
    /// </summary>
    private readonly UaAddressSpace _space;
    /// <summary>
    /// 队列溢出事件的实际监控来源。
    /// </summary>
    private readonly UaNodeId _source;
    /// <summary>
    /// 标记事件合并不合并真实丢失次数，统计由原订阅管理器锁统一拥有。
    /// </summary>
    private readonly UaSubscriptionState? _subscription;
    /// <summary>
    /// 固定容量环保存不可变事件，多消费者只在结果投影时取得自己的可变数组。
    /// </summary>
    private UaEvent?[] _queue = Array.Empty<UaEvent?>();
    /// <summary>
    /// 头索引和有效数量不依赖数组中的历史引用。
    /// </summary>
    private int _head, _count;
    /// <summary>
    /// 保留最旧策略时保存各丢失位置；每个位置只保存一个标记，数量最多为业务容量加一。
    /// </summary>
    private Queue<UaEventOverflow>? _overflows;
    /// <summary>
    /// 已消费事件的绝对位置使每次出队无需扫描全部溢出标记，位置运算按无符号回绕。
    /// </summary>
    private ulong _readPosition, _lastOverflowPosition;
    /// <summary>
    /// 丢弃最旧策略的全部损失合并为队首的一个溢出事件。
    /// </summary>
    private UaEvent? _overflowAtStart;
    /// <summary>
    /// 参数缩容和运行时丢失使用同一服务器时间来源。
    /// </summary>
    private readonly TimeProvider _clock;
    /// <summary>
    /// 已验证的当前计划和队列满时的丢弃方向。
    /// </summary>
    private UaEventFilterPlan _filter = null!;
    /// <summary>
    /// 事件与数据变化的丢弃语义不同，保留最旧时直接丢弃新事件。
    /// </summary>
    private bool _discardOldest;
    /// <summary>刷新保留独立有界序列，避免容量为一时首尾标记互相淘汰。</summary>
    private UaConditionRefresh? _refresh;
    /// <summary>刷新游标与开始边界独立于普通环，新到事件只能在刷新结束后交付。</summary>
    private int _refreshIndex;
    /// <summary>刷新前已经接纳的普通事件先消费，丢弃最旧跨过边界时刷新优先。</summary>
    private ulong _refreshPosition;
    /// <summary>各项共用管理器预算，独立事件状态在配置时建立自己的同等有界预算。</summary>
    private UaConditionScopeBudget? _scopeBudget;
    /// <summary>只为已启用过滤保留且实际匹配过where的条件分配目录，键保留原实例身份。</summary>
    private HashSet<UaConditionScopeKey>? _scopes;
    /// <summary>逐项上限固定自服务器配置，不随客户端QueueSize扩大。</summary>
    private int _maximumScopes;

    /// <summary>
    /// 业务队列的实际修订容量，溢出位置另外预留至多容量加一的预算。
    /// </summary>
    internal uint QueueSize => (uint)_queue.Length;
    /// <summary>
    /// 检查点重建请求沿用当前队列丢弃方向，不能使用数据变化项未参与事件配置的默认值。
    /// </summary>
    internal bool DiscardOldest => _discardOldest;
    /// <summary>
    /// 溢出事件也属于需要发布的通知。
    /// </summary>
    internal bool HasNotifications => _count != 0 || _overflowAtStart != null || _overflows is { Count: > 0 } || _refresh != null;
    /// <summary>仍持有的刷新数组完整占用预算，已交付前缀在整个批次释放前不提前归还。</summary>
    internal int RefreshSlots => _refresh?.Events.Length ?? 0;
    /// <summary>刷新替换需要知道旧范围占用，普通事件队列容量不能代替此预算。</summary>
    internal int ConditionScopes => _scopes?.Count ?? 0;
    /// <summary>
    /// 当前创建或修改返回的标准逐子句诊断。
    /// </summary>
    internal UaExtensionObject FilterResult { get; private set; }

    /// <summary>
    /// 检查点需要重新编译完整事件过滤图；保存独占输入正文，不把逐子句诊断误作过滤定义。
    /// </summary>
    internal UaExtensionObject Definition { get; private set; }

    /// <summary>
    /// 绑定来源后由外层监控项一次配置，不注册额外定时任务。
    /// </summary>
    internal UaEventMonitoredItemState(UaAddressSpace space, UaNodeId source, TimeProvider clock, UaConditionScopeBudget? scopeBudget = null,
        UaSubscriptionState? subscription = null)
    {
        _space = space;
        _source = source;
        _subscription = subscription;
        _clock = clock;
        _scopeBudget = scopeBudget;
    }

    /// <summary>
    /// 完整验证后再提交计划和队列，坏修改不会清除旧事件或改变旧过滤器。
    /// </summary>
    internal void Configure(MonitoringParameters parameters, UaSubscriptionOptions options)
    {
        EventFilter filter;
        try
        {
            filter = UaMessageEncoding.DecodeExtension(parameters.Filter) as EventFilter
                ?? throw new UaException(UaStatusCodes.BadMonitoredItemFilterInvalid, "Event monitoring requires an EventFilter.");
        }
        catch (UaException exception) when (exception.StatusCode is UaStatusCodes.BadDecodingError or UaStatusCodes.BadEncodingLimitsExceeded)
        {
            throw new UaException(UaStatusCodes.BadMonitoredItemFilterInvalid, "The event filter encoding is invalid.", exception);
        }
        var plan = new UaEventFilterPlan(filter, _space);
        var result = UaMessageEncoding.EncodeExtension(plan.Result);
        if (plan.Status != UaStatusCodes.Good)
            throw new UaMonitoringFilterException(plan.Status, result);
        var whereChanged = WhereChanged(Definition, filter);
        var capacity = options.ReviseQueueSize(parameters.QueueSize);
        var discarded = Math.Max(0, _count - capacity);
        if (parameters.DiscardOldest && !_discardOldest && _overflows is { Count: > 0 })
        {
            _overflowAtStart = _overflows.Peek().Event;
            _overflows.Clear();
        }
        else if (!parameters.DiscardOldest && _discardOldest && _overflowAtStart != null)
        {
            (_overflows ??= new Queue<UaEventOverflow>(capacity + 1)).Enqueue(new UaEventOverflow(_readPosition, _overflowAtStart));
            _lastOverflowPosition = _readPosition;
            _overflowAtStart = null;
        }
        if (capacity != _queue.Length)
        {
            var queue = new UaEvent?[capacity];
            var retained = Math.Min(capacity, _count);
            var offset = parameters.DiscardOldest ? _count - retained : 0;
            for (var index = 0; index < retained; index++)
                queue[index] = _queue[(_head + offset + index) % _queue.Length];
            _queue = queue;
            _head = 0;
            _count = retained;
            _readPosition = unchecked(_readPosition + (uint)offset);
            if (_overflows != null)
            {
                var positions = new Queue<UaEventOverflow>(capacity + 1);
                foreach (var marker in _overflows)
                    if (unchecked(marker.Position - _readPosition) <= (uint)_count)
                    {
                        positions.Enqueue(marker);
                        _lastOverflowPosition = marker.Position;
                    }
                _overflows = positions;
            }
        }
        _filter = plan;
        _discardOldest = parameters.DiscardOldest;
        _scopeBudget ??= new UaConditionScopeBudget(options.MaximumFilteredRetainEntries);
        _maximumScopes = options.MaximumFilteredRetainEntriesPerItem;
        if (whereChanged) ReleaseScopes();
        if (discarded != 0)
        {
            MarkOverflow();
        }
        FilterResult = result;
        Definition = parameters.Filter with { Body = parameters.Filter.Body?.AsSpan().ToArray() };
    }

    /// <summary>
    /// 只对匹配事件入队，满载记录标准溢出事件，不用数据变化的 Overflow 品质位伪装事件丢失。
    /// </summary>
    internal bool Enqueue(UaEvent value)
    {
        var matches = _filter.Matches(value);
        if (value.TryGetConditionScope(out var key))
        {
            var tracked = _scopes?.Contains(key) ?? false;
            if (!matches || value.InstanceAccess is { CompletedRemoval: true })
            {
                if (tracked) { _scopes!.Remove(key); _scopeBudget!.TryReplace(1, 0); }
                if (!matches && tracked) { value = value.WithFilteredRetain(); matches = true; }
            }
            else if (!tracked)
            {
                if (ConditionScopes == _maximumScopes || !_scopeBudget!.TryReplace(0, 1))
                {
                    MarkOverflow();
                    return false;
                }
                (_scopes ??= new HashSet<UaConditionScopeKey>()).Add(key);
            }
        }
        if (!matches)
            return false;
        if (_count == _queue.Length)
        {
            MarkOverflow();
            if (!_discardOldest)
                return false;
            _queue[_head] = null;
            _head = (_head + 1) % _queue.Length;
            _count--;
            _readPosition = unchecked(_readPosition + 1);
        }
        _queue[(_head + _count) % _queue.Length] = value;
        _count++;
        return true;
    }

    /// <summary>先筛选完整条件集合再创建首尾标记，准备失败不改变普通队列或在途刷新。</summary>
    internal UaConditionRefresh PrepareRefresh(IReadOnlyList<UaEvent> retained, int maximumEvents)
    {
        if (_refresh != null) throw new UaException(UaStatusCodes.BadRefreshInProgress, "A condition refresh is already pending for this event item.");
        var events = new List<UaEvent> { RefreshMarker(UaNodeIds.RefreshStartEventType) };
        HashSet<UaConditionScopeKey>? scopes = null;
        foreach (var value in retained)
            if (_filter.Matches(value))
            {
                if (events.Count >= maximumEvents - 1) throw new UaException(UaStatusCodes.BadResourceUnavailable, "The condition refresh event budget has been reached.");
                events.Add(value);
                if (value.TryGetConditionScope(out var key))
                {
                    scopes ??= new HashSet<UaConditionScopeKey>();
                    if (!scopes.Contains(key) && scopes.Count == _maximumScopes)
                        throw new UaException(UaStatusCodes.BadResourceUnavailable, "The filtered retain item capacity has been reached.");
                    scopes.Add(key);
                }
            }
        events.Add(RefreshMarker(UaNodeIds.RefreshEndEventType));
        return new UaConditionRefresh(events.ToArray(), scopes);
    }

    /// <summary>管理器完成全部目标及全局预算检查后一起提交，不能只刷新同订阅中的一部分项。</summary>
    internal void BeginRefresh(UaConditionRefresh refresh, bool scopesReserved = false)
    {
        if (!scopesReserved && !_scopeBudget!.TryReplace(ConditionScopes, refresh.Scopes?.Count ?? 0))
            throw new UaException(UaStatusCodes.BadResourceUnavailable, "The server filtered retain capacity has been reached.");
        _scopes = refresh.Scopes;
        _refresh = refresh;
        _refreshIndex = 0;
        _refreshPosition = unchecked(_readPosition + (ulong)_count);
    }

    /// <summary>标记属于实际监控来源，使用普通事件选择计划但始终绕过where筛选。</summary>
    private UaEvent RefreshMarker(UaNodeId type) => new(type, _source, "ConditionRefresh", _clock.GetUtcNow().UtcDateTime,
        new UaLocalizedText(type == UaNodeIds.RefreshStartEventType ? "Condition refresh started." : "Condition refresh completed."), UaEvent.MinimumSeverity);

    /// <summary>未到开始边界时先输出旧普通事件，环溢出跨过边界后立即进入刷新。</summary>
    private bool RefreshDue => _refresh != null && (_refreshPosition == _readPosition || unchecked(_refreshPosition - _readPosition) > (ulong)_count);

    /// <summary>权限复查与出队共用同一顺序视图，不能遗漏独立刷新序列中的正文。</summary>
    private UaEvent Peek() => RefreshDue ? _refresh!.Events[_refreshIndex]
        : _overflowAtStart ?? (_overflows is { Count: > 0 } && _overflows.Peek().Position == _readPosition ? _overflows.Peek().Event : _queue[_head]!);

    /// <summary>
    /// 每段丢失只创建一个标准事件，保留原位置之前已接纳的事件，新接纳事件不会越过该标记。
    /// </summary>
    private void MarkOverflow()
    {
        _subscription?.RecordQueueOverflow(true);
        var position = unchecked(_readPosition + (uint)_count);
        if (_discardOldest && _overflowAtStart != null
            || !_discardOldest && _overflows is { Count: > 0 } && _lastOverflowPosition == position)
            return;
        var value = new UaEvent(UaNodeIds.EventQueueOverflowEventType, _source, "EventQueue", _clock.GetUtcNow().UtcDateTime,
            new UaLocalizedText("Event notifications were discarded because the queue is full."), UaEvent.MinimumSeverity);
        if (_discardOldest)
            _overflowAtStart = value;
        else
        {
            (_overflows ??= new Queue<UaEventOverflow>(_queue.Length + 1)).Enqueue(new UaEventOverflow(position, value));
            _lastOverflowPosition = position;
        }
    }

    /// <summary>
    /// 按丢失位置逐条交付，分批发布和新事件入队的交错也不能将溢出标记挪到后来的事件之后。
    /// </summary>
    internal EventFieldList Take(uint clientHandle, List<UaNotificationAccess>? access = null)
    {
        var value = Dequeue();
        if (access != null)
        {
            if (value.CaptureSource(_space) is { } source) access.Add(source);
            if (_space.TryGetNode(value.EventType, out var type)) access.Add(new UaNotificationAccess(type!, PermissionType.ReceiveEvents));
            if (value.InstanceAccess is { } instanceAccess) access.Add(instanceAccess);
            else if (!value.InstanceId.IsNull && _space.TryGetNode(value.InstanceId, out var instance)) access.Add(new UaNotificationAccess(instance!, PermissionType.ReceiveEvents));
        }
        return new EventFieldList { ClientHandle = clientHandle, EventFields = _filter.Select(value) };
    }

    /// <summary>
    /// 发送前移除当前不再允许的来源或事件类型，排队后撤权也不能泄漏已保存事件字段。
    /// </summary>
    internal void PruneUnauthorized(UaAuthorizationContext authorization)
    {
        while (HasNotifications)
        {
            var value = Peek();
            if (value.CheckSource(authorization, _space) == UaStatusCodes.Good
                && authorization.Check(value.EventType, PermissionType.ReceiveEvents) == UaStatusCodes.Good
                && value.CheckInstance(authorization, _space) == UaStatusCodes.Good) return;
            if (value.InstanceAccess is { } instance) DiscardConditionScopes(instance.Node);
            Dequeue();
        }
    }

    /// <summary>
    /// 正常交付与授权丢弃共用顺序消费，丢弃不会产生假的容量溢出标记。
    /// </summary>
    private UaEvent Dequeue()
    {
        UaEvent value;
        if (RefreshDue)
        {
            value = _refresh!.Events[_refreshIndex++];
            if (_refreshIndex == _refresh.Events.Length) { _refresh = null; _refreshIndex = 0; }
        }
        else if (_overflowAtStart != null)
        {
            value = _overflowAtStart;
            _overflowAtStart = null;
        }
        else if (_overflows is { Count: > 0 } && _overflows.Peek().Position == _readPosition)
        {
            value = _overflows.Dequeue().Event;
        }
        else if (_count != 0)
        {
            value = _queue[_head]!;
            _queue[_head] = null;
            _head = (_head + 1) % _queue.Length;
            _count--;
            _readPosition = unchecked(_readPosition + 1);
        }
        else
        {
            throw new InvalidOperationException("No event notification is available.");
        }
        return value;
    }

    /// <summary>
    /// 禁用时释放所有队列引用，重新启用不会补发禁用期间的瞬态事件。
    /// </summary>
    internal void Clear(bool preserveConditionScopes = false)
    {
        Array.Clear(_queue);
        _head = _count = 0;
        _overflowAtStart = null;
        _overflows?.Clear();
        _readPosition = _lastOverflowPosition = 0;
        _refresh = null;
        _refreshIndex = 0;
        _refreshPosition = 0;
        if (!preserveConditionScopes) ReleaseScopes();
    }

    /// <summary>换过滤器、撤权或实际退场归还共享预算，并释放全部原条件引用；单纯禁用监控模式保留范围。</summary>
    private void ReleaseScopes()
    {
        if (_scopes == null) return;
        _scopeBudget!.TryReplace(_scopes.Count, 0);
        _scopes = null;
    }

    /// <summary>条件退场或原实例撤权时归还其全部分支额度，不改变已排队正文及其原授权快照。</summary>
    internal void DiscardConditionScopes(UaNode condition)
    {
        if (_scopes == null) return;
        var removed = _scopes.RemoveWhere(scope => ReferenceEquals(scope.Condition, condition));
        if (removed != 0) _scopeBudget!.TryReplace(removed, 0);
        if (_scopes.Count == 0) _scopes = null;
    }

    /// <summary>修改时比较where的标准二进制结构，select-only变化不丢弃客户端最后已知范围；普通事件入队不执行此编解码。</summary>
    private static bool WhereChanged(UaExtensionObject previous, EventFilter current)
    {
        if (previous.EncodingId.IsNull) return false;
        var old = (EventFilter)UaMessageEncoding.DecodeExtension(previous)!;
        var before = UaMessageEncoding.EncodeExtension(old.WhereClause ?? new ContentFilter());
        var after = UaMessageEncoding.EncodeExtension(current.WhereClause ?? new ContentFilter());
        return !before.Body.AsSpan().SequenceEqual(after.Body);
    }

    /// <summary>
    /// 业务事件与每段丢失边界分别保存，重启后分批Publish仍保持溢出标记相对于已接纳事件的位置。
    /// </summary>
    internal void WriteCheckpoint(ref UaBinaryWriter writer)
    {
        writer.WriteUInt64(_readPosition);
        writer.WriteInt32(_count);
        for (var index = 0; index < _count; index++) _queue[(_head + index) % _queue.Length]!.WriteCheckpoint(ref writer);
        writer.WriteBoolean(_overflowAtStart != null);
        _overflowAtStart?.WriteCheckpoint(ref writer);
        writer.WriteInt32(_overflows?.Count ?? 0);
        if (_overflows != null)
            foreach (var marker in _overflows)
            {
                writer.WriteUInt64(marker.Position);
                marker.Event.WriteCheckpoint(ref writer);
            }
        writer.WriteBoolean(_refresh != null);
        if (_refresh != null)
        {
            writer.WriteInt32(_refreshIndex);
            writer.WriteUInt64(RefreshDue ? _readPosition : _refreshPosition);
            writer.WriteInt32(_refresh.Events.Length);
            foreach (var value in _refresh.Events) value.WriteCheckpoint(ref writer);
        }
        writer.WriteInt32(ConditionScopes);
        if (_scopes != null)
            foreach (var scope in _scopes) { writer.WriteNodeId(scope.Condition.NodeId); writer.WriteNodeId(scope.BranchId); }
    }

    /// <summary>
    /// 数量和无符号相对边界受当前容量约束，溢出事件必须属于实际来源，恢复过程不重新过滤或生成身份。
    /// </summary>
    internal void ReadCheckpoint(ref UaBinaryReader reader, int maximumRefreshEvents)
    {
        _readPosition = reader.ReadUInt64();
        _count = UaSubscriptionSnapshot.ReadCount(ref reader, _queue.Length);
        for (var index = 0; index < _count; index++) _queue[index] = UaEvent.ReadCheckpoint(ref reader, _space);
        if (reader.ReadBoolean())
        {
            _overflowAtStart = ReadOverflow(ref reader);
            if (!_discardOldest) throw UaSubscriptionSnapshot.Invalid();
        }
        var count = UaSubscriptionSnapshot.ReadCount(ref reader, _queue.Length + 1);
        if (_discardOldest && count != 0) throw UaSubscriptionSnapshot.Invalid();
        if (count != 0) _overflows = new Queue<UaEventOverflow>(count);
        ulong previous = 0;
        for (var index = 0; index < count; index++)
        {
            var position = reader.ReadUInt64();
            var relative = unchecked(position - _readPosition);
            if (relative > (uint)_count || index != 0 && relative <= previous) throw UaSubscriptionSnapshot.Invalid();
            var value = ReadOverflow(ref reader);
            _overflows!.Enqueue(new UaEventOverflow(position, value));
            _lastOverflowPosition = position;
            previous = relative;
        }
        if (reader.ReadBoolean())
        {
            var cursor = reader.ReadInt32();
            var position = reader.ReadUInt64();
            var events = new UaEvent[UaSubscriptionSnapshot.ReadCount(ref reader, maximumRefreshEvents)];
            if (events.Length < 2 || cursor < 0 || cursor >= events.Length) throw UaSubscriptionSnapshot.Invalid();
            for (var index = 0; index < events.Length; index++) events[index] = UaEvent.ReadCheckpoint(ref reader, _space);
            if (events[0].EventType != UaNodeIds.RefreshStartEventType || events[^1].EventType != UaNodeIds.RefreshEndEventType
                || events[0].SourceNode != _source || events[^1].SourceNode != _source) throw UaSubscriptionSnapshot.Invalid();
            for (var index = 1; index < events.Length - 1; index++)
                if (!_space.IsSubtypeOf(events[index].EventType, UaNodeIds.ConditionType)) throw UaSubscriptionSnapshot.Invalid();
            var relative = unchecked(position - _readPosition);
            if (relative > (ulong)_count) throw UaSubscriptionSnapshot.Invalid();
            _refresh = new UaConditionRefresh(events);
            _refreshIndex = cursor;
            _refreshPosition = position;
        }
        var scopeCount = UaSubscriptionSnapshot.ReadCount(ref reader, _maximumScopes);
        var scopes = scopeCount == 0 ? null : new HashSet<UaConditionScopeKey>();
        for (var index = 0; index < scopeCount; index++)
        {
            var id = reader.ReadNodeId();
            var branch = reader.ReadNodeId();
            if (!_space.TryGetNode(id, out var node) || !node!.ConditionFilteredRetain || node.IsDeleted
                || !scopes!.Add(new UaConditionScopeKey(node, branch))) throw UaSubscriptionSnapshot.Invalid();
        }
        if (!_scopeBudget!.TryReplace(ConditionScopes, scopeCount)) throw UaSubscriptionSnapshot.Invalid();
        _scopes = scopes;
    }

    /// <summary>
    /// 辅助溢出队列只能包含本监控来源的标准溢出类型，不能用普通事件伪造丢失边界。
    /// </summary>
    private UaEvent ReadOverflow(ref UaBinaryReader reader)
    {
        var value = UaEvent.ReadCheckpoint(ref reader, _space);
        if (value.EventType != UaNodeIds.EventQueueOverflowEventType || value.SourceNode != _source)
            throw UaSubscriptionSnapshot.Invalid();
        return value;
    }
}

/// <summary>
/// 溢出位置保存绝对事件边界，只有此前已接纳事件全部出队后才交付标记。
/// </summary>
internal readonly record struct UaEventOverflow(ulong Position, UaEvent Event);
