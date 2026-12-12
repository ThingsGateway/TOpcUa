using System;
using System.Collections.Generic;

namespace TOpcUa;

/// <summary>高扇出邻接表按序号存边，哈希查重与正向索引在事务间按块共享。</summary>
internal sealed class UaReferenceIndex
{
    /// <summary>有序边被删除后留下空位，压缩前其他序号保持不变。</summary>
    private UaPagedList<UaReference> _ordered;
    /// <summary>每个散列只保存最新边的位置，完整身份统一从有序存储读取。</summary>
    private UaCompactDictionary<int, int> _heads;
    /// <summary>散列冲突链仅保存下一条边的位置，负一表示链尾。</summary>
    private UaPagedList<int> _next;
    /// <summary>同类型正向边的插入序号，空边在查询时跳过。</summary>
    internal Dictionary<UaNodeId, UaPagedList<int>> ForwardIndex { get; private set; } = new();
    /// <summary>当前有效边数。</summary>
    internal int Count { get; private set; }
    /// <summary>包括删除位置的序号上限。</summary>
    internal int Length => _ordered.Count;
    /// <summary>读取指定序号，空关系表示该边已经删除。</summary>
    internal UaReference At(int order) => _ordered[order];
    /// <summary>邻接表保持分散的短分区，避免高扇出节点的局部变更复制密集字典。</summary>
    internal UaReferenceIndex()
    {
        _ordered = new();
        _heads = new();
        _next = new();
    }
    /// <summary>直接创建共享快照，不先分配随后立即丢弃的空列表和散列目录。</summary>
    private UaReferenceIndex(UaReferenceIndex source)
    {
        _ordered = source._ordered.Clone();
        _heads = source._heads.Clone();
        _next = source._next.Clone();
        Count = source.Count;
        foreach (var pair in source.ForwardIndex) ForwardIndex.Add(pair.Key, pair.Value.Clone());
    }
    /// <summary>共享稳定数据块，分组目录只复制少量引用类型。</summary>
    internal UaReferenceIndex Clone() => new(this);
    /// <summary>追加边同时更新身份和正向序号。</summary>
    internal void Add(UaReference reference)
    {
        var hash = reference.GetHashCode();
        var head = _heads.TryGetValue(hash, out var existing) ? existing : -1;
        for (var index = head; index >= 0; index = _next[index])
            if (_ordered[index] == reference) throw new ArgumentException("The reference already exists.", nameof(reference));
        var order = _ordered.Count;
        _ordered.Add(reference);
        _next.Add(head);
        _heads[hash] = order;
        Count++;
        if (!reference.IsForward) return;
        if (!ForwardIndex.TryGetValue(reference.ReferenceTypeId, out var positions))
            ForwardIndex.Add(reference.ReferenceTypeId, positions = new());
        positions.Add(order);
    }
    /// <summary>按完整关系身份定位，已删除边立即退出查重索引。</summary>
    internal bool Contains(UaReference reference) => Find(reference, reference.GetHashCode(), out _) >= 0;

    /// <summary>沿同散列的位置链比较完整关系，散列相同不会合并不同的目标或方向。</summary>
    private int Find(UaReference reference, int hash, out int previous)
    {
        previous = -1;
        if (!_heads.TryGetValue(hash, out var head)) return -1;
        for (var index = head; index >= 0; previous = index, index = _next[index])
            if (_ordered[index] == reference) return index;
        return -1;
    }
    /// <summary>删除只修改对应块；空位超过存活边时压缩，限制反复增删的保留容量。</summary>
    internal void Remove(UaReference reference)
    {
        var hash = reference.GetHashCode();
        var order = Find(reference, hash, out var previousOrder);
        if (order < 0) return;
        var next = _next[order];
        if (previousOrder >= 0) _next[previousOrder] = next;
        else if (next >= 0) _heads[hash] = next;
        else _heads.Remove(hash);
        _next[order] = -1;
        _ordered[order] = default;
        Count--;
        if (Count == 0 || Length - Count <= Count) return;
        var previous = _ordered;
        _ordered = new();
        _heads = new();
        _next = new();
        Count = 0;
        ForwardIndex = new();
        for (var index = 0; index < previous.Count; index++)
            if (!previous[index].ReferenceTypeId.IsNull) Add(previous[index]);
    }
}
