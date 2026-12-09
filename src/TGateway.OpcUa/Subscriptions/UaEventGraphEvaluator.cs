using System;
using System.Collections.Generic;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 事件实例的视图、关系链和相对属性目标；工作区只由所属过滤计划在订阅管理器锁内复用。
/// </summary>
internal sealed class UaEventGraphEvaluator
{
    /// <summary>
    /// 读取其他元素或操作数时仍使用原事件快照，链式中间节点只改变关系遍历的起点。
    /// </summary>
    private readonly UaEventFilterPlan _plan;
    /// <summary>
    /// 当前服务器的地址空间与引用类型父链。
    /// </summary>
    private readonly UaAddressSpace _space;
    /// <summary>
    /// 单跳目标和本次关系结果分开保存，链式遍历不借用上次调用的列表内容。
    /// </summary>
    private readonly List<UaNodeId> _neighbors = new(), _matches = new();
    /// <summary>
    /// 精确跳数按节点与深度去重，任意跳数则将深度归零，循环图不会无限扩展。
    /// </summary>
    private readonly Queue<(UaNodeId Node, int Depth)> _pending = new();
    /// <summary>
    /// 队列与去重目录共用同一访问身份。
    /// </summary>
    private readonly HashSet<(UaNodeId Node, int Depth)> _visited = new();
    /// <summary>
    /// 关系链用显式栈展开元素与中间节点，避免递归调用和重复组合。
    /// </summary>
    private readonly Stack<(int Element, UaNodeId Node)> _relations = new();
    /// <summary>
    /// 不同路径到达同一过滤元素及同一中间节点时只求值一次。
    /// </summary>
    private readonly HashSet<(int Element, UaNodeId Node)> _relationVisited = new();
    /// <summary>
    /// 相对属性路径逐层保留全部限定目标，不按邻接表碰巧的首项决定属性值。
    /// </summary>
    private HashSet<UaNodeId> _path = new(), _nextPath = new();
    /// <summary>仅外部历史读取启用常驻预算，既有订阅仍由原图访问次数限制。</summary>
    private long _maximumRetainedBytes = long.MaxValue;

    /// <summary>
    /// 只由包含高级目标的计划创建，不独立注册定时器或持有事件实例。
    /// </summary>
    internal UaEventGraphEvaluator(UaEventFilterPlan plan, UaAddressSpace space)
    {
        _plan = plan;
        _space = space;
    }

    /// <summary>计入当前容器容量，即使已清空节点引用也不能把复用工作区记成零。</summary>
    internal long RetainedBytes => 1024L
        + (long)(_neighbors.Capacity + _matches.Capacity + _path.EnsureCapacity(0) + _nextPath.EnsureCapacity(0)) * 32
        + (long)(_pending.EnsureCapacity(0) + _relations.EnsureCapacity(0)) * 40
        + (long)(_visited.EnsureCapacity(0) + _relationVisited.EnsureCapacity(0)) * 48;

    /// <summary>创建历史游标时预留工作区上限，后续容量增长仍受同一上限检查。</summary>
    internal void LimitRetainedBytes(long maximumBytes)
    {
        _maximumRetainedBytes = maximumBytes;
        CheckRetainedBytes();
    }

    /// <summary>每次图容量增长后立即拒绝超额，失败上层会释放整个历史计划。</summary>
    private void CheckRetainedBytes()
    {
        if (_maximumRetainedBytes != long.MaxValue && RetainedBytes > _maximumRetainedBytes)
            throw new UaException(UaStatusCodes.BadNoContinuationPoints, "The event graph workspace exceeds its retained-byte budget.");
    }

    /// <summary>
    /// 视图成员为事件实例；瞬态事件没有地址空间实例时不猜测为 SourceNode。
    /// </summary>
    internal UaVariant InView(UaVariant operand, UaEvent value, ref int budget)
    {
        if (!Node(operand, out var view) || value.InstanceId.IsNull
            || !_space.TryGetNode(view, out var node) || node!.NodeClass != NodeClass.View)
            return UaVariant.FromBoolean(false);
        try
        {
            Walk(view, value.InstanceId, UaNodeIds.HierarchicalReferences, 0, true, false, true, ref budget);
            return UaVariant.FromBoolean(_matches.Count != 0);
        }
        finally
        {
            ClearWalk();
        }
    }

    /// <summary>
    /// 六操作数关系支持可空默认值和后继 RelatedTo 链；零跳数为任意正长度，正数为精确长度。
    /// </summary>
    internal UaVariant RelatedTo(int root, UaEvent value, ref int budget)
    {
        if (value.InstanceId.IsNull)
            return UaVariant.FromBoolean(false);
        _relations.Push((root, value.InstanceId));
        try
        {
            CheckRetainedBytes();
            while (_relations.TryPop(out var state))
            {
                if (!_relationVisited.Add(state))
                    continue;
                CheckRetainedBytes();
                if (--budget < 0)
                    throw new UaException(UaStatusCodes.BadQueryTooComplex, "The event filter relation work limit was exceeded.");
                var operands = _plan.Element(state.Element).Operands;
                if (!Node(_plan.Read(operands[0], value, ref budget), out var sourceType)
                    || !Node(_plan.Read(operands[2], value, ref budget), out var reference))
                    continue;
                var hopsValue = _plan.Read(operands[3], value, ref budget);
                var typesValue = _plan.Read(operands[4], value, ref budget);
                var referencesValue = _plan.Read(operands[5], value, ref budget);
                if (hopsValue.IsArray || typesValue.IsArray || referencesValue.IsArray)
                    continue;
                var hops = hopsValue.Type == UaBuiltInType.Null ? UaVariant.FromInt32(1)
                    : UaFilterConversions.ConvertValue(hopsValue, UaBuiltInType.Int32);
                var types = typesValue.Type == UaBuiltInType.Null ? UaVariant.FromBoolean(true)
                    : UaFilterConversions.ConvertValue(typesValue, UaBuiltInType.Boolean);
                var references = referencesValue.Type == UaBuiltInType.Null ? UaVariant.FromBoolean(true)
                    : UaFilterConversions.ConvertValue(referencesValue, UaBuiltInType.Boolean);
                if (hops.Type != UaBuiltInType.Int32 || hops.GetInt32() < 0 || types.Type != UaBuiltInType.Boolean
                    || references.Type != UaBuiltInType.Boolean || !HasType(state.Node, sourceType, types.GetBoolean()))
                    continue;
                var chain = operands[1].Element;
                var chained = chain >= 0 && _plan.Element(chain).Operation == FilterOperator.RelatedTo;
                var targetOperand = chained ? _plan.Element(chain).Operands[0] : operands[1];
                if (!Node(_plan.Read(targetOperand, value, ref budget), out var targetType))
                    continue;
                Walk(state.Node, targetType, reference, hops.GetInt32(), references.GetBoolean(), types.GetBoolean(), false, ref budget);
                if (!chained && _matches.Count != 0)
                    return UaVariant.FromBoolean(true);
                if (chained)
                    foreach (var node in _matches)
                    {
                        _relations.Push((chain, node));
                        CheckRetainedBytes();
                    }
            }
            return UaVariant.FromBoolean(false);
        }
        finally
        {
            _relations.Clear();
            _relationVisited.Clear();
            ClearWalk();
        }
    }

    /// <summary>
    /// 属性起点为明确节点，或与事件实例类型相符的类型上下文；没有实例或多目标歧义时返回空值。
    /// </summary>
    internal UaVariant ReadAttribute(UaEventOperand operand, UaEvent value, ref int budget)
    {
        var start = operand.Start;
        if (start.IsNull)
            start = value.InstanceId;
        else if (_space.TryGetNode(start, out var context) && context!.NodeClass is NodeClass.ObjectType or NodeClass.VariableType)
            start = HasType(value.InstanceId, start, true) ? value.InstanceId : default;
        if (start.IsNull || !_space.TryGetNode(start, out _))
            return default;
        _path.Add(start);
        try
        {
            CheckRetainedBytes();
            foreach (var step in operand.Path!)
            {
                foreach (var source in _path)
                {
                    _neighbors.Clear();
                    _space.CollectFilterTargets(source, step.ReferenceType, step.Inverse, step.IncludeSubtypes,
                        string.IsNullOrEmpty(step.Name.Name) ? null : step.Name, _neighbors, ref budget);
                    CheckRetainedBytes();
                    foreach (var target in _neighbors)
                    {
                        _nextPath.Add(target);
                        CheckRetainedBytes();
                    }
                }
                (_path, _nextPath) = (_nextPath, _path);
                _nextPath.Clear();
                if (_path.Count == 0)
                    return default;
            }
            if (_path.Count != 1)
                return default;
            foreach (var target in _path)
            {
                if (!_space.TryGetNode(target, out var node))
                    return default;
                var result = node!.Read(operand.Attribute, operand.Range);
                return (result.StatusCode & UaStatusCodeMasks.BadSeverity) == 0 ? result.Value ?? default : default;
            }
            return default;
        }
        finally
        {
            _path.Clear();
            _nextPath.Clear();
            _neighbors.Clear();
        }
    }

    /// <summary>
    /// 广度优先只访问前向选定引用；精确跳数允许不同深度的同一节点，任意跳数合并循环。
    /// </summary>
    private void Walk(UaNodeId source, UaNodeId target, UaNodeId reference, int hops, bool referenceSubtypes,
        bool typeSubtypes, bool targetIsNode, ref int budget)
    {
        ClearWalk();
        _pending.Enqueue((source, 0));
        _visited.Add((source, 0));
        CheckRetainedBytes();
        while (_pending.TryDequeue(out var current))
        {
            _neighbors.Clear();
            _space.CollectFilterTargets(current.Node, reference, false, referenceSubtypes, null, _neighbors, ref budget);
            CheckRetainedBytes();
            var depth = current.Depth + 1;
            foreach (var candidate in _neighbors)
            {
                var terminal = hops == 0 || depth == hops;
                if (terminal && (targetIsNode ? candidate == target : HasType(candidate, target, typeSubtypes)))
                {
                    _matches.Add(candidate);
                    CheckRetainedBytes();
                    if (targetIsNode)
                        return;
                }
                if ((hops == 0 || depth < hops) && _visited.Add((candidate, hops == 0 ? 0 : depth)))
                {
                    _pending.Enqueue((candidate, depth));
                    CheckRetainedBytes();
                }
            }
        }
    }

    /// <summary>
    /// 关系的类型操作数必须指向对象或变量类型，不能用显示名或某个实例身份冒充类型。
    /// </summary>
    private bool HasType(UaNodeId instance, UaNodeId expected, bool subtypes)
    {
        return _space.TryGetNode(instance, out var node) && !node!.TypeDefinition.IsNull
            && _space.TryGetNode(expected, out var type) && type!.NodeClass is NodeClass.ObjectType or NodeClass.VariableType
            && (subtypes ? _space.IsSubtypeOf(node.TypeDefinition, expected) : node.TypeDefinition == expected);
    }

    /// <summary>
    /// 只接纳非空标量 NodeId，不将字符串或数组隐式解释成图身份。
    /// </summary>
    private static bool Node(UaVariant value, out UaNodeId node)
    {
        node = value is { Type: UaBuiltInType.NodeId, IsArray: false } && value.Value is UaNodeId identity ? identity : default;
        return !node.IsNull;
    }

    /// <summary>
    /// 每次结束释放所有节点引用，保留容量供后继过滤复用；不持有已删除节点对象。
    /// </summary>
    private void ClearWalk()
    {
        _pending.Clear();
        _visited.Clear();
        _neighbors.Clear();
        _matches.Clear();
    }
}
