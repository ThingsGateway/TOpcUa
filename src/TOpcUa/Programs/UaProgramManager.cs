using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>程序类型和调用实例的独立目录，共用状态机模型事务和服务器停止边界，不创建调度器。</summary>
public sealed class UaProgramManager
{
    /// <summary>程序祖先与通用状态图使用相同的64层上限，注册即拒绝永远无法实例化的类型。</summary>
    private const int MaximumTypeDepth = 64;
    /// <summary>所属服务器提供模型、事件、时钟及通用状态机树。</summary>
    internal UaServer Server { get; }
    /// <summary>类型和实例目录只在地址空间写入协调门中访问。</summary>
    internal object Gate => Server.AddressSpace.ModelUpdateGate;
    /// <summary>每个类型注册拥有自己的具体事件和结果合同。</summary>
    private readonly Dictionary<UaNodeId, UaProgramType> _types = new();
    /// <summary>程序根身份到原句柄，全部子机仍由通用状态机目录计入容量。</summary>
    private readonly Dictionary<UaNodeId, UaProgram> _programs = new();
    /// <summary>停止永久关闭目录，不允许旧句柄触发懒创建。</summary>
    private bool _stopped;

    /// <summary>懒创建目录本身没有模型副作用，锁序仍由具体写入口统一建立。</summary>
    internal UaProgramManager(UaServer server) => Server = server;

    /// <summary>当前存活程序调用数，不把子机重复计为程序。</summary>
    public int Count { get { lock (Gate) return _programs.Count; } }

    /// <summary>取得目录仍拥有的原程序句柄，可将真实组件机器身份提升为含诊断和结果的程序API。</summary>
    public UaProgram Get(UaNodeId nodeId)
    {
        lock (Gate)
        {
            if (_stopped) throw new UaException(UaStatusCodes.BadSessionClosed, "The program manager has stopped.");
            if (!_programs.TryGetValue(nodeId, out var program))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The program is no longer registered.");
            _ = program.Current;
            return program;
        }
    }

    /// <summary>定义一个真实业务派生类型、容量属性、具体事件和可选Create方法，整份模型原子安装。</summary>
    public UaNodeId DefineType(UaProgramTypeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.NodeId.IsNull || options.NodeId.NamespaceIndex == 0 || string.IsNullOrWhiteSpace(options.Name) || options.Name.Length > 256)
            throw new ArgumentException("A program type requires a business identity and a bounded nonempty name.");
        lock (Gate)
        {
            RequireMutation();
            EnsureBase();
            if (!_types.TryGetValue(options.BaseType, out var parent) || !IsCurrent(parent))
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "The program base type is not registered.");
            var depth = 0;
            foreach (var _ in Ancestors(parent)) depth++;
            if (depth >= MaximumTypeDepth)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The program type hierarchy is too deep.");
            Register(options, false);
            return options.NodeId;
        }
    }

    /// <summary>本地可信创建不受Creatable限制；客户端Create沿原方法上下文保存真实创建来源。</summary>
    public UaProgram Create(UaProgramOptions options) => Create(options, null);

    /// <summary>容量和结果合同先验证，再由通用引擎一次安装包含初态的完整程序树。</summary>
    private UaProgram Create(UaProgramOptions options, UaMethodContext? origin)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (Gate)
        {
            RequireMutation();
            EnsureBase();
            if (!_types.TryGetValue(options.TypeDefinition, out var type) || !IsCurrent(type))
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "The program type is not registered.");
            if (options.InitialState != UaNodeIds.ProgramStateMachineTypeReady && options.InitialState != UaNodeIds.ProgramStateMachineTypeHalted)
                throw new UaException(UaStatusCodes.BadInvalidState, "A program initial state must be Ready or Halted.");
            foreach (var ancestor in Ancestors(type))
                if (ancestor.Count >= ancestor.Options.MaximumInstances)
                    throw new UaException(UaStatusCodes.BadResourceUnavailable, "The program type instance capacity has been reached.");
            var frozen = options with { ControlMethods = options.ControlMethods?.AsSpan().ToArray(), NodeOptions = UaFileModel.CopyOptions(options.NodeOptions) };
            var behavior = new UaProgramBehavior(this, type, frozen, origin);
            var machine = Server.StateMachines.Create(new UaStateMachineOptions
            {
                NodeId = frozen.NodeId,
                Name = frozen.Name,
                TypeDefinition = frozen.TypeDefinition,
                ParentId = frozen.ParentId,
                NodeOptions = frozen.NodeOptions,
                GuardEvaluator = frozen.GuardEvaluator,
                MethodHandler = frozen.MethodHandler,
                InitialState = frozen.InitialState,
                Behavior = behavior,
                CreationContext = origin
            });
            return _programs[machine.NodeId];
        }
    }

    /// <summary>组件程序采用自己注册类型的默认生命周期及准备器，真实路径身份和父对象不能由默认配置改写。</summary>
    internal UaStateMachineOptions PrepareComponent(UaStateMachineOptions options, bool stateOwned)
    {
        RequireMutation();
        if (!_types.TryGetValue(options.TypeDefinition, out var type) || !IsCurrent(type))
            throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "The component program type is not registered.");
        var defaults = type.Options.InstanceDefaults ?? new UaProgramOptions { NodeId = options.NodeId, Name = options.Name };
        if (defaults.InitialState != UaNodeIds.ProgramStateMachineTypeReady && defaults.InitialState != UaNodeIds.ProgramStateMachineTypeHalted)
            throw new UaException(UaStatusCodes.BadInvalidState, "A component program initial state must be Ready or Halted.");
        var frozen = defaults with
        {
            NodeId = options.NodeId,
            Name = options.Name,
            TypeDefinition = options.TypeDefinition,
            ParentId = options.ParentId,
            NodeOptions = UaFileModel.CopyOptions(defaults.NodeOptions ?? options.NodeOptions),
            ControlMethods = defaults.ControlMethods?.AsSpan().ToArray(),
            Deletable = !stateOwned && defaults.Deletable
        };
        return options with
        {
            InitialState = frozen.InitialState,
            NodeOptions = frozen.NodeOptions,
            EventType = default,
            GuardEvaluator = frozen.GuardEvaluator,
            MethodHandler = frozen.MethodHandler,
            Behavior = new UaProgramBehavior(this, type, frozen, options.CreationContext)
        };
    }

    /// <summary>整组全部程序及派生类型共享祖先配额，使用临时累计表而不在失败安装期间预扣真实数量。</summary>
    internal void ValidateInstallation(IReadOnlyList<UaStateMachine> machines)
    {
        var additions = new Dictionary<UaProgramType, uint>();
        foreach (var machine in machines)
            if (machine.Behavior is UaProgramBehavior behavior)
            {
                if (!IsCurrent(behavior.Type))
                    throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "A program installation lost its original type.");
                foreach (var ancestor in Ancestors(behavior.Type))
                    additions[ancestor] = additions.TryGetValue(ancestor, out var count) ? count + 1 : 1;
            }
        foreach (var addition in additions)
            if (addition.Key.Count > addition.Key.Options.MaximumInstances
                || addition.Value > addition.Key.Options.MaximumInstances - addition.Key.Count)
                throw new UaException(UaStatusCodes.BadResourceUnavailable, "The program ownership group exceeds its type instance capacity.");
    }

    /// <summary>所有模型完成安装后才发布专属句柄，容量已按整组校验，普通状态转换不经过此目录路径。</summary>
    internal void Installed(UaStateMachine machine, UaProgramType type, bool deletable)
    {
        _programs.Add(machine.NodeId, new UaProgram(this, machine, deletable));
        foreach (var ancestor in Ancestors(type)) UpdateCount(ancestor, true);
    }

    /// <summary>宿主显式删除允许任意程序状态，但必须是本目录仍拥有的原实例。</summary>
    internal void Remove(UaProgram program)
    {
        lock (Gate)
        {
            RequireMutation();
            if (!_programs.TryGetValue(program.NodeId, out var current) || !ReferenceEquals(program, current))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The program is no longer registered.");
            Server.StateMachines.RemoveWithOwnership(program.Machine);
        }
    }

    /// <summary>DeleteNodes服务只允许可删除且停止的程序根，实例内部字段不可绕过整个生命周期单独删除。</summary>
    internal uint? DeleteFromClient(UaNodeId id)
    {
        lock (Gate)
        {
            RequireMutation();
            if (_programs.TryGetValue(id, out var program))
            {
                if (!program.Deletable) return UaStatusCodes.BadNoDeleteRights;
                if (program.Current.StateId != UaNodeIds.ProgramStateMachineTypeHalted) return UaStatusCodes.BadInvalidState;
                Server.StateMachines.RemoveWithOwnership(program.Machine);
                return UaStatusCodes.Good;
            }
            foreach (var owner in _programs.Values)
                foreach (var node in owner.Machine.Hierarchy.Nodes) if (node.NodeId == id) return UaStatusCodes.BadNoDeleteRights;
            return null;
        }
    }

    /// <summary>首次真正使用时注册标准基类型的默认生命周期，事件放业务命名空间，标准类型身份保持不变。</summary>
    private void EnsureBase()
    {
        if (!_types.ContainsKey(UaNodeIds.ProgramStateMachineType))
            Register(new UaProgramTypeOptions { NodeId = UaNodeIds.ProgramStateMachineType, Name = "ProgramStateMachineType" }, true);
    }

    /// <summary>静态类型合同与具体事件一次构造；Create只提供本类型固定默认配置，不接受任意运行期委托。</summary>
    private void Register(UaProgramTypeOptions options, bool standard)
    {
        var space = Server.AddressSpace;
        if (_types.ContainsKey(options.NodeId)) throw new UaException(UaStatusCodes.BadNodeIdExists, "The program type is already registered.");
        var validator = new UaMethod(null, options.FinalResultFields, static (_, _) => ValueTask.FromResult(new CallMethodResult()));
        var fields = validator.CopyArguments(false);
        var inherited = !standard ? _types[options.BaseType] : null;
        if (options.FinalResultFields == null && inherited != null) fields = inherited.ResultFields;
        var snapshot = options with
        {
            FinalResultFields = null,
            NodeOptions = UaFileModel.CopyOptions(options.NodeOptions),
            InstanceDefaults = options.InstanceDefaults is { } defaults ? defaults with { ControlMethods = defaults.ControlMethods?.AsSpan().ToArray(), NodeOptions = UaFileModel.CopyOptions(defaults.NodeOptions) } : null
        };
        var nodes = new List<UaNode>();
        var references = new List<UaModelReference>();
        var type = standard ? UaStateMachineGraph.RequireNode(space, options.NodeId, NodeClass.ObjectType)
            : new UaNode(options.NodeId, NodeClass.ObjectType, new UaQualifiedName(options.NodeId.NamespaceIndex, options.Name), new UaLocalizedText(options.Name), options: snapshot.NodeOptions);
        if (!standard) { nodes.Add(type); references.Add(new(options.BaseType, UaNodeIds.HasSubtype, type.NodeId)); }
        var propertyNodes = new Dictionary<string, UaNode>(StringComparer.Ordinal);
        foreach (var property in new (string Name, UaVariant Value)[] { ("Creatable", UaVariant.FromBoolean(options.Creatable)),
            ("InstanceCount", UaVariant.FromUInt32(0)), ("MaxInstanceCount", UaVariant.FromUInt32(options.MaximumInstances)),
            ("MaxRecycleCount", UaVariant.FromUInt32(options.MaximumRecycleCount)) })
        {
            UaNode node;
            if (standard)
            {
                node = FindStandardProperty(property.Name);
                node.UpdateValue(new UaDataValue(property.Value));
            }
            else
            {
                node = new UaNode(TypeId(options.NodeId, property.Name), NodeClass.Variable, new UaQualifiedName(0, property.Name),
                    new UaLocalizedText(property.Name), property.Value.Type == UaBuiltInType.Boolean ? UaNodeIds.Boolean : UaNodeIds.UInt32,
                    new UaDataValue(property.Value), typeDefinition: UaNodeIds.PropertyType, options: UaFileModel.ReadOnlyOptions(snapshot.NodeOptions));
                nodes.Add(node); references.Add(new(type.NodeId, UaNodeIds.HasProperty, node.NodeId));
            }
            propertyNodes.Add(property.Name, node);
        }
        var eventId = TypeId(options.NodeId, "TransitionEvent");
        var auditId = TypeId(options.NodeId, "AuditTransitionEvent");
        foreach (var item in new[] { (eventId, UaNodeIds.ProgramTransitionEventType, "ProgramTransitionEvent"), (auditId, UaNodeIds.AuditProgramTransitionEventType, "ProgramAuditTransitionEvent") })
        {
            nodes.Add(new UaNode(item.Item1, NodeClass.ObjectType, new UaQualifiedName(item.Item1.NamespaceIndex, item.Item3),
                new UaLocalizedText(item.Item3), options: UaFileModel.ReadOnlyOptions(snapshot.NodeOptions)));
            references.Add(new(item.Item2, UaNodeIds.HasSubtype, item.Item1)); references.Add(new(type.NodeId, UaNodeIds.GeneratesEvent, item.Item1));
        }
        var slots = new Dictionary<UaNodeId, int>();
        if (!standard && (fields.Length != 0 || options.FinalResultFields != null))
        {
            var container = new UaNode(TypeId(type.NodeId, "FinalResultData"), NodeClass.Object, new UaQualifiedName(0, "FinalResultData"),
                new UaLocalizedText("FinalResultData"), typeDefinition: UaNodeIds.BaseObjectType);
            nodes.Add(container); references.Add(new(type.NodeId, UaNodeIds.HasComponent, container.NodeId));
            for (var index = 0; index < fields.Length; index++)
            {
                var field = fields[index]; var id = TypeId(type.NodeId, "FinalResultData/" + index);
                nodes.Add(new UaNode(id, NodeClass.Variable, new UaQualifiedName(type.NodeId.NamespaceIndex, field.Name), field.Description,
                    field.DataType, valueRank: field.ValueRank, typeDefinition: UaNodeIds.BaseDataVariableType,
                    options: new UaNodeOptions { ArrayDimensions = field.ArrayDimensions }));
                references.Add(new(container.NodeId, UaNodeIds.HasComponent, id)); slots.Add(id, index);
            }
        }
        else if (inherited != null) foreach (var item in inherited.ResultSlots) slots.Add(item.Key, item.Value);
        var registration = new UaProgramType
        {
            Node = type,
            Options = snapshot,
            ResultFields = fields,
            ResultSlots = slots,
            OwnedNodes = nodes.AsReadOnly(),
            EventType = eventId,
            AuditType = auditId,
            CountNode = propertyNodes["InstanceCount"]
        };
        if (options.Creatable) AddCreate(registration, nodes, references);
        space.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        _types.Add(type.NodeId, registration);
    }

    /// <summary>Create为Part3允许的类型创建入口，具体有序参数由本类型明示，实际Session来自Call上下文。</summary>
    private void AddCreate(UaProgramType type, List<UaNode> nodes, List<UaModelReference> references)
    {
        var id = TypeId(type.Node.NodeId, "Create");
        var method = new UaMethod(new[] { new Argument { Name = "RequestedNodeId", DataType = UaNodeIds.NodeId, ValueRank = UaValueRanks.Scalar },
            new Argument { Name = "Name", DataType = UaNodeIds.String, ValueRank = UaValueRanks.Scalar } },
            new[] { new Argument { Name = "ProgramId", DataType = UaNodeIds.NodeId, ValueRank = UaValueRanks.Scalar } },
            (context, cancellation) => CreateFromMethod(type, context, cancellation));
        nodes.Add(new UaNode(id, NodeClass.Method, new UaQualifiedName(0, "Create"), new UaLocalizedText("Create"), method: method,
            options: UaFileModel.ReadOnlyOptions(type.Options.NodeOptions)));
        references.Add(new(type.Node.NodeId, UaNodeIds.HasComponent, id));
        foreach (var input in new[] { true, false })
        {
            var argument = method.CreateArgumentsNode(TypeId(type.Node.NodeId, input ? "Create/InputArguments" : "Create/OutputArguments"), input,
                UaFileModel.ReadOnlyOptions(type.Options.NodeOptions));
            nodes.Add(argument); references.Add(new(id, UaNodeIds.HasProperty, argument.NodeId));
        }
    }

    /// <summary>类型Create只允许原类型作为ObjectId，创建参数经过UaMethod固定签名验证后才产生模型副作用。</summary>
    private ValueTask<CallMethodResult> CreateFromMethod(UaProgramType type, UaMethodContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (Gate)
        {
            RequireMutation();
            if (context.ObjectId != type.Node.NodeId || !_types.TryGetValue(type.Node.NodeId, out var current) || !ReferenceEquals(type, current) || type.Node.IsDeleted)
                throw new UaException(UaStatusCodes.BadMethodInvalid, "The Create method requires its original program type.");
            var id = (UaNodeId)context.InputArguments.Span[0].Value!;
            var name = (string)context.InputArguments.Span[1].Value!;
            var defaults = type.Options.InstanceDefaults ?? new UaProgramOptions { NodeId = id, Name = name };
            var program = Create(defaults with { NodeId = id, Name = name, TypeDefinition = type.Node.NodeId }, context);
            return ValueTask.FromResult(new CallMethodResult { OutputArguments = new[] { new UaVariant(UaBuiltInType.NodeId, program.NodeId) } });
        }
    }

    /// <summary>标准类型已有只读属性，注册只设置当前值，不制造第二套namespace零身份。</summary>
    private UaNode FindStandardProperty(string name)
    {
        foreach (var field in UaConditionDeclarations.Fields)
            if (field.Owner == UaNodeIds.ProgramStateMachineType && field.Path == name)
                return UaStateMachineGraph.RequireNode(Server.AddressSpace, field.Id, NodeClass.Variable);
        throw new UaException(UaStatusCodes.BadNodeIdUnknown, "A standard program type property is missing.");
    }

    /// <summary>祖先计数让派生类型也服从基类型容量，最多64层且仅沿目录中固定的注册链。</summary>
    private IEnumerable<UaProgramType> Ancestors(UaProgramType type)
    {
        for (var depth = 0; ; depth++)
        {
            if (depth >= MaximumTypeDepth) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The program type hierarchy is too deep.");
            yield return type;
            if (type.Node.NodeId == UaNodeIds.ProgramStateMachineType) yield break;
            type = _types[type.Options.BaseType];
        }
    }

    /// <summary>原类型及其全部辅助节点和祖先必须仍由目录拥有，同身份替代不继承旧合同。</summary>
    private bool IsCurrent(UaProgramType type)
    {
        foreach (var ancestor in Ancestors(type))
        {
            if (ancestor.Node.IsDeleted) return false;
            foreach (var node in ancestor.OwnedNodes) if (node.IsDeleted) return false;
        }
        return true;
    }

    /// <summary>只在创建和退场改变真实数量，普通状态转换不遍历类型或重写类型属性。</summary>
    private void UpdateCount(UaProgramType type, bool add)
    {
        type.Count = add ? checked(type.Count + 1) : type.Count - 1;
        if (!type.CountNode.IsDeleted) type.CountNode.UpdateValue(new UaDataValue(UaVariant.FromUInt32(type.Count), SourceTimestamp: Server.TimeProvider.GetUtcNow().UtcDateTime));
    }

    /// <summary>外部模型删除或替代使旧句柄退场，并清除该程序仍拥有的其余节点，避免遗留无引擎结果。</summary>
    internal void ModelChanged()
    {
        lock (Gate)
        {
            if (_stopped) return;
            List<UaNode>? removed = null;
            foreach (var pair in _programs)
            {
                var program = pair.Value;
                if (!program.Machine.IsRetired && program.Machine.Hierarchy.IsCurrent && IsCurrent(_types[program.Machine.Node.TypeDefinition])) continue;
                _programs.Remove(pair.Key);
                foreach (var ancestor in Ancestors(_types[program.Machine.Node.TypeDefinition])) UpdateCount(ancestor, false);
                if (!program.Machine.IsRetired) (removed ??= new()).AddRange(program.Machine.Hierarchy.Nodes);
            }
            List<UaNodeId>? retired = null;
            foreach (var pair in _types)
                if (!IsCurrent(pair.Value)) { (retired ??= new()).Add(pair.Key); (removed ??= new()).AddRange(pair.Value.OwnedNodes); }
            if (retired != null) foreach (var id in retired) _types.Remove(id);
            if (removed != null) Server.AddressSpace.RemoveOwnedNodes(removed);
        }
    }

    /// <summary>所有公开写入口先经过通用禁止重入检查，准备器不能通过程序目录间接修改模型。</summary>
    private void RequireMutation()
    {
        if (_stopped) throw new UaException(UaStatusCodes.BadSessionClosed, "The program manager has stopped.");
        Server.StateMachines.RequireMutation();
    }

    /// <summary>停机释放程序目录，实例和子机随后由共用状态机目录统一关闭。</summary>
    internal void Stop()
    {
        lock (Gate) { _stopped = true; _programs.Clear(); _types.Clear(); }
    }

    /// <summary>类型辅助节点使用完整类型身份，标准根类型的辅助对象放业务命名空间。</summary>
    private static UaNodeId TypeId(UaNodeId type, string path) => new("ProgramType/" + type + "/" + path, type.NamespaceIndex == 0 ? (ushort)1 : type.NamespaceIndex);
}
