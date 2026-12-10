using System;
using System.Threading;

namespace TGateway.OpcUa;

/// <summary>
/// 标准数据聚合的独立区间计算，函数身份由源生成常量分派，数值类型由静态生成操作处理。
/// </summary>
internal static class UaAggregateCalculator
{
    /// <summary>
    /// 计算结果信息位，不能把低位聚合标记误当成独立状态子码。
    /// </summary>
    private const uint Calculated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated;

    /// <summary>
    /// 逐项声明已实现的数据函数，不以标准数值范围猜测函数支持。
    /// </summary>
    internal static bool Supports(UaNodeId id) => id.NamespaceIndex == 0 && id.NumericIdentifier is
        UaNodeIdValues.AggregateFunctionInterpolative or UaNodeIdValues.AggregateFunctionAverage
        or UaNodeIdValues.AggregateFunctionTimeAverage or UaNodeIdValues.AggregateFunctionTimeAverage2
        or UaNodeIdValues.AggregateFunctionTotal or UaNodeIdValues.AggregateFunctionTotal2
        or UaNodeIdValues.AggregateFunctionMinimum or UaNodeIdValues.AggregateFunctionMaximum
        or UaNodeIdValues.AggregateFunctionMinimumActualTime or UaNodeIdValues.AggregateFunctionMaximumActualTime
        or UaNodeIdValues.AggregateFunctionRange or UaNodeIdValues.AggregateFunctionMinimum2 or UaNodeIdValues.AggregateFunctionMaximum2
        or UaNodeIdValues.AggregateFunctionMinimumActualTime2 or UaNodeIdValues.AggregateFunctionMaximumActualTime2
        or UaNodeIdValues.AggregateFunctionRange2 or UaNodeIdValues.AggregateFunctionCount
        or UaNodeIdValues.AggregateFunctionDurationInStateZero or UaNodeIdValues.AggregateFunctionDurationInStateNonZero
        or UaNodeIdValues.AggregateFunctionNumberOfTransitions or UaNodeIdValues.AggregateFunctionStart
        or UaNodeIdValues.AggregateFunctionEnd or UaNodeIdValues.AggregateFunctionDelta or UaNodeIdValues.AggregateFunctionStartBound
        or UaNodeIdValues.AggregateFunctionEndBound or UaNodeIdValues.AggregateFunctionDeltaBounds
        or UaNodeIdValues.AggregateFunctionDurationGood or UaNodeIdValues.AggregateFunctionDurationBad
        or UaNodeIdValues.AggregateFunctionPercentGood or UaNodeIdValues.AggregateFunctionPercentBad
        or UaNodeIdValues.AggregateFunctionWorstQuality or UaNodeIdValues.AggregateFunctionWorstQuality2
        or UaNodeIdValues.AggregateFunctionStandardDeviationPopulation or UaNodeIdValues.AggregateFunctionVariancePopulation
        or UaNodeIdValues.AggregateFunctionStandardDeviationSample or UaNodeIdValues.AggregateFunctionVarianceSample;

    /// <summary>
    /// 按请求方向固定半开区间，内部计算始终按时间递增，结果时标为请求方向起点。
    /// </summary>
    internal static UaDataValue Compute(uint function, UaAggregateTimeline timeline, DateTime early, DateTime late, bool reverse,
        bool stepped, UaAggregateOptions configuration, CancellationToken cancellationToken)
    {
        var stamp = reverse ? late : early;
        if (function == UaNodeIdValues.AggregateFunctionAnnotationCount)
            return Result(UaVariant.FromInt32(timeline.CountRecords(early, late, !reverse, reverse, cancellationToken)), Calculated, stamp);
        if (function == UaNodeIdValues.AggregateFunctionInterpolative)
            return timeline.Bound(stamp, false, stepped, true, configuration);
        if (timeline.FirstTime == null || late < timeline.FirstTime
            || early > timeline.LastTime && function is not (UaNodeIdValues.AggregateFunctionTimeAverage or UaNodeIdValues.AggregateFunctionTotal))
            return UaAggregateTimeline.NoData(stamp);
        if (function == UaNodeIdValues.AggregateFunctionCount)
        {
            var counts = timeline.CountQuality(early, late, !reverse, reverse, cancellationToken);
            var status = ValueStatus(counts.Total, counts.Good, configuration);
            return Result(UaVariant.FromInt32(counts.Good), IsBad(status) ? status : status | Calculated, stamp);
        }
        if (function is UaNodeIdValues.AggregateFunctionStartBound or UaNodeIdValues.AggregateFunctionEndBound or UaNodeIdValues.AggregateFunctionDeltaBounds)
            return Bounds(function, timeline, early, late, reverse, stepped, configuration);
        if (function is UaNodeIdValues.AggregateFunctionTimeAverage or UaNodeIdValues.AggregateFunctionTotal
            or UaNodeIdValues.AggregateFunctionTimeAverage2 or UaNodeIdValues.AggregateFunctionTotal2)
        {
            var simple = function is UaNodeIdValues.AggregateFunctionTimeAverage2 or UaNodeIdValues.AggregateFunctionTotal2;
            var values = timeline.ReadBounded(early, late, simple, stepped, false, configuration, cancellationToken);
            return TimeAverage(values, simple, stepped, configuration, stamp,
                function is UaNodeIdValues.AggregateFunctionTotal or UaNodeIdValues.AggregateFunctionTotal2);
        }
        if (function is UaNodeIdValues.AggregateFunctionMinimum2 or UaNodeIdValues.AggregateFunctionMaximum2 or UaNodeIdValues.AggregateFunctionRange2
            or UaNodeIdValues.AggregateFunctionMinimumActualTime2 or UaNodeIdValues.AggregateFunctionMaximumActualTime2)
        {
            var values = timeline.ReadBounded(early, late, true, stepped, true, configuration, cancellationToken);
            return Extremum(values, function, configuration, stamp, late, reverse, stepped, true);
        }
        if (function is UaNodeIdValues.AggregateFunctionDurationInStateZero or UaNodeIdValues.AggregateFunctionDurationInStateNonZero)
        {
            var values = timeline.ReadBounded(early, late, true, stepped, true, configuration, cancellationToken);
            return StateDuration(values, function == UaNodeIdValues.AggregateFunctionDurationInStateNonZero, stepped, configuration, stamp);
        }
        if (function is UaNodeIdValues.AggregateFunctionDurationGood or UaNodeIdValues.AggregateFunctionDurationBad
            or UaNodeIdValues.AggregateFunctionPercentGood or UaNodeIdValues.AggregateFunctionPercentBad)
            return QualityDuration(function, timeline, early, late, stamp, cancellationToken);
        if (function is UaNodeIdValues.AggregateFunctionStart or UaNodeIdValues.AggregateFunctionEnd)
            return timeline.ReadEndpoint(early, late, !reverse, reverse, function == UaNodeIdValues.AggregateFunctionEnd,
                cancellationToken) ?? UaAggregateTimeline.NoData(stamp);
        if (function == UaNodeIdValues.AggregateFunctionDelta)
        {
            var endpoints = timeline.ReadGoodNumberEndpoints(early, late, !reverse, reverse, cancellationToken);
            return endpoints is not { } numbers ? UaAggregateTimeline.NoData(stamp)
                : Result(UaValueOperations.SubtractAggregateNumbers(numbers.Last, numbers.First, false),
                    (numbers.Skipped ? UaStatusCodes.UncertainDataSubNormal : UaStatusCodes.Good) | Calculated, stamp);
        }
        if (function is UaNodeIdValues.AggregateFunctionWorstQuality or UaNodeIdValues.AggregateFunctionWorstQuality2)
        {
            var worst = timeline.ReadWorstQuality(early, late, !reverse, reverse,
                function == UaNodeIdValues.AggregateFunctionWorstQuality2, stepped, configuration, cancellationToken);
            return worst.Count == 0 ? UaAggregateTimeline.NoData(stamp)
                : Result(UaVariant.FromStatusCode(worst.StatusCode),
                    Calculated | (worst.Count > 1 ? UaStatusCodeMasks.HistorianMultipleValues : 0), stamp);
        }
        if (IsRawStatistic(function))
        {
            var records = timeline.RecordsInRange(early, late, !reverse, reverse);
            return Statistics(records, function, configuration, stamp, cancellationToken);
        }
        var raw = timeline.Read(early, late, !reverse, reverse, cancellationToken);
        return function switch
        {
            UaNodeIdValues.AggregateFunctionNumberOfTransitions => Transitions(raw, timeline.Previous(early, true, false), configuration, stamp),
            UaNodeIdValues.AggregateFunctionMinimum or UaNodeIdValues.AggregateFunctionMaximum or UaNodeIdValues.AggregateFunctionRange
                or UaNodeIdValues.AggregateFunctionMinimumActualTime or UaNodeIdValues.AggregateFunctionMaximumActualTime
                => Extremum(raw, function, configuration, stamp, late, reverse, stepped, false),
            _ => throw new UaException(UaStatusCodes.BadAggregateNotSupported, "The requested data aggregate is not supported.")
        };
    }

    /// <summary>
    /// 只有插值边界函数可以使用尾端外推，简单边界和原始统计不能因此隐藏不完整区间。
    /// </summary>
    internal static bool UsesExtrapolation(uint function, UaAggregateTimeline timeline, DateTime late) =>
        function is UaNodeIdValues.AggregateFunctionInterpolative or UaNodeIdValues.AggregateFunctionTimeAverage or UaNodeIdValues.AggregateFunctionTotal
        && timeline.RequiresExtrapolation(late);

    /// <summary>这些统计函数只消费方向半开区间内的原始记录，归档覆盖时间独立参与品质判定。</summary>
    internal static bool IsRawStatistic(uint function) => function is UaNodeIdValues.AggregateFunctionAverage
        or UaNodeIdValues.AggregateFunctionStandardDeviationPopulation or UaNodeIdValues.AggregateFunctionStandardDeviationSample
        or UaNodeIdValues.AggregateFunctionVariancePopulation or UaNodeIdValues.AggregateFunctionVarianceSample;

    /// <summary>
    /// 平均使用缩放在线均值，方差使用在线中心矩；只接纳好品质有限数值，不保存额外数值列表。
    /// </summary>
    private static UaDataValue Statistics(ReadOnlySpan<UaHistoryRecord> records, uint function, UaAggregateOptions configuration, DateTime stamp,
        CancellationToken cancellationToken)
    {
        var count = 0;
        var average = function == UaNodeIdValues.AggregateFunctionAverage;
        var exponent = int.MinValue;
        double mean = 0, moment = 0;
        var good = 0;
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = record.Decode();
            if (!UaAggregateRegions.IsGood(value.StatusCode)) continue;
            good++;
            if (value.Value is not { } variant
                || !UaValueOperations.TryGetAggregateNumber(variant, out var number))
                continue;
            count++;
            if (average)
            {
                if (count == 1) mean = number;
                else if (number != mean) mean = mean * ((double)(count - 1) / count) + number / count;
                continue;
            }
            if (number != 0 && Math.ILogB(number) is var next && next > exponent)
            {
                if (exponent != int.MinValue)
                {
                    mean = Math.ScaleB(mean, exponent - next);
                    moment = Math.ScaleB(moment, 2 * (exponent - next));
                }
                exponent = next;
            }
            var scaled = number == 0 ? 0 : Math.ScaleB(number, -exponent);
            var delta = scaled - mean;
            mean += delta / count;
            moment += delta * (scaled - mean);
        }
        if (count == 0) return UaAggregateTimeline.NoData(stamp);
        var sample = function is UaNodeIdValues.AggregateFunctionStandardDeviationSample or UaNodeIdValues.AggregateFunctionVarianceSample;
        var deviation = function is UaNodeIdValues.AggregateFunctionStandardDeviationSample or UaNodeIdValues.AggregateFunctionStandardDeviationPopulation;
        var variance = count <= 1 ? 0 : Math.Max(0, moment / (sample ? count - 1 : count));
        var result = average ? mean : variance == 0 ? 0 : deviation ? Math.ScaleB(Math.Sqrt(variance), exponent) : Math.ScaleB(variance, 2 * exponent);
        var status = average ? ValueStatus(records.Length, good, configuration) : count < records.Length ? UaStatusCodes.UncertainDataSubNormal : UaStatusCodes.Good;
        return NumericResult(result, status | Calculated, stamp);
    }

    /// <summary>
    /// 首个非坏样本与区间之前的非坏状态比较，无前态也算一次变化；内容比较使用生成入口。
    /// </summary>
    private static UaDataValue Transitions(ReadOnlySpan<UaDataValue> values, UaDataValue? previous, UaAggregateOptions configuration, DateTime stamp)
    {
        var count = 0;
        var last = previous?.Value;
        foreach (var value in values)
        {
            if (IsBad(value.StatusCode)) continue;
            if (last == null || value.Value == null || !UaValueOperations.ContentEquals(last.Value, value.Value.Value)) count++;
            last = value.Value;
        }
        var status = ValueStatus(values, configuration, false);
        return Result(UaVariant.FromInt32(count), IsBad(status) ? status : status | Calculated, stamp);
    }

    /// <summary>
    /// 简单首末边界保留不确定状态；EndBound 使用请求起点时标，DeltaBounds 始终按年代顺序相减。
    /// </summary>
    private static UaDataValue Bounds(uint function, UaAggregateTimeline timeline, DateTime early, DateTime late, bool reverse,
        bool stepped, UaAggregateOptions configuration)
    {
        var stamp = reverse ? late : early;
        var first = timeline.Bound(early, true, stepped, true, configuration);
        var last = timeline.Bound(late, true, stepped, true, configuration);
        if (function == UaNodeIdValues.AggregateFunctionDeltaBounds)
        {
            if (IsBad(first.StatusCode) || IsBad(last.StatusCode) || first.Value == null || last.Value == null) return UaAggregateTimeline.NoData(stamp);
            var status = UaAggregateRegions.IsGood(first.StatusCode) && UaAggregateRegions.IsGood(last.StatusCode)
                ? UaStatusCodes.Good : UaStatusCodes.UncertainDataSubNormal;
            return Result(UaValueOperations.SubtractAggregateNumbers(last.Value.Value, first.Value.Value, false), status | Calculated, stamp);
        }
        var end = function == UaNodeIdValues.AggregateFunctionEndBound;
        var value = end != reverse ? last : first;
        if (IsBad(value.StatusCode)) return UaAggregateTimeline.NoData(value.SourceTimestamp ?? stamp);
        return end ? value with { SourceTimestamp = stamp, ServerTimestamp = stamp, StatusCode = value.StatusCode | Calculated } : value;
    }

    /// <summary>
    /// 极值直接保留选中 Variant，UInt64 相邻极值不会经 Double 缩窄；普通版本与简单边界版本分别算品质。
    /// </summary>
    private static UaDataValue Extremum(ReadOnlySpan<UaDataValue> values, uint function, UaAggregateOptions configuration,
        DateTime stamp, DateTime late, bool reverse, bool stepped, bool bounded)
    {
        var minimum = -1;
        var maximum = -1;
        var minimumDuplicates = false;
        var maximumDuplicates = false;
        var bad = false;
        for (var index = 0; index < values.Length; index++)
        {
            var value = values[index];
            if (bounded && stepped && value.SourceTimestamp == late) break;
            if ((bounded ? !UaAggregateRegions.IsUsable(value.StatusCode, configuration) : IsBad(value.StatusCode))
                || value.Value is not { } variant || !UaValueOperations.TryGetAggregateNumber(variant, out _))
            {
                bad = true;
                continue;
            }
            var toMinimum = minimum < 0 ? -1 : UaValueOperations.CompareAggregateNumbers(variant, values[minimum].Value!.Value);
            var toMaximum = maximum < 0 ? 1 : UaValueOperations.CompareAggregateNumbers(variant, values[maximum].Value!.Value);
            if (toMinimum < 0) { minimum = index; minimumDuplicates = false; }
            else if (toMinimum == 0) minimumDuplicates = true;
            if (toMaximum > 0) { maximum = index; maximumDuplicates = false; }
            else if (toMaximum == 0) maximumDuplicates = true;
        }
        if (minimum < 0) return UaAggregateTimeline.NoData(stamp);
        var range = function is UaNodeIdValues.AggregateFunctionRange or UaNodeIdValues.AggregateFunctionRange2;
        var isMaximum = function is UaNodeIdValues.AggregateFunctionMaximum or UaNodeIdValues.AggregateFunctionMaximum2
            or UaNodeIdValues.AggregateFunctionMaximumActualTime or UaNodeIdValues.AggregateFunctionMaximumActualTime2;
        var actual = function is UaNodeIdValues.AggregateFunctionMinimumActualTime or UaNodeIdValues.AggregateFunctionMaximumActualTime
            or UaNodeIdValues.AggregateFunctionMinimumActualTime2 or UaNodeIdValues.AggregateFunctionMaximumActualTime2;
        var selected = values[isMaximum ? maximum : minimum];
        var status = bounded ? selected.StatusCode : bad || !UaAggregateRegions.IsGood(selected.StatusCode)
            || range && !UaAggregateRegions.IsGood(values[maximum].StatusCode) ? UaStatusCodes.UncertainDataSubNormal : UaStatusCodes.Good;
        var variantResult = range ? UaValueOperations.SubtractAggregateNumbers(values[maximum].Value!.Value, values[minimum].Value!.Value, true) : selected.Value!.Value;
        var selectedTime = range ? stamp : selected.SourceTimestamp!.Value;
        if (range || !actual && selectedTime != stamp && (status & UaStatusCodeMasks.HistorianInterpolated) == 0
            || !bounded && !UaAggregateRegions.IsGood(status)) status |= Calculated;
        if (!range && (isMaximum ? maximumDuplicates : minimumDuplicates))
            status |= UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianMultipleValues;
        if (bounded)
        {
            status = UaAggregateRegions.Status(UaAggregateRegions.Build(values, false, stepped, configuration), configuration, status);
            if (actual && selectedTime == (reverse ? values[0].SourceTimestamp : values[^1].SourceTimestamp))
            {
                selectedTime = selectedTime.AddMilliseconds(reverse ? 1 : -1);
                status |= UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated;
            }
        }
        return Result(variantResult, status, actual ? selectedTime : stamp);
    }

    /// <summary>
    /// 时间平均与总量分别采用毫秒权重与秒积分，插值边界函数和简单边界函数不共享品质判定。
    /// </summary>
    private static UaDataValue TimeAverage(ReadOnlySpan<UaDataValue> values, bool simple, bool stepped,
        UaAggregateOptions configuration, DateTime stamp, bool total)
    {
        var regions = UaAggregateRegions.Build(values, !simple, stepped, configuration);
        double duration = 0, result = 0;
        var nonGood = false;
        foreach (var region in regions)
        {
            nonGood |= !UaAggregateRegions.IsGood(region.StatusCode);
            if (IsBad(region.StatusCode)) continue;
            var nextDuration = duration + region.DurationMilliseconds;
            var mean = region.StartValue / 2 + region.EndValue / 2;
            result = total ? result + mean * (region.DurationMilliseconds / 1000)
                : result * (duration / nextDuration) + mean * (region.DurationMilliseconds / nextDuration);
            duration = nextDuration;
        }
        var status = simple ? UaAggregateRegions.Status(regions, configuration)
            : nonGood ? UaStatusCodes.UncertainDataSubNormal : UaStatusCodes.Good;
        if (duration == 0) return simple && regions.Length > 0 ? Result(null, status | Calculated, stamp) : UaAggregateTimeline.NoData(stamp);
        return NumericResult(result, status | Calculated, stamp);
    }

    /// <summary>
    /// 状态持续时间使用阶梯段，最终品质仍按变量的阶梯或斜率语义判断。
    /// </summary>
    private static UaDataValue StateDuration(ReadOnlySpan<UaDataValue> values, bool nonZero, bool stepped,
        UaAggregateOptions configuration, DateTime stamp)
    {
        double duration = 0;
        foreach (var region in UaAggregateRegions.Build(values, false, true, configuration))
            if (UaAggregateRegions.IsGood(region.StatusCode) && (region.StartValue != 0) == nonZero) duration += region.DurationMilliseconds;
        var status = UaAggregateRegions.Status(UaAggregateRegions.Build(values, false, stepped, configuration), configuration);
        return NumericResult(duration, status | Calculated, stamp);
    }

    /// <summary>
    /// 原始品质沿时间保持，不确定时间既不算好也不算坏，TreatUncertainAsBad 不改变此函数定义。
    /// </summary>
    private static UaDataValue QualityDuration(uint function, UaAggregateTimeline timeline, DateTime early, DateTime late, DateTime stamp,
        CancellationToken cancellationToken)
    {
        var bad = function is UaNodeIdValues.AggregateFunctionDurationBad or UaNodeIdValues.AggregateFunctionPercentBad;
        var percent = function is UaNodeIdValues.AggregateFunctionPercentGood or UaNodeIdValues.AggregateFunctionPercentBad;
        var previous = timeline.Previous(early, false, true);
        var status = previous?.StatusCode ?? UaStatusCodes.BadNoData;
        var time = early;
        double duration = 0;
        foreach (var value in timeline.Read(early, late, false, false, cancellationToken))
        {
            if (bad ? IsBad(status) : UaAggregateRegions.IsGood(status)) duration += (value.SourceTimestamp!.Value - time).TotalMilliseconds;
            time = value.SourceTimestamp!.Value;
            status = value.StatusCode;
        }
        if (bad ? IsBad(status) : UaAggregateRegions.IsGood(status)) duration += (late - time).TotalMilliseconds;
        return NumericResult(percent ? duration / (late - early).TotalMilliseconds * 100 : duration, Calculated, stamp);
    }

    /// <summary>
    /// 原始值计数品质优先判好，再判坏；好值专用函数始终将不确定点视作非好点。
    /// </summary>
    private static uint ValueStatus(ReadOnlySpan<UaDataValue> values, UaAggregateOptions configuration, bool goodOnly)
    {
        var good = 0;
        foreach (var value in values)
            if (goodOnly ? UaAggregateRegions.IsGood(value.StatusCode) : UaAggregateRegions.IsUsable(value.StatusCode, configuration)) good++;
        return ValueStatus(values.Length, good, configuration);
    }

    /// <summary>已解码聚合与元数据计数共用相同百分比边界，空区间保持Good品质。</summary>
    private static uint ValueStatus(int count, int good, UaAggregateOptions configuration)
    {
        return count == 0 || (double)good / count * 100 >= configuration.PercentDataGood ? UaStatusCodes.Good
            : (double)(count - good) / count * 100 >= configuration.PercentDataBad ? UaStatusCodes.Bad
            : UaStatusCodes.UncertainDataSubNormal;
    }

    /// <summary>
    /// 坏严重级别判断与状态子码无关。
    /// </summary>
    private static bool IsBad(uint status) => (status & UaStatusCodeMasks.BadSeverity) != 0;

    /// <summary>
    /// 非有限计算显式失败，不向线上响应发布成功的 NaN 或无穷值。
    /// </summary>
    private static UaDataValue NumericResult(double number, uint status, DateTime stamp) => double.IsFinite(number)
        ? Result(UaVariant.FromDouble(number), status, stamp) : Result(null, UaStatusCodes.BadTypeMismatch, stamp);

    /// <summary>
    /// 坏品质统一清空值，首末时标保持同一有效来源时间；原始首末样本由专用分支原样返回。
    /// </summary>
    private static UaDataValue Result(UaVariant? value, uint status, DateTime stamp) => new()
    {
        Value = IsBad(status) ? null : value,
        StatusCode = status,
        SourceTimestamp = stamp,
        ServerTimestamp = stamp
    };
}
