namespace TOpcUa;

/// <summary>
/// 节点原子发布的运行时元数据；显示更新共享稳定的权限、声明和回调配置，快照身份仍用于拒绝迟到写入。
/// </summary>
internal sealed record UaNodeMetadata(UaNodeOptions? Options, UaQualifiedName BrowseName,
    UaLocalizedText DisplayName, UaLocalizedText? Description) : IUaNodeState;
