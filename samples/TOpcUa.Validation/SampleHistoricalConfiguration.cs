using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.Validation;

/// <summary>
/// 两个变量使用相同归档值和不同历史合同，经TCP分别核对配置关系、指定时刻插值和时间平均。
/// </summary>
internal static class SampleHistoricalConfiguration
{
    /// <summary>
    /// 两个例子变量与其它验证场景保持独立，标准编号全部使用生成常量。
    /// </summary>
    private static readonly UaNodeId LinearId = new("ConfiguredLinearHistory", 1), SteppedId = new("ConfiguredSteppedHistory", 1);
    /// <summary>
    /// 独立配置使用业务身份，多个变量可以显式共享同一不可变配置。
    /// </summary>
    private static readonly UaNodeId ConfigurationId = new("ConfiguredSteppedHistory.Configuration", 1);
    /// <summary>
    /// 归档时间与示例实际执行时间分开，固定时间轴可独立手算。
    /// </summary>
    private static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// provider在构造时复制节点配置，服务器页预算可继续使用同一不可变选项的普通字段。
    /// </summary>
    internal static UaHistoryOptions CreateOptions() => new()
    {
        DataConfigurations = new Dictionary<UaNodeId, UaHistoricalDataConfiguration>
        {
            [SteppedId] = new()
            {
                ConfigurationId = ConfigurationId,
                Stepped = true,
                AggregateConfiguration = new UaAggregateOptions { PercentDataGood = 50 }
            }
        }
    };

    /// <summary>
    /// 变量当前值和历史访问分别声明，普通Write不自动归档。
    /// </summary>
    internal static void Install(UaServer server)
    {
        foreach (var id in new[] { LinearId, SteppedId })
            server.AddressSpace.AddNode(new UaNode(id, NodeClass.Variable, new UaQualifiedName(1, id.StringIdentifier),
                new UaLocalizedText(id.StringIdentifier), UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(0)),
                options: new UaNodeOptions { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite }));
    }

    /// <summary>
    /// 线性在5秒返回50、时间平均50，阶梯分别返回0和0；配置图必须指向同一真实合同而不能只改计算结果。
    /// </summary>
    internal static async Task VerifyAsync(UaClient client, CancellationToken cancellationToken)
    {
        var nodes = new[] { LinearId, SteppedId };
        var update = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = nodes.Select(id => UaMessageEncoding.EncodeExtension(new UpdateDataDetails
            {
                NodeId = id,
                PerformInsertReplace = PerformUpdateType.Insert,
                UpdateValues = new[] { new UaDataValue(UaVariant.FromInt32(0), SourceTimestamp: Origin),
                    new UaDataValue(UaVariant.FromInt32(100), SourceTimestamp: Origin.AddSeconds(10)) }
            })).ToArray()
        }, cancellationToken);
        if (update.Results is not { Length: 2 } changes || changes.Any(result => result.StatusCode != UaStatusCodes.Good
            || result.OperationResults is not { Length: 2 } values || values.Any(status => status != UaStatusCodes.Good)))
            throw new InvalidOperationException("Historical configuration sample could not insert its source values.");
        var atTime = await client.HistoryReadAsync(new HistoryReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Source,
            HistoryReadDetails = UaMessageEncoding.EncodeExtension(new ReadAtTimeDetails { UseSimpleBounds = true, ReqTimes = new[] { Origin.AddSeconds(5) } }),
            NodesToRead = nodes.Select(id => new HistoryReadValueId { NodeId = id }).ToArray()
        }, cancellationToken);
        CheckValues(atTime, new[] { 50.0, 0.0 }, UaBuiltInType.Int32,
            UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated, Origin.AddSeconds(5));
        var processed = await client.HistoryReadAsync(new HistoryReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Source,
            HistoryReadDetails = UaMessageEncoding.EncodeExtension(new ReadProcessedDetails
            {
                StartTime = Origin,
                EndTime = Origin.AddSeconds(10),
                ProcessingInterval = 10000,
                AggregateType = new[] { UaNodeIds.AggregateFunctionTimeAverage2, UaNodeIds.AggregateFunctionTimeAverage2 },
                AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
            }),
            NodesToRead = nodes.Select(id => new HistoryReadValueId { NodeId = id }).ToArray()
        }, cancellationToken);
        CheckValues(processed, new[] { 50.0, 0.0 }, UaBuiltInType.Double,
            UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated, Origin);
        var configurations = await client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = nodes.Select(id => new BrowseDescription
            { NodeId = id, BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = UaNodeIds.HasHistoricalConfiguration, ResultMask = UaBrowseResultMasks.All }).ToArray()
        }, cancellationToken);
        if (configurations.Results is not { Length: 2 } bindings
            || bindings.Any(value => value.StatusCode != UaStatusCodes.Good || value.References is not { Length: 1 })
            || bindings[0].References![0].NodeId.NodeId != UaNodeIds.HAConfiguration
            || bindings[1].References![0].NodeId.NodeId != ConfigurationId
            || bindings.Any(value => value.References![0].TypeDefinition.NodeId != UaNodeIds.HistoricalDataConfigurationType))
            throw new InvalidOperationException("Historical configuration bindings do not match the actual provider contracts.");
    }

    /// <summary>
    /// 逐项检查服务状态、数据类型、完整品质、值和来源时间，空页或错误正文不能冒充成功。
    /// </summary>
    private static void CheckValues(HistoryReadResponse response, double[] expected, UaBuiltInType type, uint status, DateTime source)
    {
        if (response.Results is not { Length: 2 } results) throw new InvalidOperationException("Historical configuration returned an invalid result count.");
        for (var index = 0; index < results.Length; index++)
        {
            var result = results[index];
            if (result.StatusCode != UaStatusCodes.Good || result.ContinuationPoint is { Length: > 0 }
                || UaMessageEncoding.DecodeExtension(result.HistoryData) is not HistoryData { DataValues: { Length: 1 } values }
                || values[0].Value is not { } value || value.Type != type || values[0].StatusCode != status || values[0].SourceTimestamp != source
                || (type == UaBuiltInType.Int32 ? value.GetInt32() : value.GetDouble()) != expected[index])
                throw new InvalidOperationException("Historical configuration changed an exact value, quality, type or timestamp.");
        }
    }
}
