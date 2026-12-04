namespace TGateway.OpcUa;

/// <summary>独立告警组的模型合同，成员引用在创建后可通过类型化API或标准节点管理服务修改。</summary>
public sealed record UaAlarmGroupOptions
{
    /// <summary>组对象必须使用业务命名空间中的稳定身份。</summary>
    public required UaNodeId NodeId { get; init; }
    /// <summary>所属父对象中的浏览名称，不参与成员身份比较。</summary>
    public required string Name { get; init; }
    /// <summary>组通过Organizes挂接到父对象，默认位于Objects目录。</summary>
    public UaNodeId ParentId { get; init; } = UaNodeIds.ObjectsFolder;
    /// <summary>普通组及抑制组使用真实标准或业务派生对象类型。</summary>
    public UaNodeId TypeDefinition { get; init; } = UaNodeIds.AlarmGroupType;
    /// <summary>组节点的权限与安全合同在安装时复制，不能借用宿主可变数组。</summary>
    public UaNodeOptions? NodeOptions { get; init; }
}
