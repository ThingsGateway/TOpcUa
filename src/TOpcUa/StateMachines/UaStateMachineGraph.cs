using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>从真实有限状态机类型编译有界图，派生声明保留首次状态及转换身份，运行边沿不再浏览整个模型。</summary>
internal sealed class UaStateMachineGraph
{
    /// <summary>单机器模型的资源边界，防止一份配置放大类型与转换图遍历。</summary>
    private const int MaximumTypes = 64, MaximumStates = 256, MaximumTransitions = 1024;
    /// <summary>状态和转换的规范身份索引只在模型代次改变时重建。</summary>
    internal readonly Dictionary<UaNodeId, UaMachineState> States = new();
    /// <summary>转换可按最初或派生声明身份查找，但对外报告始终用最初身份。</summary>
    internal readonly Dictionary<UaNodeId, UaMachineTransition> Transitions = new();
    /// <summary>类型祖先按从根到具体类型排序，方法与字段覆盖遵循相同的限定名称。</summary>
    internal readonly List<UaNode> Types = new();
    /// <summary>当前有效转换按规范声明顺序保存，守卫多分支选择保持确定。</summary>
    internal readonly List<UaMachineTransition> OrderedTransitions = new();
    /// <summary>有效方法按限定名覆盖，原因必须指向本类型祖先拥有的真实方法声明。</summary>
    internal readonly Dictionary<UaQualifiedName, UaNode> Methods = new();
    /// <summary>类型方法可以仅有标准Argument元数据，实例签名仍通过源生成解码建立，不要求类型绑定业务处理器。</summary>
    internal readonly Dictionary<UaQualifiedName, UaMethod> Signatures = new();
    /// <summary>每个方法只索引自身原因边沿，状态发布和Call不按方法重复扫描整个转换图。</summary>
    internal readonly Dictionary<UaQualifiedName, List<UaMachineTransition>> Causes = new();
    /// <summary>每个子机保留实例声明和所属本地状态，相同类型可在不同路径独立使用。</summary>
    internal readonly List<UaMachineChild> Children = new();
    /// <summary>树容量在编译阶段累计，尚未安装模型时就拒绝递归或放大的声明。</summary>
    internal int MachineCount { get; private set; } = 1;
    /// <summary>类型声明的事件能力必须覆盖每个转换的事件效果，不能只在运行时伪造类型信息。</summary>
    private readonly HashSet<UaNodeId> _generatedEvents = new();
    /// <summary>状态别名只用于解析派生转换端点，不向客户端暴露第二套状态身份。</summary>
    private readonly Dictionary<UaNodeId, UaNodeId> _stateAliases = new();
    /// <summary>有效状态集是类型提供的完整集合，不等同于从当前状态可达的后继。</summary>
    internal UaNodeId[] StateIds { get; private set; } = Array.Empty<UaNodeId>();
    /// <summary>可用转换包括全图声明，不把AvailableTransitions误读为当前可执行边沿。</summary>
    internal UaNodeId[] TransitionIds { get; private set; } = Array.Empty<UaNodeId>();
    /// <summary>未指定InitialStateType时由宿主显式选择初始状态。</summary>
    internal UaNodeId InitialState { get; private set; }
    /// <summary>本图所依据的完整模型版本，字段读取无需参与重新编译。</summary>
    internal long Version { get; }
    /// <summary>直接节点或引用变更也使图失效，低层写入不必发布新的批次版本。</summary>
    internal long Mutation { get; }

    /// <summary>编译阶段只读，所有编号、端点和继承约束通过之后才把图交给实例。</summary>
    internal UaStateMachineGraph(UaAddressSpace space, UaNodeId typeId, IReadOnlyList<UaNode>? instanceDeclarations = null)
        : this(space, typeId, new HashSet<UaNodeId>(), 0, instanceDeclarations) { }

    /// <summary>递归类型路径只在编译期间存在，兄弟可以复用类型，但祖先循环和超过32层的树明确拒绝。</summary>
    private UaStateMachineGraph(UaAddressSpace space, UaNodeId typeId, HashSet<UaNodeId> ancestry, int depth,
        IReadOnlyList<UaNode>? instanceDeclarations = null)
    {
        if (depth >= 32 || !ancestry.Add(typeId)) throw Limit();
        Version = space.ModelVersion;
        Mutation = space.ModelMutationStamp;
        ResolveTypeHierarchy(space, typeId, instanceDeclarations);
        var states = new Dictionary<UaQualifiedName, UaMachineState>();
        var transitions = new Dictionary<UaQualifiedName, (UaNode Node, UaNode Canonical, uint Number, bool AddedToConcrete)>();
        var children = new Dictionary<UaQualifiedName, UaNode>();
        var childAliases = new Dictionary<UaNodeId, UaQualifiedName>();
        var aliases = new Dictionary<UaNodeId, UaQualifiedName>();
        var overrides = new List<(UaNode Previous, UaNode Current)>();
        var methodAliases = new Dictionary<UaNodeId, UaQualifiedName>();
        var declarations = new Dictionary<UaQualifiedName, List<UaNode>>();
        var frozen = false;
        foreach (var owner in Types)
        {
            var declaredNames = new Dictionary<UaQualifiedName, UaNodeId>();
            foreach (var generated in References(space, owner.NodeId, UaNodeIds.GeneratesEvent))
            {
                if (generated.NodeClass != NodeClass.ObjectType || !space.IsSubtypeOf(generated.NodeId, UaNodeIds.BaseEventType))
                    throw Invalid("GeneratesEvent requires a BaseEventType subtype.");
                _generatedEvents.Add(generated.NodeId);
            }
            foreach (var node in References(space, owner.NodeId, UaNodeIds.HasComponent))
            {
                if (declaredNames.TryGetValue(node.BrowseName, out var declared) && declared != node.NodeId)
                    throw Invalid("A state machine type contains ambiguous component browse names.");
                declaredNames[node.BrowseName] = node.NodeId;
                if (node.NodeClass == NodeClass.Method)
                {
                    Methods[node.BrowseName] = node;
                    Signatures[node.BrowseName] = node.Method ?? MethodSignature(space, node);
                    if (Methods.Count > MaximumTransitions) throw Limit();
                    methodAliases[node.NodeId] = node.BrowseName;
                }
                if (node.NodeClass != NodeClass.Object) continue;
                if (space.IsSubtypeOf(node.TypeDefinition, UaNodeIds.StateType))
                {
                    var number = Number(space, node, "StateNumber", true);
                    var initial = space.IsSubtypeOf(node.TypeDefinition, UaNodeIds.InitialStateType);
                    var choice = space.IsSubtypeOf(node.TypeDefinition, UaNodeIds.ChoiceStateType);
                    var canonical = node;
                    if (states.TryGetValue(node.BrowseName, out var previous))
                    {
                        if (previous.Number != number || previous.Node.TypeDefinition != node.TypeDefinition)
                            throw Invalid("A derived state changed its number or state type.");
                        canonical = previous.Canonical;
                    }
                    else if (frozen) throw Invalid("A concrete state machine subtype cannot add states.");
                    states[node.BrowseName] = new(node, canonical, number, initial, choice);
                    _stateAliases[node.NodeId] = canonical.NodeId;
                    if (states.Count > MaximumStates) throw Limit();
                }
                else if (space.IsSubtypeOf(node.TypeDefinition, UaNodeIds.TransitionType))
                {
                    var number = Number(space, node, "TransitionNumber", true);
                    var canonical = node;
                    if (transitions.TryGetValue(node.BrowseName, out var previous))
                    {
                        if (previous.Number != number || previous.Node.TypeDefinition != node.TypeDefinition)
                            throw Invalid("A derived transition changed its number or transition type.");
                        canonical = previous.Canonical;
                        overrides.Add((previous.Node, node));
                    }
                    transitions[node.BrowseName] = (node, canonical, number,
                        transitions.TryGetValue(node.BrowseName, out var inherited) ? inherited.AddedToConcrete : frozen);
                    aliases[node.NodeId] = node.BrowseName;
                    if (!declarations.TryGetValue(node.BrowseName, out var lineage)) declarations.Add(node.BrowseName, lineage = new());
                    if (!lineage.Contains(node)) lineage.Add(node);
                    if (transitions.Count > MaximumTransitions) throw Limit();
                }
                else if (space.IsSubtypeOf(node.TypeDefinition, UaNodeIds.StateMachineType))
                {
                    if (children.TryGetValue(node.BrowseName, out var previous)
                        && !space.IsSubtypeOf(node.TypeDefinition, previous.TypeDefinition))
                        throw Invalid("An overridden submachine must preserve its declared type hierarchy.");
                    children[node.BrowseName] = node;
                    childAliases[node.NodeId] = node.BrowseName;
                    if (children.Count > 128) throw Limit();
                }
            }
            if (!owner.IsAbstract && states.Count != 0) frozen = true;
        }
        if (states.Count == 0) throw Invalid("A finite state machine requires at least one state.");
        var stateNumbers = new HashSet<uint>();
        foreach (var state in states.Values)
        {
            if (!stateNumbers.Add(state.Number)) throw Invalid("State numbers must be unique within a state machine.");
            States.Add(state.Canonical.NodeId, state);
            if (state.Initial)
            {
                if (!InitialState.IsNull) throw Invalid("A state machine can have at most one initial state.");
                InitialState = state.Canonical.NodeId;
            }
        }
        var childOwners = new Dictionary<UaQualifiedName, UaNodeId>();
        foreach (var alias in _stateAliases)
            foreach (var child in References(space, alias.Key, UaNodeIds.HasSubStateMachine))
            {
                if (!childAliases.TryGetValue(child.NodeId, out var name))
                    throw Invalid("A submachine and its owning state must belong to the same machine type.");
                if (childOwners.TryGetValue(name, out var owner) && owner != alias.Value)
                    throw Invalid("A submachine can belong to only one state.");
                childOwners[name] = alias.Value;
            }
        foreach (var child in children)
        {
            if (!childOwners.TryGetValue(child.Key, out var owner))
                throw Invalid("A submachine component requires a HasSubStateMachine owner.");
            if (States[owner].Choice) throw Invalid("A choice pseudostate cannot own a submachine.");
            var graph = new UaStateMachineGraph(space, child.Value.TypeDefinition, ancestry, depth + 1);
            MachineCount = checked(MachineCount + graph.MachineCount);
            if (MachineCount > 128) throw Limit();
            Children.Add(new(child.Value, owner, graph));
        }
        var transitionNumbers = new HashSet<uint>();
        var byName = new Dictionary<UaQualifiedName, UaMachineTransition>();
        foreach (var pair in overrides)
            if (!Endpoint(space, pair.Previous, UaNodeIds.FromState).Matches(Endpoint(space, pair.Current, UaNodeIds.FromState))
                || !Endpoint(space, pair.Previous, UaNodeIds.ToState).Matches(Endpoint(space, pair.Current, UaNodeIds.ToState)))
                throw Invalid("A derived transition changed its original from state or to state.");
        var elseStates = new HashSet<UaNodeId>();
        foreach (var declaration in transitions.Values)
        {
            var from = Endpoint(space, declaration.Node, UaNodeIds.FromState);
            var to = Endpoint(space, declaration.Node, UaNodeIds.ToState);
            if (declaration.AddedToConcrete && from.Path.Length == 0 && to.Path.Length == 0)
                throw Invalid("A concrete state machine subtype cannot add transitions between its local states.");
            if (!transitionNumbers.Add(declaration.Number)) throw Invalid("Transition numbers must be unique within a state machine.");
            var causes = new List<UaNode>();
            var guards = new List<UaNode>();
            var events = new List<UaNode>();
            var alarmDeclarations = new List<UaNode>();
            foreach (var ancestor in declarations[declaration.Node.BrowseName])
            {
                AddUnique(causes, References(space, ancestor.NodeId, UaNodeIds.HasCause));
                AddUnique(guards, References(space, ancestor.NodeId, UaNodeIds.HasGuard));
                if (CollectEffects(space, ancestor, events)) alarmDeclarations.Add(ancestor);
            }
            for (var index = 0; index < causes.Count; index++)
            {
                if (!methodAliases.TryGetValue(causes[index].NodeId, out var name)) throw Invalid("A transition cause must reference a method owned by its machine type.");
                causes[index] = Methods[name];
            }
            if (causes.Count > MaximumStates || guards.Count > MaximumStates || events.Count > MaximumStates)
                throw Limit();
            if (from.State.Choice && causes.Count != 0) throw Invalid("A choice state outgoing transition cannot declare a method cause.");
            var otherwise = ValidateGuards(space, from.State, guards, elseStates);
            var item = new UaMachineTransition(declaration.Node, declaration.Canonical, declaration.Number, from, to,
                causes.ToArray(), events.ToArray(), alarmDeclarations.ToArray(), guards.ToArray(), otherwise);
            byName.Add(declaration.Node.BrowseName, item);
            OrderedTransitions.Add(item);
            foreach (var cause in item.Causes)
            {
                if (!Causes.TryGetValue(cause.BrowseName, out var edges)) Causes.Add(cause.BrowseName, edges = new());
                if (!edges.Contains(item)) edges.Add(item);
            }
        }
        foreach (var alias in aliases) Transitions.Add(alias.Key, byName[alias.Value]);
        StateIds = new UaNodeId[States.Count];
        States.Keys.CopyTo(StateIds, 0);
        TransitionIds = new UaNodeId[OrderedTransitions.Count];
        for (var index = 0; index < TransitionIds.Length; index++) TransitionIds[index] = OrderedTransitions[index].Canonical.NodeId;
        ancestry.Remove(typeId);
    }

    /// <summary>按基类到派生类的顺序收集唯一继承链，实例声明最后参与覆盖。</summary>
    private void ResolveTypeHierarchy(UaAddressSpace space, UaNodeId typeId, IReadOnlyList<UaNode>? instanceDeclarations)
    {
        var type = RequireNode(space, typeId, NodeClass.ObjectType);
        if (type.IsAbstract || !space.IsSubtypeOf(typeId, UaNodeIds.FiniteStateMachineType))
            throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "A state machine requires a concrete FiniteStateMachineType subtype.");
        var visited = new HashSet<UaNodeId>();
        for (var current = type; current.NodeId != UaNodeIds.FiniteStateMachineType;)
        {
            if (!visited.Add(current.NodeId) || Types.Count >= MaximumTypes)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The state machine type hierarchy is cyclic or too deep.");
            Types.Add(current);
            var parents = References(space, current.NodeId, UaNodeIds.HasSubtype, BrowseDirection.Inverse);
            if (parents.Count != 1) throw Invalid("The state machine type requires exactly one base type.");
            current = RequireNode(space, parents[0].NodeId, NodeClass.ObjectType);
        }
        Types.Reverse();
        if (instanceDeclarations != null) Types.AddRange(instanceDeclarations);
    }

    /// <summary>按引用顺序收集当前声明的事件效果，返回该声明是否还控制报警。</summary>
    private bool CollectEffects(UaAddressSpace space, UaNode ancestor, List<UaNode> events)
    {
        var controlsAlarms = false;
        foreach (var reference in space.Browse(new BrowseDescription
        {
            NodeId = ancestor.NodeId,
            BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = UaNodeIds.HasEffect,
            IncludeSubtypes = true,
            ResultMask = UaBrowseResultMasks.All
        }))
        {
            if (reference.NodeId.ServerIndex != 0 || reference.NodeId.NamespaceUri != null)
                throw new UaException(UaStatusCodes.BadNotSupported, "A state machine effect cannot reference a remote target.");
            if (space.IsReferenceSubtype(reference.ReferenceTypeId, UaNodeIds.HasEffectDisable)
                || space.IsReferenceSubtype(reference.ReferenceTypeId, UaNodeIds.HasEffectEnable)
                || space.IsReferenceSubtype(reference.ReferenceTypeId, UaNodeIds.HasEffectSuppressed)
                || space.IsReferenceSubtype(reference.ReferenceTypeId, UaNodeIds.HasEffectUnsuppressed))
            {
                controlsAlarms = true;
                continue;
            }
            var effect = RequireNode(space, reference.NodeId.NodeId, NodeClass.ObjectType);
            if (!space.IsSubtypeOf(effect.NodeId, UaNodeIds.BaseEventType)) throw Invalid("A transition event effect requires a BaseEventType subtype.");
            if (!_generatedEvents.Contains(effect.NodeId)) throw Invalid("A transition event effect must be declared by GeneratesEvent on its machine type.");
            if (!events.Contains(effect)) events.Add(effect);
        }
        return controlsAlarms;
    }

    /// <summary>核对守卫结构，并保证同一选择状态只有一条默认转换。</summary>
    private static bool ValidateGuards(UaAddressSpace space, UaMachineState from, List<UaNode> guards, HashSet<UaNodeId> elseStates)
    {
        var otherwise = false;
        foreach (var guard in guards)
        {
            if (guard.NodeClass != NodeClass.Variable || !space.IsSubtypeOf(guard.TypeDefinition, UaNodeIds.GuardVariableType)
                || guard.DataType != UaNodeIds.LocalizedText || guard.ValueRank != UaValueRanks.Scalar)
                throw Invalid("A transition guard requires a GuardVariableType variable.");
            if (space.IsSubtypeOf(guard.TypeDefinition, UaNodeIds.ExpressionGuardVariableType))
            {
                UaNode? expression = null;
                foreach (var property in References(space, guard.NodeId, UaNodeIds.HasProperty))
                    if (property.BrowseName == new UaQualifiedName(0, "Expression"))
                    {
                        if (expression != null) throw Invalid("An expression guard has ambiguous Expression properties.");
                        expression = property;
                    }
                if (expression is not { NodeClass: NodeClass.Variable, ValueRank: UaValueRanks.Scalar }
                    || expression.DataType != UaNodeIds.ContentFilter)
                    throw Invalid("An expression guard requires its scalar ContentFilter Expression property.");
            }
            if (!space.IsSubtypeOf(guard.TypeDefinition, UaNodeIds.ElseGuardVariableType)) continue;
            if (!from.Choice || guards.Count != 1 || !elseStates.Add(from.Canonical.NodeId))
                throw Invalid("An Else guard must be the sole guard of one outgoing choice transition.");
            otherwise = true;
        }
        return otherwise;
    }

    /// <summary>宿主可以使用最初或有效派生声明身份，规范状态始终回到首次类型声明。</summary>
    internal UaNodeId StateId(UaNodeId id) => _stateAliases.TryGetValue(id, out var canonical) ? canonical : default;

    /// <summary>继承原因及守卫按真实节点身份合并，不能因派生类型新增声明而丢失祖先效果。</summary>
    private static void AddUnique(List<UaNode> target, List<UaNode> source)
    {
        foreach (var item in source) if (!target.Contains(item)) target.Add(item);
    }

    /// <summary>未绑定的模型方法从真实标准属性取得参数合同，省略属性表示零参数；可选描述必须为输入尾部。</summary>
    internal static UaMethod MethodSignature(UaAddressSpace space, UaNode method)
    {
        Argument[]? inputs = null, outputs = null;
        foreach (var property in References(space, method.NodeId, UaNodeIds.HasProperty))
        {
            var input = property.BrowseName == new UaQualifiedName(0, "InputArguments");
            var output = property.BrowseName == new UaQualifiedName(0, "OutputArguments");
            if (!input && !output) continue;
            if (input && inputs != null || output && outputs != null || property.DataType != UaNodeIds.Argument
                || property.ValueRank != UaValueRanks.OneDimension || property.Read(UaAttributeIds.Value) is not
                { StatusCode: UaStatusCodes.Good, Value: { Type: UaBuiltInType.ExtensionObject, IsArray: true, Value: UaExtensionObject[] encoded } })
                throw Invalid("A state machine method requires unique good Argument array properties.");
            if (encoded.Length > MaximumTransitions) throw Limit();
            var arguments = new Argument[encoded.Length];
            for (var index = 0; index < encoded.Length; index++)
                arguments[index] = UaMessageEncoding.DecodeExtension(encoded[index]) as Argument
                    ?? throw Invalid("A method argument property contains a non-Argument extension.");
            if (input) inputs = arguments; else outputs = arguments;
        }
        var optional = References(space, method.NodeId, UaNodeIds.HasOptionalInputArgumentDescription);
        if (optional.Count > (inputs?.Length ?? 0)) throw Invalid("A method has more optional descriptions than inputs.");
        var names = new HashSet<UaQualifiedName>();
        for (var index = (inputs?.Length ?? 0) - optional.Count; index < (inputs?.Length ?? 0); index++)
        {
            var argument = inputs![index];
            var found = false;
            foreach (var description in optional)
                if (description.BrowseName == new UaQualifiedName(0, argument.Name))
                {
                    if (description.NodeClass != NodeClass.Variable || description.DataType != argument.DataType
                        || description.ValueRank != argument.ValueRank || !names.Add(description.BrowseName))
                        throw Invalid("An optional method description differs from its input signature.");
                    found = true;
                }
            if (!found) throw Invalid("Optional descriptions must match the trailing input arguments.");
        }
        return new(inputs, outputs, static (_, _) => ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNotExecutable }), optional.Count);
    }

    /// <summary>正向端点先解析所属机器的本地状态；仅查后代时共享类型的多实例路径仍明确拒绝歧义。</summary>
    private UaMachineEndpoint Endpoint(UaAddressSpace space, UaNode transition, UaNodeId reference)
    {
        var endpoints = References(space, transition.NodeId, reference);
        if (endpoints.Count != 1) throw Invalid("A transition requires exactly one from state and one to state.");
        if (_stateAliases.TryGetValue(endpoints[0].NodeId, out var local))
            return new(Array.Empty<UaQualifiedName>(), States[local]);
        var matches = new List<UaMachineEndpoint>();
        FindEndpoints(endpoints[0].NodeId, new List<UaQualifiedName>(), matches);
        if (matches.Count != 1) throw Invalid("A transition endpoint must identify exactly one local or descendant state instance path.");
        return matches[0];
    }

    /// <summary>限定路径区分兄弟实例，原始与派生声明均解析到同一规范状态。</summary>
    private void FindEndpoints(UaNodeId id, List<UaQualifiedName> path, List<UaMachineEndpoint> matches)
    {
        if (_stateAliases.TryGetValue(id, out var canonical)) matches.Add(new(path.ToArray(), States[canonical]));
        foreach (var child in Children)
        {
            path.Add(child.Node.BrowseName);
            child.Graph.FindEndpoints(id, path, matches);
            path.RemoveAt(path.Count - 1);
        }
    }

    /// <summary>模型编号从真实只读属性读取，坏品质或非UInt32拒绝编译。</summary>
    private static uint Number(UaAddressSpace space, UaNode node, string name, bool required)
    {
        UaNode? property = null;
        foreach (var candidate in References(space, node.NodeId, UaNodeIds.HasProperty))
            if (candidate.BrowseName == new UaQualifiedName(0, name))
            {
                if (property != null) throw Invalid("A state machine number property is ambiguous.");
                property = candidate;
            }
        if (property == null && !required) return 0;
        var value = property?.Read(UaAttributeIds.Value);
        if (value is not { StatusCode: UaStatusCodes.Good, Value: { Type: UaBuiltInType.UInt32, IsArray: false } number })
            throw Invalid("A state machine number property requires a good scalar UInt32 value.");
        return number.GetUInt32();
    }

    /// <summary>所有编译引用必须为本机真实节点，远端扩展身份不按本机数值误匹配。</summary>
    internal static List<UaNode> References(UaAddressSpace space, UaNodeId source, UaNodeId reference, BrowseDirection direction = BrowseDirection.Forward)
    {
        var result = new List<UaNode>();
        foreach (var item in space.Browse(new BrowseDescription
        {
            NodeId = source,
            BrowseDirection = direction,
            ReferenceTypeId = reference,
            IncludeSubtypes = true,
            ResultMask = UaBrowseResultMasks.All
        }))
        {
            if (item.NodeId.ServerIndex != 0 || item.NodeId.NamespaceUri != null)
                throw new UaException(UaStatusCodes.BadNotSupported, "A state machine graph cannot use remote declarations.");
            if (!space.TryGetNode(item.NodeId.NodeId, out var node)) throw Invalid("A state machine declaration no longer exists.");
            result.Add(node!);
        }
        return result;
    }

    /// <summary>精确节点类别检查在图发布前完成，不能留给第一次状态转换才暴露。</summary>
    internal static UaNode RequireNode(UaAddressSpace space, UaNodeId id, NodeClass kind)
    {
        if (!space.TryGetNode(id, out var node)) throw new UaException(UaStatusCodes.BadNodeIdUnknown, "A state machine model node does not exist.");
        if (node!.NodeClass != kind) throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "A state machine model node has the wrong node class.");
        return node;
    }

    /// <summary>结构错误统一返回状态不合法，容量错误保持独立的协议状态。</summary>
    private static UaException Invalid(string message) => new(UaStatusCodes.BadInvalidState, message);
    /// <summary>任何编译容量超额均在模型及实例状态产生副作用前失败。</summary>
    private static UaException Limit() => new(UaStatusCodes.BadEncodingLimitsExceeded, "The state machine graph capacity was exceeded.");
}

/// <summary>规范身份和有效声明分别保存，派生状态副本不能改写对外Id。</summary>
internal readonly record struct UaMachineState(UaNode Node, UaNode Canonical, uint Number, bool Initial, bool Choice);

/// <summary>有界转换描述包含真实原因、效果与守卫，不借用调用方的模型数组。</summary>
internal sealed record UaMachineTransition(UaNode Node, UaNode Canonical, uint Number, UaMachineEndpoint FromEndpoint, UaMachineEndpoint ToEndpoint,
    UaNode[] Causes, UaNode[] EventEffects, UaNode[] AlarmDeclarations, UaNode[] Guards, bool Otherwise)
{
    /// <summary>端点规范Id用于事件和协议集合，运行实例由对应限定路径确定。</summary>
    internal UaNodeId From => FromEndpoint.State.Canonical.NodeId;
    /// <summary>跨层目标的状态Id仍来自子机类型，不使用实际动态字段的身份。</summary>
    internal UaNodeId To => ToEndpoint.State.Canonical.NodeId;
}

/// <summary>子机模型的独立声明和所属状态，不在实例上复制State和Transition对象。</summary>
internal sealed record UaMachineChild(UaNode Node, UaNodeId OwnerState, UaStateMachineGraph Graph);

/// <summary>跨层端点包含从边沿所属机器开始的限定路径和首次状态声明，避免共享类型被混为一台运行机器。</summary>
internal readonly record struct UaMachineEndpoint(UaQualifiedName[] Path, UaMachineState State)
{
    /// <summary>继承副本必须同时保留规范状态及完整子机路径，不允许悄悄重定向端点。</summary>
    internal bool Matches(UaMachineEndpoint other) => State.Canonical.NodeId == other.State.Canonical.NodeId
        && Path.AsSpan().SequenceEqual(other.Path);
}
