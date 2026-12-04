using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>
/// 仅存活于一次变更事务的单别名工作区，批内去重和删除不反复复制已发布目标数组。
/// </summary>
internal sealed class UaAliasEntryBuilder
{
    /// <summary>
    /// 原条目保持只读，提交时才生成独占的新条目。
    /// </summary>
    private readonly UaAliasEntry? _original;

    /// <summary>
    /// 完整名称和引用类型在同一批内固定，防止一个别名混用目标关系。
    /// </summary>
    private readonly UaQualifiedName _name;

    /// <summary>
    /// 新建条目使用请求引用类型，既有条目始终保留原引用类型。
    /// </summary>
    private readonly UaNodeId _referenceType;

    /// <summary>
    /// 新增映射的有序列表只在添加模式分配，不改变现有目标的顺序。
    /// </summary>
    private readonly List<(UaExpandedNodeId Target, string Server)>? _added;

    /// <summary>
    /// 添加时使用完整目标和服务器身份去重，避免同名大批次的平方级扫描。
    /// </summary>
    private readonly HashSet<(UaExpandedNodeId Target, string Server)>? _identities;

    /// <summary>
    /// 同一事务的URI目录用于比较等价展开身份，保留原始请求数组作为公开返回值。
    /// </summary>
    private readonly UaTextEncodingContext _context;

    /// <summary>
    /// 删除按目标统计全部服务器映射，一个输入只删除一次且返回实际释放的容量。
    /// </summary>
    private readonly Dictionary<UaExpandedNodeId, int>? _remaining;

    /// <summary>
    /// 已删除目标在最终物化时一次过滤，不在每个输入后重建数组。
    /// </summary>
    private readonly HashSet<UaExpandedNodeId>? _removed;

    /// <summary>
    /// 剩余映射数量在逐项处理时维护，最终数组只分配一次准确容量。
    /// </summary>
    internal int Count { get; private set; }

    /// <summary>
    /// 仅为当前批次涉及的名称建立索引，不复制整个分类的所有目标。
    /// </summary>
    internal UaAliasEntryBuilder(UaQualifiedName name, UaNodeId referenceType, UaAliasEntry? original, bool deleting, UaTextEncodingContext context)
    {
        _name = name; _referenceType = original?.ReferenceType ?? referenceType; _original = original; _context = context;
        Count = original?.Targets.Length ?? 0;
        if (deleting)
        {
            _remaining = new(); _removed = new();
            if (original != null)
                foreach (var target in original.Targets) _remaining[target] = _remaining.GetValueOrDefault(target) + 1;
        }
        else
        {
            _added = new(); _identities = new();
            if (original != null)
                for (var index = 0; index < original.Targets.Length; index++) _identities.Add(Identity(original.Targets[index], original.Servers[index]));
        }
    }

    /// <summary>
    /// 相同名称已有的引用类型和完整映射均不能被重复添加，即使它们来自当前尚未提交的批次。
    /// </summary>
    internal uint Add(UaExpandedNodeId target, string server, UaNodeId referenceType, bool hasCapacity)
    {
        var identity = Identity(target, server);
        if (_referenceType != referenceType || _identities!.Contains(identity)) return UaStatusCodes.BadBrowseNameDuplicated;
        if (!hasCapacity) return UaStatusCodes.BadOutOfRange;
        _identities.Add(identity); _added!.Add((target, server)); Count++; return UaStatusCodes.Good;
    }

    /// <summary>
    /// 与标准删除参数相同，不需要服务器数组，返回同一目标全部服务器映射的数量。
    /// </summary>
    internal int Remove(UaExpandedNodeId target)
    {
        if (!_remaining!.Remove(target, out var count)) return 0;
        _removed!.Add(target); Count -= count; return count;
    }

    /// <summary>
    /// 保持旧目标及批内新增目标的顺序，空条目由调用方从分类中移除。
    /// </summary>
    internal UaAliasEntry Build()
    {
        var targets = new UaExpandedNodeId[Count]; var servers = new string[Count]; var next = 0;
        if (_original != null)
            for (var index = 0; index < _original.Targets.Length; index++)
            {
                if (_removed?.Contains(_original.Targets[index]) == true) continue;
                targets[next] = _original.Targets[index]; servers[next++] = _original.Servers[index];
            }
        if (_added != null)
            foreach (var item in _added) { targets[next] = item.Target; servers[next++] = item.Server; }
        return new(_name, _referenceType, targets, servers, _original?.Node);
    }

    /// <summary>
    /// 本地数字命名空间与URI、远端数字服务器与URI按相同身份去重，避免物化时才发现重复引用而回滚整批。
    /// </summary>
    private (UaExpandedNodeId Target, string Server) Identity(UaExpandedNodeId target, string server)
    {
        if (target.ServerIndex != 0) server = _context.ServerUris[(int)target.ServerIndex];
        if (server == _context.ServerUris[0]) server = string.Empty;
        var uri = string.IsNullOrEmpty(target.NamespaceUri) ? null : target.NamespaceUri;
        if (uri == null && server.Length == 0) uri = _context.NamespaceUris[target.NodeId.NamespaceIndex];
        var id = target.NodeId;
        if (uri != null && id.NamespaceIndex != 0)
            id = id.Kind switch { 0 => new(id.NumericIdentifier), 1 => new(id.StringIdentifier!), 2 => new(id.GuidIdentifier), _ => new(id.OpaqueIdentifier.Span) };
        return (new(id, uri), server);
    }
}
