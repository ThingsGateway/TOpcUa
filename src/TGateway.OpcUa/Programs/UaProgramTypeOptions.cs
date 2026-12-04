using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>独立程序类型的静态生命周期合同，容量和结果签名在注册后保持固定。</summary>
public sealed record UaProgramTypeOptions
{
    /// <summary>无应用层限制的UInt32哨兵；实际实例仍受服务器状态机总容量限制。</summary>
    public const uint Unlimited = uint.MaxValue;
    /// <summary>新建类型的业务身份，不覆盖已存在模型。</summary>
    public required UaNodeId NodeId { get; init; }
    /// <summary>类型真实浏览名称。</summary>
    public required string Name { get; init; }
    /// <summary>可继承已有程序类型的状态和子机，不能替换标准四状态的含义。</summary>
    public UaNodeId BaseType { get; init; } = UaNodeIds.ProgramStateMachineType;
    /// <summary>允许通过此类型的Create方法创建实例；本地可信Create始终可用。</summary>
    public bool Creatable { get; init; }
    /// <summary>包含该类型全部派生实例的容量，零明确禁止创建。</summary>
    public uint MaximumInstances { get; init; } = Unlimited;
    /// <summary>首次开始不计重复运行，后续每次Ready到Running增加一次；Resume不增加。</summary>
    public uint MaximumRecycleCount { get; init; } = Unlimited;
    /// <summary>FinalResultData下的有序只读结果变量，Argument描述其数据类型、秩和维度。</summary>
    public Argument[]? FinalResultFields { get; init; }
    /// <summary>类型、Create入口及生成的事件子类使用相同权限，实例可另行收紧。</summary>
    public UaNodeOptions? NodeOptions { get; init; }
    /// <summary>通过Create方法创建的实例默认生命周期配置，身份和类型由真实请求覆盖。</summary>
    public UaProgramOptions? InstanceDefaults { get; init; }
}
