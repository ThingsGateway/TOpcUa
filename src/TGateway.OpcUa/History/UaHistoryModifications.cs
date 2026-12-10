using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>一页完整修改记录。整批事务的相同记录仅保存一次，异构页与修改后的页独占值数组。</summary>
public sealed class UaHistoryModifications : IReadOnlyList<ModificationInfo>
{
    /// <summary>统一页的事务元数据，由值类型和不可变作者文本组成。</summary>
    private readonly ModificationInfo _first;
    /// <summary>存在不同记录或由调用方写入时，独占完整记录数组。</summary>
    private volatile ModificationInfo[]? _items;

    /// <summary>数组赋值沿用该数组的修改，不复制作者文本。</summary>
    private UaHistoryModifications(ModificationInfo[] items) { _items = items; Length = items.Length; }
    /// <summary>同一批事务按真实记录数量建立紧凑页。</summary>
    internal UaHistoryModifications(ModificationInfo first, int length) { _first = first; Length = length; }

    /// <summary>赋值缺失、空数组及实际记录时保留各自含义。</summary>
    [return: NotNullIfNotNull(nameof(items))]
    public static implicit operator UaHistoryModifications?(ModificationInfo[]? items) => items == null ? null : new(items);
    /// <summary>完整线上记录数。</summary>
    public int Length { get; }
    /// <summary>集合接口中的同一记录数。</summary>
    public int Count => Length;

    /// <summary>读取按值交付对应记录，写入只影响指定位置。</summary>
    public ModificationInfo this[int index]
    {
        get
        {
            if (_items != null) return _items[index];
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Length);
            return _first;
        }
        set
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Length);
            var items = _items;
            if (items == null)
            {
                items = new ModificationInfo[Length];
                Array.Fill(items, _first);
                items = Interlocked.CompareExchange(ref _items, items, null) ?? items;
            }
            items[index] = value;
        }
    }

    /// <summary>逐条按生成 codec 校验和解码，元数据不同时才为所有记录保留独立槽。</summary>
    internal static UaHistoryModifications? Read(ref UaBinaryReader reader)
    {
        var count = reader.ReadArrayLength(0);
        if (count < 0) return null;
        if (count == 0) return Array.Empty<ModificationInfo>();
        var page = new UaHistoryModifications(UaProtocolCodec.ReadModificationInfo(ref reader), count);
        for (var i = 1; i < count; i++)
        {
            var item = UaProtocolCodec.ReadModificationInfo(ref reader);
            if (page._items == null && item.ModificationTime == page._first.ModificationTime
                && item.UpdateType == page._first.UpdateType && item.UserName == page._first.UserName) continue;
            if (page._items == null)
            {
                page._items = new ModificationInfo[count];
                page._items.AsSpan(0, i).Fill(page._first);
            }
            page._items[i] = item;
        }
        return page;
    }

    /// <summary>按线顺序枚举完整记录，包括页内相同事务的每一项。</summary>
    public IEnumerator<ModificationInfo> GetEnumerator()
    {
        for (var i = 0; i < Length; i++) yield return this[i];
    }
    /// <summary>非泛型枚举沿用相同的字段及顺序。</summary>
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
