namespace TGateway.OpcUa;

/// <summary>
/// 内联保存节点身份、命名空间 URI 和服务器索引；使用 URI 时线上命名空间索引归零。
/// </summary>
public readonly record struct UaExpandedNodeId(UaNodeId NodeId, string? NamespaceUri = null, uint ServerIndex = 0);
