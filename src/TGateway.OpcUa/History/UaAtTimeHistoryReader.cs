using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 指定时刻读取只保留实际使用的边界记录，查询顺序和重复时刻按调用方原顺序交付。
/// </summary>
internal sealed class UaAtTimeHistoryReader : IUaHistoryReader
{
    /// <summary>
    /// 编译后的不可变边界计划，释放后不再持有旧归档正文。
    /// </summary>
    private UaAtTimeSample[]? _samples;

    /// <summary>
    /// 读取时固定阶梯或斜率语义，页间不会因外部配置改变。
    /// </summary>
    private readonly bool _stepped;

    /// <summary>
    /// 已完整交付的请求时刻数。
    /// </summary>
    private int _offset;

    /// <summary>
    /// 重复边界按逻辑计划保守计入，实际共享正文不会使准入低估保留成本。
    /// </summary>
    public long RetainedBytes { get; }

    /// <summary>
    /// 一次建立好值索引，后续每个请求时刻执行二分定位，不逐时刻扫描整个历史区间。
    /// </summary>
    internal UaAtTimeHistoryReader(List<UaHistoryRecord>? records, DateTime[] requestedTimes, bool simpleBounds, bool stepped,
        CancellationToken cancellationToken)
    {
        records ??= new List<UaHistoryRecord>();
        List<UaHistoryRecord>? usable = null;
        if (!simpleBounds)
        {
            usable = new List<UaHistoryRecord>(records.Count);
            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((record.StatusCode & UaStatusCodeMasks.BadSeverity) == 0) usable.Add(record);
            }
        }
        _stepped = stepped;
        _samples = new UaAtTimeSample[requestedTimes.Length];
        long bytes = (long)_samples.Length * 64;
        for (var index = 0; index < _samples.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sample = Plan(records, usable, requestedTimes[index], simpleBounds, stepped);
            _samples[index] = sample;
            bytes = checked(bytes + (sample.Before?.Body.Length ?? 0) + (sample.After?.Body.Length ?? 0));
        }
        RetainedBytes = bytes;
    }

    /// <summary>接管外部稳定边界已经编译的计划，后续取页沿用同一数值和品质计算。</summary>
    internal UaAtTimeHistoryReader(UaAtTimeSample[] samples, bool stepped)
    {
        _samples = samples;
        _stepped = stepped;
        long bytes = 24L + (long)samples.Length * 64;
        foreach (var sample in samples)
            bytes = checked(bytes + (sample.Before == null ? 0 : sample.Before.Body.LongLength + 80)
                + (sample.After == null ? 0 : sample.After.Body.LongLength + 80));
        RetainedBytes = bytes;
    }

    /// <summary>
    /// 原始精确点优先；简单边界保留最近坏值影响，非简单边界在好值索引中定位并标记跳过数据。
    /// </summary>
    private static UaAtTimeSample Plan(List<UaHistoryRecord> raw, List<UaHistoryRecord>? usable, DateTime time, bool simple, bool stepped)
    {
        var nextRaw = Locate(raw, time);
        if (nextRaw < raw.Count && raw[nextRaw].Timestamp == time)
            return new UaAtTimeSample(time, raw[nextRaw], null, true, false);
        var candidates = simple ? raw : usable!;
        var after = Locate(candidates, time);
        if (after == 0) return new UaAtTimeSample(time, null, null, false, false);
        var before = candidates[after - 1];
        var previous = !simple && !stepped && after == candidates.Count ? Locate(candidates, before.Timestamp) - 1 : -1;
        return Plan(time, simple, stepped, nextRaw > 0 ? raw[nextRaw - 1] : null,
            nextRaw < raw.Count ? raw[nextRaw] : null, before,
            after < candidates.Count ? candidates[after] : null,
            previous >= 0 ? candidates[previous] : null);
    }

    /// <summary>内存索引与外部相邻查询共用边界组合，引用身份表示未跳过原始采样。</summary>
    internal static UaAtTimeSample Plan(DateTime time, bool simple, bool stepped,
        UaHistoryRecord? rawBefore, UaHistoryRecord? rawAfter, UaHistoryRecord? before, UaHistoryRecord? right,
        UaHistoryRecord? previous)
    {
        if (rawAfter?.Timestamp == time) return new UaAtTimeSample(time, rawAfter, null, true, false);
        if (before == null) return new UaAtTimeSample(time, null, null, false, false);
        if ((before.StatusCode & UaStatusCodeMasks.BadSeverity) != 0)
            return new UaAtTimeSample(time, null, null, false, false);
        var uncertain = right == null || !simple && (rawBefore != null && !ReferenceEquals(before, rawBefore)
            || !stepped && rawAfter != null && !ReferenceEquals(right, rawAfter));
        if (simple && !stepped && right != null && (right.StatusCode & UaStatusCodeMasks.BadSeverity) != 0)
        {
            right = null;
            uncertain = true;
        }
        if (!simple && right == null && !stepped && previous != null)
        {
            right = before;
            before = previous;
        }
        return new UaAtTimeSample(time, before, right, false, uncertain);
    }

    /// <summary>
    /// 找到第一个不早于目标时刻的记录，分别供原始索引与好值索引使用。
    /// </summary>
    private static int Locate(List<UaHistoryRecord> records, DateTime time)
    {
        var first = 0;
        var end = records.Count;
        while (first < end)
        {
            var middle = first + (end - first) / 2;
            if (records[middle].Timestamp < time) first = middle + 1;
            else end = middle;
        }
        return first;
    }

    /// <summary>
    /// 每页只解码其实际边界，不在计划编译期构造所有值图；无数据与计算错误保留各自品质。
    /// </summary>
    public ValueTask<UaHistoryPage> ReadAsync(int maximumValues, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_samples == null, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumValues, 1);
        cancellationToken.ThrowIfCancellationRequested();
        var samples = _samples!;
        var count = Math.Min(maximumValues, samples.Length - _offset);
        var values = new UaDataValue[count];
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            values[index] = Evaluate(samples[_offset + index]);
        }
        _offset += count;
        return ValueTask.FromResult(new UaHistoryPage(values, null, _offset < samples.Length));
    }

    /// <summary>
    /// 数值插值调用源生成直接分派，状态保留不确定性并明确设置历史插值信息位。
    /// </summary>
    private UaDataValue Evaluate(UaAtTimeSample sample)
    {
        if (sample.Before == null) return new UaDataValue(null, UaStatusCodes.BadNoData, sample.Time);
        var before = sample.Before.Decode();
        if (sample.Exact) return before with { StatusCode = before.StatusCode & ~UaStatusCodeMasks.HistorianBits };
        var status = before.StatusCode;
        var result = before.Value;
        var serverTimestamp = before.ServerTimestamp;
        if (!_stepped && sample.After != null)
        {
            var after = sample.After.Decode();
            if (before.Value == null || after.Value == null)
                return new UaDataValue(null, UaStatusCodes.BadNoData, sample.Time);
            try
            {
                var fraction = (decimal)(sample.Time.Ticks - sample.Before.Timestamp.Ticks)
                    / (sample.After.Timestamp.Ticks - sample.Before.Timestamp.Ticks);
                result = UaValueOperations.InterpolateNumber(before.Value.Value, after.Value.Value, fraction);
                if ((after.StatusCode & UaStatusCodeMasks.Severity) != 0) status = UaStatusCodes.UncertainDataSubNormal;
            }
            catch (Exception exception) when (exception is OverflowException or UaException)
            {
                return new UaDataValue(null, exception is UaException ua ? ua.StatusCode : UaStatusCodes.BadTypeMismatch, sample.Time);
            }
        }
        if (sample.Uncertain) status = UaStatusCodes.UncertainDataSubNormal;
        status = status & ~UaStatusCodeMasks.HistorianBits | UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated;
        return new UaDataValue(result, status, sample.Time, serverTimestamp);
    }

    /// <summary>
    /// 只释放本读取的边界计划，不触碰存储或其它会话仍拥有的记录。
    /// </summary>
    public void Dispose() => _samples = null;
}

/// <summary>
/// 一个请求时刻的稳定边界与品质来源，Exact 表示直接交付原始值而不进行插值。
/// </summary>
internal readonly record struct UaAtTimeSample(DateTime Time, UaHistoryRecord? Before, UaHistoryRecord? After, bool Exact, bool Uncertain);
