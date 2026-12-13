using System;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.InteropReference;

/// <summary>官方Client使用自己的线上模型核对新Server全部37个聚合的独立六点手算向量。</summary>
internal static class OfficialAggregateVerification
{
    /// <summary>来源时间和十秒窗口均固定，不依赖墙钟或采样线程。</summary>
    private static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    /// <summary>标准计算品质信息位保持准确，不能只验证Good严重度。</summary>
    private static readonly StatusCode Calculated = StatusCodes.Good.WithAggregateBits(AggregateBits.Calculated);
    /// <summary>重复极值的品质标志属于结果合同。</summary>
    private static readonly StatusCode Multiple = StatusCodes.Good.WithAggregateBits(AggregateBits.Calculated | AggregateBits.MultipleValues);
    /// <summary>实际时间落在内移右界时应标为插值。</summary>
    private static readonly StatusCode Interpolated = StatusCodes.Good.WithAggregateBits(AggregateBits.Interpolated);
    /// <summary>服务期限独立于总场景预算，单位毫秒。</summary>
    private const uint ServiceTimeoutMilliseconds = 5000;

    /// <summary>所有函数使用具名标准身份，注释计数的输入是独立空注释流。</summary>
    private static readonly (NodeId Function, BuiltInType Type, double Value, int Milliseconds, StatusCode Status)[] Cases = {
        (ObjectIds.AggregateFunction_Interpolative, BuiltInType.Int32, 0, 0, StatusCodes.Good),
        (ObjectIds.AggregateFunction_Average, BuiltInType.Double, 4, 0, Calculated),
        (ObjectIds.AggregateFunction_TimeAverage, BuiltInType.Double, 5, 0, Calculated),
        (ObjectIds.AggregateFunction_TimeAverage2, BuiltInType.Double, 5, 0, Calculated),
        (ObjectIds.AggregateFunction_Total, BuiltInType.Double, 50, 0, Calculated),
        (ObjectIds.AggregateFunction_Total2, BuiltInType.Double, 50, 0, Calculated),
        (ObjectIds.AggregateFunction_Minimum, BuiltInType.Int32, 0, 0, StatusCodes.Good),
        (ObjectIds.AggregateFunction_Maximum, BuiltInType.Int32, 8, 0, Calculated),
        (ObjectIds.AggregateFunction_MinimumActualTime, BuiltInType.Int32, 0, 0, StatusCodes.Good),
        (ObjectIds.AggregateFunction_MaximumActualTime, BuiltInType.Int32, 8, 8000, StatusCodes.Good),
        (ObjectIds.AggregateFunction_Range, BuiltInType.Int32, 8, 0, Calculated),
        (ObjectIds.AggregateFunction_Minimum2, BuiltInType.Int32, 0, 0, StatusCodes.Good),
        (ObjectIds.AggregateFunction_Maximum2, BuiltInType.Int32, 10, 0, Calculated),
        (ObjectIds.AggregateFunction_MinimumActualTime2, BuiltInType.Int32, 0, 0, StatusCodes.Good),
        (ObjectIds.AggregateFunction_MaximumActualTime2, BuiltInType.Int32, 10, 9999, Interpolated),
        (ObjectIds.AggregateFunction_Range2, BuiltInType.Int32, 10, 0, Calculated),
        (ObjectIds.AggregateFunction_AnnotationCount, BuiltInType.Int32, 0, 0, Calculated),
        (ObjectIds.AggregateFunction_Count, BuiltInType.Int32, 5, 0, Calculated),
        (ObjectIds.AggregateFunction_DurationInStateZero, BuiltInType.Double, 2000, 0, Calculated),
        (ObjectIds.AggregateFunction_DurationInStateNonZero, BuiltInType.Double, 8000, 0, Calculated),
        (ObjectIds.AggregateFunction_NumberOfTransitions, BuiltInType.Int32, 5, 0, Calculated),
        (ObjectIds.AggregateFunction_Start, BuiltInType.Int32, 0, 0, StatusCodes.Good),
        (ObjectIds.AggregateFunction_End, BuiltInType.Int32, 8, 8000, StatusCodes.Good),
        (ObjectIds.AggregateFunction_Delta, BuiltInType.Int32, 8, 0, Calculated),
        (ObjectIds.AggregateFunction_StartBound, BuiltInType.Int32, 0, 0, StatusCodes.Good),
        (ObjectIds.AggregateFunction_EndBound, BuiltInType.Int32, 10, 0, Calculated),
        (ObjectIds.AggregateFunction_DeltaBounds, BuiltInType.Int32, 10, 0, Calculated),
        (ObjectIds.AggregateFunction_DurationGood, BuiltInType.Double, 10000, 0, Calculated),
        (ObjectIds.AggregateFunction_DurationBad, BuiltInType.Double, 0, 0, Calculated),
        (ObjectIds.AggregateFunction_PercentGood, BuiltInType.Double, 100, 0, Calculated),
        (ObjectIds.AggregateFunction_PercentBad, BuiltInType.Double, 0, 0, Calculated),
        (ObjectIds.AggregateFunction_WorstQuality, BuiltInType.StatusCode, StatusCodes.Good.Code, 0, Multiple),
        (ObjectIds.AggregateFunction_WorstQuality2, BuiltInType.StatusCode, StatusCodes.Good.Code, 0, Multiple),
        (ObjectIds.AggregateFunction_StandardDeviationPopulation, BuiltInType.Double, Math.Sqrt(8), 0, Calculated),
        (ObjectIds.AggregateFunction_StandardDeviationSample, BuiltInType.Double, Math.Sqrt(10), 0, Calculated),
        (ObjectIds.AggregateFunction_VariancePopulation, BuiltInType.Double, 8, 0, Calculated),
        (ObjectIds.AggregateFunction_VarianceSample, BuiltInType.Double, 10, 0, Calculated)
    };

    /// <summary>独立插入六点后一次提交完整混合函数请求，不以多次重试挑选正确结果。</summary>
    internal static async Task VerifyAsync(ITransportChannel channel, NodeId token, ushort namespaceIndex, CancellationToken cancellationToken)
    {
        var nodeId = new NodeId("AggregateHistory", namespaceIndex);
        var inputs = new DataValue[6];
        for (var index = 0; index < inputs.Length; index++)
            inputs[index] = new DataValue(Variant.From(index * 2), StatusCodes.Good, Origin.AddSeconds(index * 2), Origin);
        var updated = (HistoryUpdateResponse)await channel.SendRequestAsync(new HistoryUpdateRequest
        {
            RequestHeader = Header(token, 1),
            HistoryUpdateDetails = new[] { new ExtensionObject(new UpdateDataDetails { NodeId = nodeId,
                PerformInsertReplace = PerformUpdateType.Insert, UpdateValues = inputs }) }
        }, cancellationToken);
        if (updated.ResponseHeader.ServiceResult != StatusCodes.Good || updated.Results.Count != 1
            || updated.Results[0].StatusCode != StatusCodes.Good || updated.Results[0].OperationResults.Count != inputs.Length)
            throw new InvalidOperationException("The independent aggregate fixture did not insert its complete six-point input.");
        foreach (var status in updated.Results[0].OperationResults)
            if (status != StatusCodes.Good) throw new ServiceResultException(status);
        var functions = new NodeId[Cases.Length + 1];
        var nodes = new HistoryReadValueId[functions.Length];
        for (var index = 0; index < functions.Length; index++)
        {
            functions[index] = index < Cases.Length ? Cases[index].Function : DataTypeIds.Int32;
            nodes[index] = new HistoryReadValueId { NodeId = nodeId };
        }
        var response = (HistoryReadResponse)await channel.SendRequestAsync(new HistoryReadRequest
        {
            RequestHeader = Header(token, 2),
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = nodes,
            HistoryReadDetails = new ExtensionObject(new ReadProcessedDetails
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
        if (response.ResponseHeader.ServiceResult != StatusCodes.Good || response.Results.Count != functions.Length
            || response.Results[^1].StatusCode != StatusCodes.BadAggregateNotSupported)
            throw new InvalidOperationException("The independent aggregate service did not preserve the complete mixed function list.");
        for (var index = 0; index < Cases.Length; index++)
        {
            var expected = Cases[index];
            var result = response.Results[index];
            if (result.StatusCode != StatusCodes.Good || !result.ContinuationPoint.IsEmpty
                || !result.HistoryData.TryGetValue<HistoryData>(out var body) || body.DataValues.Count != 1)
                throw new InvalidOperationException($"The independent aggregate returned an unexpected status or page: {expected.Function}.");
            var item = body.DataValues[0];
            var value = item.WrappedValue;
            if (item.SourceTimestamp != Origin.AddMilliseconds(expected.Milliseconds) || item.StatusCode != expected.Status
                || value.TypeInfo.BuiltInType != expected.Type || value.TypeInfo.ValueRank != ValueRanks.Scalar)
                throw new InvalidOperationException($"The independent aggregate lost its exact type, quality or timestamp: {expected.Function}.");
            var actual = expected.Type switch
            {
                BuiltInType.Int32 => value.GetInt32(),
                BuiltInType.Double => value.GetDouble(),
                BuiltInType.StatusCode => value.GetStatusCode().Code,
                _ => throw new InvalidOperationException("The aggregate vector has an unsupported output type.")
            };
            if (!double.IsFinite(actual) || Math.Abs(actual - expected.Value) > 1e-12)
                throw new InvalidOperationException($"The independent aggregate returned an incorrect value: {expected.Function}; actual={actual}; expected={expected.Value}.");
        }
        Console.WriteLine("HistoryAggregateVerification: official client; all 37 functions retained exact values, types, qualities, timestamps and mixed invalid-function isolation.");
    }

    /// <summary>已激活的原始Session拥有全部请求，句柄只在当前串行场景中使用。</summary>
    private static RequestHeader Header(NodeId token, uint handle) => new()
    {
        AuthenticationToken = token,
        RequestHandle = handle,
        Timestamp = DateTimeUtc.Now,
        TimeoutHint = ServiceTimeoutMilliseconds
    };
}
