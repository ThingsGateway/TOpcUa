using System;
using System.Collections.Generic;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>表达式守卫仅编译基本运算符，操作数定位真实实例节点，不读取类型变量的默认值冒充运行状态。</summary>
internal sealed class UaStateMachineGuardPlan
{
    /// <summary>表达式及路径的安装预算固定，防止一次转换放大为无界图遍历。</summary>
    private const int MaximumElements = 256, MaximumOperands = 256, MaximumPath = 100, MaximumLikeSteps = 1_000_000;
    /// <summary>运算期间只借用原实例节点，模型变化后所属机器清除整个计划。</summary>
    private readonly UaAddressSpace _space;
    /// <summary>声明变量身份映射到本实例，显式AttributeOperand也遵循和简单路径相同的实例绑定。</summary>
    private readonly IReadOnlyDictionary<UaNodeId, UaNode> _bindings;
    /// <summary>操作数和中间值属于单个守卫，在机器协调锁内复用。</summary>
    private readonly UaMachineGuardElement[] _elements;
    /// <summary>根不可达的元素只校验结构，不触发变量读取或改变运行结果。</summary>
    private readonly bool[] _reachable;
    /// <summary>完整工作区只在编译时分配，转换结束清除借用值。</summary>
    private readonly UaVariant[] _values, _arguments;

    /// <summary>完整解码、签名和本机路径检查失败时不发布计划，也不推进机器。</summary>
    internal UaStateMachineGuardPlan(ContentFilter filter, UaAddressSpace space, UaNodeId machine, UaNodeId type,
        IReadOnlyDictionary<UaNodeId, UaNode> bindings)
    {
        _space = space;
        _bindings = bindings;
        var source = filter.Elements ?? Array.Empty<ContentFilterElement>();
        if (source.Length == 0 || source.Length > MaximumElements) throw Invalid("A guard expression requires a bounded nonempty filter.");
        _elements = new UaMachineGuardElement[source.Length];
        _values = new UaVariant[source.Length];
        _reachable = new bool[source.Length];
        var maximumArguments = 0;
        for (var index = 0; index < source.Length; index++)
        {
            var element = source[index] ?? throw Invalid("A guard filter element is missing.");
            var operands = element.FilterOperands ?? Array.Empty<UaExtensionObject>();
            var count = OperandCount(element.FilterOperator);
            if (count == 0) throw new UaException(UaStatusCodes.BadFilterOperatorInvalid, "A guard expression supports only basic filter operators.");
            if (operands.Length > MaximumOperands || (count > 0 ? operands.Length != count : operands.Length < 2))
                throw new UaException(UaStatusCodes.BadFilterOperandCountMismatch, "The guard filter operand count is invalid.");
            maximumArguments = Math.Max(maximumArguments, operands.Length);
            var compiled = new UaMachineGuardOperand[operands.Length];
            for (var operand = 0; operand < operands.Length; operand++)
                compiled[operand] = UaMessageEncoding.DecodeExtension(operands[operand]) switch
                {
                    LiteralOperand literal => new(UaValueOperations.Clone(literal.Value), null, 0, null, -1),
                    ElementOperand reference when reference.Index > index && reference.Index < source.Length => new(default, null, 0, null, (int)reference.Index),
                    SimpleAttributeOperand field => CompileSimple(field, machine, type),
                    AttributeOperand field => CompileAttribute(field, machine, type),
                    _ => throw Invalid("A guard operand or element reference is invalid.")
                };
            _elements[index] = new(element.FilterOperator, compiled);
        }
        _arguments = new UaVariant[maximumArguments];
        _reachable[0] = true;
        for (var index = 0; index < _elements.Length; index++)
            if (_reachable[index]) foreach (var operand in _elements[index].Operands)
                if (operand.Element >= 0) _reachable[operand.Element] = true;
    }

    /// <summary>简单路径以机器实例为起点，类型约束保留继承语义及完整限定名。</summary>
    private UaMachineGuardOperand CompileSimple(SimpleAttributeOperand field, UaNodeId machine, UaNodeId type)
    {
        if (!field.TypeDefinitionId.IsNull && !_space.IsSubtypeOf(type, field.TypeDefinitionId))
            throw Invalid("The guard operand type does not match the state machine.");
        var names = field.BrowsePath ?? Array.Empty<UaQualifiedName>();
        if (names.Length > MaximumPath) throw Invalid("The guard operand path is too deep.");
        var steps = new RelativePathElement[names.Length];
        for (var index = 0; index < steps.Length; index++)
            steps[index] = new RelativePathElement { ReferenceTypeId = UaNodeIds.HierarchicalReferences, IncludeSubtypes = true, TargetName = names[index] };
        return CompilePath(machine, steps, field.AttributeId, field.IndexRange);
    }

    /// <summary>属性操作数的类型起点映射到本机实例；显式外部变量仍须通过真实实例引用可达。</summary>
    private UaMachineGuardOperand CompileAttribute(AttributeOperand field, UaNodeId machine, UaNodeId type)
    {
        var bound = _bindings.TryGetValue(field.NodeId, out var instance);
        var start = bound ? instance!.NodeId : field.NodeId.IsNull || _space.IsSubtypeOf(type, field.NodeId) ? machine : field.NodeId;
        if (start != machine && !bound)
        {
            var reachable = false;
            foreach (var target in UaStateMachineGraph.References(_space, machine, UaNodeIds.References))
                if (target.NodeId == start) { reachable = true; break; }
            if (!reachable) throw Invalid("An external guard variable must be referenced by the state machine instance.");
        }
        return CompilePath(start, field.BrowsePath?.Elements ?? Array.Empty<RelativePathElement>(), field.AttributeId, field.IndexRange);
    }

    /// <summary>路径必须唯一且本地；歧义和远端目标不能选取第一个节点悄悄成功。</summary>
    private UaMachineGuardOperand CompilePath(UaNodeId start, RelativePathElement[] steps, uint attribute, string? range)
    {
        if (steps.Length > MaximumPath) throw Invalid("The guard operand path is too deep.");
        if (attribute is < UaAttributeIds.NodeId or > UaAttributeIds.AccessLevelEx)
            throw new UaException(UaStatusCodes.BadAttributeIdInvalid, "The guard operand attribute is invalid.");
        if (!string.IsNullOrEmpty(range) && attribute != UaAttributeIds.Value)
            throw new UaException(UaStatusCodes.BadIndexRangeInvalid, "Only a guard value may specify an index range.");
        var target = start;
        if (steps.Length != 0)
        {
            var translated = _space.Translate(new BrowsePath { StartingNode = start, RelativePath = new RelativePath { Elements = steps } });
            if (translated.StatusCode != UaStatusCodes.Good || translated.Targets is not { Length: 1 } targets
                || targets[0].RemainingPathIndex != uint.MaxValue || targets[0].TargetId.ServerIndex != 0 || targets[0].TargetId.NamespaceUri != null)
                throw Invalid("The guard operand path does not resolve to one local node.");
            target = targets[0].TargetId.NodeId;
        }
        if (!_space.TryGetNode(target, out var node)) throw Invalid("The guard operand node does not exist.");
        if (attribute == UaAttributeIds.Value ? node!.NodeClass is not (NodeClass.Variable or NodeClass.VariableType)
            : node!.Read(attribute).StatusCode == UaStatusCodes.BadAttributeIdInvalid)
            throw new UaException(UaStatusCodes.BadAttributeIdInvalid, "The guard operand node does not expose the selected attribute.");
        return new(default, node, attribute, UaNumericRange.Parse(range), -1);
    }

    /// <summary>只有Boolean true满足守卫；坏品质、空值和类型转换失败均不能放行。</summary>
    internal bool Evaluate()
    {
        try
        {
            var likeBudget = MaximumLikeSteps;
            var conversionBudget = UaEncodingLimits.Default.MaxArrayLength;
            for (var index = _elements.Length - 1; index >= 0; index--)
            {
                if (!_reachable[index]) continue;
                var element = _elements[index];
                for (var operand = 0; operand < element.Operands.Length; operand++)
                {
                    var source = element.Operands[operand];
                    _arguments[operand] = source.Element >= 0 ? _values[source.Element] : source.Node == null ? source.Literal
                        : source.Node.Read(source.Attribute, source.Range) is { StatusCode: UaStatusCodes.Good, Value: { } value } ? value : default;
                }
                _values[index] = UaFilterOperations.Evaluate(element.Operator, _arguments.AsSpan(0, element.Operands.Length), null, _space, null,
                    ref likeBudget, ref conversionBudget);
            }
            return _values[0] is { Type: UaBuiltInType.Boolean, IsArray: false } && _values[0].GetBoolean();
        }
        finally { Array.Clear(_values); Array.Clear(_arguments); }
    }

    /// <summary>高级图运算及事件OfType不属于表达式守卫允许的基本运算符。</summary>
    private static int OperandCount(FilterOperator operation) => operation switch
    {
        FilterOperator.IsNull or FilterOperator.Not => 1,
        FilterOperator.Equals or FilterOperator.GreaterThan or FilterOperator.LessThan or FilterOperator.GreaterThanOrEqual
            or FilterOperator.LessThanOrEqual or FilterOperator.Like or FilterOperator.And or FilterOperator.Or
            or FilterOperator.Cast or FilterOperator.BitwiseAnd or FilterOperator.BitwiseOr => 2,
        FilterOperator.Between => 3,
        FilterOperator.InList => -1,
        _ => 0
    };

    /// <summary>表达式错误使用过滤器状态，不能将损坏配置解释为正常false而隐藏问题。</summary>
    private static UaException Invalid(string message) => new(UaStatusCodes.BadFilterOperandInvalid, message);
}

/// <summary>单个基本运算元素保存已验证的操作数，没有运行期间的反射或递归解码。</summary>
internal readonly record struct UaMachineGuardElement(FilterOperator Operator, UaMachineGuardOperand[] Operands);

/// <summary>操作数只承载独占常量、真实节点或后继元素之一，索引范围在编译时固定。</summary>
internal readonly record struct UaMachineGuardOperand(UaVariant Literal, UaNode? Node, uint Attribute, UaNumericRange? Range, int Element);
