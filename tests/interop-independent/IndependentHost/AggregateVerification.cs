using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.InteropIndependent;

/// <summary>使用独立六点线性向量逐一检查官方Server全部37个聚合的值、类型、品质及来源时间。</summary>
internal static class AggregateVerification
{
    /// <summary>固定来源时间使所有窗口边界与当前墙钟无关。</summary>
    private static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    /// <summary>标准聚合计算标志与状态严重度共同接受精确检查。</summary>
    private const uint Calculated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated;
    /// <summary>多个样本共享极值时的标准信息位。</summary>
    private const uint Multiple = UaStatusCodeMasks.HistorianMultipleValues;
    /// <summary>右开边界内移后的实际时间必须保留插值信息。</summary>
    private const uint Interpolated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated;

    /// <summary>每个具名函数有独立手算预期，注释计数检查空注释流而非将普通值当作注释。</summary>
    private static readonly (UaNodeId Function, UaBuiltInType Type, double Value, int Milliseconds, uint Status)[] Cases = {
        (UaNodeIds.AggregateFunctionInterpolative, UaBuiltInType.Int32, 0, 0, UaStatusCodes.Good),
        (UaNodeIds.AggregateFunctionAverage, UaBuiltInType.Double, 4, 0, Calculated),
        (UaNodeIds.AggregateFunctionTimeAverage, UaBuiltInType.Double, 5, 0, Calculated),
        (UaNodeIds.AggregateFunctionTimeAverage2, UaBuiltInType.Double, 5, 0, Calculated),
        (UaNodeIds.AggregateFunctionTotal, UaBuiltInType.Double, 50, 0, Calculated),
        (UaNodeIds.AggregateFunctionTotal2, UaBuiltInType.Double, 50, 0, Calculated),
        (UaNodeIds.AggregateFunctionMinimum, UaBuiltInType.Int32, 0, 0, UaStatusCodes.Good),
        (UaNodeIds.AggregateFunctionMaximum, UaBuiltInType.Int32, 8, 0, Calculated),
        (UaNodeIds.AggregateFunctionMinimumActualTime, UaBuiltInType.Int32, 0, 0, UaStatusCodes.Good),
        (UaNodeIds.AggregateFunctionMaximumActualTime, UaBuiltInType.Int32, 8, 8000, UaStatusCodes.Good),
        (UaNodeIds.AggregateFunctionRange, UaBuiltInType.Int32, 8, 0, Calculated),
        (UaNodeIds.AggregateFunctionMinimum2, UaBuiltInType.Int32, 0, 0, UaStatusCodes.Good),
        (UaNodeIds.AggregateFunctionMaximum2, UaBuiltInType.Int32, 10, 0, Calculated),
        (UaNodeIds.AggregateFunctionMinimumActualTime2, UaBuiltInType.Int32, 0, 0, UaStatusCodes.Good),
        (UaNodeIds.AggregateFunctionMaximumActualTime2, UaBuiltInType.Int32, 10, 9999, Interpolated),
        (UaNodeIds.AggregateFunctionRange2, UaBuiltInType.Int32, 10, 0, Calculated),
        (UaNodeIds.AggregateFunctionAnnotationCount, UaBuiltInType.Int32, 0, 0, Calculated),
        (UaNodeIds.AggregateFunctionCount, UaBuiltInType.Int32, 5, 0, Calculated),
        (UaNodeIds.AggregateFunctionDurationInStateZero, UaBuiltInType.Double, 2000, 0, Calculated),
        (UaNodeIds.AggregateFunctionDurationInStateNonZero, UaBuiltInType.Double, 8000, 0, Calculated),
        (UaNodeIds.AggregateFunctionNumberOfTransitions, UaBuiltInType.Int32, 5, 0, Calculated),
        (UaNodeIds.AggregateFunctionStart, UaBuiltInType.Int32, 0, 0, UaStatusCodes.Good),
        (UaNodeIds.AggregateFunctionEnd, UaBuiltInType.Int32, 8, 8000, UaStatusCodes.Good),
        (UaNodeIds.AggregateFunctionDelta, UaBuiltInType.Int32, 8, 0, Calculated),
        (UaNodeIds.AggregateFunctionStartBound, UaBuiltInType.Int32, 0, 0, UaStatusCodes.Good),
        (UaNodeIds.AggregateFunctionEndBound, UaBuiltInType.Int32, 10, 0, Calculated),
        (UaNodeIds.AggregateFunctionDeltaBounds, UaBuiltInType.Int32, 10, 0, Calculated),
        (UaNodeIds.AggregateFunctionDurationGood, UaBuiltInType.Double, 10000, 0, Calculated),
        (UaNodeIds.AggregateFunctionDurationBad, UaBuiltInType.Double, 0, 0, Calculated),
        (UaNodeIds.AggregateFunctionPercentGood, UaBuiltInType.Double, 100, 0, Calculated),
        (UaNodeIds.AggregateFunctionPercentBad, UaBuiltInType.Double, 0, 0, Calculated),
        (UaNodeIds.AggregateFunctionWorstQuality, UaBuiltInType.StatusCode, UaStatusCodes.Good, 0, Calculated | Multiple),
        (UaNodeIds.AggregateFunctionWorstQuality2, UaBuiltInType.StatusCode, UaStatusCodes.Good, 0, Calculated | Multiple),
        (UaNodeIds.AggregateFunctionStandardDeviationPopulation, UaBuiltInType.Double, Math.Sqrt(8), 0, Calculated),
        (UaNodeIds.AggregateFunctionStandardDeviationSample, UaBuiltInType.Double, Math.Sqrt(10), 0, Calculated),
        (UaNodeIds.AggregateFunctionVariancePopulation, UaBuiltInType.Double, 8, 0, Calculated),
        (UaNodeIds.AggregateFunctionVarianceSample, UaBuiltInType.Double, 10, 0, Calculated)
    };

    /// <summary>一个混合请求保留全部函数身份与未知函数错误，逐项检查服务级Good不能掩盖的结果。</summary>
    internal static async Task VerifyAsync(UaClient client, ushort namespaceIndex, CancellationToken cancellationToken)
    {
        var nodeId = new UaNodeId("AggregateHistory", namespaceIndex);
        var inputs = new UaDataValue[6];
        for (var index = 0; index < inputs.Length; index++)
            inputs[index] = new UaDataValue(UaVariant.FromInt32(index * 2), SourceTimestamp: Origin.AddSeconds(index * 2), ServerTimestamp: Origin);
        var updated = await client.HistoryUpdateAsync(new()
        {
            HistoryUpdateDetails = new[] { UaMessageEncoding.EncodeExtension(
            new UpdateDataDetails { NodeId = nodeId, PerformInsertReplace = PerformUpdateType.Insert, UpdateValues = inputs }) }
        }, cancellationToken);
        if (updated.ResponseHeader.ServiceResult != UaStatusCodes.Good || updated.Results is not { Length: 1 }
            || updated.Results[0].StatusCode != UaStatusCodes.Good || updated.Results[0].OperationResults is not { Length: 6 } operations)
            throw new InvalidOperationException("The official aggregate fixture did not insert its complete six-point input.");
        foreach (var status in operations)
            if (status != UaStatusCodes.GoodEntryInserted) throw new UaException(status, "The official aggregate fixture did not insert a point.");
        var functions = new UaNodeId[Cases.Length + 1];
        var nodes = new HistoryReadValueId[functions.Length];
        for (var index = 0; index < functions.Length; index++)
        {
            functions[index] = index < Cases.Length ? Cases[index].Function : UaNodeIds.Int32;
            nodes[index] = new HistoryReadValueId { NodeId = nodeId };
        }
        var response = await client.HistoryReadAsync(new()
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = nodes,
            HistoryReadDetails = UaMessageEncoding.EncodeExtension(new ReadProcessedDetails
            {
                StartTime = Origin,
                EndTime = Origin.AddSeconds(10),
                ProcessingInterval = 10000,
                AggregateType = functions,
                AggregateConfiguration = new AggregateConfiguration
                {
                    UseServerCapabilitiesDefaults = false,
                    TreatUncertainAsBad = true,
                    PercentDataBad = 100,
                    PercentDataGood = 100
                }
            })
        }, cancellationToken);
        if (response.ResponseHeader.ServiceResult != UaStatusCodes.Good || response.Results == null || response.Results.Length != functions.Length
            || response.Results[^1].StatusCode != UaStatusCodes.BadAggregateNotSupported)
            throw new InvalidOperationException("The official aggregate service did not preserve the complete mixed function list.");
        var failures = new List<string>();
        for (var index = 0; index < Cases.Length; index++)
        {
            var expected = Cases[index];
            var result = response.Results[index];
            if (result.StatusCode != UaStatusCodes.Good || result.ContinuationPoint is { Length: > 0 }
                || UaMessageEncoding.DecodeExtension(result.HistoryData) is not HistoryData { DataValues: { Length: 1 } values })
            {
                failures.Add($"{expected.Function}: unexpected result status={result.StatusCode:X8} or page/body.");
                continue;
            }
            var item = values[0];
            if (item.SourceTimestamp != Origin.AddMilliseconds(expected.Milliseconds) || item.StatusCode != expected.Status
                || item.Value is not { IsArray: false } value || value.Type != expected.Type)
            {
                failures.Add($"{expected.Function}: actual type={item.Value?.Type}, status={item.StatusCode:X8}, source={item.SourceTimestamp:O}; "
                    + $"expected type={expected.Type}, status={expected.Status:X8}, source={Origin.AddMilliseconds(expected.Milliseconds):O}.");
                continue;
            }
            var actual = value.Type switch
            {
                UaBuiltInType.Int32 => value.GetInt32(),
                UaBuiltInType.Double => value.GetDouble(),
                UaBuiltInType.StatusCode => value.GetStatusCode(),
                _ => throw new InvalidOperationException("The aggregate vector has an unsupported output type.")
            };
            if (!double.IsFinite(actual) || Math.Abs(actual - expected.Value) > 1e-12)
                failures.Add($"{expected.Function}: actual value={actual}; expected value={expected.Value}.");
        }
        if (failures.Count != 0) throw new InvalidOperationException("The official aggregate vector failed: " + string.Join(" | ", failures));
        Console.WriteLine("HistoryAggregateVerification: independent client; all 37 functions retained exact values, types, qualities, timestamps and mixed invalid-function isolation.");
    }
}
