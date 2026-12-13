using System;
using System.Collections.Generic;

using TOpcUa.Protocol;

namespace TOpcUa;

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
    /// <summary>所有者显式选择条件刷新是否使用普通事件队列的容量与淘汰规则。</summary>
    private bool _refreshInEventQueue;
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

    /// <summary>本项被同步发布保留的游标；只有重入修改时才按需冻结原事件顺序。</summary>
    private UaEventPublicationCursor? _publication;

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
        FreezePublication();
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
        _refreshInEventQueue = options.UseEventQueueForConditionRefresh;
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
        return EnqueueAccepted(value);
    }

    /// <summary>已完成过滤及范围计数的事件统一按队列边界入队，刷新标记也使用相同溢出位置。</summary>
    private bool EnqueueAccepted(UaEvent value)
    {
        if (_count == _queue.Length)
        {
            MarkOverflow();
            if (!_discardOldest)
                return false;
        }
        FreezePublication();
        if (_count == _queue.Length)
        {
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
        FreezePublication();
        _scopes = refresh.Scopes;
        if (_refreshInEventQueue)
        {
            foreach (var value in refresh.Events) EnqueueAccepted(value!);
            return;
        }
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
    private UaEvent Peek() => RefreshDue ? _refresh!.Events[_refreshIndex]!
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
        FreezePublication();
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

    /// <summary>保存普通环、溢出和刷新各自的位置，原载荷在整个同步预览期间保持归属。</summary>
    internal UaEventPublicationCursor PreparePublication()
    {
        var cursor = CreatePublicationCursor();
        _publication = cursor;
        return cursor;
    }

    /// <summary>顺序遍历器本身不取得发布资格，供正式发布和重入前的冻结共用。</summary>
    private UaEventPublicationCursor CreatePublicationCursor()
    {
        var cursor = new UaEventPublicationCursor
        {
            Head = _head,
            Remaining = _count,
            Position = _readPosition,
            StartOverflow = _overflowAtStart,
            Refresh = _refresh,
            RefreshIndex = _refreshIndex,
            RefreshPosition = _refreshPosition
        };
        if (_overflows != null)
        {
            cursor.Overflows = _overflows.GetEnumerator();
            if (cursor.Overflows.MoveNext()) cursor.NextOverflow = cursor.Overflows.Current;
        }
        return cursor;
    }

    /// <summary>所有退出路径解除临时游标根，失败消息不会把冻结正文留到下一轮。</summary>
    internal void ReleasePublication() => _publication = null;

    /// <summary>同步回调第一次改队列前冻结原位置；后续入队仍立即执行正常容量与溢出规则。</summary>
    private void FreezePublication()
    {
        if (_publication is not { Snapshot: null } publication) return;
        var length = checked(_count + (_overflowAtStart == null ? 0 : 1) + (_overflows?.Count ?? 0));
        if (_refresh != null)
            for (var index = _refreshIndex; index < _refresh.Events.Length; index++)
                if (_refresh.Events[index] != null) length = checked(length + 1);
        var snapshot = new UaEventPublicationEntry[length];
        var cursor = CreatePublicationCursor();
        var offset = 0;
        while (cursor.HasNotifications)
        {
            var isRefresh = cursor.Refresh != null && (cursor.RefreshPosition == cursor.Position
                || unchecked(cursor.RefreshPosition - cursor.Position) > (ulong)cursor.Remaining);
            var kind = isRefresh ? UaEventPublicationEntry.Refresh
                : cursor.StartOverflow != null ? UaEventPublicationEntry.StartOverflow
                : cursor.NextOverflow is { } overflow && overflow.Position == cursor.Position
                    ? UaEventPublicationEntry.PositionedOverflow : UaEventPublicationEntry.Queued;
            var position = isRefresh ? (ulong)cursor.RefreshIndex : cursor.Position;
            snapshot[offset++] = new UaEventPublicationEntry(AdvancePublication(cursor), position, kind);
        }
        publication.SnapshotRefresh = _refresh;
        publication.Snapshot = snapshot;
    }

    /// <summary>只推进本轮游标，投影失败和后续批次编码失败均不移除原事件。</summary>
    internal EventFieldList Preview(UaEventPublicationCursor cursor, uint clientHandle, List<UaNotificationAccess> access)
    {
        var value = AdvancePublication(cursor);
        if (value.CaptureSource(_space) is { } source) access.Add(source);
        if (_space.TryGetNode(value.EventType, out var type)) access.Add(new UaNotificationAccess(type!, PermissionType.ReceiveEvents));
        if (value.InstanceAccess is { } instanceAccess) access.Add(instanceAccess);
        else if (!value.InstanceId.IsNull && _space.TryGetNode(value.InstanceId, out var instance))
            access.Add(new UaNotificationAccess(instance!, PermissionType.ReceiveEvents));
        return new EventFieldList { ClientHandle = clientHandle, EventFields = _filter.Select(value) };
    }

    /// <summary>跳过本轮不再授权的事件，实际槽位仍在编码成功提交时统一清理。</summary>
    internal int PrunePublication(UaEventPublicationCursor cursor, UaAuthorizationContext authorization, int consumed,
        ref List<int>? discarded)
    {
        var count = 0;
        while (cursor.HasNotifications)
        {
            var value = PeekPublication(cursor);
            if (value.CheckSource(authorization, _space) == UaStatusCodes.Good
                && authorization.Check(value.EventType, PermissionType.ReceiveEvents) == UaStatusCodes.Good
                && value.CheckInstance(authorization, _space) == UaStatusCodes.Good) break;
            if (value.InstanceAccess is { } instance) DiscardConditionScopes(instance.Node);
            (discarded ??= new List<int>()).Add(consumed + count);
            AdvancePublication(cursor);
            count++;
        }
        return count;
    }

    /// <summary>失败路径按原逻辑位置清除已拒绝事件，重新定位溢出与刷新边界，不消费仍授权的预览值。</summary>
    internal void DiscardPublication(List<int> discarded)
    {
        if (_publication is { Snapshot: not null } publication)
        {
            DiscardSnapshot(publication, 0, discarded);
            return;
        }
        List<int>? normal = null, overflows = null, refresh = null;
        var discardStart = false;
        var cursor = CreatePublicationCursor();
        var offset = 0;
        var ordinal = 0;
        var overflowIndex = 0;
        while (cursor.HasNotifications && offset < discarded.Count)
        {
            var isRefresh = cursor.Refresh != null && (cursor.RefreshPosition == cursor.Position
                || unchecked(cursor.RefreshPosition - cursor.Position) > (ulong)cursor.Remaining);
            var isStart = !isRefresh && cursor.StartOverflow != null;
            var isOverflow = !isRefresh && !isStart && cursor.NextOverflow is { } marker && marker.Position == cursor.Position;
            if (ordinal == discarded[offset])
            {
                if (isRefresh) (refresh ??= new List<int>()).Add(cursor.RefreshIndex);
                else if (isStart) discardStart = true;
                else if (isOverflow) (overflows ??= new List<int>()).Add(overflowIndex);
                else (normal ??= new List<int>()).Add(_count - cursor.Remaining);
                offset++;
            }
            if (isOverflow) overflowIndex++;
            AdvancePublication(cursor);
            ordinal++;
        }
        DiscardEntries(normal, overflows, refresh, discardStart);
    }

    /// <summary>重入后以原位置和引用匹配仍在队列中的目标，已淘汰条目不能消费新事件。</summary>
    private void DiscardSnapshot(UaEventPublicationCursor publication, int consumed, List<int>? discarded)
    {
        List<int>? normal = null, refresh = null, overflows = null;
        HashSet<UaEvent>? markers = null;
        var discardStart = false;
        var offset = 0;
        var snapshot = publication.Snapshot!;
        for (var index = 0; index < snapshot.Length && (index < consumed || offset < (discarded?.Count ?? 0)); index++)
        {
            var rejected = discarded != null && offset < discarded.Count && discarded[offset] == index;
            if (rejected) offset++;
            if (index >= consumed && !rejected) continue;
            var entry = snapshot[index];
            switch (entry.Kind)
            {
                case UaEventPublicationEntry.Queued:
                    var relative = unchecked(entry.Position - _readPosition);
                    if (!publication.QueueReset && relative < (ulong)_count
                        && ReferenceEquals(_queue[(_head + (int)relative) % _queue.Length], entry.Value))
                        (normal ??= new List<int>()).Add((int)relative);
                    break;
                case UaEventPublicationEntry.StartOverflow:
                case UaEventPublicationEntry.PositionedOverflow:
                    (markers ??= new HashSet<UaEvent>(ReferenceEqualityComparer.Instance)).Add(entry.Value);
                    break;
                case UaEventPublicationEntry.Refresh:
                    if (ReferenceEquals(_refresh, publication.SnapshotRefresh) && _refresh != null
                        && entry.Position >= (ulong)_refreshIndex && entry.Position < (ulong)_refresh.Events.Length
                        && ReferenceEquals(_refresh.Events[(int)entry.Position], entry.Value))
                        (refresh ??= new List<int>()).Add((int)entry.Position);
                    break;
            }
        }
        if (markers != null)
        {
            discardStart = _overflowAtStart != null && markers.Contains(_overflowAtStart);
            if (_overflows != null)
            {
                var index = 0;
                foreach (var marker in _overflows)
                {
                    if (markers.Contains(marker.Event)) (overflows ??= new List<int>()).Add(index);
                    index++;
                }
            }
        }
        DiscardEntries(normal, overflows, refresh, discardStart);
    }

    /// <summary>一次压缩已选中的原槽位，保留实时新增事件及其溢出、刷新相对位置。</summary>
    private void DiscardEntries(List<int>? normal, List<int>? overflows, List<int>? refresh, bool discardStart)
    {
        if (discardStart) _overflowAtStart = null;
        if (_overflows is { Count: > 0 } && (normal != null || overflows != null))
        {
            var remaining = new Queue<UaEventOverflow>(_overflows.Count - (overflows?.Count ?? 0));
            var index = 0;
            var removed = 0;
            foreach (var marker in _overflows)
            {
                if (overflows != null && removed < overflows.Count && index == overflows[removed]) removed++;
                else
                {
                    var position = CompactPublicationPosition(marker.Position, normal);
                    if (remaining.Count == 0 || _lastOverflowPosition != position)
                    {
                        remaining.Enqueue(new UaEventOverflow(position, marker.Event));
                        _lastOverflowPosition = position;
                    }
                }
                index++;
            }
            _overflows = remaining.Count == 0 ? null : remaining;
        }
        if (_refresh != null)
        {
            _refreshPosition = CompactPublicationPosition(_refreshPosition, normal);
            if (refresh != null)
            {
                var events = _refresh.Events;
                foreach (var index in refresh) events[index] = null;
                while (_refreshIndex < events.Length && events[_refreshIndex] == null) _refreshIndex++;
                if (_refreshIndex == events.Length) { _refresh = null; _refreshIndex = 0; }
            }
        }
        if (normal != null)
        {
            var remaining = 0;
            var removed = 0;
            for (var index = 0; index < _count; index++)
            {
                if (removed < normal.Count && index == normal[removed]) removed++;
                else _queue[(_head + remaining++) % _queue.Length] = _queue[(_head + index) % _queue.Length];
            }
            for (var index = remaining; index < _count; index++) _queue[(_head + index) % _queue.Length] = null;
            _count = remaining;
        }
    }

    /// <summary>事件环压缩后用保留项数量重新定位标记，已跨过的刷新边界保持立即可读。</summary>
    private ulong CompactPublicationPosition(ulong position, List<int>? removed)
    {
        var relative = unchecked(position - _readPosition);
        if (relative > (ulong)_count) return _readPosition;
        var count = 0;
        if (removed != null)
            while (count < removed.Count && (ulong)removed[count] < relative) count++;
        return unchecked(_readPosition + relative - (uint)count);
    }

    /// <summary>与推进游标共用事件顺序，刷新仍先于同位置的溢出标记。</summary>
    private UaEvent PeekPublication(UaEventPublicationCursor cursor)
        => cursor.Snapshot is { } entries ? entries[cursor.Consumed].Value
            : cursor.Refresh != null && (cursor.RefreshPosition == cursor.Position
            || unchecked(cursor.RefreshPosition - cursor.Position) > (ulong)cursor.Remaining)
            ? cursor.Refresh.Events[cursor.RefreshIndex]!
            : cursor.StartOverflow ?? (cursor.NextOverflow is { } overflow && overflow.Position == cursor.Position
                ? overflow.Event : _queue[cursor.Head]!);

    /// <summary>字段投影与授权剪枝使用同一临时游标，不修改普通环、溢出目录或刷新数组。</summary>
    private UaEvent AdvancePublication(UaEventPublicationCursor cursor)
    {
        if (cursor.Snapshot is { } entries) return entries[cursor.Consumed++].Value;
        UaEvent value;
        if (cursor.Refresh != null && (cursor.RefreshPosition == cursor.Position
            || unchecked(cursor.RefreshPosition - cursor.Position) > (ulong)cursor.Remaining))
        {
            value = cursor.Refresh.Events[cursor.RefreshIndex++]!;
            while (cursor.RefreshIndex < cursor.Refresh.Events.Length && cursor.Refresh.Events[cursor.RefreshIndex] == null)
                cursor.RefreshIndex++;
            if (cursor.RefreshIndex == cursor.Refresh.Events.Length) { cursor.Refresh = null; cursor.RefreshIndex = 0; }
        }
        else if (cursor.StartOverflow != null)
        {
            value = cursor.StartOverflow;
            cursor.StartOverflow = null;
        }
        else if (cursor.NextOverflow is { } overflow && overflow.Position == cursor.Position)
        {
            value = overflow.Event;
            cursor.NextOverflow = cursor.Overflows.MoveNext() ? cursor.Overflows.Current : null;
        }
        else
        {
            value = _queue[cursor.Head]!;
            cursor.Head = (cursor.Head + 1) % _queue.Length;
            cursor.Remaining--;
            cursor.Position = unchecked(cursor.Position + 1);
        }
        cursor.Consumed++;
        return value;
    }

    /// <summary>成功编码后清理原轮次选择；重入路径按身份匹配，其余路径沿原出队边界推进。</summary>
    internal void CommitPublication(int count)
    {
        if (_publication is { Snapshot: not null } publication) DiscardSnapshot(publication, count, null);
        else for (var index = 0; index < count; index++) Dequeue();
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
            value = _refresh!.Events[_refreshIndex++]!;
            while (_refreshIndex < _refresh.Events.Length && _refresh.Events[_refreshIndex] == null) _refreshIndex++;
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
        FreezePublication();
        if (_publication != null) _publication.QueueReset = true;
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
            foreach (var value in _refresh.Events)
            {
                writer.WriteBoolean(value != null);
                value?.WriteCheckpoint(ref writer);
            }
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
            var events = new UaEvent?[UaSubscriptionSnapshot.ReadCount(ref reader, maximumRefreshEvents)];
            if (events.Length < 2 || cursor < 0 || cursor >= events.Length) throw UaSubscriptionSnapshot.Invalid();
            for (var index = 0; index < events.Length; index++)
                if (reader.ReadBoolean()) events[index] = UaEvent.ReadCheckpoint(ref reader, _space);
            if (events[cursor] == null
                || events[0] is { } start && (start.EventType != UaNodeIds.RefreshStartEventType || start.SourceNode != _source)
                || events[^1] is { } end && (end.EventType != UaNodeIds.RefreshEndEventType || end.SourceNode != _source))
                throw UaSubscriptionSnapshot.Invalid();
            for (var index = 1; index < events.Length - 1; index++)
                if (events[index] is { } value && !_space.IsSubtypeOf(value.EventType, UaNodeIds.ConditionType))
                    throw UaSubscriptionSnapshot.Invalid();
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
