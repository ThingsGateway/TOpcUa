using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>三层业务图包含跨层边沿、独立子机和真实方法，用于通过公共API验证整树事务。</summary>
internal sealed class HierarchicalStateMachineTestModel
{
    /// <summary>跨层边沿编号集中定义，故意不同于各本地类型中的编号。</summary>
    internal const uint EnterNumber = 1101, LeaveNumber = 1103, SwapNumber = 1109, DeepNumber = 1117, ChoiceEntryNumber = 1123;
    /// <summary>子实例和跨层方法限定名由模型声明，测试不依赖私有NodeId拼接方式。</summary>
    internal static readonly UaQualifiedName LeftName = new(1, "Left"), RightName = new(1, "Right"),
        DeepName = new(1, "Deep"), JumpName = new(1, "Jump");
    /// <summary>根及三个子类型各自拥有不同的规范状态身份。</summary>
    internal StateMachineTestModel Outer { get; }
    /// <summary>第一子机在根Ready状态时活动，可选择包含Guard或Choice。</summary>
    internal StateMachineTestModel Left { get; }
    /// <summary>第二子机可挂到另一根状态或同一父状态，检验分叉语义。</summary>
    internal StateMachineTestModel Right { get; }
    /// <summary>第三层机器只在Left.Ready时活动。</summary>
    internal StateMachineTestModel Deep { get; }
    /// <summary>整树模型属于测试服务器，所有变更使用真实地址空间事务。</summary>
    internal UaServer Server { get; }
    /// <summary>从根初态直接进入Left.Ready的根边沿。</summary>
    internal UaNodeId EnterId => Outer.Id("EnterLeft");
    /// <summary>从Left.Ready返回根初态，边沿仍属于根。</summary>
    internal UaNodeId LeaveId => Outer.Id("LeaveLeft");
    /// <summary>在两个子机的具体状态之间转换。</summary>
    internal UaNodeId SwapId => Outer.Id("Swap");
    /// <summary>从根初态直接进入第三层目标。</summary>
    internal UaNodeId DeepId => Outer.Id("EnterDeep");
    /// <summary>跨层原因方法由根拥有，来源子机停用时Executable为false。</summary>
    internal UaNodeId JumpId => Outer.Id("Jump");

    /// <summary>类型先独立安装，子机声明与跨层边沿再同事务发布，复用路径和无初态作为独立分区。</summary>
    internal HierarchicalStateMachineTestModel(UaServer server, bool parallel = false, bool shared = false, bool choice = false, bool guard = false,
        bool cross = true)
    {
        Server = server;
        Outer = new(server, "outer"); Left = new(server, "left", choice: choice, guard: guard);
        Right = shared ? Left : new(server, "right"); Deep = new(server, "deep");
        var nodes = new List<UaNode>();
        var references = new List<UaModelReference>();
        AddChild(nodes, references, Outer, LeftName, Left.TypeId, Outer.ReadyId);
        AddChild(nodes, references, Outer, RightName, Right.TypeId, parallel ? Outer.ReadyId : Outer.InitialId);
        if (!shared) AddChild(nodes, references, Left, DeepName, Deep.TypeId, Left.ReadyId);
        if (cross)
        {
            StateMachineTestModel.AddTransition(nodes, references, Outer.TypeId, EnterId, new(1, "EnterLeft"), EnterNumber, Outer.InitialId, Left.ReadyId);
            StateMachineTestModel.AddTransition(nodes, references, Outer.TypeId, LeaveId, new(1, "LeaveLeft"), LeaveNumber, Left.ReadyId, Outer.InitialId);
            StateMachineTestModel.AddTransition(nodes, references, Outer.TypeId, SwapId, new(1, "Swap"), SwapNumber, Left.InitialId, Right.ReadyId);
            if (!shared) StateMachineTestModel.AddTransition(nodes, references, Outer.TypeId, DeepId, new(1, "EnterDeep"), DeepNumber, Outer.InitialId, Deep.ReadyId);
            nodes.Add(new(JumpId, NodeClass.Method, JumpName, new("Jump"), method: new UaMethod(null, null,
                static (_, _) => ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNotExecutable }))
            { Executable = false }));
            references.Add(new(Outer.TypeId, UaNodeIds.HasComponent, JumpId));
            references.Add(new(LeaveId, UaNodeIds.HasCause, JumpId));
        }
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
    }

    /// <summary>默认使用一个具体TransitionEventType，Guard回调同时接收所属子机的真实实例身份。</summary>
    internal UaStateMachine Create(Func<UaStateMachineGuardContext, bool>? guard = null, Func<UaMethodContext, CallMethodResult>? handler = null)
        => Server.StateMachines.Create(new UaStateMachineOptions
        {
            NodeId = Outer.Id("Instance"),
            Name = "Instance",
            TypeDefinition = Outer.TypeId,
            EventType = Outer.EventId,
            GuardEvaluator = guard,
            MethodHandler = handler
        });

    /// <summary>真实对象声明同时被类型HasComponent和父状态HasSubStateMachine引用，不在实例上伪造State对象。</summary>
    internal static void AddChild(List<UaNode> nodes, List<UaModelReference> references, StateMachineTestModel owner,
        UaQualifiedName name, UaNodeId type, UaNodeId state)
    {
        var id = owner.Id(name.Name!);
        nodes.Add(new(id, NodeClass.Object, name, new(name.Name), typeDefinition: type));
        references.Add(new(owner.TypeId, UaNodeIds.HasComponent, id));
        references.Add(new(state, UaNodeIds.HasSubStateMachine, id));
    }
}
