using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>标准告警汇总变量的安装合同，父来源支持Object或Variable，不要求建立事件订阅。</summary>
public sealed record UaAlarmSummaryOptions
{
    /// <summary>业务命名空间中的变量身份，不能占用标准节点。</summary>
    public required UaNodeId NodeId { get; init; }
    /// <summary>父来源下用于Browse和Translate的变量名称。</summary>
    public required string Name { get; init; }
    /// <summary>汇总父来源及其Object/Variable层级后代；Server表示服务器全部告警。</summary>
    public UaNodeId ParentId { get; init; } = UaNodeIds.Server;
    /// <summary>按最新冻结分支事件编译的内容过滤器，null或空元素表示接纳全部，安装时独占复制。</summary>
    public ContentFilter? Filter { get; init; }
    /// <summary>汇总及属性的只读权限合同，安装时复制角色数组，不借用调用者可变配置。</summary>
    public UaNodeOptions? NodeOptions { get; init; }
}
