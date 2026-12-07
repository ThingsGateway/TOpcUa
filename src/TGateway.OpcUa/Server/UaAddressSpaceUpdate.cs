using System;
using System.Collections.Generic;
using System.Linq;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 一次地址空间事务的独占操作清单，顺序固定为删引用、删节点、加节点、加引用；构造失败不触及服务器。
/// </summary>
public sealed class UaAddressSpaceUpdate
{
    /// <summary>
    /// 限定所有操作之和，防止分别满足上限的多个列表合并为无界事务。
    /// </summary>
    public UaAddressSpaceUpdate(IEnumerable<UaNode>? addedNodes = null, IEnumerable<UaNodeId>? removedNodes = null,
        IEnumerable<UaModelReference>? addedReferences = null, IEnumerable<UaModelReference>? removedReferences = null,
        int maximumOperations = 1_000_000)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumOperations);
        var remaining = maximumOperations;
        AddedNodes = Copy(addedNodes, ref remaining);
        RemovedNodes = Copy(removedNodes, ref remaining);
        AddedReferences = Copy(addedReferences, ref remaining);
        RemovedReferences = Copy(removedReferences, ref remaining);
    }

    /// <summary>
    /// 节点实例保存自己的值和方法生命周期；清单本身不借用调用方可修改的集合。
    /// </summary>
    public IReadOnlyList<UaNode> AddedNodes { get; }

    /// <summary>
    /// 删除采用双向清理，同标识替换必须提交全新的节点实例。
    /// </summary>
    public IReadOnlyList<UaNodeId> RemovedNodes { get; }

    /// <summary>
    /// 添加的本地或远程引用在整批节点已就绪后校验，输入不要求拓扑排序。
    /// </summary>
    public IReadOnlyList<UaModelReference> AddedReferences { get; }

    /// <summary>
    /// 明确移除的引用，缺失关系视为事务失败；远程边只修改当前服务器持有的一侧。
    /// </summary>
    public IReadOnlyList<UaModelReference> RemovedReferences { get; }

    /// <summary>
    /// 在枚举期间检查累计预算，枚举器异常与超额均只影响尚未发布的输入清单。
    /// </summary>
    private static IReadOnlyList<T> Copy<T>(IEnumerable<T>? input, ref int remaining)
    {
        if (input == null)
        {
            return Array.Empty<T>();
        }
        var capacity = input.TryGetNonEnumeratedCount(out var count) ? Math.Min(count, remaining) : 0;
        var result = new List<T>(capacity);
        foreach (var item in input)
        {
            if (remaining == 0)
            {
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The address space update operation limit was exceeded.");
            }
            result.Add(item);
            remaining--;
        }
        return result.Count == 0 ? Array.Empty<T>() : result.AsReadOnly();
    }
}

/// <summary>
/// 模型关系缺省为本地正向边，远程身份、方向和服务器 URI 独立保留，不隐式修改远端地址空间。
/// </summary>
public readonly record struct UaModelReference(UaNodeId Source, UaNodeId ReferenceType, UaNodeId Target)
{
    /// <summary>
    /// 绝对命名空间 URI 供远程身份使用，本地关系保持 null。
    /// </summary>
    public string? TargetNamespaceUri { get; init; }

    /// <summary>
    /// 目标服务器索引由当前 ServerArray 解释，零表示本地。
    /// </summary>
    public uint TargetServerIndex { get; init; }

    /// <summary>
    /// 声明远程服务器 URI 时按 URI 分配目标索引，不借用源 NodeSet 的数字索引。
    /// </summary>
    public string? TargetServerUri { get; init; }

    /// <summary>
    /// 远程反向边仍由本地 Source 持有，不能通过交换端点把远端节点当成本地源。
    /// </summary>
    public bool IsInverse { get; init; }

    /// <summary>
    /// 已知的远程节点类别参与引用准入，未声明时保持 Unspecified。
    /// </summary>
    public NodeClass TargetNodeClass { get; init; }

    /// <summary>
    /// 别名目录可保留尚未可访问的非层次目标；普通节点管理仍要求本地目标存在。
    /// </summary>
    internal bool AllowUnresolvedAliasTarget { get; init; }

    /// <summary>
    /// 服务边界使用完整展开身份，普通本地边无需额外分配载体。
    /// </summary>
    internal UaExpandedNodeId ExpandedTarget => new(Target, TargetNamespaceUri, TargetServerIndex);
}
