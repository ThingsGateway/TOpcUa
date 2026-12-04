using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>
/// 单个浏览批次的视图成员快照；远程成员仅在实际遇到外部层级引用时创建。
/// </summary>
/// <param name="Local">从视图根沿正向层级引用到达的本地节点。</param>
/// <param name="Remote">本地成员显式包含的远程目标，保留服务器和命名空间身份。</param>
internal sealed record UaViewSnapshot(HashSet<UaNodeId> Local, HashSet<UaExpandedNodeId>? Remote);
