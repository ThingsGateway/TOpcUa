using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;

namespace TGateway.OpcUa;

/// <summary>按选择子句顺序保存事件字段，通知交付后及会话关闭后仍可访问。</summary>
/// <remarks>压缩页中的行共享该页的列。长期保存单行时可调用 <see cref="ToArray"/> 复制字段并释放原页引用。</remarks>
public sealed class UaEventFields : IReadOnlyList<UaVariant>
{
    /// <summary>解码时持有列页，首次修改时原子发布该行的可变数组并释放列页的引用。</summary>
    private volatile object _storage;
    /// <summary>列页内的行号。独立数组模式直接按字段索引访问。</summary>
    private readonly int _index;

    /// <summary>使用业务提交的字段数组，读写直接观察该数组。</summary>
    private UaEventFields(UaVariant[] array) => _storage = array;
    /// <summary>同一通知的规则行共享列头，各可变单元仍有自己的值。</summary>
    internal UaEventFields(UaEventColumns columns, int index) { _storage = columns; _index = index; }
    /// <summary>保留提交数组、空数组与缺失行三种状态。</summary>
    [return: NotNullIfNotNull(nameof(array))]
    public static implicit operator UaEventFields?(UaVariant[]? array) => array == null ? null : new(array);
    /// <summary>此事件实际交付的字段数。</summary>
    public int Length
    {
        get
        {
            var storage = _storage;
            return storage is UaEventColumns columns ? columns.Width : ((UaVariant[])storage).Length;
        }
    }
    /// <summary>集合访问使用同一字段数量。</summary>
    public int Count => Length;
    /// <summary>读取和替换本行的单个字段，发布后按写入的最新值返回。</summary>
    public UaVariant this[int column]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            var storage = _storage;
            return storage is UaEventColumns columns ? columns.Get(_index, column) : ((UaVariant[])storage)[column];
        }
        set
        {
            var storage = _storage;
            if (storage is UaEventColumns columns)
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)column, (uint)columns.Width);
                var row = CopyRow(columns);
                var previous = Interlocked.CompareExchange(ref _storage, row, columns);
                storage = ReferenceEquals(previous, columns) ? row : previous;
            }
            ((UaVariant[])storage)[column] = value;
        }
    }
    /// <summary>复制当前行的字段到独立数组，数组不持有页级列存储。单个 Variant 中的可变值仍与原字段共享。</summary>
    public UaVariant[] ToArray()
    {
        var storage = _storage;
        return storage is UaVariant[] array ? (UaVariant[])array.Clone() : CopyRow((UaEventColumns)storage);
    }

    /// <summary>从共享列中取出当前行，供显式复制和首次字段修改使用。</summary>
    private UaVariant[] CopyRow(UaEventColumns columns)
    {
        var result = new UaVariant[columns.Width];
        for (var column = 0; column < result.Length; column++) result[column] = columns.Get(_index, column);
        return result;
    }

    /// <summary>按选择子句的原顺序枚举此行的全部字段。</summary>
    public IEnumerator<UaVariant> GetEnumerator()
    {
        for (var i = 0; i < Length; i++) yield return this[i];
    }
    /// <summary>非泛型遍历也保留原字段顺序。</summary>
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
