using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace TOpcUa;

/// <summary>可独立保留和修改的历史值页。规则数值列共享时标，私有标量正文可按行读取，其余页持有完整值。</summary>
public sealed class UaHistoryValues : IReadOnlyList<UaDataValue>
{
    /// <summary>各页持有完整值数组、数值列或独立行索引，首次修改后统一使用完整值数组。</summary>
    private volatile object _storage;
    /// <summary>规则页每一行共有的品质和皮秒，以及首行的源时间与服务时间。</summary>
    private readonly UaDataValue _first;
    /// <summary>源时间的相邻间隔，以一百纳秒为单位。</summary>
    private long _step;
    /// <summary>按时刻读取的插值页可逐行共享源时间与服务时间，其余规则页使用首行的固定服务时间。</summary>
    private bool _serverFollowsSource;

    /// <summary>使用调用方指定的数组作为可变页。</summary>
    private UaHistoryValues(UaDataValue[] values) => (_storage, Length) = (values, values.Length);

    /// <summary>接收页共享不可变的正文，首次修改时展开到本页独占的数组。</summary>
    internal UaHistoryValues(UaIndexedHistoryValues indexed, int count) => (_storage, Length) = (indexed, count);

    /// <summary>为接收页保留实际数值及首行元数据。</summary>
    internal UaHistoryValues(UaHistoryNumbers numbers, UaDataValue first, long step = 0)
    {
        _storage = numbers;
        _first = first;
        _step = step;
        Length = numbers.Length;
    }

    /// <summary>模型赋值沿用输入数组的可变内容，空引用仍表示缺失字段。</summary>
    [return: NotNullIfNotNull(nameof(values))]
    public static implicit operator UaHistoryValues?(UaDataValue[]? values) => values == null ? null : new(values);

    /// <summary>线上数据值的完整数量。</summary>
    public int Length { get; }
    /// <summary>集合接口的元素数与公开页长度相同。</summary>
    public int Count => Length;

    /// <summary>随机读取恢复完整值，首次修改可将任意异构值写入同一页。</summary>
    public UaDataValue this[int index]
    {
        get => ReadValue(_storage, index);
        set
        {
            var storage = _storage;
            if (storage is not UaDataValue[])
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Length);
                var expanded = Expand(storage, Length);
                var previous = Interlocked.CompareExchange(ref _storage, expanded, storage);
                storage = ReferenceEquals(previous, storage) ? expanded : previous;
            }
            ((UaDataValue[])storage)[index] = value;
        }
    }

    /// <summary>数组模式可直接使用原有批量编码预留，规则模式逐值写出相同字段。</summary>
    internal void Write(ref UaBinaryWriter writer)
    {
        var storage = _storage;
        if (storage is UaDataValue[] values)
        {
            writer.WriteDataValueArray(values);
            return;
        }
        writer.WriteArrayLength(Length);
        for (var i = 0; i < Length; i++) writer.WriteDataValue(ReadValue(storage, i));
    }

    /// <summary>每一行通过标准读取器完成类型、配额和深度校验。首次遇到异构行只展开已读部分。</summary>
    internal static UaHistoryValues? Read(ref UaBinaryReader reader)
    {
        var count = reader.ReadArrayLength(1);
        if (count < 0) return null;
        if (count == 0) return Array.Empty<UaDataValue>();
        var first = reader.ReadDataValue();
        if (count < 8 || first.Value is not { Type: UaBuiltInType.Double, IsArray: false } scalar)
        {
            var values = new UaDataValue[count];
            values[0] = first;
            for (var i = 1; i < count; i++) values[i] = reader.ReadDataValue();
            return values;
        }
        var numbers = new double[count];
        var column = new UaHistoryNumbers(numbers);
        var page = new UaHistoryValues(column, first);
        numbers[0] = scalar.GetDouble();
        for (var i = 1; i < count; i++)
        {
            var value = reader.ReadDataValue();
            if (value.Value is { Type: UaBuiltInType.Double, IsArray: false } number
                && page.MatchesMetadata(i, value))
            {
                numbers[i] = number.GetDouble();
                continue;
            }
            var values = page.Expand(column, i);
            values[i] = value;
            for (i++; i < count; i++) values[i] = reader.ReadDataValue();
            page._storage = values;
            break;
        }
        return page;
    }

    /// <summary>比较相邻实际源时间差，避免在验证不规则日期前乘出越界的预测时间。</summary>
    private bool MatchesMetadata(int index, UaDataValue value)
    {
        if (index == 1)
            _serverFollowsSource = _first.SourceTimestamp.HasValue && _first.ServerTimestamp == _first.SourceTimestamp
                && value.SourceTimestamp.HasValue && value.ServerTimestamp == value.SourceTimestamp;
        if (value.StatusCode != _first.StatusCode || value.SourcePicoseconds != _first.SourcePicoseconds
            || value.ServerPicoseconds != _first.ServerPicoseconds
            || value.ServerTimestamp != (_serverFollowsSource ? value.SourceTimestamp : _first.ServerTimestamp))
            return false;
        if (_first.SourceTimestamp is not { } start) return value.SourceTimestamp == null;
        if (value.SourceTimestamp is not { } time) return false;
        if (index == 1) _step = time.Ticks - start.Ticks;
        return time.Ticks - (start.Ticks + _step * (index - 1L)) == _step;
    }

    /// <summary>只重建已验证的逻辑行，保留原时间的存在状态与 Kind。</summary>
    private UaDataValue Restore(int index, double number)
    {
        var source = _first.SourceTimestamp?.AddTicks(_step * index);
        return _first with
        {
            Value = UaVariant.FromDouble(number),
            SourceTimestamp = source,
            ServerTimestamp = _serverFollowsSource ? source : _first.ServerTimestamp
        };
    }

    /// <summary>从选定的页存储读取，展开或写出期间都使用同一份快照。</summary>
    private UaDataValue ReadValue(object storage, int index) => storage switch
    {
        UaDataValue[] values => values[index],
        UaIndexedHistoryValues indexed => indexed[index],
        _ => Restore(index, ((UaHistoryNumbers)storage)[index])
    };

    /// <summary>还原已验证的前缀，完成后才向调用方发布可变数组。</summary>
    private UaDataValue[] Expand(object storage, int written)
    {
        var values = new UaDataValue[Length];
        for (var i = 0; i < written; i++) values[i] = ReadValue(storage, i);
        return values;
    }

    /// <summary>顺序枚举与随机索引读取相同的公开值。</summary>
    public IEnumerator<UaDataValue> GetEnumerator()
    {
        for (var i = 0; i < Length; i++) yield return this[i];
    }
    /// <summary>非泛型集合遍历沿用同一页次序。</summary>
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
