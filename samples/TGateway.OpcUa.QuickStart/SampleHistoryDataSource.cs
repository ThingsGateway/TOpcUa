using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.QuickStart;

/// <summary>借用宿主固定的标量档案实现一次稳定查询，实际数据库可换成同一只读事务中的索引查询。</summary>
internal sealed class SampleHistoryDataSource : IUaHistoryDataSource
{
    /// <summary>宿主在全部查询完成前保持数组和标量值不变，关闭源只解除本次借用。</summary>
    private UaDataValue[]? _values;

    /// <summary>当前源只持有数组引用，结果页的预算由范围游标单独申报。</summary>
    public long RetainedBytes => 128;

    /// <summary>整个档案的覆盖起点，不能用查询窗口第一条代替。</summary>
    public DateTime? FirstTimestamp { get; }

    /// <summary>整个档案的覆盖终点，聚合用它识别部分覆盖。</summary>
    public DateTime? LastTimestamp { get; }

    /// <summary>档案按来源时刻升序排列；相同时间的原始顺序保持稳定。</summary>
    internal SampleHistoryDataSource(UaDataValue[] values)
    {
        _values = values;
        FirstTimestamp = values.Length == 0 ? null : values[0].SourceTimestamp;
        LastTimestamp = values.Length == 0 ? null : values[^1].SourceTimestamp;
    }

    /// <summary>仅定位包含两端的窗口，逐页读取时才分配输出数组。</summary>
    public ValueTask<IUaHistoryReader> OpenRangeAsync(DateTime first, DateTime last, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_values == null, this);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IUaHistoryReader>(new SampleHistoryValueReader(_values!,
            LowerBound(first, false), LowerBound(last, true)));
    }

    /// <summary>从目标前的最后一条向前查找，坏品质筛选不排除Uncertain。</summary>
    public ValueTask<UaDataValue?> ReadPreviousAsync(DateTime timestamp, bool inclusive, bool nonBadOnly,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_values == null, this);
        cancellationToken.ThrowIfCancellationRequested();
        for (var index = LowerBound(timestamp, inclusive) - 1; index >= 0; index--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = _values![index];
            if (!nonBadOnly || (value.StatusCode & UaStatusCodeMasks.BadSeverity) == 0)
                return ValueTask.FromResult<UaDataValue?>(value);
        }
        return ValueTask.FromResult<UaDataValue?>(null);
    }

    /// <summary>从目标后的第一条向后查找，本例只返回不含可变正文的标量值。</summary>
    public ValueTask<UaDataValue?> ReadNextAsync(DateTime timestamp, bool inclusive, bool nonBadOnly,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_values == null, this);
        cancellationToken.ThrowIfCancellationRequested();
        for (var index = LowerBound(timestamp, !inclusive); index < _values!.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = _values[index];
            if (!nonBadOnly || (value.StatusCode & UaStatusCodeMasks.BadSeverity) == 0)
                return ValueTask.FromResult<UaDataValue?>(value);
        }
        return ValueTask.FromResult<UaDataValue?>(null);
    }

    /// <summary>结束一次查询，不影响宿主档案或其他读者。</summary>
    public void Dispose() => _values = null;

    /// <summary>二分定位第一个大于或大于等于给定时刻的位置，避免窄窗扫描全部档案。</summary>
    private int LowerBound(DateTime time, bool after)
    {
        var first = 0;
        var end = _values!.Length;
        while (first < end)
        {
            var middle = first + (end - first) / 2;
            if (_values[middle].SourceTimestamp < time || after && _values[middle].SourceTimestamp == time)
                first = middle + 1;
            else end = middle;
        }
        return first;
    }
}
