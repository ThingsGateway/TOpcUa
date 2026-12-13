using System.Collections.Generic;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>模型锁内共享少量宽节点的不可变字段快照，变更只淘汰包含受影响身份的结果。</summary>
internal sealed class UaBrowseSnapshotCache
{
    /// <summary>同时限制查询数和引用总数，避免客户端用不同筛选长期积累大快照。</summary>
    private const int MaximumEntries = 4, MaximumReferences = 262144, MinimumReferences = 512;

    /// <summary>查询按加入顺序淘汰；旧续点继续持有已交付的快照。</summary>
    private readonly List<Entry> _entries = new(MaximumEntries);

    /// <summary>当前目录持有的总引用数，不包含已经淘汰但仍被续点使用的快照。</summary>
    private int _referenceCount;

    /// <summary>只复用确实需要分页的完整字段快照，协议数组仍由单次请求独占。</summary>
    internal bool TryGet(BrowseDescription description, uint maximum, out UaBrowseSnapshot snapshot)
    {
        var key = Key.From(description);
        foreach (var entry in _entries)
            if (entry.Key == key && entry.Snapshot.Length > maximum)
            {
                snapshot = entry.Snapshot;
                return true;
            }
        snapshot = default;
        return false;
    }

    /// <summary>身份索引只建立一次，后续无关节点和诊断目录变化无需重建宽节点快照。</summary>
    internal void Remember(BrowseDescription description, UaBrowseSnapshot snapshot)
    {
        if (snapshot.Length is < MinimumReferences or > MaximumReferences) return;
        while (_entries.Count >= MaximumEntries || _referenceCount + snapshot.Length > MaximumReferences)
            RemoveAt(0);
        var targets = new HashSet<UaNodeId>();
        for (var index = 0; index < snapshot.Length; index++)
        {
            var target = snapshot.Target(index);
            if (target.ServerIndex == 0 && target.NamespaceUri == null) targets.Add(target.NodeId);
        }
        _entries.Add(new Entry(Key.From(description), snapshot, targets));
        _referenceCount += snapshot.Length;
    }

    /// <summary>源关系、目标字段或存在性变化使相应查询失效；引用类型继承变化影响所有筛选。</summary>
    internal void Invalidate(UaNodeId id, bool referenceType)
    {
        for (var index = _entries.Count - 1; index >= 0; index--)
            if (referenceType || _entries[index].Key.NodeId == id || _entries[index].Targets.Contains(id))
                RemoveAt(index);
    }

    /// <summary>目录与引用预算一并更新，不改写已交付的字段数组。</summary>
    private void RemoveAt(int index)
    {
        _referenceCount -= _entries[index].Snapshot.Length;
        _entries.RemoveAt(index);
    }

    /// <summary>筛选身份复制请求值，调用方修改请求对象不能改变缓存键。</summary>
    private readonly record struct Key(UaNodeId NodeId, BrowseDirection Direction, UaNodeId ReferenceTypeId,
        bool IncludeSubtypes, uint NodeClassMask, uint ResultMask)
    {
        /// <summary>页大小不改变字段集合，不参与分页快照身份。</summary>
        internal static Key From(BrowseDescription description) => new(description.NodeId, description.BrowseDirection,
            description.ReferenceTypeId, description.IncludeSubtypes, description.NodeClassMask, description.ResultMask);
    }

    /// <summary>一条有界缓存项共同持有查询、不可变字段和失效用目标身份集合。</summary>
    private sealed record Entry(Key Key, UaBrowseSnapshot Snapshot, HashSet<UaNodeId> Targets);
}
