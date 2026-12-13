using System;
using System.Collections.Generic;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>有界客户端条件目录，刷新在End时原子替换对应事件项，未完成或丢失的刷新保留原可见快照。</summary>
public sealed class UaConditionCache
{
    /// <summary>所有缓存、预算及刷新代次共用短锁，不在其中执行网络请求或用户回调。</summary>
    private readonly object _gate = new();
    /// <summary>订阅和客户端句柄共同限定刷新目标，两个会话应分别使用独立缓存实例。</summary>
    private readonly Dictionary<(uint Subscription, uint Handle), UaConditionCacheTarget> _targets = new();
    /// <summary>空事件项与实际保留事件分别受限，刷新候选也计入真实存活项预算。</summary>
    private readonly int _maximumTargets, _maximumEntries;
    /// <summary>包括原快照和在途刷新候选的当前总项数，不提前归还仍被持有的正文。</summary>
    private int _entries;

    /// <summary>固定容量而不创建隐藏订阅或第二个Publish读取器，实际调用由宿主拥有。</summary>
    public UaConditionCache(int maximumEntries = 65536, int maximumTargets = 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumEntries, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumTargets, 1);
        _maximumEntries = maximumEntries;
        _maximumTargets = maximumTargets;
    }

    /// <summary>生成固定列并选择全部条件、刷新和溢出事件；调用者应保留这些子句的完整顺序。</summary>
    public static EventFilter CreateFilter()
    {
        var types = new[] { UaNodeIds.ConditionType, UaNodeIds.RefreshStartEventType, UaNodeIds.RefreshEndEventType,
            UaNodeIds.RefreshRequiredEventType, UaNodeIds.EventQueueOverflowEventType };
        var elements = new ContentFilterElement[types.Length * 2 - 1];
        for (var index = 0; index < types.Length - 1; index++)
            elements[index] = new ContentFilterElement
            {
                FilterOperator = FilterOperator.Or,
                FilterOperands = new[]
            {
                UaMessageEncoding.EncodeExtension(new ElementOperand { Index = (uint)(types.Length - 1 + index) }),
                UaMessageEncoding.EncodeExtension(new ElementOperand { Index = (uint)(index == types.Length - 2 ? elements.Length - 1 : index + 1) })
            }
            };
        for (var index = 0; index < types.Length; index++)
            elements[types.Length - 1 + index] = new ContentFilterElement
            {
                FilterOperator = FilterOperator.OfType,
                FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new UaVariant(UaBuiltInType.NodeId, types[index]) }) }
            };
        return new EventFilter { SelectClauses = UaConditionEventLayout.CreateClauses(), WhereClause = new ContentFilter { Elements = elements } };
    }

    /// <summary>逐事件验证再提交；返回可见快照是否变化，标记和在途刷新正文不会提前替换旧快照。</summary>
    public bool Apply(uint subscriptionId, EventFieldList notification)
    {
        ArgumentOutOfRangeException.ThrowIfZero(subscriptionId);
        if (notification.EventFields is not { } fields || fields.Length != UaConditionEventLayout.Count) throw Invalid();
        if (UaConditionEvent.Scalar(fields, UaConditionEventLayout.EventType, UaBuiltInType.NodeId).Value is not UaNodeId type || type.IsNull) throw Invalid();
        var control = type == UaNodeIds.RefreshStartEventType || type == UaNodeIds.RefreshEndEventType
            || type == UaNodeIds.RefreshRequiredEventType || type == UaNodeIds.EventQueueOverflowEventType;
        var value = control ? null : UaConditionEvent.Decode(notification);
        lock (_gate)
        {
            var key = (subscriptionId, notification.ClientHandle);
            if (!_targets.TryGetValue(key, out var target))
            {
                if (_targets.Count == _maximumTargets) throw Capacity();
                _targets.Add(key, target = new UaConditionCacheTarget());
            }
            if (type == UaNodeIds.RefreshStartEventType)
            {
                if (target.Pending != null) throw new UaException(UaStatusCodes.BadRefreshInProgress, "A condition refresh is already in progress for this event item.");
                target.Pending = new();
                target.Failed = false;
                return false;
            }
            if (type == UaNodeIds.RefreshEndEventType)
            {
                if (target.Pending == null) throw new UaException(UaStatusCodes.BadInvalidState, "A condition refresh ended without a matching start marker.");
                if (target.Failed) { Abort(target); return false; }
                _entries -= target.Current.Count;
                target.Current = target.Pending;
                target.Pending = null;
                target.RequiresRefresh = false;
                return true;
            }
            if (control)
            {
                target.RequiresRefresh = true;
                target.Failed = true;
                return false;
            }
            var destination = target.Pending ?? target.Current;
            var identity = (value!.ConditionId, value.BranchId);
            if (!value.Retain)
            {
                if (!destination.Remove(identity)) return false;
                _entries--;
                return target.Pending == null;
            }
            if (destination.TryGetValue(identity, out var previous))
            {
                if (value.EventId.Span.SequenceEqual(previous.EventId.Span)) return false;
            }
            else if (_entries == _maximumEntries)
            {
                target.RequiresRefresh = true;
                target.Failed = true;
                throw Capacity();
            }
            else _entries++;
            destination[identity] = value;
            return target.Pending == null;
        }
    }

    /// <summary>只复制可见快照引用；快照及其EventId由缓存独占，调用方不能修改服务端原始数组。</summary>
    public UaConditionEvent[] GetSnapshot(uint subscriptionId, uint clientHandle)
    {
        lock (_gate)
        {
            if (!_targets.TryGetValue((subscriptionId, clientHandle), out var target)) return Array.Empty<UaConditionEvent>();
            var result = new UaConditionEvent[target.Current.Count];
            target.Current.Values.CopyTo(result, 0);
            return result;
        }
    }

    /// <summary>新目标或任何丢失通知都要求显式刷新，成功的完整End才恢复可信资格。</summary>
    public bool RequiresRefresh(uint subscriptionId, uint clientHandle)
    {
        lock (_gate) return !_targets.TryGetValue((subscriptionId, clientHandle), out var target) || target.RequiresRefresh;
    }

    /// <summary>连接或序号缺口中止整个订阅的在途刷新，但保留最后完整可见状态供业务标记为陈旧。</summary>
    public void Invalidate(uint subscriptionId)
    {
        lock (_gate)
            foreach (var pair in _targets)
                if (pair.Key.Subscription == subscriptionId) { Abort(pair.Value); pair.Value.RequiresRefresh = true; }
    }

    /// <summary>删除监控项后显式释放其全部快照和候选预算，不让旧句柄污染同编号新订阅。</summary>
    public void Forget(uint subscriptionId, uint clientHandle)
    {
        lock (_gate)
            if (_targets.Remove((subscriptionId, clientHandle), out var target))
                _entries -= target.Current.Count + (target.Pending?.Count ?? 0);
    }

    /// <summary>丢失批次仅释放未提交候选，先前的完整目录不被部分刷新覆盖。</summary>
    private void Abort(UaConditionCacheTarget target)
    {
        _entries -= target.Pending?.Count ?? 0;
        target.Pending = null;
        target.Failed = true;
    }

    /// <summary>容量失败不淘汰仍保留的条件，宿主可扩大显式预算或释放目标后重新刷新。</summary>
    private static UaException Capacity() => new(UaStatusCodes.BadResourceUnavailable, "The condition cache capacity has been reached.");
    /// <summary>形状损坏不会被解释为Retain=false或刷新结束。</summary>
    private static UaException Invalid() => new(UaStatusCodes.BadDecodingError, "The condition notification does not match the generated event layout.");
}

/// <summary>单一事件项的完整可见目录和未提交刷新候选，所有访问由所属缓存锁保护。</summary>
internal sealed class UaConditionCacheTarget
{
    /// <summary>仅由完整刷新或正常实时事件更新的可见目录。</summary>
    internal Dictionary<(UaNodeId Condition, UaNodeId Branch), UaConditionEvent> Current = new();
    /// <summary>Start至End之间独立构建，不提前替换Current。</summary>
    internal Dictionary<(UaNodeId Condition, UaNodeId Branch), UaConditionEvent>? Pending;
    /// <summary>未做初始刷新前目录不能被认为完整。</summary>
    internal bool RequiresRefresh = true;
    /// <summary>刷新期间收到溢出或Required标记时，该批次不允许提交。</summary>
    internal bool Failed;
}
