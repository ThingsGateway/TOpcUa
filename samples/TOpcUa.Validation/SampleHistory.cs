using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.Validation;

/// <summary>
/// 通过真实客户端演示历史更新、原始分页、修改记录和指定时刻插值，内存与文件 provider 共用相同行为。
/// </summary>
internal static class SampleHistory
{
    /// <summary>
    /// 历史业务身份不使用标准数字 NodeId，避免与标准类型和对象混淆。
    /// </summary>
    private static readonly UaNodeId ValueId = new("HistoryTemperature", 1);

    /// <summary>
    /// 标准Annotations属性通过HasProperty关联，归档按父变量身份保存。
    /// </summary>
    private static readonly UaNodeId AnnotationId = new("HistoryAnnotations", 1);

    /// <summary>
    /// 固定来源时刻便于两个独立进程核对同一份持久化历史。
    /// </summary>
    private static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// 显式公布历史访问能力，当前值与历史写入互相独立；宿主另行配置实际 provider。
    /// </summary>
    internal static void Install(UaServer server)
    {
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "HistoryTemperature"),
            new UaLocalizedText("HistoryTemperature"), UaNodeIds.Double, new UaDataValue(UaVariant.FromDouble(0)),
            options: new UaNodeOptions
            {
                AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite,
                Historizing = true
            }));
        server.AddressSpace.AddNode(new UaNode(AnnotationId, NodeClass.Variable, new UaQualifiedName(0, "Annotations"),
            new UaLocalizedText("Annotations"), new UaNodeId(UaDataTypeIds.Annotation),
            new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, Array.Empty<UaExtensionObject>(), true)),
            valueRank: UaValueRanks.OneDimension, typeDefinition: UaNodeIds.PropertyType,
            options: new UaNodeOptions { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite }));
        server.AddressSpace.AddReference(ValueId, UaNodeIds.HasProperty, AnnotationId);
        SampleEventHistory.Install(server);
    }

    /// <summary>
    /// 三个独立时间点插入后替换中点；错误类型同行返回 BadTypeMismatch，不能覆盖已提交归档。
    /// </summary>
    internal static async Task WriteAsync(UaClient client, CancellationToken cancellationToken)
    {
        var inserted = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[]
        {
            UaExtensionObject.FromModel(new UpdateDataDetails { NodeId = ValueId, PerformInsertReplace = PerformUpdateType.Insert,
                UpdateValues = new[] { Value(0, 0), Value(10, 100), Value(20, 200) } })
        }
        }, cancellationToken);
        if (inserted.Results is not { Length: 1 } || inserted.Results[0].StatusCode != UaStatusCodes.Good
            || inserted.Results[0].OperationResults is not { Length: 3 } operations
            || operations[0] != UaStatusCodes.Good || operations[1] != UaStatusCodes.Good || operations[2] != UaStatusCodes.Good)
            throw new InvalidOperationException("History sample inserts failed.");
        var changed = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[]
        {
            UaExtensionObject.FromModel(new UpdateDataDetails { NodeId = ValueId, PerformInsertReplace = PerformUpdateType.Replace,
                UpdateValues = new[] { Value(10, 110), Value(0, 999) with { Value = new UaVariant(UaBuiltInType.String, "wrong") } } })
        }
        }, cancellationToken);
        if (changed.Results is not { Length: 1 } || changed.Results[0].StatusCode != UaStatusCodes.Good
            || changed.Results[0].OperationResults is not { Length: 2 } statuses
            || statuses[0] != UaStatusCodes.Good || statuses[1] != UaStatusCodes.BadTypeMismatch)
            throw new InvalidOperationException("History sample partial updates did not retain their exact results.");
        var annotations = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[]
        {
            UaExtensionObject.FromModel(new UpdateStructureDataDetails { NodeId = AnnotationId, PerformInsertReplace = PerformUpdateType.Insert,
                UpdateValues = new[] { AnnotationValue(0, 30, "start"), AnnotationValue(10, 40, "corrected midpoint") } })
        }
        }, cancellationToken);
        if (annotations.Results is not { Length: 1 } annotationResults || annotationResults[0].StatusCode != UaStatusCodes.Good
            || annotationResults[0].OperationResults is not { Length: 2 } annotationStatuses
            || annotationStatuses[0] != UaStatusCodes.Good || annotationStatuses[1] != UaStatusCodes.Good)
            throw new InvalidOperationException("History sample annotation inserts failed.");
        await SampleEventHistory.WriteAsync(client, cancellationToken);
    }

    /// <summary>
    /// 核对完整分页、旧值修改记录和中间时刻的实际插值；不以连接成功或非空数组代替业务正确。
    /// </summary>
    internal static async Task VerifyAsync(UaClient client, CancellationToken cancellationToken)
    {
        var details = new ReadRawModifiedDetails { StartTime = Origin, EndTime = Origin.AddSeconds(30), NumValuesPerNode = 2 };
        var first = await ReadAsync(client, details, null, cancellationToken);
        var values = (HistoryData)UaMessageEncoding.DecodeExtension(first.HistoryData)!;
        if (values.DataValues is not { Length: 2 } page || page[0].Value?.GetDouble() != 0 || page[1].Value?.GetDouble() != 110
            || first.ContinuationPoint is not { Length: 16 })
            throw new InvalidOperationException("History sample first page is incorrect.");
        var final = await ReadAsync(client, details, first.ContinuationPoint, cancellationToken);
        var last = (HistoryData)UaMessageEncoding.DecodeExtension(final.HistoryData)!;
        if (last.DataValues is not { Length: 1 } tail || tail[0].Value?.GetDouble() != 200 || final.ContinuationPoint is { Length: > 0 })
            throw new InvalidOperationException("History sample final page is incorrect.");
        var bounded = await ReadAsync(client, new ReadRawModifiedDetails
        { StartTime = Origin, EndTime = Origin.AddSeconds(20), NumValuesPerNode = 2 }, null, cancellationToken);
        var boundedData = (HistoryData)UaMessageEncoding.DecodeExtension(bounded.HistoryData)!;
        if (boundedData.DataValues is not { Length: 2 } interval || interval[0].Value?.GetDouble() != 0
            || interval[1].Value?.GetDouble() != 110 || bounded.ContinuationPoint is { Length: > 0 })
            throw new InvalidOperationException("History sample time domain did not exclude its exact end.");
        details.IsReadModified = true;
        var modified = (HistoryModifiedData)UaMessageEncoding.DecodeExtension((await ReadAsync(client, details, null, cancellationToken)).HistoryData)!;
        if (modified.DataValues is not { Length: 1 } prior || prior[0].Value?.GetDouble() != 100
            || modified.ModificationInfos is not { Length: 1 } changes || changes[0].UpdateType != HistoryUpdateType.Replace)
            throw new InvalidOperationException("History sample modification metadata is incorrect.");
        var atTime = (HistoryData)UaMessageEncoding.DecodeExtension((await ReadAsync(client, new ReadAtTimeDetails
        { ReqTimes = new[] { Origin.AddSeconds(5) }, UseSimpleBounds = true }, null, cancellationToken)).HistoryData)!;
        if (atTime.DataValues is not { Length: 1 } interpolated || interpolated[0].Value?.GetDouble() != 55
            || interpolated[0].SourceTimestamp != Origin.AddSeconds(5)
            || interpolated[0].StatusCode != (UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated))
            throw new InvalidOperationException("History sample interpolation value, quality or timestamp is incorrect.");
        var processed = (HistoryData)UaMessageEncoding.DecodeExtension((await ReadAsync(client, new ReadProcessedDetails
        {
            StartTime = Origin,
            EndTime = Origin.AddSeconds(20),
            ProcessingInterval = 10000,
            AggregateType = new[] { UaNodeIds.AggregateFunctionTimeAverage2 },
            AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
        }, null, cancellationToken)).HistoryData)!;
        var calculated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated;
        if (processed.DataValues is not { Length: 2 } aggregates || aggregates[0].Value?.GetDouble() != 55
            || aggregates[1].Value?.GetDouble() != 155 || aggregates[0].StatusCode != calculated || aggregates[1].StatusCode != calculated
            || aggregates[0].SourceTimestamp != Origin || aggregates[1].SourceTimestamp != Origin.AddSeconds(10))
            throw new InvalidOperationException("History sample processed values, quality or timestamps are incorrect.");
        var count = (HistoryData)UaMessageEncoding.DecodeExtension((await ReadAsync(client, new ReadProcessedDetails
        {
            StartTime = Origin,
            EndTime = Origin.AddSeconds(20),
            AggregateType = new[] { UaNodeIds.AggregateFunctionAnnotationCount },
            AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
        }, null, cancellationToken)).HistoryData)!;
        if (count.DataValues is not { Length: 1 } counted || counted[0].Value?.GetInt32() != 2 || counted[0].StatusCode != calculated)
            throw new InvalidOperationException("History sample annotation count is incorrect.");
        var annotationPage = (HistoryData)UaMessageEncoding.DecodeExtension((await ReadAsync(client,
            new ReadRawModifiedDetails { StartTime = Origin, EndTime = Origin.AddSeconds(20) }, null, cancellationToken, AnnotationId)).HistoryData)!;
        if (annotationPage.DataValues is not { Length: 2 } annotationValues
            || annotationValues[1].Value?.Value is not UaExtensionObject annotationBody
            || UaMessageEncoding.DecodeExtension(annotationBody) is not Annotation annotation
            || annotation.Message != "corrected midpoint" || annotation.AnnotationTime != Origin.AddSeconds(40)
            || annotationValues[1].SourceTimestamp != Origin.AddSeconds(10))
            throw new InvalidOperationException("History sample annotation source time or payload is incorrect.");
        await VerifySequenceAsync(client, cancellationToken);
        await SampleEventHistory.VerifyAsync(client, cancellationToken);
    }

    /// <summary>逐项遍历当前值和修改字段，分页返回数量与业务预期分别核对，消费期间不创建整页模型。</summary>
    private static async Task VerifySequenceAsync(UaClient client, CancellationToken cancellationToken)
    {
        var details = new ReadRawModifiedDetails { StartTime = Origin, EndTime = Origin.AddSeconds(30), NumValuesPerNode = 2 };
        byte[]? point = null;
        var read = 0;
        do
        {
            var result = await ReadAsync(client, details, point, cancellationToken);
            var count = UaProtocolCodec.ReadHistoryDataSequence(result.HistoryData, (_, value) =>
            {
                var expected = read switch { 0 => 0, 1 => 110, 2 => 200, _ => throw new InvalidOperationException("Unexpected history sample.") };
                if (value.Value?.GetDouble() != expected || value.SourceTimestamp != Origin.AddSeconds(read * 10))
                    throw new InvalidOperationException("History sequence changed its value or source time.");
                read++;
            }, cancellationToken: cancellationToken);
            if (count < 1) throw new InvalidOperationException("History sequence returned an empty page.");
            point = result.ContinuationPoint;
        } while (point is { Length: > 0 });
        if (read != 3) throw new InvalidOperationException("History sequence did not return every sample.");
        details.IsReadModified = true;
        var modified = await ReadAsync(client, details, null, cancellationToken);
        var counts = UaProtocolCodec.ReadHistoryModifiedDataSequence(modified.HistoryData, static (_, value) =>
        {
            if (value.Value?.GetDouble() != 100 || value.SourceTimestamp != Origin.AddSeconds(10))
                throw new InvalidOperationException("Modified history sequence changed its prior value.");
        }, static (_, time, kind, _) =>
        {
            if (kind != HistoryUpdateType.Replace || time <= Origin)
                throw new InvalidOperationException("Modified history sequence changed its audit fields.");
        }, cancellationToken: cancellationToken);
        if (counts.DataValues != 1 || counts.ModificationInfos != 1)
            throw new InvalidOperationException("Modified history sequence returned inconsistent field counts.");
    }

    /// <summary>
    /// 使用真实生成的历史读取请求；每次都独立检查逐节点结果再消费正文。
    /// </summary>
    private static async Task<HistoryReadResult> ReadAsync(UaClient client, HistoryReadDetails details, byte[]? token, CancellationToken cancellationToken, UaNodeId? nodeId = null)
    {
        var response = await client.HistoryReadAsync(new HistoryReadRequest
        {
            HistoryReadDetails = UaExtensionObject.FromModel(details),
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[] { new HistoryReadValueId { NodeId = nodeId ?? ValueId, ContinuationPoint = token } }
        }, cancellationToken);
        if (response.Results is not { Length: 1 } results || results[0].StatusCode != UaStatusCodes.Good)
            throw new InvalidOperationException("History sample read failed.");
        return results[0];
    }

    /// <summary>
    /// 来源时标与服务器时标分开存储，不依赖当前时间生成归档查询范围。
    /// </summary>
    private static UaDataValue Value(int second, double value) => new(UaVariant.FromDouble(value), SourceTimestamp: Origin.AddSeconds(second),
        ServerTimestamp: Origin.AddSeconds(second).AddMilliseconds(1));

    /// <summary>
    /// 注释创建时间与被注释数据来源时间分别编码，用例在新进程中逐字段核对。
    /// </summary>
    private static UaDataValue AnnotationValue(int sourceSecond, int createdSecond, string message) => new(new UaVariant(UaBuiltInType.ExtensionObject,
        UaMessageEncoding.EncodeExtension(new Annotation { Message = message, UserName = "sample-author", AnnotationTime = Origin.AddSeconds(createdSecond) })),
        SourceTimestamp: Origin.AddSeconds(sourceSecond));
}
