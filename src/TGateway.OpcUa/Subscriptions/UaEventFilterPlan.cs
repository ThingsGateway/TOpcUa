using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 将源生成的事件过滤模型编译为固定操作数与逆序求值计划，采样期间不解码、不反射、不递归展开过滤图。
/// </summary>
internal sealed class UaEventFilterPlan
{
    /// <summary>
    /// 元素、操作数与选择字段分别限制，避免宽图或重复引用放大事件报告成本。
    /// </summary>
    internal const int MaximumElements = 256;
    /// <summary>每个过滤元素的操作数及限定路径深度分别限制，不能通过单个元素绕过总模型预算。</summary>
    private const int MaximumOperands = 256, MaximumPathDepth = 100;
    /// <summary>
    /// 所有 LIKE 元素共同消耗一次事件过滤的工作预算，不能通过拼接多个模式绕过限制。
    /// </summary>
    private const int MaximumLikeSteps = 1000000;
    /// <summary>节点文本身份在UaNodeId中的形式编号。</summary>
    private const byte StringIdentifierKind = 1;
    /// <summary>
    /// 所有高级目标共用一次过滤的图访问预算，链式关系不能按元素重新取得完整预算。
    /// </summary>
    private const int MaximumGraphSteps = 100000;
    /// <summary>
    /// 类型检查始终针对当前服务器的模型。
    /// </summary>
    private readonly UaAddressSpace _space;
    /// <summary>
    /// 选择字段在创建时固定路径键及范围，坏字段保留原位置并输出空 Variant。
    /// </summary>
    private readonly UaEventOperand[] _select;
    /// <summary>
    /// 每个元素只求值一次，所有引用只能指向后继元素。
    /// </summary>
    private readonly UaEventFilterElement[] _elements;
    /// <summary>
    /// 只有根条件可达的元素参与运行时求值，未引用的尾部元素仍参与创建时的合法性检查。
    /// </summary>
    private readonly bool[] _reachable;
    /// <summary>
    /// 由监控项独占且在管理器锁内复用的工作区，不按事件分配条件临时数组。
    /// </summary>
    private readonly UaVariant[] _values, _arguments;
    /// <summary>
    /// 只有实际使用高级目标的计划拥有遍历工作区，普通数据和简单事件过滤不分配图状态。
    /// </summary>
    private readonly UaEventGraphEvaluator? _graph;

    /// <summary>
    /// 服务返回的逐选择子句和逐条件元素结果。
    /// </summary>
    internal EventFilterResult Result { get; }
    /// <summary>
    /// 部分选择失败仍可成功；没有有效选择或任何条件错误时整项失败。
    /// </summary>
    internal uint Status { get; }

    /// <summary>
    /// 已编译选择子句的固定数量，供同步编码者建立一行独占工作区。
    /// </summary>
    internal int SelectedFieldCount => _select.Length;

    /// <summary>高级图操作会随实际模型增长工作区，历史游标为它保留独立的有限额度。</summary>
    internal bool HasGraphWorkspace => _graph != null;

    /// <summary>计划本体和已取得的图容量；服务器地址空间由宿主持有，不能重复算成游标的独占模型。</summary>
    internal long RetainedBytes => checked(CalculateRetainedBytes() + (_graph?.RetainedBytes ?? 0));

    /// <summary>外部历史游标把已保留的限额传给图工作区，普通订阅继续使用原有遍历预算。</summary>
    internal void LimitRetainedBytes(long maximumBytes)
    {
        var fixedBytes = CalculateRetainedBytes();
        if (maximumBytes < fixedBytes)
            throw new UaException(UaStatusCodes.BadNoContinuationPoints, "The event filter exceeds its retained-byte budget.");
        _graph?.LimitRetainedBytes(maximumBytes - fixedBytes);
    }

    /// <summary>仅历史游标准入时累加固定数组、范围、路径和字面量，不参与逐事件求值。</summary>
    private long CalculateRetainedBytes()
    {
        long bytes = 384L + (long)_select.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<UaEventOperand>()
            + (long)_elements.Length * (System.Runtime.CompilerServices.Unsafe.SizeOf<UaEventFilterElement>() + 1)
            + (long)(_values.Length + _arguments.Length) * System.Runtime.CompilerServices.Unsafe.SizeOf<UaVariant>();
        foreach (var operand in _select) bytes = checked(bytes + OperandBytes(operand));
        foreach (var element in _elements)
        {
            bytes = checked(bytes + 24L + (long)element.Operands.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<UaEventOperand>()
                + (element.Pattern?.RetainedBytes ?? 0));
            foreach (var operand in element.Operands) bytes = checked(bytes + OperandBytes(operand));
        }
        bytes = checked(bytes + 24L + (long)(Result.SelectClauseResults?.Length ?? 0) * sizeof(uint));
        foreach (var result in Result.WhereClauseResult.ElementResults ?? Array.Empty<ContentFilterElementResult>())
            if (result != null) bytes = checked(bytes + 64L + (long)(result.OperandStatusCodes?.Length ?? 0) * sizeof(uint));
        return bytes;
    }

    /// <summary>共享不可变身份仍保守重复计入，路径、范围与字面量正文不得遗漏。</summary>
    private static long OperandBytes(UaEventOperand operand)
    {
        var bytes = UaValueOperations.RetainedBytes(operand.Literal)
            + NodeBytes(operand.Type) + NodeBytes(operand.Start)
            + (operand.Key == null ? 0 : 24L + (long)operand.Key.Length * sizeof(char))
            + (operand.Range?.RetainedBytes ?? 0);
        if (operand.Path is { } path)
        {
            bytes = checked(bytes + 24L + (long)path.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<UaFilterPathStep>());
            foreach (var step in path)
                bytes = checked(bytes
                    + NodeBytes(step.ReferenceType) + (step.Name.Name == null ? 0 : 24L + (long)step.Name.Name.Length * sizeof(char)));
        }
        return bytes;
    }

    /// <summary>标识本体已内联在操作数中，仅计算不可变标识的引用载荷，避免预算检查临时装箱。</summary>
    private static long NodeBytes(UaNodeId value) => value.Kind switch
    {
        UaNodeId.NumericKind => 0,
        StringIdentifierKind => value.StringIdentifier == null ? 0 : 24L + (long)value.StringIdentifier.Length * sizeof(char),
        UaNodeId.GuidKind => 32,
        _ => 24L + value.OpaqueIdentifier.Length
    };

    /// <summary>
    /// 成功时只保留执行计划，失败时按原字段和元素位置补全诊断，只有验证成功的实例才进入事件队列。
    /// </summary>
    internal UaEventFilterPlan(EventFilter filter, UaAddressSpace space)
    {
        _space = space;
        var clauses = filter.SelectClauses ?? Array.Empty<SimpleAttributeOperand>();
        var elements = filter.WhereClause?.Elements ?? Array.Empty<ContentFilterElement>();
        if (clauses.Length > UaEvent.MaximumFields || elements.Length > MaximumElements)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The event filter exceeds the field or element limit.");
        _select = clauses.Length == 0 ? Array.Empty<UaEventOperand>() : new UaEventOperand[clauses.Length];
        _elements = elements.Length == 0 ? Array.Empty<UaEventFilterElement>() : new UaEventFilterElement[elements.Length];
        _reachable = elements.Length == 0 ? Array.Empty<bool>() : new bool[elements.Length];
        _values = elements.Length == 0 ? Array.Empty<UaVariant>() : new UaVariant[elements.Length];
        var maximumArguments = 0;
        uint[]? selectResults = null;
        ContentFilterElementResult[]? elementResults = null;
        var valid = 0;
        for (var index = 0; index < clauses.Length; index++)
        {
            try
            {
                _select[index] = CompileField(clauses[index]);
                valid++;
            }
            catch (UaException exception)
            {
                _select[index] = new UaEventOperand(Element: -1);
                (selectResults ??= new uint[clauses.Length])[index] = exception.StatusCode;
            }
        }
        var needsGraph = false;
        for (var index = 0; index < elements.Length; index++)
        {
            var source = elements[index];
            var operands = source?.FilterOperands ?? Array.Empty<UaExtensionObject>();
            maximumArguments = Math.Max(maximumArguments, operands.Length);
            if (operands.Length > MaximumOperands)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The event filter operand limit was exceeded.");
            var status = UaStatusCodes.Good;
            uint[]? operandResults = null;
            var operation = source?.FilterOperator ?? (FilterOperator)(-1);
            var count = OperandCount(operation);
            if (count == 0)
                status = UaStatusCodes.BadFilterOperatorInvalid;
            else if (count > 0 ? operands.Length != count : operands.Length < 2)
                status = UaStatusCodes.BadFilterOperandCountMismatch;
            needsGraph |= operation is FilterOperator.InView or FilterOperator.RelatedTo;
            var compiled = new UaEventOperand[operands.Length];
            for (var operandIndex = 0; operandIndex < operands.Length; operandIndex++)
            {
                try
                {
                    var decoded = UaMessageEncoding.DecodeExtension(operands[operandIndex]);
                    compiled[operandIndex] = decoded switch
                    {
                        LiteralOperand literal
                            => new UaEventOperand(Literal: UaValueOperations.Clone(literal.Value), Element: -1),
                        ElementOperand element when element.Index > index && element.Index < elements.Length
                            => new UaEventOperand(Element: (int)element.Index),
                        SimpleAttributeOperand field => CompileField(field),
                        AttributeOperand field => CompileAttribute(field),
                        _ => throw new UaException(UaStatusCodes.BadFilterOperandInvalid, "The filter operand or element reference is invalid.")
                    };
                    needsGraph |= compiled[operandIndex].Path != null;
                }
                catch (UaException exception)
                {
                    (operandResults ??= new uint[operands.Length])[operandIndex] = exception.StatusCode;
                    if (status == UaStatusCodes.Good)
                        status = UaStatusCodes.BadFilterOperandInvalid;
                }
            }
            UaLikePattern? pattern = null;
            if (operation == FilterOperator.Like && compiled.Length == 2 && compiled[1].Type.IsNull && compiled[1].Element < 0
                && UaFilterOperations.StringValue(compiled[1].Literal) is string expression)
            {
                var budget = MaximumLikeSteps;
                if (!UaLikePattern.TryCompile(expression, ref budget, out pattern))
                {
                    (operandResults ??= new uint[operands.Length])[1] = UaStatusCodes.BadFilterOperandInvalid;
                    status = UaStatusCodes.BadFilterOperandInvalid;
                }
            }
            _elements[index] = new UaEventFilterElement(operation, compiled, pattern);
            if (status != UaStatusCodes.Good)
            {
                (elementResults ??= new ContentFilterElementResult[elements.Length])[index] = new ContentFilterElementResult
                {
                    StatusCode = status,
                    OperandStatusCodes = operandResults ?? (operands.Length == 0 ? Array.Empty<uint>() : new uint[operands.Length])
                };
            }
        }
        if (elementResults != null)
        {
            for (var index = 0; index < elementResults.Length; index++)
            {
                elementResults[index] ??= new ContentFilterElementResult
                {
                    OperandStatusCodes = _elements[index].Operands.Length == 0 ? Array.Empty<uint>() : new uint[_elements[index].Operands.Length]
                };
            }
        }
        Status = valid == 0 || elementResults != null ? UaStatusCodes.BadEventFilterInvalid : UaStatusCodes.Good;
        _arguments = maximumArguments == 0 ? Array.Empty<UaVariant>() : new UaVariant[maximumArguments];
        _graph = needsGraph ? new UaEventGraphEvaluator(this, space) : null;
        if (_reachable.Length != 0)
            _reachable[0] = true;
        if (elementResults == null)
            for (var index = 0; index < _elements.Length; index++)
                if (_reachable[index])
                    foreach (var operand in _elements[index].Operands)
                        if (operand.Element >= 0)
                            _reachable[operand.Element] = true;
        Result = new EventFilterResult
        {
            SelectClauseResults = selectResults ?? Array.Empty<uint>(),
            WhereClauseResult = new ContentFilterResult { ElementResults = elementResults ?? Array.Empty<ContentFilterElementResult>() }
        };
    }

    /// <summary>
    /// 校验事件类型、继承字段、属性与范围，合法但本次事件没有的字段在运行时返回空值。
    /// </summary>
    private UaEventOperand CompileField(SimpleAttributeOperand? field)
    {
        if (field == null)
            throw new UaException(UaStatusCodes.BadFilterOperandInvalid, "An event field operand is required.");
        var type = field.TypeDefinitionId.IsNull ? UaNodeIds.BaseEventType : field.TypeDefinitionId;
        if (!_space.TryGetNode(type, out var typeNode) || typeNode!.NodeClass != NodeClass.ObjectType
            || !_space.IsSubtypeOf(type, UaNodeIds.BaseEventType))
            throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "The operand requires an event type definition.");
        var path = field.BrowsePath ?? Array.Empty<UaQualifiedName>();
        if (path.Length > MaximumPathDepth)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The event field path is too deep.");
        if (path.Length == 0)
        {
            if (field.AttributeId != UaAttributeIds.NodeId || !string.IsNullOrEmpty(field.IndexRange))
                throw new UaException(UaStatusCodes.BadAttributeIdInvalid, "An empty event path only exposes the instance NodeId.");
            return new UaEventOperand(Type: type, Element: -1, Instance: true);
        }
        foreach (var name in path)
            if (string.IsNullOrEmpty(name.Name))
                throw new UaException(UaStatusCodes.BadBrowseNameInvalid, "An event field path contains an empty name.");
        var declaration = _space.ResolveEventDeclaration(type, path)
            ?? throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The event field is not declared by the selected type.");
        if (declaration.Read(field.AttributeId).StatusCode == UaStatusCodes.BadAttributeIdInvalid)
            throw new UaException(UaStatusCodes.BadAttributeIdInvalid, "The event declaration does not expose the selected attribute.");
        if (!string.IsNullOrEmpty(field.IndexRange) && field.AttributeId != UaAttributeIds.Value)
            throw new UaException(UaStatusCodes.BadIndexRangeInvalid, "Only an event Value attribute may specify an IndexRange.");
        var range = string.IsNullOrEmpty(field.IndexRange) ? null : UaNumericRange.Parse(field.IndexRange);
        return new UaEventOperand(Type: type, Key: UaEvent.FieldKey(path, field.AttributeId), Range: range, Element: -1);
    }

    /// <summary>
    /// 相对路径在配置时独占复制，普通事件字段复用快照；图路径保留完整引用类型、方向及限定名。
    /// </summary>
    private UaEventOperand CompileAttribute(AttributeOperand field)
    {
        if (field.AttributeId is < UaAttributeIds.NodeId or > UaAttributeIds.AccessLevelEx)
            throw new UaException(UaStatusCodes.BadAttributeIdInvalid, "The related attribute identifier is invalid.");
        if (!string.IsNullOrEmpty(field.IndexRange) && field.AttributeId != UaAttributeIds.Value)
            throw new UaException(UaStatusCodes.BadIndexRangeInvalid, "Only a related Value may specify an IndexRange.");
        if (!field.NodeId.IsNull && !_space.TryGetNode(field.NodeId, out _))
            throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The attribute operand start node does not exist.");
        var source = field.BrowsePath?.Elements ?? Array.Empty<RelativePathElement>();
        if (source.Length > MaximumPathDepth)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The related attribute path is too deep.");
        var steps = new UaFilterPathStep[source.Length];
        var names = new UaQualifiedName[source.Length];
        var simple = field.NodeId.IsNull || _space.IsSubtypeOf(field.NodeId, UaNodeIds.BaseEventType);
        for (var index = 0; index < source.Length; index++)
        {
            var step = source[index] ?? throw new UaException(UaStatusCodes.BadFilterOperandInvalid, "A related attribute path element is missing.");
            steps[index] = new UaFilterPathStep(step.ReferenceTypeId, step.IsInverse, step.IncludeSubtypes, step.TargetName);
            names[index] = step.TargetName;
            simple &= !step.IsInverse && !string.IsNullOrEmpty(step.TargetName.Name);
        }
        if (simple)
        {
            if (names.Length != 0 && _space.ResolveEventDeclaration(field.NodeId.IsNull ? UaNodeIds.BaseEventType : field.NodeId, names, steps) == null)
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The event attribute declaration does not match the relative reference path.");
            return CompileField(new SimpleAttributeOperand
            {
                TypeDefinitionId = field.NodeId, BrowsePath = names, AttributeId = field.AttributeId, IndexRange = field.IndexRange
            });
        }
        return new UaEventOperand(Start: field.NodeId, Path: steps, Attribute: field.AttributeId,
            Range: string.IsNullOrEmpty(field.IndexRange) ? null : UaNumericRange.Parse(field.IndexRange), Element: -1);
    }

    /// <summary>
    /// 高级关系按固定元素身份执行链式目标，不借用调用方的过滤 DTO。
    /// </summary>
    internal UaEventFilterElement Element(int index) => _elements[index];

    /// <summary>
    /// 标准操作数数量集中定义；InList 是至少两项的可变长度运算符。
    /// </summary>
    private static int OperandCount(FilterOperator operation)
    {
        return operation switch
        {
            FilterOperator.IsNull or FilterOperator.Not or FilterOperator.InView or FilterOperator.OfType => 1,
            FilterOperator.Equals or FilterOperator.GreaterThan or FilterOperator.LessThan or FilterOperator.GreaterThanOrEqual
                or FilterOperator.LessThanOrEqual or FilterOperator.Like or FilterOperator.And or FilterOperator.Or
                or FilterOperator.Cast or FilterOperator.BitwiseAnd or FilterOperator.BitwiseOr => 2,
            FilterOperator.Between => 3,
            FilterOperator.InList => -1,
            FilterOperator.RelatedTo => 6,
            _ => 0
        };
    }

    /// <summary>
    /// 过滤根只有 Boolean true 才接纳，空值和类型失败均不匹配；清除工作区中的借用引用。
    /// </summary>
    internal bool Matches(UaEvent value)
    {
        if (Status != UaStatusCodes.Good)
            return false;
        if (_elements.Length == 0)
            return true;
        try
        {
            var likeBudget = MaximumLikeSteps;
            var graphBudget = MaximumGraphSteps;
            var conversionBudget = UaEncodingLimits.Default.MaxArrayLength;
            for (var index = _elements.Length - 1; index >= 0; index--)
            {
                if (!_reachable[index])
                    continue;
                var element = _elements[index];
                if (element.Operation == FilterOperator.RelatedTo)
                {
                    _values[index] = _graph!.RelatedTo(index, value, ref graphBudget);
                    continue;
                }
                for (var operand = 0; operand < element.Operands.Length; operand++)
                    _arguments[operand] = Read(element.Operands[operand], value, ref graphBudget);
                if (element.Operation == FilterOperator.InView)
                {
                    _values[index] = _graph!.InView(_arguments[0], value, ref graphBudget);
                    continue;
                }
                _values[index] = UaFilterOperations.Evaluate(element.Operation, _arguments.AsSpan(0, element.Operands.Length), value, _space,
                    element.Pattern, ref likeBudget, ref conversionBudget);
            }
            return _values[0].Type == UaBuiltInType.Boolean && !_values[0].IsArray && _values[0].GetBoolean();
        }
        catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadQueryTooComplex)
        {
            return false;
        }
        finally
        {
            Array.Clear(_values);
            Array.Clear(_arguments);
        }
    }

    /// <summary>
    /// 同一事件可投递给多个监控项，每个排队结果均拥有自己的数组与扩展正文。
    /// </summary>
    internal UaVariant[] Select(UaEvent value)
    {
        var result = new UaVariant[_select.Length];
        var budget = MaximumGraphSteps;
        for (var index = 0; index < result.Length; index++)
            result[index] = UaValueOperations.Clone(Read(_select[index], value, ref budget));
        return result;
    }

    /// <summary>
    /// 同步编码期间借用事件字段；调用方必须在复用工作区前消费完毕，不得交付或保留其中的可变值。
    /// </summary>
    internal void SelectBorrowed(UaEvent value, Span<UaVariant> fields)
    {
        var budget = MaximumGraphSteps;
        for (var index = 0; index < _select.Length; index++)
            fields[index] = Read(_select[index], value, ref budget);
    }

    /// <summary>
    /// 元素引用、字面量与字段共享一个固定读取入口，范围没有数据时仅返回空字段。
    /// </summary>
    internal UaVariant Read(UaEventOperand operand, UaEvent value, ref int budget)
    {
        if (operand.Element >= 0)
            return _values[operand.Element];
        if (operand.Path != null)
            return _graph!.ReadAttribute(operand, value, ref budget);
        if (operand.Type.IsNull)
            return operand.Literal;
        if (!_space.IsSubtypeOf(value.EventType, operand.Type))
            return default;
        if (operand.Instance)
            return value.InstanceId.IsNull ? default : new UaVariant(UaBuiltInType.NodeId, value.InstanceId);
        var field = value.Read(operand.Key!);
        try
        {
            return operand.Range == null ? field : operand.Range.Read(field);
        }
        catch (UaException)
        {
            return default;
        }
    }
}

/// <summary>
/// 编译后的简单操作数；默认值代表无效选择字段，不保留调用方的可变协议模型。
/// </summary>
internal readonly record struct UaEventOperand(UaNodeId Type = default, string? Key = null, UaNumericRange? Range = null,
    UaVariant Literal = default, int Element = -1, bool Instance = false, UaNodeId Start = default,
    UaFilterPathStep[]? Path = null, uint Attribute = 0);

/// <summary>
/// 已复制的相对路径一跳，不保留外部可变的协议元素。
/// </summary>
internal readonly record struct UaFilterPathStep(UaNodeId ReferenceType, bool Inverse, bool IncludeSubtypes, UaQualifiedName Name);

/// <summary>
/// 一个条件元素的固定操作与操作数，不单独拥有资源或调度生命周期。
/// </summary>
internal readonly record struct UaEventFilterElement(FilterOperator Operation, UaEventOperand[] Operands, UaLikePattern? Pattern);
