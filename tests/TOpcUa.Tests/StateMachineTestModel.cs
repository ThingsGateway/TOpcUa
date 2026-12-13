using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>在服务器地址空间安装业务状态机类型及其状态、转换和方法，供测试创建实例并驱动转换。</summary>
internal sealed class StateMachineTestModel
{
    /// <summary>状态及转换故意不按数组下标编号，用于识别错误的线上身份推算。</summary>
    internal const uint InitialNumber = 17, ReadyNumber = 29, ChoiceNumber = 41, StartNumber = 101, BackNumber = 203,
        ChooseNumber = 307, FallbackNumber = 409;
    /// <summary>业务限定名在类型继承副本间保持不变。</summary>
    internal static readonly UaQualifiedName InitialName = new(1, "Initial"), ReadyName = new(1, "Ready"),
        StartName = new(1, "Start"), BackName = new(1, "Back"), ProceedName = new(1, "Proceed"), InputName = new(1, "Input");
    /// <summary>每套模型的文本前缀隔离不同机器及派生类型。</summary>
    private readonly string _prefix;
    /// <summary>服务器拥有真实地址空间、时钟和目录。</summary>
    internal UaServer Server { get; }
    /// <summary>实际业务有限状态机类型，默认具体，派生测试可显式使用抽象基型。</summary>
    internal UaNodeId TypeId => Id("Type");
    /// <summary>具体转换事件由标准抽象TransitionEventType继承。</summary>
    internal UaNodeId EventId => Id("Event");
    /// <summary>首次声明状态及边沿身份供独立断言使用。</summary>
    internal UaNodeId InitialId => Id("Initial");
    /// <summary>稳定目标状态身份。</summary>
    internal UaNodeId ReadyId => Id("Ready");
    /// <summary>Choice是立即退出的伪状态，不能被Current观察为稳定状态。</summary>
    internal UaNodeId ChoiceId => Id("Choice");
    /// <summary>实际方法触发的首条转换。</summary>
    internal UaNodeId StartId => Id("Start");
    /// <summary>返回初始状态的独立转换。</summary>
    internal UaNodeId BackId => Id("Back");
    /// <summary>普通真守卫对应的Choice出边。</summary>
    internal UaNodeId ChooseId => Id("Choose");
    /// <summary>Else仅在其他出边全假时触发。</summary>
    internal UaNodeId FallbackId => Id("Fallback");
    /// <summary>普通或表达式守卫的声明身份。</summary>
    internal UaNodeId GuardId => Id("Guard");
    /// <summary>类型方法本身保持不可执行，实例绑定不应改写此对象。</summary>
    internal UaNodeId MethodId => Id("Proceed");

    /// <summary>安装完整类型图；Choice、表达式和可选参数作为不同真实协议合同切换。</summary>
    internal StateMachineTestModel(UaServer server, string prefix = "machine", bool choice = false, bool guard = false,
        bool expression = false, bool optional = false, bool abstractType = false, bool output = false, bool unbound = false)
    {
        Server = server; _prefix = prefix;
        var nodes = new List<UaNode>
        {
            new(TypeId, NodeClass.ObjectType, new(1, prefix + "Type"), new(prefix + "Type"), options: new UaNodeOptions { IsAbstract = abstractType }),
            new(EventId, NodeClass.ObjectType, new(1, prefix + "Event"), new(prefix + "Event"))
        };
        var references = new List<UaModelReference> { new(UaNodeIds.FiniteStateMachineType, UaNodeIds.HasSubtype, TypeId),
            new(UaNodeIds.TransitionEventType, UaNodeIds.HasSubtype, EventId), new(TypeId, UaNodeIds.GeneratesEvent, EventId) };
        AddState(nodes, references, TypeId, InitialId, InitialName, InitialNumber, UaNodeIds.InitialStateType);
        AddState(nodes, references, TypeId, ReadyId, ReadyName, ReadyNumber);
        if (choice) AddState(nodes, references, TypeId, ChoiceId, new(1, "Choice"), ChoiceNumber, UaNodeIds.ChoiceStateType);
        var signature = optional ? new[] { new Argument { Name = "Mode", DataType = UaNodeIds.UInt32, ValueRank = UaValueRanks.Scalar } } : null;
        var outputs = output ? new[] { new Argument { Name = "Result", DataType = UaNodeIds.UInt32, ValueRank = UaValueRanks.Scalar } } : null;
        var method = new UaMethod(signature, outputs, static (_, _) => ValueTask.FromResult(new CallMethodResult
        { StatusCode = UaStatusCodes.BadNotExecutable }), optional ? 1 : 0)
        { Executable = false };
        nodes.Add(new(MethodId, NodeClass.Method, ProceedName, new("Proceed"), method: unbound ? null : method));
        references.Add(new(TypeId, UaNodeIds.HasComponent, MethodId));
        if (output)
        {
            nodes.Add(method.CreateArgumentsNode(Id("Method/Output"), false));
            references.Add(new(MethodId, UaNodeIds.HasProperty, Id("Method/Output")));
        }
        if (optional)
        {
            nodes.Add(method.CreateArgumentsNode(Id("Method/Input"), true));
            references.Add(new(MethodId, UaNodeIds.HasProperty, Id("Method/Input")));
            nodes.Add(method.CreateOptionalInputNode(Id("Method/Mode"), 0));
            references.Add(new(MethodId, UaNodeIds.HasOptionalInputArgumentDescription, Id("Method/Mode")));
        }
        AddTransition(nodes, references, TypeId, StartId, StartName, StartNumber, InitialId, choice ? ChoiceId : ReadyId);
        AddTransition(nodes, references, TypeId, BackId, BackName, BackNumber, ReadyId, InitialId);
        references.Add(new(StartId, UaNodeIds.HasCause, MethodId));
        references.Add(new(StartId, UaNodeIds.HasEffect, EventId));
        if (choice)
        {
            AddTransition(nodes, references, TypeId, ChooseId, new(1, "Choose"), ChooseNumber, ChoiceId, ReadyId);
            AddTransition(nodes, references, TypeId, FallbackId, new(1, "Fallback"), FallbackNumber, ChoiceId, InitialId);
            nodes.Add(new(Id("Else"), NodeClass.Variable, new(1, "Else"), new("Else"), UaNodeIds.LocalizedText,
                new UaDataValue(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("Else", "en"))), typeDefinition: UaNodeIds.ElseGuardVariableType));
            references.Add(new(FallbackId, UaNodeIds.HasGuard, Id("Else")));
        }
        if (guard || expression || choice)
        {
            nodes.Add(new(GuardId, NodeClass.Variable, new(1, "Allowed"), new("Allowed"), UaNodeIds.LocalizedText,
                new UaDataValue(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("Input must be true"))),
                typeDefinition: expression ? UaNodeIds.ExpressionGuardVariableType : UaNodeIds.GuardVariableType));
            references.Add(new(choice ? ChooseId : StartId, UaNodeIds.HasGuard, GuardId));
        }
        if (expression)
        {
            nodes.Add(new(Id("Input"), NodeClass.Variable, InputName, new("Input"), UaNodeIds.Boolean,
                new UaDataValue(UaVariant.FromBoolean(false)), writable: true, typeDefinition: UaNodeIds.BaseDataVariableType));
            references.Add(new(TypeId, UaNodeIds.HasComponent, Id("Input")));
            nodes.Add(new(Id("Expression"), NodeClass.Variable, new(0, "Expression"), new("Expression"), UaNodeIds.ContentFilter,
                new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(Expression(TypeId)))),
                writable: true, typeDefinition: UaNodeIds.PropertyType));
            references.Add(new(GuardId, UaNodeIds.HasProperty, Id("Expression")));
        }
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
    }

    /// <summary>实例事件类型显式固定；默认NodeId可在多个服务器间复用，不依赖全局计数器。</summary>
    internal UaStateMachine Create(Func<UaStateMachineGuardContext, bool>? guard = null, string name = "Instance",
        Func<UaMethodContext, CallMethodResult>? handler = null)
        => Server.StateMachines.Create(new UaStateMachineOptions
        {
            NodeId = Id(name),
            Name = name,
            TypeDefinition = TypeId,
            EventType = EventId,
            GuardEvaluator = guard,
            MethodHandler = handler
        });

    /// <summary>业务字符串身份集中构造，数值标准身份只使用具名常量。</summary>
    internal UaNodeId Id(string name) => new(_prefix + "/" + name, 1);

    /// <summary>标准字段与业务字段都通过完整限定路径解析，不假定实现的私有身份格式。</summary>
    internal static UaNode Resolve(UaServer server, UaNodeId root, params UaQualifiedName[] path)
    {
        var result = server.AddressSpace.Translate(new BrowsePath
        {
            StartingNode = root,
            RelativePath = new RelativePath
            {
                Elements = path.Select(name => new RelativePathElement
                {
                    ReferenceTypeId = UaNodeIds.HierarchicalReferences,
                    IncludeSubtypes = true,
                    TargetName = name
                }).ToArray()
            }
        });
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(result.Targets, Has.Length.EqualTo(1));
        Assert.That(server.AddressSpace.TryGetNode(result.Targets![0].TargetId.NodeId, out var node), Is.True);
        return node!;
    }

    /// <summary>读取动态标准字段时保留品质与时标，避免只比较非空值而遗漏停用合同。</summary>
    internal static UaDataValue Read(UaServer server, UaStateMachine machine, params string[] path)
        => Resolve(server, machine.NodeId, path.Select(name => new UaQualifiedName(0, name)).ToArray()).Read(UaAttributeIds.Value);

    /// <summary>通过真实Guard容器浏览Expression，不借用生产类的私有节点字典。</summary>
    internal static UaNode InstanceExpression(UaServer server, UaStateMachine machine)
        => server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = machine.NodeId,
            ReferenceTypeId = UaNodeIds.HierarchicalReferences,
            IncludeSubtypes = true,
            ResultMask = UaBrowseResultMasks.All
        })
            .SelectMany(container => server.AddressSpace.Browse(new BrowseDescription
            {
                NodeId = container.NodeId.NodeId,
                ReferenceTypeId = UaNodeIds.HasComponent,
                IncludeSubtypes = true,
                ResultMask = UaBrowseResultMasks.All
            }))
            .Where(guard => guard.TypeDefinition.NodeId == UaNodeIds.ExpressionGuardVariableType)
            .Select(guard => Resolve(server, guard.NodeId.NodeId, new UaQualifiedName(0, "Expression"))).Single();

    /// <summary>简单表达式比较实例Input与true，类型默认false用于识别误读声明值。</summary>
    internal static ContentFilter Expression(UaNodeId type) => new()
    {
        Elements = new[] { new ContentFilterElement
        { FilterOperator = FilterOperator.Equals, FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new SimpleAttributeOperand
            { TypeDefinitionId = type, AttributeId = UaAttributeIds.Value, BrowsePath = new[] { InputName } }),
            UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromBoolean(true) }) } } }
    };

    /// <summary>状态编号是真实UInt32属性，派生副本保留限定名和协议类型。</summary>
    internal static void AddState(List<UaNode> nodes, List<UaModelReference> references, UaNodeId owner, UaNodeId id,
        UaQualifiedName name, uint number, UaNodeId type = default)
    {
        nodes.Add(new(id, NodeClass.Object, name, new(name.Name), typeDefinition: type.IsNull ? UaNodeIds.StateType : type));
        var property = new UaNodeId(id + "/StateNumber", id.NamespaceIndex);
        nodes.Add(new(property, NodeClass.Variable, new(0, "StateNumber"), new("StateNumber"), UaNodeIds.UInt32,
            new UaDataValue(UaVariant.FromUInt32(number)), typeDefinition: UaNodeIds.PropertyType));
        references.Add(new(owner, UaNodeIds.HasComponent, id)); references.Add(new(id, UaNodeIds.HasProperty, property));
    }

    /// <summary>真实边沿包含必需TransitionNumber及唯一From/To引用。</summary>
    internal static void AddTransition(List<UaNode> nodes, List<UaModelReference> references, UaNodeId owner, UaNodeId id,
        UaQualifiedName name, uint number, UaNodeId from, UaNodeId to)
    {
        nodes.Add(new(id, NodeClass.Object, name, new(name.Name), typeDefinition: UaNodeIds.TransitionType));
        var property = new UaNodeId(id + "/TransitionNumber", id.NamespaceIndex);
        nodes.Add(new(property, NodeClass.Variable, new(0, "TransitionNumber"), new("TransitionNumber"), UaNodeIds.UInt32,
            new UaDataValue(UaVariant.FromUInt32(number)), typeDefinition: UaNodeIds.PropertyType));
        references.Add(new(owner, UaNodeIds.HasComponent, id)); references.Add(new(id, UaNodeIds.HasProperty, property));
        references.Add(new(id, UaNodeIds.FromState, from)); references.Add(new(id, UaNodeIds.ToState, to));
    }
}
