using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>
/// 仅在模型事务提交点发布的别名目录；已发布字典、数组和条目都不再修改。
/// </summary>
internal sealed record UaAliasCatalog(Dictionary<UaNodeId, UaAliasCategoryState> Categories, int MappingCount);

/// <summary>
/// 分类的查询状态与原节点所有权一起保留，外部同编号替换不能接收旧目录的后续变更。
/// </summary>
internal sealed record UaAliasCategoryState(UaAliasCategoryOptions Options, UaNode[] Nodes, UaAliasMethodBinding[] Methods,
    Dictionary<UaQualifiedName, UaAliasEntry> Entries, Dictionary<UaQualifiedName, UaAliasEntry> BrowseEntries, uint Version, bool Materialized);

/// <summary>
/// 一个限定别名的独占目标与服务器对应数组，物化对象可在同编号下用事务更换其全部目标关系。
/// </summary>
internal sealed record UaAliasEntry(UaQualifiedName Name, UaNodeId ReferenceType, UaExpandedNodeId[] Targets, string[] Servers, UaNode? Node);
