using System.Collections.Generic;

namespace TOpcUa.Tests;

/// <summary>真实父状态通过HasSubStateMachine拥有专用程序，全部类型及运行句柄由公开模型入口构造。</summary>
internal sealed class OwnedProgramTestModel
{
    /// <summary>兄弟程序使用不同限定名，同类型声明仍可验证独立生命周期和整组容量。</summary>
    internal static readonly UaQualifiedName ProgramName = new(1, "Controller"), SecondName = new(1, "SecondController");
    /// <summary>父图包含两个可往返状态及实际Proceed方法。</summary>
    internal StateMachineTestModel Outer { get; }
    /// <summary>专用程序注册类型供结果、容量和默认配置使用。</summary>
    internal UaNodeId TypeId { get; }
    /// <summary>原声明删除或替代必须使原所有权组退场。</summary>
    internal UaNodeId DeclarationId => Outer.Id(ProgramName.Name!);
    /// <summary>辅助只借用真实服务器，不访问引擎内部快照。</summary>
    private readonly UaServer _server;

    /// <summary>程序只属于父Ready状态；可选同状态兄弟用于精确安装容量和相互独立性验证。</summary>
    internal OwnedProgramTestModel(UaServer server, UaProgramOptions? defaults = null, bool parallel = false,
        uint capacity = UaProgramTypeOptions.Unlimited, uint recycles = UaProgramTypeOptions.Unlimited)
    {
        _server = server;
        Outer = new(server, "owned-program-parent");
        TypeId = ProgramTestModel.Define(server, "owned-program-child", capacity, recycles,
            defaults: defaults ?? new UaProgramOptions
            {
                NodeId = new("owned-program-unused-default", 1),
                Name = "Defaults",
                TransitionHandler = ProgramTestModel.Results
            });
        var nodes = new List<UaNode>(); var references = new List<UaModelReference>();
        HierarchicalStateMachineTestModel.AddChild(nodes, references, Outer, ProgramName, TypeId, Outer.ReadyId);
        if (parallel) HierarchicalStateMachineTestModel.AddChild(nodes, references, Outer, SecondName, TypeId, Outer.ReadyId);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
    }

    /// <summary>安装后程序尚未活动，父状态进入决定其运行准入。</summary>
    internal UaStateMachine Create() => Outer.Create();

    /// <summary>按声明限定名取得真实子机，再从程序目录提升为专用句柄。</summary>
    internal UaProgram Get(UaStateMachine parent, bool second = false)
        => _server.Programs.Get(parent.GetSubmachine(second ? SecondName : ProgramName).NodeId);

    /// <summary>实际类型属性反映所有已安装程序，包括父状态尚未激活的子机。</summary>
    internal uint InstanceCount() => ProgramTestModel.Resolve(_server, TypeId, new UaQualifiedName(0, "InstanceCount"))
        .Read(UaAttributeIds.Value).Value!.Value.GetUInt32();
}
