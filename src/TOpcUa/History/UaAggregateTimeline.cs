using System;
using System.Collections.Generic;
using System.Threading;

namespace TOpcUa;

/// <summary>
/// 聚合游标独占的不可变记录索引，只在实际计算区间时解码正文。
/// </summary>
internal sealed class UaAggregateTimeline
{
    /// <summary>
    /// 同一提交边界取得的有序记录引用，存储后续替换不会改变此时间轴。
    /// </summary>
    private readonly UaHistoryRecord[] _records;

    /// <summary>
    /// 仅含坏样本时建立非坏位置索引；全部非坏时使用记录的自然顺序。
    /// </summary>
    private readonly int[]? _usable;

    /// <summary>
    /// 正文与记录索引的保守预算，在游标释放前不减少。
    /// </summary>
    internal long RetainedBytes { get; }

    /// <summary>
    /// 原始归档覆盖的首个时刻，裁剪后的内部空窗仍保留其全局边界。
    /// </summary>
    internal DateTime? FirstTime { get; }

    /// <summary>
    /// 真实归档的最后时刻，用于部分区间与外推的独立判断。
    /// </summary>
    internal DateTime? LastTime { get; }

    /// <summary>
    /// 插值请求晚于最后非坏原始点时只能外推；坏尾点不能充当未来右边界。
    /// </summary>
    internal bool RequiresExtrapolation(DateTime time) => _usable == null
        ? _records.Length != 0 && time > _records[^1].Timestamp
        : _usable.Length != 0 && time > _records[_usable[^1]].Timestamp;

    /// <summary>
    /// 接收内部记录引用数组并计入全部保留正文，取消时不发布半成品索引。
    /// </summary>
    internal UaAggregateTimeline(UaHistoryRecord[] records, CancellationToken cancellationToken)
        : this(records, cancellationToken, null, null)
    {
    }

    /// <summary>
    /// 接收裁剪记录及同一提交边界的全局首尾时间，仅扩展覆盖判断而不持有区间外的正文。
    /// </summary>
    internal UaAggregateTimeline(UaHistoryRecord[] records, CancellationToken cancellationToken, DateTime? firstTime, DateTime? lastTime)
    {
        _records = records;
        FirstTime = firstTime ?? (records.Length == 0 ? null : records[0].Timestamp);
        LastTime = lastTime ?? (records.Length == 0 ? null : records[^1].Timestamp);
        cancellationToken.ThrowIfCancellationRequested();
        List<int>? usable = null;
        long bytes = (long)records.Length * (IntPtr.Size + sizeof(int));
        for (var index = 0; index < records.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bytes = checked(bytes + records[index].Body.Length + 64L);
            if ((records[index].StatusCode & UaStatusCodeMasks.BadSeverity) == 0) usable?.Add(index);
            else if (usable == null)
            {
                usable = new List<int>(records.Length - 1);
                for (var prior = 0; prior < index; prior++) usable.Add(prior);
            }
        }
        _usable = usable?.ToArray();
        RetainedBytes = bytes;
    }

    /// <summary>
    /// 返回实际区间样本；正向包含早端、反向包含晚端，简单边界集使用严格内部样本。
    /// </summary>
    internal UaDataValue[] Read(DateTime early, DateTime late, bool includeEarly, bool includeLate, CancellationToken cancellationToken)
    {
        var records = RecordsInRange(early, late, includeEarly, includeLate);
        var result = new UaDataValue[records.Length];
        for (var index = 0; index < result.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            result[index] = records[index].Decode();
        }
        return result;
    }

    /// <summary>统计函数逐条解码游标拥有的有序归档记录，半开边界与原始区间读取相同。</summary>
    internal ReadOnlySpan<UaHistoryRecord> RecordsInRange(DateTime early, DateTime late, bool includeEarly, bool includeLate)
    {
        var first = Locate(early, !includeEarly);
        var end = Locate(late, includeLate);
        return _records.AsSpan(first, Math.Max(0, end - first));
    }

    /// <summary>按相同半开边界只解码首条或末条记录，交付正文仍由当前调用独占。</summary>
    internal UaDataValue? ReadEndpoint(DateTime early, DateTime late, bool includeEarly, bool includeLate, bool last,
        CancellationToken cancellationToken)
    {
        var first = Locate(early, !includeEarly);
        var end = Locate(late, includeLate);
        if (first >= end) return null;
        cancellationToken.ThrowIfCancellationRequested();
        return _records[last ? end - 1 : first].Decode();
    }

    /// <summary>逐条验证半开区间正文并保留首末好品质有限数值，避免物化整窗数据值。</summary>
    internal (UaVariant First, UaVariant Last, bool Skipped)? ReadGoodNumberEndpoints(DateTime early, DateTime late,
        bool includeEarly, bool includeLate, CancellationToken cancellationToken)
    {
        var first = Locate(early, !includeEarly);
        var end = Locate(late, includeLate);
        var left = -1;
        var right = -1;
        UaVariant firstValue = default;
        UaVariant lastValue = default;
        for (var index = first; index < end; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = _records[index].Decode();
            if (!UaAggregateRegions.IsGood(value.StatusCode) || value.Value is not { } variant
                || !UaValueOperations.TryGetAggregateNumber(variant, out _)) continue;
            if (left < 0)
            {
                left = index;
                firstValue = variant;
            }
            right = index;
            lastValue = variant;
        }
        return left < 0 ? null : (firstValue, lastValue, left != first || right != end - 1);
    }

    /// <summary>最坏品质只扫描已归档状态码，第二版仍计算缺失早端的真实边界并保留其失败语义。</summary>
    internal (uint StatusCode, int Count) ReadWorstQuality(DateTime early, DateTime late, bool includeEarly, bool includeLate,
        bool useBound, bool stepped, UaAggregateOptions configuration, CancellationToken cancellationToken)
    {
        var first = Locate(early, !includeEarly);
        var end = Locate(late, includeLate);
        if (first < end) cancellationToken.ThrowIfCancellationRequested();
        uint? bound = useBound && (first >= end || _records[first].Timestamp != early)
            ? Bound(early, true, stepped, true, configuration).StatusCode : null;
        if (first >= end && bound == null) return default;
        var worst = bound ?? _records[first].StatusCode;
        var count = bound.HasValue ? 1 : 0;
        for (var index = first; index < end; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var code = _records[index].StatusCode;
            var severity = code & UaStatusCodeMasks.Severity;
            var current = worst & UaStatusCodeMasks.Severity;
            if (severity > current) { worst = code; count = 1; }
            else if (severity == current) count++;
        }
        return (worst & UaStatusCodeMasks.CodeBits, count);
    }

    /// <summary>注释计数只定位半开区间，不为无需读取的已验证正文建立解码对象。</summary>
    internal int CountRecords(DateTime early, DateTime late, bool includeEarly, bool includeLate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Math.Max(0, Locate(late, includeLate) - Locate(early, !includeEarly));
    }

    /// <summary>Count只消费归档时固定的品质和时刻，逐条检查取消而不复制值载荷。</summary>
    internal (int Total, int Good) CountQuality(DateTime early, DateTime late, bool includeEarly, bool includeLate, CancellationToken cancellationToken)
    {
        var first = Locate(early, !includeEarly);
        var end = Locate(late, includeLate);
        var good = 0;
        for (var index = first; index < end; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (UaAggregateRegions.IsGood(_records[index].StatusCode)) good++;
        }
        return (Math.Max(0, end - first), good);
    }

    /// <summary>
    /// 边界与严格内部原始点合为一个数组，不重复精确端点；输出数组只属于本次计算。
    /// </summary>
    internal UaDataValue[] ReadBounded(DateTime early, DateTime late, bool simple, bool stepped, bool sourceType,
        UaAggregateOptions configuration, CancellationToken cancellationToken)
    {
        var first = Locate(early, true);
        var end = Locate(late);
        var result = new UaDataValue[Math.Max(0, end - first) + 2];
        result[0] = Bound(early, simple, stepped, sourceType, configuration);
        result[^1] = Bound(late, simple, stepped, sourceType, configuration);
        for (var index = 1; index < result.Length - 1; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            result[index] = _records[first + index - 1].Decode();
        }
        return result;
    }

    /// <summary>
    /// 取得早于区间的最后非坏原始值，供状态转移计数与时间品质使用。
    /// </summary>
    internal UaDataValue? Previous(DateTime time, bool nonBad, bool inclusive)
    {
        var position = Locate(time);
        if (inclusive && position < _records.Length && _records[position].Timestamp == time)
            return _records[position].Decode();
        if (!nonBad || _usable == null) return position == 0 ? null : _records[position - 1].Decode();
        var usable = Array.BinarySearch(_usable, position);
        usable = usable >= 0 ? usable - 1 : ~usable - 1;
        return usable < 0 ? null : _records[_usable[usable]].Decode();
    }

    /// <summary>
    /// 简单边界不跨过最近坏值且不外推；插值边界使用非坏索引并在跳过或外推时标记不确定。
    /// </summary>
    internal UaDataValue Bound(DateTime time, bool simple, bool stepped, bool sourceType, UaAggregateOptions configuration)
    {
        var position = Locate(time);
        if (position < _records.Length && _records[position].Timestamp == time
            && (simple || (_records[position].StatusCode & UaStatusCodeMasks.BadSeverity) == 0))
            return _records[position].Decode();
        var before = position - 1;
        var after = position;
        var uncertain = false;
        if (!simple && _usable != null)
        {
            var usable = Array.BinarySearch(_usable, position);
            usable = usable >= 0 ? usable : ~usable;
            before = usable == 0 ? -1 : _usable[usable - 1];
            after = usable < _usable.Length ? _usable[usable] : _records.Length;
            if (after < _records.Length && _records[after].Timestamp == time)
            {
                usable++;
                after = usable < _usable.Length ? _usable[usable] : _records.Length;
            }
            uncertain = before != position - 1 || after != position;
        }
        if (before < 0 || simple && (after >= _records.Length || (_records[before].StatusCode & UaStatusCodeMasks.BadSeverity) != 0))
            return NoData(time);
        var left = _records[before].Decode();
        UaDataValue? right = after < _records.Length ? _records[after].Decode() : null;
        if (right == null)
        {
            uncertain = true;
            if (!stepped && configuration.UseSlopedExtrapolation)
            {
                var previous = Previous(_records[before].Timestamp, true, false);
                if (previous != null)
                {
                    right = left;
                    left = previous.Value;
                }
            }
        }
        if (right != null && (right.Value.StatusCode & UaStatusCodeMasks.BadSeverity) != 0)
        {
            right = null;
            uncertain |= !stepped;
        }
        if (left.Value is not { } first) return NoData(time);
        var value = first;
        if (!stepped && right is { Value: { } second } last)
        {
            var fraction = (decimal)(time.Ticks - left.SourceTimestamp!.Value.Ticks)
                / (last.SourceTimestamp!.Value.Ticks - left.SourceTimestamp!.Value.Ticks);
            value = sourceType ? UaValueOperations.InterpolateNumber(first, second, fraction)
                : UaValueOperations.TryGetAggregateNumber(first, out var a) && UaValueOperations.TryGetAggregateNumber(second, out var b)
                    ? UaVariant.FromDouble(a * (1 - (double)fraction) + b * (double)fraction)
                    : throw new UaException(UaStatusCodes.BadTypeMismatch, "Aggregate interpolation requires finite numeric bounds.");
            uncertain |= (last.StatusCode & UaStatusCodeMasks.Severity) != UaStatusCodes.Good;
        }
        uncertain |= (left.StatusCode & UaStatusCodeMasks.Severity) != UaStatusCodes.Good;
        return new UaDataValue
        {
            Value = value,
            SourceTimestamp = time,
            ServerTimestamp = time,
            StatusCode = (uncertain ? UaStatusCodes.UncertainDataSubNormal : UaStatusCodes.Good)
                | UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated
        };
    }

    /// <summary>
    /// 首个不早于目标的索引，每个区间只需对数时间定位而不重扫先前历史。
    /// </summary>
    private int Locate(DateTime time, bool after = false)
    {
        var first = 0;
        var end = _records.Length;
        while (first < end)
        {
            var middle = first + (end - first) / 2;
            if (_records[middle].Timestamp < time || after && _records[middle].Timestamp == time) first = middle + 1;
            else end = middle;
        }
        return first;
    }

    /// <summary>
    /// 缺少有效边界仍返回请求时刻，不能把无数据变成零或附近样本。
    /// </summary>
    internal static UaDataValue NoData(DateTime time) => new() { SourceTimestamp = time, ServerTimestamp = time, StatusCode = UaStatusCodes.BadNoData };
}
