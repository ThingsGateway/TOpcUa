using System;
using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>
/// 时间加权函数共用的区间积分与品质规则，数值贡献和时间品质分别累计。
/// </summary>
internal static class UaAggregateRegions
{
    /// <summary>
    /// 将有序边界与原始点编为相邻时间段，坏值跨越只发生在明确使用插值边界的函数中。
    /// </summary>
    internal static UaAggregateRegion[] Build(ReadOnlySpan<UaDataValue> values, bool ignoreBad, bool stepped, UaAggregateOptions configuration)
    {
        if (values.Length < 2) return Array.Empty<UaAggregateRegion>();
        var regions = new List<UaAggregateRegion>(values.Length - 1);
        var previous = values[0];
        var previousNumber = Number(previous, 0, out var previousStatus);
        if (!ignoreBad && !IsUsable(previousStatus, configuration)) previousStatus = UaStatusCodes.BadNoData;
        for (var index = 1; index < values.Length; index++)
        {
            var current = values[index];
            var currentNumber = Number(current, previousNumber, out var currentStatus);
            var acceptable = IsUsable(currentStatus, configuration);
            if (ignoreBad && !acceptable)
            {
                if ((previousStatus & UaStatusCodeMasks.BadSeverity) == 0) previousStatus = UaStatusCodes.UncertainDataSubNormal;
                if (index < values.Length - 1) continue;
            }
            var endNumber = previousNumber;
            var regionStatus = previousStatus;
            if (!stepped)
            {
                if (acceptable)
                {
                    endNumber = currentNumber;
                    if (!IsGood(current.StatusCode) && (regionStatus & UaStatusCodeMasks.BadSeverity) == 0)
                        regionStatus = UaStatusCodes.UncertainDataSubNormal;
                }
                else
                {
                    if ((regionStatus & UaStatusCodeMasks.BadSeverity) == 0) regionStatus = UaStatusCodes.UncertainDataSubNormal;
                    if (ignoreBad && (currentStatus & UaStatusCodeMasks.BadSeverity) == 0) endNumber = currentNumber;
                }
            }
            var duration = (current.SourceTimestamp!.Value - previous.SourceTimestamp!.Value).TotalMilliseconds;
            if (!ignoreBad && IsUsable(previous.StatusCode, configuration) && currentStatus == UaStatusCodes.BadNoData && index == values.Length - 1)
                duration = Math.Min(duration, 1d);
            if (duration > 0) regions.Add(new UaAggregateRegion(duration, previousNumber, endNumber, regionStatus, previous.StatusCode));
            previous = current;
            previousNumber = currentNumber;
            previousStatus = !IsGood(currentStatus) && (currentStatus & UaStatusCodeMasks.BadSeverity) == 0
                && configuration.TreatUncertainAsBad ? UaStatusCodes.BadNoData : currentStatus;
        }
        return regions.ToArray();
    }

    /// <summary>
    /// 时间品质先判断非零坏时间比例，再判断好时间比例；保留调用方已有历史信息位。
    /// </summary>
    internal static uint Status(ReadOnlySpan<UaAggregateRegion> regions, UaAggregateOptions configuration, uint information = 0)
    {
        if (regions.Length == 0) return UaStatusCodes.BadNoData;
        double total = 0, bad = 0;
        foreach (var region in regions)
        {
            total += region.DurationMilliseconds;
            if (!IsUsable(region.StatusCode, configuration)) bad += region.DurationMilliseconds;
        }
        var code = bad > 0 && bad / total * 100 >= configuration.PercentDataBad ? UaStatusCodes.Bad
            : total == 0 || (total - bad) / total * 100 >= configuration.PercentDataGood ? UaStatusCodes.Good
            : UaStatusCodes.UncertainDataSubNormal;
        return code | (information & ~UaStatusCodeMasks.CodeBits);
    }

    /// <summary>
    /// 明确允许不确定数据的函数使用此配置判断，好值专用函数单独使用 IsGood。
    /// </summary>
    internal static bool IsUsable(uint status, UaAggregateOptions configuration) => IsGood(status)
        || !configuration.TreatUncertainAsBad && (status & UaStatusCodeMasks.Severity) == UaStatusCodes.Uncertain;

    /// <summary>
    /// Good 信息位不改变严重级别；不能将不确定值当作好值。
    /// </summary>
    internal static bool IsGood(uint status) => (status & UaStatusCodeMasks.Severity) == UaStatusCodes.Good;

    /// <summary>
    /// 不可转换的非坏值成为类型错误时间段，原始坏值沿用先前数值但不贡献正常积分。
    /// </summary>
    private static double Number(UaDataValue value, double fallback, out uint status)
    {
        status = value.StatusCode;
        if ((status & UaStatusCodeMasks.BadSeverity) != 0) return fallback;
        if (value.Value is { } variant && UaValueOperations.TryGetAggregateNumber(variant, out var number)) return number;
        status = UaStatusCodes.BadTypeMismatch;
        return 0;
    }
}

/// <summary>
/// 一个积分时间段的不可变数值和品质摘要，时长以毫秒计，原始品质用于持续时间函数。
/// </summary>
internal readonly record struct UaAggregateRegion(double DurationMilliseconds, double StartValue, double EndValue, uint StatusCode, uint RawStatusCode);
