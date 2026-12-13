namespace TOpcUa.Tests;

/// <summary>普通业务容器中的两个程序声明复用真实注册类型，默认准备器和生命周期由程序类型独立拥有。</summary>
internal sealed class ComponentProgramTestModel
{
    /// <summary>宿主与现有普通成员图共用真实地址空间，不注入状态机内部数据。</summary>
    internal StateMachineMemberTestModel Outer { get; }
    /// <summary>内嵌程序的注册类型用于容量、默认配置及标准属性读回。</summary>
    internal UaNodeId TypeId { get; }
    /// <summary>程序组件声明参与原对象生命周期，可经事务删除或同身份替代。</summary>
    internal UaNodeId DeclarationId { get; }
    /// <summary>已发布实例通过真实路径定位，辅助不依赖生产节点身份的字符串编码。</summary>
    private readonly UaServer _server;

    /// <summary>程序结果使用实际UInt32签名，非法默认初态等输入保留给产品安装边界处理。</summary>
    internal ComponentProgramTestModel(UaServer server, UaProgramOptions? defaults = null,
        uint capacity = UaProgramTypeOptions.Unlimited, uint recycles = UaProgramTypeOptions.Unlimited)
    {
        _server = server; Outer = new(server);
        TypeId = ProgramTestModel.Define(server, "component-program", capacity, recycles,
            defaults: defaults ?? new UaProgramOptions
            {
                NodeId = new("unused-default", 1),
                Name = "Default",
                TransitionHandler = ProgramTestModel.Results
            });
        DeclarationId = ComponentMachineTests.AddController(server, Outer.BaseType, TypeId);
    }

    /// <summary>完整所有权组由通用状态机入口一次安装，程序组件不能提前单独发布。</summary>
    internal UaStateMachine Create() => Outer.Create();

    /// <summary>句柄先按完整组件路径解析，再通过程序目录验证该身份具有专用生命周期。</summary>
    internal UaProgram Get(UaStateMachine root, bool second = false)
        => _server.Programs.Get(root.GetComponentMachine(second ? StateMachineMemberTestModel.Second : StateMachineMemberTestModel.First,
            ComponentMachineTests.ControllerName).NodeId);

    /// <summary>实际标准类型属性读取用于证明成功安装及失败回滚的真实实例计数。</summary>
    internal uint InstanceCount() => ProgramTestModel.Resolve(_server, TypeId, new UaQualifiedName(0, "InstanceCount"))
        .Read(UaAttributeIds.Value).Value!.Value.GetUInt32();
}
