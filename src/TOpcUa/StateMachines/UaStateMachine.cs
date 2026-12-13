using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>真实有限状态机实例，完整准备守卫、Choice链及效果后提交，不通过读取字段触发隐式转换。</summary>
public sealed class UaStateMachine
{
    /// <summary>单实例模型有独立节点容量，恶意声明不能放大字段安装。</summary>
    private const int MaximumInstanceNodes = 4096;
    /// <summary>转换两端共享标准状态字段的形状，各自的限定路径仅编码一次。</summary>
    private static readonly (string Text, string Id, string Name, string Number, string EffectiveDisplayName)
        FromStateKeys = StateFieldKeys("FromState"), ToStateKeys = StateFieldKeys("ToState");
    /// <summary>转换字段的键只含命名空间零的标准名称，不持有任何业务节点或模型。</summary>
    private static readonly (string Text, string Id, string Name, string Number, string Time, string EffectiveTime) TransitionKeys =
        (EventKey("Transition"), EventKey("Transition", "Id"), EventKey("Transition", "Name"),
         EventKey("Transition", "Number"), EventKey("Transition", "TransitionTime"), EventKey("Transition", "EffectiveTransitionTime"));
    /// <summary>目录拥有所有写入及停止边界，实例不创建自己的后台任务。</summary>
    private readonly UaStateMachineManager _manager;
    /// <summary>整树共用一次不可变发布和效果提交，子机不会独立安装或留下半份状态。</summary>
    private readonly UaStateMachineHierarchy _hierarchy;
    /// <summary>节点在树中的固定位置供动态字段直接读取，运行时不按字符串查找快照。</summary>
    internal int Index { get; }
    /// <summary>子机所属父机器；根机器没有状态机父级。</summary>
    public UaStateMachine? Parent { get; }
    /// <summary>子机只允许在此父状态活动时进入；根机器保持空身份。</summary>
    public UaNodeId ParentStateId { get; }
    /// <summary>子机数组在模型发布前固定，不允许调用者改写运行树。</summary>
    private UaStateMachine[] _children = Array.Empty<UaStateMachine>();
    /// <summary>公开只读包装共享固定子机数组，不复制每次浏览结果。</summary>
    private IReadOnlyList<UaStateMachine> _submachines = Array.Empty<UaStateMachine>();
    /// <summary>树中直接子机的实际实例，状态与方法分别属于各自节点。</summary>
    public IReadOnlyList<UaStateMachine> Submachines => _submachines;
    /// <summary>事务按固定子机顺序遍历，限定名在图编译时已经唯一。</summary>
    internal UaStateMachine[] Children => _children;
    /// <summary>原父节点及原实例绑定生命周期，同编号替代不继承旧句柄。</summary>
    private readonly UaNode _parent, _type;
    /// <summary>真实模型父对象用于独立组件退场时确定其拥有后代，状态父级仍由Parent单独表示。</summary>
    internal UaNode ModelParent => _parent;
    /// <summary>专用对象的明确初态也用于父状态重入，普通机器保持空值并沿用类型InitialState声明。</summary>
    internal UaNodeId InstallationState => _options.InitialState;
    /// <summary>事件类型和守卫回调在创建时固定，不借用可变配置。</summary>
    private readonly UaStateMachineOptions _options;
    /// <summary>全部节点和引用仅在构造时填充，卸载按原对象所有权操作。</summary>
    private readonly List<UaNode> _nodes = new();
    /// <summary>安装清单不向调用方暴露，根与动态字段在一个事务发布。</summary>
    private readonly List<UaModelReference> _references = new();
    /// <summary>标准字段路径到真实节点的索引，继承覆盖不产生重复限定名。</summary>
    private readonly Dictionary<string, UaNode> _fields = new(StringComparer.Ordinal);
    /// <summary>方法以限定名保存，类型声明及处理器不会因实例状态改变。</summary>
    private readonly Dictionary<UaQualifiedName, UaNode> _methods = new();
    /// <summary>普通组件的方法独立绑定实际父对象，不参与本机状态转换原因索引。</summary>
    private readonly List<UaNode> _memberMethods = new();
    /// <summary>普通组件中的机器先准备根节点，整组构造器随后建立其独立状态图，不把它当作父状态子机。</summary>
    private List<UaMachineComponent>? _componentMachines;
    /// <summary>实例声明覆盖按基到派生保留，模型重编译必须继续使用同一份真实声明。</summary>
    internal IReadOnlyList<UaNode>? InstanceDeclarations { get; }
    /// <summary>内嵌机器的根节点尚未发布，整组安装阶段才与其字段和方法一起提交。</summary>
    internal IReadOnlyList<UaMachineComponent> ComponentMachines => _componentMachines is { } components ? components : Array.Empty<UaMachineComponent>();
    /// <summary>真实守卫节点及表达式属性按声明身份查找，不按显示文本推测语义。</summary>
    private readonly Dictionary<UaNodeId, UaNode> _expressions = new();
    /// <summary>类型变量及其属性到真实实例的绑定供属性操作数和共享Guard复用，不能把类型默认值当作实例值。</summary>
    private readonly Dictionary<UaNodeId, UaNode> _variableBindings = new();
    /// <summary>相同类型声明出现在多个实例路径时不允许按声明身份任意选择，完整浏览路径仍可使用。</summary>
    private HashSet<UaNodeId>? _ambiguousBindings;
    /// <summary>表达式正文变化时重编译，普通读取和值变化不重建整个状态图。</summary>
    private readonly Dictionary<UaNodeId, UaMachineGuardCache> _guards = new();
    /// <summary>实例变量、对象及Guard的真实结构在创建时固定，值更新不改变此合同。</summary>
    private readonly List<UaMachineMember> _members;
    /// <summary>图只在模型版本改变后的写入入口重建，采样始终读取不可变视图。</summary>
    private UaStateMachineGraph _graph;
    /// <summary>可用集合限制保留宿主自己的独占身份，模型更新时重新验证。</summary>
    private UaNodeId[]? _availableStates, _availableTransitions;
    /// <summary>动态字段只读取此快照，不进入目录或生命周期锁。</summary>
    private UaMachineView _view => _hierarchy.Read(Index);
    /// <summary>安装前的初始视图由树一次收集，动态读取只在完成整树安装后发生。</summary>
    internal UaMachineView InitialView { get; }
    /// <summary>树提交引用当前编译图，不向宿主公开内部可变索引。</summary>
    internal UaStateMachineGraph Graph => _graph;
    /// <summary>可选标准对象事务参与者，通用引擎只依赖此行为合同。</summary>
    internal UaStateMachineBehavior? Behavior => _options.Behavior;
    /// <summary>动态专属字段借用同一原子视图；外部可变数据仍由对应公开入口复制。</summary>
    internal UaStateMachineSnapshot ReadSnapshot => _view.Snapshot;
    /// <summary>专属动态字段的无锁退役检查，不在采样时重新遍历整树模型。</summary>
    internal bool IsRetired => Volatile.Read(ref _retired);
    /// <summary>退役永久生效，旧节点读回也不能绑定到相同NodeId的新机器。</summary>
    private bool _retired;
    /// <summary>实际可浏览、调用和授权的根节点。</summary>
    internal UaNode Node { get; }

    /// <summary>编译声明与安装清单时没有状态、告警或事件副作用。</summary>
    internal UaStateMachine(UaStateMachineManager manager, UaStateMachineOptions options, UaStateMachineHierarchy hierarchy,
        UaStateMachineGraph graph, UaNode parent, UaStateMachine? owner, UaNodeId ownerState, int index, UaQualifiedName? browseName = null,
        UaNode? instanceNode = null, IReadOnlyList<UaNode>? instanceDeclarations = null)
    {
        _manager = manager;
        _hierarchy = hierarchy; Parent = owner; ParentStateId = ownerState; Index = index;
        _options = options with { NodeOptions = UaFileModel.CopyOptions(options.NodeOptions), CreationContext = null };
        InstanceDeclarations = instanceDeclarations;
        var space = manager.Server.AddressSpace;
        _parent = parent;
        _type = UaStateMachineGraph.RequireNode(space, options.TypeDefinition, NodeClass.ObjectType);
        _graph = graph;
        if (!options.EventType.IsNull) RequireEventType(options.EventType, UaNodeIds.TransitionEventType);
        Node = instanceNode ?? new UaNode(options.NodeId, NodeClass.Object, browseName ?? new UaQualifiedName(options.NodeId.NamespaceIndex, options.Name),
            new UaLocalizedText(options.Name), typeDefinition: options.TypeDefinition,
            eventNotifier: EventNotifierType.SubscribeToEvents, options: _options.NodeOptions);
        _nodes.Add(Node);
        _references.Add(new(_parent.NodeId, UaNodeIds.HasComponent, NodeId));
        _references.Add(new(_parent.NodeId, UaNodeIds.HasEventSource, NodeId));
        if (!options.EventType.IsNull) _references.Add(new(NodeId, UaNodeIds.GeneratesEvent, options.EventType));
        InitialView = new(new UaStateMachineSnapshot { Data = Behavior?.InitialData }, ArrayValue(_graph.StateIds), ArrayValue(_graph.TransitionIds));
        CreateFields();
        CreateMethods();
        CreateVariables();
        CreateGuards();
        _members = CaptureMembers(_graph);
        if (_nodes.Count > MaximumInstanceNodes)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The state machine instance node capacity was exceeded.");
    }

    /// <summary>机器实例的真实身份，状态及转换Id仍指向最初类型声明。</summary>
    public UaNodeId NodeId => Node.NodeId;
    /// <summary>读取整代次状态，不暴露内部可变数组；退役后旧句柄明确失败。</summary>
    public UaStateMachineSnapshot Current
    {
        get { lock (_manager.Gate) { _manager.Require(this, mutation: false); return _view.Snapshot; } }
    }

    /// <summary>从声明InitialState或显式状态激活，Choice会在发布前走到稳定状态；重复激活拒绝。</summary>
    public UaStateMachineSnapshot Activate(UaNodeId initialState = default, CancellationToken cancellationToken = default)
    {
        lock (_manager.Gate)
        {
            Require();
            cancellationToken.ThrowIfCancellationRequested();
            if (_view.Snapshot.Active) throw Invalid("The state machine is already active.");
            var id = initialState.IsNull ? (_options.InitialState.IsNull ? _graph.InitialState : _graph.StateId(_options.InitialState))
                : _graph.StateId(initialState);
            if (id.IsNull || !HasState(id)) throw Invalid("The initial state is not available in this instance.");
            return _hierarchy.Activate(this, id, cancellationToken);
        }
    }

    /// <summary>停用保留最近状态和转换历史，协议字段品质立即成为BadStateNotActive。</summary>
    public UaStateMachineSnapshot Deactivate(CancellationToken cancellationToken = default)
    {
        lock (_manager.Gate)
        {
            Require();
            cancellationToken.ThrowIfCancellationRequested();
            return _hierarchy.Deactivate(this, cancellationToken);
        }
    }

    /// <summary>真实转换必须匹配当前FromState、可用列表和全部守卫，拒绝时状态及效果保持原值。</summary>
    public UaStateMachineSnapshot Transition(UaNodeId transitionId, CancellationToken cancellationToken = default)
    {
        lock (_manager.Gate)
        {
            Require();
            cancellationToken.ThrowIfCancellationRequested();
            if (!_graph.Transitions.TryGetValue(transitionId, out var transition))
                throw Invalid("The transition is not permitted in the current state.");
            return _hierarchy.Transition(this, transition, cancellationToken).Snapshot;
        }
    }

    /// <summary>动态可用集合是类型图的子集，null恢复全图；当前活动状态不能被无声移除。</summary>
    public void SetAvailable(UaNodeId[]? states, UaNodeId[]? transitions, CancellationToken cancellationToken = default)
    {
        lock (_manager.Gate)
        {
            Require();
            cancellationToken.ThrowIfCancellationRequested();
            var nextStates = Normalize(states, false);
            var nextTransitions = Normalize(transitions, true);
            if (_view.Snapshot.Active && nextStates != null && Array.IndexOf(nextStates, _view.Snapshot.StateId) < 0)
                throw Invalid("The current state must remain available until the machine is deactivated.");
            lock (_manager.Server.EventReportGate)
            {
                _manager.Server.RequireEventReports();
                _availableStates = nextStates; _availableTransitions = nextTransitions;
                Publish(_view.Snapshot);
            }
        }
    }

    /// <summary>显式移除释放所属整棵状态机树的模型和目录容量。</summary>
    public void Remove() => _manager.Remove(this);
    /// <summary>限定名包含声明命名空间，找不到直接子机时明确失败。</summary>
    public UaStateMachine GetSubmachine(UaQualifiedName name)
    {
        lock (_manager.Gate)
        {
            _manager.Require(this, mutation: false);
            foreach (var child in _children) if (child.Node.BrowseName == name) return child;
            throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The state machine has no submachine with this qualified name.");
        }
    }

    /// <summary>按真实组件限定路径获取同一所有权组的机器；独立组件不受容器当前状态约束。</summary>
    public UaStateMachine GetComponentMachine(params UaQualifiedName[] path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length == 0 || path.Length > 100) throw new ArgumentException("A component machine requires a bounded nonempty browse path.", nameof(path));
        lock (_manager.Gate)
        {
            _manager.Require(this, mutation: false);
            return _hierarchy.FindComponent(this, path);
        }
    }
    /// <summary>模型安装之前固定直接子机，后续结构改变必须重建整棵实例树。</summary>
    internal void SetChildren(UaStateMachine[] children)
    {
        _children = children; _submachines = Array.AsReadOnly(children);
    }
    /// <summary>目录以整树为最小所有权单位，删除任意所属字段时一并退役。</summary>
    internal UaStateMachineHierarchy Hierarchy => _hierarchy;
    /// <summary>卸载使用原对象清单，不能按NodeId误删替代节点。</summary>
    internal IReadOnlyList<UaNode> ModelNodes => _nodes;
    /// <summary>层级构造器合并每台机器的引用，与全部节点一并提交。</summary>
    internal IReadOnlyList<UaModelReference> ModelReferences => _references;
    /// <summary>目录模型回调核对全部原节点，字段被替代也会永久关闭旧机器。</summary>
    internal bool IsCurrent
    {
        get
        {
            if (_retired || _parent.IsDeleted || _type.IsDeleted) return false;
            foreach (var type in _graph.Types) if (type.IsDeleted) return false;
            foreach (var node in _nodes) if (node.IsDeleted) return false;
            foreach (var member in _members) if (member.Node.IsDeleted) return false;
            return true;
        }
    }

    /// <summary>停止和删除关闭全部方法并释放表达式计划，动态值不再返回历史成功品质。</summary>
    internal void Retire()
    {
        Volatile.Write(ref _retired, true);
        foreach (var node in _methods.Values) node.Method!.Executable = false;
        foreach (var node in _memberMethods) node.Method!.Executable = false;
        _guards.Clear();
    }

    /// <summary>模型代次改变后重新核对图；不能把正在活动的状态悄悄重定向到新声明。</summary>
    private void Require()
    {
        _manager.Require(this);
        _hierarchy.Require();
    }

    /// <summary>重新编译先验证全部原方法与活动状态，整树全部兼容后才切换图代次。</summary>
    internal void ValidateGraph(UaStateMachineGraph next)
    {
        if (_view.Snapshot.Active && !next.States.ContainsKey(_view.Snapshot.StateId))
            throw Invalid("The active state is no longer declared by the machine type.");
        if (next.Methods.Count != _graph.Methods.Count) throw Invalid("The state machine method model changed; recreate the instance.");
        foreach (var method in next.Methods)
            if (!_graph.Methods.TryGetValue(method.Key, out var original) || !ReferenceEquals(original, method.Value)
                || !_graph.Signatures[method.Key].HasSameSignature(next.Signatures[method.Key]))
                throw Invalid("The state machine method model changed; recreate the instance.");
        var members = CaptureMembers(next);
        if (members.Count != _members.Count) throw Invalid("The state machine instance member structure changed; recreate the tree.");
        for (var index = 0; index < members.Count; index++)
            if (!members[index].Matches(_members[index])) throw Invalid("The state machine instance member contract changed; recreate the tree.");
        if (_availableStates != null)
            foreach (var id in _availableStates) if (!next.States.ContainsKey(id)) throw Invalid("An available state is no longer declared.");
        if (_availableTransitions != null)
            foreach (var id in _availableTransitions) if (!next.Transitions.ContainsKey(id)) throw Invalid("An available transition is no longer declared.");
    }

    /// <summary>结构核对成功后替换冷路径图，既有表达式计划不能跨声明代次复用。</summary>
    internal void ReplaceGraph(UaStateMachineGraph next)
    {
        _graph = next; _guards.Clear();
    }

    /// <summary>普通守卫用宿主语义，表达式读取实例Expression正文且按内容失效，不把LocalizedText当Boolean。</summary>
    internal bool GuardsPass(UaMachineTransition transition)
    {
        foreach (var guard in transition.Guards)
        {
            if (_manager.Server.AddressSpace.IsSubtypeOf(guard.TypeDefinition, UaNodeIds.ExpressionGuardVariableType))
            {
                if (!_expressions.TryGetValue(guard.NodeId, out var expression)
                    || expression.Read(UaAttributeIds.Value) is not
                    {
                        StatusCode: UaStatusCodes.Good,
                        Value: { Type: UaBuiltInType.ExtensionObject, IsArray: false, Value: UaExtensionObject encoded }
                    })
                    throw Invalid("The expression guard requires a good ContentFilter value on its instance.");
                if (!_guards.TryGetValue(guard.NodeId, out var cached) || cached.Encoded.EncodingId != encoded.EncodingId
                    || cached.Encoded.Encoding != encoded.Encoding
                    || !cached.Encoded.Body.AsSpan().SequenceEqual(encoded.Body))
                {
                    encoded = encoded with { Body = encoded.Body?.AsSpan().ToArray() };
                    if (UaMessageEncoding.DecodeExtension(encoded) is not ContentFilter filter)
                        throw Invalid("The expression guard value is not a ContentFilter.");
                    cached = new(encoded, new(filter, _manager.Server.AddressSpace, NodeId, _type.NodeId, _variableBindings));
                    _guards[guard.NodeId] = cached;
                }
                if (!cached.Plan.Evaluate()) return false;
            }
            else if (_options.GuardEvaluator == null
                || !_manager.Evaluate(_options.GuardEvaluator, new UaStateMachineGuardContext(NodeId, transition.Canonical.NodeId, guard.NodeId))) return false;
        }
        _manager.Require(this);
        return true;
    }

    /// <summary>整树事务在首个状态改变前收集每个边沿的事件及告警效果，来源使用真实边沿所属机器。</summary>
    internal void PrepareEffects(UaMachineTransition transition, DateTime time, List<UaEvent> reports,
        List<Dictionary<UaCondition, UaAlarmTransitionControl>> effects, CancellationToken cancellationToken)
    {
        var server = _manager.Server;
        cancellationToken.ThrowIfCancellationRequested();
        var reportedTypes = new HashSet<UaNodeId>();
        foreach (var effect in transition.EventEffects)
        {
            if (Behavior?.HandlesEvent(effect.NodeId) == true) continue;
            var type = !_options.EventType.IsNull && server.AddressSpace.IsSubtypeOf(_options.EventType, effect.NodeId)
                ? _options.EventType : effect.NodeId;
            RequireEventType(type, effect.NodeId);
            if (reportedTypes.Add(type)) reports.Add(CreateEvent(type, transition, time));
        }
        if (transition.AlarmDeclarations.Length != 0)
        {
            var merged = new Dictionary<UaCondition, UaAlarmTransitionControl>();
            foreach (var declaration in transition.AlarmDeclarations)
                foreach (var effect in server.Conditions.PrepareTransitionEffects(NodeId, declaration.NodeId, cancellationToken))
                    UaConditionManager.AddTransitionControl(merged, effect.Key, effect.Value.Enabled, effect.Value.Suppressed);
            effects.Add(merged);
        }
        if (!_options.EventType.IsNull && reportedTypes.Add(_options.EventType)) reports.Add(CreateEvent(_options.EventType, transition, time));
    }

    /// <summary>可用状态及转换在实例中按规范身份检查，不要求转换必须是当前状态的出边。</summary>
    internal bool CanUse(UaMachineTransition transition) => _hierarchy.Resolve(this, transition.FromEndpoint.Path).HasState(transition.From)
        && _hierarchy.Resolve(this, transition.ToEndpoint.Path).HasState(transition.To)
        && (_availableTransitions == null || Array.IndexOf(_availableTransitions, transition.Canonical.NodeId) >= 0);
    /// <summary>空限制允许类型中的全部状态，显式空数组表示没有可用状态。</summary>
    internal bool HasState(UaNodeId id) => _graph.States.ContainsKey(id) && (_availableStates == null || Array.IndexOf(_availableStates, id) >= 0);
    /// <summary>调用方数组完整复制并拒绝重复及外部身份，派生声明正规化到首次声明。</summary>
    private UaNodeId[]? Normalize(UaNodeId[]? source, bool transitions)
    {
        if (source == null) return null;
        if (source.Length > (transitions ? _graph.TransitionIds.Length : _graph.StateIds.Length))
            throw Invalid("The available identity set exceeds its machine type graph.");
        var result = new UaNodeId[source.Length];
        var unique = new HashSet<UaNodeId>();
        for (var index = 0; index < source.Length; index++)
        {
            var id = transitions ? _graph.Transitions.TryGetValue(source[index], out var item) ? item.Canonical.NodeId : default : _graph.StateId(source[index]);
            if (id.IsNull || !unique.Add(id)) throw Invalid("Available identities must be unique members of this machine type.");
            result[index] = id;
        }
        return result;
    }

    /// <summary>一次发布状态与可用列表；转换不复制稳定列表，只有列表变更才建立新正文。</summary>
    private void Publish(UaStateMachineSnapshot snapshot)
    {
        _hierarchy.PublishSingle(this, CreateView(snapshot));
    }

    /// <summary>专属方法失败的诊断发布仍核对原实例和模型代次，不借旧节点修改替代程序。</summary>
    internal void PublishBehavior(UaStateMachineSnapshot snapshot)
    {
        Require();
        lock (_manager.Server.EventReportGate)
        {
            _manager.Server.RequireEventReports();
            Publish(snapshot);
        }
    }

    /// <summary>转换复用稳定可用数组，整树提交只建立快照包装，不复制协议列表正文。</summary>
    internal UaMachineView CreateView(UaStateMachineSnapshot snapshot) => new(snapshot,
        ArrayValue(_availableStates ?? _graph.StateIds), ArrayValue(_availableTransitions ?? _graph.TransitionIds));

    /// <summary>Executable包含跨层FromState的真实活动性，兄弟子机切换后同代次刷新祖先方法。</summary>
    internal void RefreshMethods(UaMachineView[] views)
    {
        var snapshot = views[Index].Snapshot;
        foreach (var item in _methods)
        {
            var hasCause = _graph.Causes.TryGetValue(item.Key, out var causes);
            var executable = !hasCause && _options.MethodHandler != null;
            if (snapshot.Active && hasCause)
                foreach (var transition in causes!)
                    if (_hierarchy.CanStart(this, transition, views) && CanUse(transition)
                        && (Behavior?.CanInvoke(item.Value, transition, snapshot) ?? true)) { executable = true; break; }
            item.Value.Method!.Executable = executable;
        }
        foreach (var method in _memberMethods) method.Method!.Executable = _options.MethodHandler != null;
    }

    /// <summary>可用集合正文属于实例内部稳定数组，协议编码借用后不会修改。</summary>
    private static UaVariant ArrayValue(UaNodeId[] values) => new(UaBuiltInType.NodeId, values, true);

    /// <summary>标准动态字段来自源生成目录，完整路径保留有限状态的NodeId与时标合同。</summary>
    private void CreateFields()
    {
        var metadata = UaFileModel.ReadOnlyOptions(_options.NodeOptions) ?? new UaNodeOptions();
        foreach (var field in UaConditionDeclarations.Fields)
        {
            if (field.Owner == UaNodeIds.FiniteStateMachineType)
            {
                var path = field.Path;
                var node = new UaNode(FieldId("Fields/" + path), NodeClass.Variable, new UaQualifiedName(0, field.Name), new UaLocalizedText(field.Name),
                    field.DataType, valueRank: field.Rank, typeDefinition: field.TypeDefinition, options: metadata with { ValueReader = () => ReadField(path) });
                _nodes.Add(node); _fields.Add(path, node);
                _variableBindings.Add(field.Id, node);
                var slash = path.LastIndexOf('/');
                _references.Add(new(slash < 0 ? NodeId : _fields[path[..slash]].NodeId, field.Reference, node.NodeId));
            }
        }
        foreach (var field in UaConditionDeclarations.Fields)
            if (field.Owner == UaNodeIds.StateMachineType && _fields.TryGetValue(field.Path, out var instance)) _variableBindings[field.Id] = instance;
    }

    /// <summary>字段读取不取目录锁，停用及退役明确返回坏品质，不把旧快照当作活跃状态。</summary>
    private UaDataValue ReadField(string path)
    {
        if (Volatile.Read(ref _retired) || Node.IsDeleted || _parent.IsDeleted) return new(null, UaStatusCodes.BadNodeIdUnknown);
        var view = _view;
        var state = view.Snapshot;
        if (path == "AvailableStates") return new(view.States);
        if (path == "AvailableTransitions") return new(view.Transitions);
        if (!state.Active || path.StartsWith("LastTransition", StringComparison.Ordinal) && state.TransitionId.IsNull)
            return new(null, UaStatusCodes.BadStateNotActive);
        var value = path switch
        {
            "CurrentState" => new UaVariant(UaBuiltInType.LocalizedText, state.StateDisplayName),
            "CurrentState/EffectiveDisplayName" => new(UaBuiltInType.LocalizedText, state.EffectiveDisplayName),
            "CurrentState/Id" => new(UaBuiltInType.NodeId, state.StateId),
            "CurrentState/Name" => new(UaBuiltInType.QualifiedName, state.StateName),
            "CurrentState/Number" => UaVariant.FromUInt32(state.StateNumber),
            "LastTransition" => new(UaBuiltInType.LocalizedText, state.TransitionDisplayName),
            "LastTransition/Id" => new(UaBuiltInType.NodeId, state.TransitionId),
            "LastTransition/Name" => new(UaBuiltInType.QualifiedName, state.TransitionName),
            "LastTransition/Number" => UaVariant.FromUInt32(state.TransitionNumber),
            "LastTransition/TransitionTime" => UaVariant.FromDateTime(state.TransitionTime),
            "LastTransition/EffectiveTransitionTime" => UaVariant.FromDateTime(state.EffectiveTransitionTime),
            _ => default
        };
        return new(value, SourceTimestamp: path is "CurrentState/EffectiveDisplayName" or "LastTransition/EffectiveTransitionTime"
            ? state.EffectiveTransitionTime : path.StartsWith("CurrentState", StringComparison.Ordinal) ? state.StateTime : state.TransitionTime);
    }

    /// <summary>原因方法创建自己的签名、参数和Executable，不更改祖先方法声明。</summary>
    /// <remarks>完成通知只依赖所属状态机，同一实例的全部原因方法共用该回调。</remarks>
    private void CreateMethods()
    {
        Action<UaMethodContext, CallMethodResult>? completed = null;
        if (Behavior != null) completed = (context, result) => Behavior.ObserveResult(this, context, result);
        foreach (var declaration in _graph.Methods.Values)
        {
            if (Behavior?.Includes(declaration, null) == false) continue;
            var signature = _graph.Signatures[declaration.BrowseName];
            if (signature.OutputCount != 0 && _options.MethodHandler == null)
                throw new UaException(UaStatusCodes.BadNotSupported, "A state transition cause with outputs requires a host method implementation.");
            var name = declaration.BrowseName;
            var method = signature.Bind((context, cancellation) => InvokeCause(name, context, cancellation));
            if (Behavior != null)
            {
                method.Completed = completed;
                method.RemovesOwnNode = Behavior.RemovesOwnNode;
            }
            method.Executable = false;
            var node = new UaNode(FieldId("Methods/" + declaration.NodeId), NodeClass.Method, name, declaration.DisplayName,
                method: method, options: UaFileModel.ReadOnlyOptions(_options.NodeOptions));
            _methods.Add(name, node); _nodes.Add(node); _references.Add(new(NodeId, UaNodeIds.HasComponent, node.NodeId));
            if (method.InputCount != 0) AddArguments(node, true);
            if (method.OutputCount != 0) AddArguments(node, false);
            for (var index = 0; index < method.OptionalInputCount; index++)
            {
                var optional = method.CreateOptionalInputNode(FieldId("Methods/" + declaration.NodeId + "/Optional/" + index), index,
                    UaFileModel.ReadOnlyOptions(_options.NodeOptions));
                _nodes.Add(optional); _references.Add(new(node.NodeId, UaNodeIds.HasOptionalInputArgumentDescription, optional.NodeId));
            }
        }
    }

    /// <summary>参数属性采用签名的真实编码，标准Call验证不会看到残缺的实例方法。</summary>
    private void AddArguments(UaNode method, bool input)
    {
        var node = method.Method!.CreateArgumentsNode(FieldId("Arguments/" + method.NodeId + (input ? "/Input" : "/Output")), input,
            UaFileModel.ReadOnlyOptions(_options.NodeOptions));
        _nodes.Add(node); _references.Add(new(method.NodeId, UaNodeIds.HasProperty, node.NodeId));
    }

    /// <summary>原因方法只作用于原实例，多个合法出边按声明顺序选择第一个满足全部守卫的边沿。</summary>
    private ValueTask<CallMethodResult> InvokeCause(UaQualifiedName name, UaMethodContext context, CancellationToken cancellationToken)
    {
        lock (_manager.Gate)
        {
            Require();
            cancellationToken.ThrowIfCancellationRequested();
            if (context.ObjectId != NodeId || !_methods.TryGetValue(name, out var method) || context.MethodId != method.NodeId)
                throw new UaException(UaStatusCodes.BadMethodInvalid, "The cause method requires its original state machine instance.");
            var hasCause = _graph.Causes.TryGetValue(name, out var causes);
            if (hasCause) foreach (var transition in causes!)
            {
                if (!_hierarchy.CanStart(this, transition) || !CanUse(transition)
                    || Behavior?.CanInvoke(method, transition, _view.Snapshot) == false) continue;
                if (!GuardsPass(transition)) continue;
                return ValueTask.FromResult(_hierarchy.Transition(this, transition, cancellationToken, method, context, guardChecked: true).Result);
            }
            if (!hasCause && _options.MethodHandler != null)
            {
                var result = PrepareMethod(method, context);
                cancellationToken.ThrowIfCancellationRequested();
                if (Behavior != null && (result.StatusCode & UaStatusCodeMasks.BadSeverity) == 0)
                    _hierarchy.CompleteMethod(method, context, result, cancellationToken);
                lock (_manager.Server.EventReportGate) _manager.Server.RequireEventReports();
                return ValueTask.FromResult(result);
            }
            throw Invalid("No transition accepts this cause in the current state.");
        }
    }

    /// <summary>业务准备器返回的错误或损坏输出先规范化，不能在转换已经生效后才由外层Call发现签名错误。</summary>
    internal CallMethodResult PrepareMethod(UaNode method, UaMethodContext context)
    {
        var result = _options.MethodHandler == null ? new CallMethodResult() : _manager.Evaluate(_options.MethodHandler, context);
        return method.Method!.ValidateResult(_manager.Server.AddressSpace, result, context.SuppliedArguments.Length);
    }

    /// <summary>业务变量按派生限定名覆盖并复制实例值，标准状态、转换及方法保持类型声明身份。</summary>
    private void CreateVariables()
    {
        var variables = Members(_graph);
        foreach (var variable in variables.Values)
        {
            var path = variable.Node.BrowseName.Name!;
            var standard = variable.Node.BrowseName.NamespaceIndex == 0 ? path : null;
            CopyVariable(variable.Node, Node, "Variables/" + variable.Node.NodeId, variable.Reference, new HashSet<UaNodeId>(), standard, variable.Declarations);
        }
        foreach (var type in _graph.Types)
            foreach (var variable in Components(type.NodeId))
                if (variables.TryGetValue(variable.Node.BrowseName, out var effective)
                    && _variableBindings.TryGetValue(effective.Node.NodeId, out var instance)) _variableBindings[variable.Node.NodeId] = instance;
    }

    /// <summary>守卫实例各归其转换容器，重复浏览名不会使不同边沿共享可变表达式。</summary>
    private void CreateGuards()
    {
        foreach (var transition in _graph.OrderedTransitions)
        {
            if (transition.Guards.Length == 0) continue;
            var container = new UaNode(FieldId("Guards/" + transition.Canonical.NodeId), NodeClass.Object,
                new UaQualifiedName(NodeId.NamespaceIndex, "Guards_" + transition.Node.NodeId), transition.Node.DisplayName, typeDefinition: UaNodeIds.BaseObjectType,
                options: UaFileModel.ReadOnlyOptions(_options.NodeOptions));
            _nodes.Add(container); _references.Add(new(NodeId, UaNodeIds.HasComponent, container.NodeId));
            foreach (var guard in transition.Guards)
            {
                if (_variableBindings.TryGetValue(guard.NodeId, out var existing))
                    _references.Add(new(container.NodeId, UaNodeIds.HasComponent, existing.NodeId));
                else CopyVariable(guard, container, "Guards/" + transition.Canonical.NodeId + "/" + guard.NodeId, UaNodeIds.HasComponent, new HashSet<UaNodeId>());
                if (_expressions.ContainsKey(guard.NodeId)) continue;
                foreach (var property in UaStateMachineGraph.References(_manager.Server.AddressSpace, guard.NodeId, UaNodeIds.HasProperty))
                    if (property.BrowseName == new UaQualifiedName(0, "Expression")) _expressions.Add(guard.NodeId, _variableBindings[property.NodeId]);
            }
        }
    }

    /// <summary>递归展开类型和显式成员有环及总量边界，不复制值读取委托或借用源模型可变数组。</summary>
    private UaNode CopyVariable(UaNode declaration, UaNode parent, string path, UaNodeId reference, HashSet<UaNodeId> ancestors,
        string? standardPath = null, IReadOnlyList<UaNode>? declarations = null)
    {
        if (!ancestors.Add(declaration.NodeId) || ancestors.Count > 100 || _nodes.Count >= MaximumInstanceNodes)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The state machine instance variable graph is cyclic or too large.");
        if (declaration.NodeClass == NodeClass.Object && _manager.Server.AddressSpace.IsSubtypeOf(declaration.TypeDefinition, UaNodeIds.StateMachineType))
        {
            if (!_manager.Server.AddressSpace.IsReferenceSubtype(reference, UaNodeIds.HasComponent) || parent.NodeClass != NodeClass.Object)
                throw Invalid("A component state machine requires an Object parent and a HasComponent reference.");
            var component = new UaNode(FieldId(path), NodeClass.Object, declaration.BrowseName, declaration.DisplayName,
                typeDefinition: declaration.TypeDefinition, eventNotifier: EventNotifierType.SubscribeToEvents, options: _options.NodeOptions);
            (_componentMachines ??= new()).Add(new(component, parent, declarations ?? new[] { declaration }));
            foreach (var source in declarations ?? new[] { declaration }) BindMember(source.NodeId, component);
            ancestors.Remove(declaration.NodeId);
            return component;
        }
        UaNode node;
        if (standardPath != null && _fields.TryGetValue(standardPath, out var field))
        {
            if (declaration.NodeClass != NodeClass.Variable || declaration.DataType != field.DataType || declaration.ValueRank != field.ValueRank
                || !_manager.Server.AddressSpace.IsSubtypeOf(declaration.TypeDefinition, field.TypeDefinition))
                throw Invalid("An overridden standard state machine field has an incompatible type.");
            node = field;
        }
        else if (declaration.NodeClass == NodeClass.Method)
            node = CreateMemberMethod(declaration, parent, path, reference);
        else
        {
            if (declaration.NodeClass is not (NodeClass.Variable or NodeClass.Object))
                throw new UaException(UaStatusCodes.BadNotSupported, "A nested state machine member must be an object or variable.");
            node = new UaNode(FieldId(path), declaration.NodeClass, declaration.BrowseName, declaration.DisplayName, declaration.DataType,
                declaration.NodeClass == NodeClass.Variable ? UaValueOperations.Clone(declaration.Read(UaAttributeIds.Value)) : default,
                declaration.Writable, declaration.ValueRank, declaration.TypeDefinition,
                options: (_options.NodeOptions ?? new UaNodeOptions()) with
                {
                    ArrayDimensions = declaration.DimensionLimits?.AsSpan().ToArray(),
                    ValueReader = Behavior?.CreateReader(this, declaration, standardPath)
                });
            _nodes.Add(node); _references.Add(new(parent.NodeId, reference, node.NodeId));
        }
        declarations ??= new[] { declaration };
        foreach (var source in declarations) BindMember(source.NodeId, node);
        foreach (var child in MemberComponents(declarations))
        {
            if (declaration.NodeClass == NodeClass.Method && (_manager.Server.AddressSpace.IsReferenceSubtype(child.Reference, UaNodeIds.HasArgumentDescription)
                || child.Node.BrowseName.NamespaceIndex == 0 && child.Node.BrowseName.Name is "InputArguments" or "OutputArguments")) continue;
            var nextStandard = standardPath != null && child.Node.BrowseName.NamespaceIndex == 0 ? standardPath + "/" + child.Node.BrowseName.Name : null;
            if (Behavior?.Includes(child.Node, nextStandard) == false) continue;
            CopyVariable(child.Node, node, path + "/" + child.Node.NodeId, child.Reference, ancestors, nextStandard, child.Declarations);
        }
        ancestors.Remove(declaration.NodeId);
        return node;
    }

    /// <summary>类型根的业务对象、变量和属性按限定名覆盖，标准状态、转换和子机交给各自的图及层级逻辑。</summary>
    private Dictionary<UaQualifiedName, UaMachineMemberSources> Members(UaStateMachineGraph graph)
    {
        var result = new Dictionary<UaQualifiedName, UaMachineMemberSources>();
        foreach (var type in graph.Types)
            foreach (var member in Components(type.NodeId))
            {
                var node = member.Node;
                if (node.NodeClass == NodeClass.Method) continue;
                if (node.NodeClass == NodeClass.Object && (_manager.Server.AddressSpace.IsSubtypeOf(node.TypeDefinition, UaNodeIds.StateType)
                    || _manager.Server.AddressSpace.IsSubtypeOf(node.TypeDefinition, UaNodeIds.TransitionType)
                    || _manager.Server.AddressSpace.IsSubtypeOf(node.TypeDefinition, UaNodeIds.StateMachineType))) continue;
                var typeOnly = false;
                foreach (var field in UaConditionDeclarations.Fields) if (field.Id == node.NodeId && field.TypeOnly) { typeOnly = true; break; }
                if (!typeOnly && (Behavior?.Includes(node, node.BrowseName.NamespaceIndex == 0 ? node.BrowseName.Name : null) ?? true))
                    MergeMember(result, node, member.Reference);
            }
        return result;
    }

    /// <summary>对象和变量的实际子声明保留引用类别，重复限定名在实例构造之前拒绝。</summary>
    private List<(UaNode Node, UaNodeId Reference)> Components(UaNodeId owner)
    {
        var result = new List<(UaNode Node, UaNodeId Reference)>();
        var names = new HashSet<UaQualifiedName>();
        var space = _manager.Server.AddressSpace;
        foreach (var reference in new[] { UaNodeIds.HasProperty, UaNodeIds.HasComponent })
            foreach (var item in space.Browse(new BrowseDescription
            {
                NodeId = owner,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = reference,
                IncludeSubtypes = true,
                ResultMask = UaBrowseResultMasks.All
            }))
            {
                if (item.NodeId.ServerIndex != 0 || item.NodeId.NamespaceUri != null)
                    throw new UaException(UaStatusCodes.BadNotSupported, "A state machine instance member cannot reference a remote declaration.");
                if (!space.TryGetNode(item.NodeId.NodeId, out var node) || node == null) throw Invalid("A state machine member declaration is missing.");
                if (!names.Add(node.BrowseName)) throw Invalid("A state machine member has ambiguous child browse names.");
                result.Add((node, item.ReferenceTypeId));
            }
        return result;
    }

    /// <summary>先合并有效类型的全部祖先，再按基声明到派生声明补显式成员，覆盖不丢弃原声明的子属性。</summary>
    private Dictionary<UaQualifiedName, UaMachineMemberSources>.ValueCollection MemberComponents(IReadOnlyList<UaNode> declarations)
    {
        var result = new Dictionary<UaQualifiedName, UaMachineMemberSources>();
        var types = MemberTypes(declarations[declarations.Count - 1]);
        for (var index = types.Count - 1; index >= 0; index--)
            foreach (var member in Components(types[index].NodeId)) MergeMember(result, member.Node, member.Reference);
        foreach (var declaration in declarations)
            foreach (var member in Components(declaration.NodeId)) MergeMember(result, member.Node, member.Reference);
        return result.Values;
    }

    /// <summary>普通对象与变量只允许单一有界类型链，循环和非同类类型定义在安装前拒绝。</summary>
    private List<UaNode> MemberTypes(UaNode declaration)
    {
        var result = new List<UaNode>();
        if (declaration.NodeClass is not (NodeClass.Object or NodeClass.Variable) || declaration.TypeDefinition.IsNull) return result;
        var kind = declaration.NodeClass == NodeClass.Object ? NodeClass.ObjectType : NodeClass.VariableType;
        var space = _manager.Server.AddressSpace; var id = declaration.TypeDefinition;
        var visited = new HashSet<UaNodeId>();
        while (!id.IsNull)
        {
            if (result.Count >= 64 || !visited.Add(id))
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The state machine member type hierarchy is cyclic or too deep.");
            var type = UaStateMachineGraph.RequireNode(space, id, kind); result.Add(type);
            var parents = UaStateMachineGraph.References(space, id, UaNodeIds.HasSubtype, BrowseDirection.Inverse);
            if (parents.Count > 1) throw Invalid("A state machine member type requires a unique supertype.");
            id = parents.Count == 0 ? default : parents[0].NodeId;
        }
        return result;
    }

    /// <summary>同层限定名已由Components去歧义，继承覆盖必须保留节点类别及原引用语义。</summary>
    private void MergeMember(Dictionary<UaQualifiedName, UaMachineMemberSources> members, UaNode node, UaNodeId reference)
    {
        if (members.TryGetValue(node.BrowseName, out var previous))
        {
            if (previous.Node.NodeClass != node.NodeClass || previous.Reference != reference)
                throw Invalid("An inherited state machine member has an incompatible node or reference class.");
            var space = _manager.Server.AddressSpace;
            if (!previous.Node.TypeDefinition.IsNull && !space.IsSubtypeOf(node.TypeDefinition, previous.Node.TypeDefinition)
                || node.NodeClass == NodeClass.Variable && !previous.Node.DataType.IsNull
                    && !space.DeclarationNarrows(node.DataType, node.ValueRank, node.DimensionLimits,
                        previous.Node.DataType, previous.Node.ValueRank, previous.Node.DimensionLimits))
                throw Invalid("An inherited state machine member widens its type, rank or dimension contract.");
            if (!previous.Declarations.Contains(node)) previous.Declarations.Add(node);
            members[node.BrowseName] = previous with { Node = node };
        }
        else members.Add(node.BrowseName, new(node, reference, new List<UaNode> { node }));
    }

    /// <summary>只有唯一声明到实例映射才可供AttributeOperand使用，重复路径必须改用完整浏览路径。</summary>
    private void BindMember(UaNodeId declaration, UaNode node)
    {
        if (_ambiguousBindings?.Contains(declaration) == true) return;
        if (_variableBindings.TryGetValue(declaration, out var existing) && !ReferenceEquals(existing, node))
        {
            _variableBindings.Remove(declaration); (_ambiguousBindings ??= new()).Add(declaration);
        }
        else _variableBindings[declaration] = node;
    }

    /// <summary>普通组件方法使用真实父对象、源生成参数codec和现有宿主准备器，不冒充转换原因。</summary>
    private UaNode CreateMemberMethod(UaNode declaration, UaNode parent, string path, UaNodeId reference)
    {
        if (parent.NodeClass != NodeClass.Object || !_manager.Server.AddressSpace.IsReferenceSubtype(reference, UaNodeIds.HasComponent))
            throw Invalid("A nested method must be a component of an Object instance.");
        var signature = declaration.Method ?? UaStateMachineGraph.MethodSignature(_manager.Server.AddressSpace, declaration);
        if (signature.OutputCount != 0 && _options.MethodHandler == null)
            throw new UaException(UaStatusCodes.BadNotSupported, "A nested method with outputs requires a host method implementation.");
        UaNode? node = null;
        var method = signature.Bind((context, cancellation) => InvokeMember(parent, node!, context, cancellation));
        method.Executable = false;
        node = new UaNode(FieldId(path), NodeClass.Method, declaration.BrowseName, declaration.DisplayName, method: method,
            options: UaFileModel.ReadOnlyOptions(_options.NodeOptions));
        _memberMethods.Add(node); _nodes.Add(node); _references.Add(new(parent.NodeId, reference, node.NodeId));
        if (method.InputCount != 0) AddArguments(node, true);
        if (method.OutputCount != 0) AddArguments(node, false);
        for (var index = 0; index < method.OptionalInputCount; index++)
        {
            var optional = method.CreateOptionalInputNode(FieldId(path + "/Optional/" + index), index, UaFileModel.ReadOnlyOptions(_options.NodeOptions));
            _nodes.Add(optional); _references.Add(new(node.NodeId, UaNodeIds.HasOptionalInputArgumentDescription, optional.NodeId));
        }
        return node;
    }

    /// <summary>非转换方法不隐式改变机器状态或程序诊断，取消和模型结构验证仍服从整个实例生命周期。</summary>
    private ValueTask<CallMethodResult> InvokeMember(UaNode parent, UaNode method, UaMethodContext context, CancellationToken cancellationToken)
    {
        lock (_manager.Gate)
        {
            Require(); cancellationToken.ThrowIfCancellationRequested();
            if (parent.IsDeleted || method.IsDeleted || context.ObjectId != parent.NodeId || context.MethodId != method.NodeId)
                throw new UaException(UaStatusCodes.BadMethodInvalid, "The nested method requires its original component instance.");
            var result = PrepareMethod(method, context);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_manager.Server.EventReportGate) _manager.Server.RequireEventReports();
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>冷路径只保存结构和类型，不把可写值或Expression正文纳入重建条件。</summary>
    private List<UaMachineMember> CaptureMembers(UaStateMachineGraph graph)
    {
        var result = new List<UaMachineMember>();
        var ancestors = new HashSet<UaNodeId>();
        foreach (var member in Members(graph).Values) CaptureMember(member.Node, default, member.Reference, result, ancestors, member.Declarations);
        var guards = new HashSet<UaNodeId>();
        foreach (var transition in graph.OrderedTransitions)
            foreach (var guard in transition.Guards)
                if (guards.Add(guard.NodeId)) CaptureMember(guard, default, UaNodeIds.HasGuard, result, ancestors);
        return result;
    }

    /// <summary>递归结构受与实例相同的深度及节点边界限制，节点同身份替代也视为合同改变。</summary>
    private void CaptureMember(UaNode node, UaNodeId parent, UaNodeId reference, List<UaMachineMember> members, HashSet<UaNodeId> ancestors,
        IReadOnlyList<UaNode>? declarations = null)
    {
        if (!ancestors.Add(node.NodeId) || ancestors.Count > 100 || members.Count >= MaximumInstanceNodes)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The state machine member contract is cyclic or too large.");
        var signature = node.NodeClass == NodeClass.Method ? node.Method ?? UaStateMachineGraph.MethodSignature(_manager.Server.AddressSpace, node) : null;
        members.Add(new(node, parent, reference, node.BrowseName, node.DataType, node.ValueRank, node.TypeDefinition, node.Writable, node.DimensionLimits, signature));
        declarations ??= new[] { node };
        foreach (var source in declarations)
            if (!ReferenceEquals(source, node)) members.Add(new(source, node.NodeId, reference, source.BrowseName, source.DataType,
                source.ValueRank, source.TypeDefinition, source.Writable, source.DimensionLimits));
        foreach (var type in MemberTypes(node))
            members.Add(new(type, node.NodeId, UaNodeIds.HasTypeDefinition, type.BrowseName, type.DataType, type.ValueRank, default, type.Writable, type.DimensionLimits));
        if (node.NodeClass == NodeClass.Object && _manager.Server.AddressSpace.IsSubtypeOf(node.TypeDefinition, UaNodeIds.StateMachineType))
        {
            ancestors.Remove(node.NodeId);
            return;
        }
        foreach (var child in MemberComponents(declarations)) CaptureMember(child.Node, node.NodeId, child.Reference, members, ancestors, child.Declarations);
        if (members.Count > MaximumInstanceNodes)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The state machine member contract capacity was exceeded.");
        ancestors.Remove(node.NodeId);
    }

    /// <summary>转换事件包含真实来源、首次声明Id、编号和完整字段路径，不能只发送一个自定义消息。</summary>
    internal UaEvent CreateEvent(UaNodeId type, UaMachineTransition transition, DateTime time, UaEventField[]? additionalFields = null, bool completedRemoval = false)
    {
        if (!_manager.Server.AddressSpace.IsSubtypeOf(type, UaNodeIds.TransitionEventType))
            return new(Node, type, NodeId, _options.Name, time, transition.Node.DisplayName, UaEvent.MinimumSeverity, additionalFields, completedRemoval);

        var from = transition.FromEndpoint.State;
        var to = transition.ToEndpoint.State;
        return new(Node, type, NodeId, _options.Name, time, transition.Node.DisplayName, UaEvent.MinimumSeverity, additionalFields, completedRemoval,
            fixedFields: [
                new(FromStateKeys.Text, new(UaBuiltInType.LocalizedText, from.Node.DisplayName)),
                new(FromStateKeys.Id, new(UaBuiltInType.NodeId, from.Canonical.NodeId)),
                new(FromStateKeys.Name, new(UaBuiltInType.QualifiedName, from.Node.BrowseName)),
                new(FromStateKeys.Number, UaVariant.FromUInt32(from.Number)),
                new(FromStateKeys.EffectiveDisplayName, new(UaBuiltInType.LocalizedText, from.Node.DisplayName)),
                new(ToStateKeys.Text, new(UaBuiltInType.LocalizedText, to.Node.DisplayName)),
                new(ToStateKeys.Id, new(UaBuiltInType.NodeId, to.Canonical.NodeId)),
                new(ToStateKeys.Name, new(UaBuiltInType.QualifiedName, to.Node.BrowseName)),
                new(ToStateKeys.Number, UaVariant.FromUInt32(to.Number)),
                new(ToStateKeys.EffectiveDisplayName, new(UaBuiltInType.LocalizedText, to.Node.DisplayName)),
                new(TransitionKeys.Text, new(UaBuiltInType.LocalizedText, transition.Node.DisplayName)),
                new(TransitionKeys.Id, new(UaBuiltInType.NodeId, transition.Canonical.NodeId)),
                new(TransitionKeys.Name, new(UaBuiltInType.QualifiedName, transition.Node.BrowseName)),
                new(TransitionKeys.Number, UaVariant.FromUInt32(transition.Number)),
                new(TransitionKeys.Time, UaVariant.FromDateTime(time)),
                new(TransitionKeys.EffectiveTime, UaVariant.FromDateTime(time))
            ]);
    }

    /// <summary>首次声明身份、显示名和状态编号按起点或终点的标准属性发布。</summary>
    private static (string Text, string Id, string Name, string Number, string EffectiveDisplayName) StateFieldKeys(string state)
        => (EventKey(state), EventKey(state, "Id"), EventKey(state, "Name"), EventKey(state, "Number"), EventKey(state, "EffectiveDisplayName"));

    /// <summary>生成与事件过滤器一致的限定键，子字段是独立的 BrowseName 段。</summary>
    private static string EventKey(string root, string? child = null)
        => UaEvent.FieldKey(child == null ? [new(0, root)] : [new(0, root), new(0, child)], UaAttributeIds.Value);

    /// <summary>抽象事件不能直接报告，宿主提供的具体事件必须满足声明效果的继承约束。</summary>
    private void RequireEventType(UaNodeId id, UaNodeId expected)
    {
        var type = UaStateMachineGraph.RequireNode(_manager.Server.AddressSpace, id, NodeClass.ObjectType);
        if (type.IsAbstract || !_manager.Server.AddressSpace.IsSubtypeOf(id, expected))
            throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "A transition report requires a concrete subtype of its declared event effect.");
    }

    /// <summary>实例字段身份包含完整根身份，不依赖散落的数字NodeId或进程内计数器。</summary>
    private UaNodeId FieldId(string path) => new("StateMachine/" + NodeId + "/" + path, NodeId.NamespaceIndex);
    /// <summary>状态、守卫及Choice拒绝保留明确的状态机协议错误。</summary>
    private static UaException Invalid(string message) => new(UaStatusCodes.BadInvalidState, message);
}

/// <summary>跨线程发布的单份动态视图，稳定数组仅由实例内部读取和编码。</summary>
internal sealed record UaMachineView(UaStateMachineSnapshot Snapshot, UaVariant States, UaVariant Transitions);

/// <summary>表达式缓存独占已编译正文，编码身份或正文内容变化时重新编译计划。</summary>
internal sealed record UaMachineGuardCache(UaExtensionObject Encoded, UaStateMachineGuardPlan Plan);

/// <summary>实例成员的静态合同不包含可写值，模型变化时按原对象和结构完整校验。</summary>
internal readonly record struct UaMachineMember(UaNode Node, UaNodeId Parent, UaNodeId Reference,
    UaQualifiedName Name, UaNodeId DataType, int Rank, UaNodeId TypeDefinition, bool Writable, uint[]? Dimensions, UaMethod? Signature = null)
{
    /// <summary>签名采用内容比较，重新解码产生的等价Argument对象不构成模型变化。</summary>
    internal bool Matches(UaMachineMember other) => (this with { Signature = null, Dimensions = null }) == (other with { Signature = null, Dimensions = null })
        && (Dimensions == null ? other.Dimensions == null : other.Dimensions != null && Dimensions.AsSpan().SequenceEqual(other.Dimensions))
        && (Signature == null ? other.Signature == null : other.Signature != null && Signature.HasSameSignature(other.Signature));
}

/// <summary>同一有效成员保留全部继承声明，后续递归合并不会丢失被覆盖声明的子属性。</summary>
internal sealed record UaMachineMemberSources(UaNode Node, UaNodeId Reference, List<UaNode> Declarations);
