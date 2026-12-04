using System;
using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>有限状态机的当前状态和最近已声明转换；无活动状态或尚无转换时保留明确的不可用资格。</summary>
internal struct UaConditionMachineValue
{
    /// <summary>两种标准告警状态机的目录只物化一次，不在每次报告中枚举并建立数组。</summary>
    private static readonly Dictionary<UaNodeId, (UaNodeId[] States, UaNodeId[] Transitions)> Catalogs = CreateCatalogs();
    /// <summary>当前活动状态的静态声明；非活动限值机没有状态。</summary>
    private UaConditionState? _current;
    /// <summary>最近实际走过的已声明转换，进入非活动状态不伪造不存在的转换节点。</summary>
    private UaConditionTransition? _last;
    /// <summary>最近已声明转换的UTC时刻，不随注释、重复输入或报告更新。</summary>
    private DateTime _transitionTime;

    /// <summary>根据生成的完整图匹配边，不以数字相减推导标准编号。</summary>
    internal void Observe(UaNodeId owner, UaNodeId state, DateTime now)
    {
        var previous = _current?.Id ?? default;
        if (previous == state) return;
        foreach (var transition in UaConditionGraphs.Transitions)
            if (transition.Owner == owner && transition.From == previous && transition.To == state)
            {
                _last = transition;
                _transitionTime = now;
                break;
            }
        _current = null;
        foreach (var candidate in UaConditionGraphs.States)
            if (candidate.Owner == owner && candidate.Id == state) { _current = candidate; break; }
    }

    /// <summary>当前状态及最近转换的不可用状态应用到实际读取，不把空编号当作成功状态。</summary>
    internal bool IsAvailable(ReadOnlySpan<char> path) => path.StartsWith("CurrentState", StringComparison.Ordinal)
        ? _current.HasValue : !path.StartsWith("LastTransition", StringComparison.Ordinal) || _last.HasValue;

    /// <summary>元数据直接来自编译期声明，限定名、编号及转换时间与实际图中节点一致。</summary>
    internal UaVariant Read(UaNodeId owner, ReadOnlySpan<char> path)
    {
        if (path.SequenceEqual("AvailableStates")) return new UaVariant(UaBuiltInType.NodeId, Catalogs[owner].States, true);
        if (path.SequenceEqual("AvailableTransitions")) return new UaVariant(UaBuiltInType.NodeId, Catalogs[owner].Transitions, true);
        var current = path.StartsWith("CurrentState", StringComparison.Ordinal);
        var name = current ? _current?.Name : _last?.Name;
        var id = current ? _current?.Id ?? default : _last?.Id ?? default;
        var number = current ? _current?.Number ?? 0 : _last?.Number ?? 0;
        var slash = path.IndexOf('/');
        var property = slash < 0 ? ReadOnlySpan<char>.Empty : path[(slash + 1)..];
        if (property.SequenceEqual("Id")) return new UaVariant(UaBuiltInType.NodeId, id);
        if (property.SequenceEqual("Name")) return new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(0, name));
        if (property.SequenceEqual("Number")) return UaVariant.FromUInt32(number);
        if (property.SequenceEqual("TransitionTime") || property.SequenceEqual("EffectiveTransitionTime")) return UaVariant.FromDateTime(_transitionTime);
        return new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText(name));
    }

    /// <summary>按真实图的拥有类型固定全部状态与转换数组，静态目录不借用宿主可变数据。</summary>
    private static Dictionary<UaNodeId, (UaNodeId[] States, UaNodeId[] Transitions)> CreateCatalogs()
    {
        var result = new Dictionary<UaNodeId, (UaNodeId[], UaNodeId[])>();
        foreach (var owner in new[] { UaNodeIds.ShelvedStateMachineType, UaNodeIds.ExclusiveLimitStateMachineType })
        {
            var states = new List<UaNodeId>();
            var transitions = new List<UaNodeId>();
            foreach (var state in UaConditionGraphs.States) if (state.Owner == owner) states.Add(state.Id);
            foreach (var transition in UaConditionGraphs.Transitions) if (transition.Owner == owner) transitions.Add(transition.Id);
            result.Add(owner, (states.ToArray(), transitions.ToArray()));
        }
        return result;
    }
}
