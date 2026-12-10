using System;
using System.Runtime.CompilerServices;
using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>通知页按选择字段存储，重复数值及不可变引用共用首值，变化、异构和可变字段完整保留。</summary>
internal sealed class UaEventColumns
{
    /// <summary>不变列保留首值。引用和原始位分别在首次出现差异时展开，读取时直接取相应的类型化列。</summary>
    private readonly (UaVariant First, object?[]? References, ulong[]? Bits)[] _columns;
    /// <summary>已验证形状相同的最大行数，决定各展开列的容量。</summary>
    private readonly int _rows;
    /// <summary>页宽来自第一行的线上长度，进入列模式前已验证总容量。</summary>
    private UaEventColumns(int width, int rows)
    {
        _columns = new (UaVariant, object?[]?, ulong[]?)[width];
        _rows = rows;
    }
    /// <summary>该页内所有列存储行的实际字段数。</summary>
    internal int Width => _columns.Length;
    /// <summary>取得指定行、列的完整 Variant。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal UaVariant Get(int row, int column)
    {
        ref var slot = ref _columns[column];
        var first = slot.First.Storage;
        return UaVariant.FromStorage(slot.References is { } references ? references[row] : first.Reference,
            slot.Bits is { } bits ? bits[row] : first.Bits);
    }

    /// <summary>所有行在返回前解码完成，宽度不同的行按自身长度持有独立数组，不借用网络正文。</summary>
    internal static EventFieldList[]? Read(ref UaBinaryReader reader)
    {
        var count = reader.ReadArrayLength(sizeof(uint) + sizeof(int));
        if (count < 0) return null;
        if (count == 0) return Array.Empty<EventFieldList>();
        var result = new EventFieldList[count];
        UaEventColumns? columns = null;
        for (var row = 0; row < count; row++)
        {
            reader.EnterStructure();
            try
            {
                var handle = reader.ReadUInt32();
                var width = reader.ReadArrayLength(1);
                if (row == 0 && count >= 8 && width is > 0 and <= 64
                    && (long)count * width <= reader.Remaining && (long)count * width <= 131_072)
                    columns = new UaEventColumns(width, count);
                UaEventFields? fields = null;
                if (columns != null && width == columns.Width)
                {
                    for (var col = 0; col < width; col++)
                        columns.Append(row, col, reader.ReadVariant());
                    fields = new UaEventFields(columns, row);
                }
                else if (width >= 0)
                {
                    var values = width == 0 ? Array.Empty<UaVariant>() : new UaVariant[width];
                    for (var col = 0; col < width; col++) values[col] = reader.ReadVariant();
                    fields = values;
                }
                result[row] = new EventFieldList { ClientHandle = handle, EventFields = fields };
            }
            finally { reader.ExitStructure(); }
        }
        return result;
    }

    /// <summary>只在构造页时追加。列形状改变时恢复已读前缀，发布后的各列保持只读。</summary>
    private void Append(int row, int column, UaVariant value)
    {
        ref var slot = ref _columns[column];
        if (row == 0)
        {
            slot.First = value;
            return;
        }
        var first = slot.First.Storage;
        var current = value.Storage;
        var references = slot.References;
        if (references != null) references[row] = current.Reference;
        else if (!ReferenceEquals(current.Reference, first.Reference))
        {
            references = new object?[_rows];
            references.AsSpan(0, row).Fill(first.Reference);
            references[row] = current.Reference;
            slot.References = references;
        }
        var bits = slot.Bits;
        if (bits != null) bits[row] = current.Bits;
        else if (current.Bits != first.Bits)
        {
            bits = new ulong[_rows];
            bits.AsSpan(0, row).Fill(first.Bits);
            bits[row] = current.Bits;
            slot.Bits = bits;
        }
    }
}
