using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.Validation;

/// <summary>
/// 通过真实TCP读取标准历史能力并浏览实时及历史聚合目录，不直接读取服务器内部配置。
/// </summary>
internal static class SampleHistoryCapabilities
{
    /// <summary>
    /// 此例安装独立注释provider，历史与实时目录均包含37个实际可用函数，不能只公布类型而缺少输入。
    /// </summary>
    internal static async Task VerifyAsync(UaClient client, CancellationToken cancellationToken)
    {
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
        {
            new ReadValueId { NodeId = UaNodeIds.HistoryServerCapabilitiesAccessHistoryDataCapability, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = UaNodeIds.HistoryServerCapabilitiesAccessHistoryEventsCapability, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = UaNodeIds.HistoryServerCapabilitiesInsertAnnotationCapability, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = UaNodeIds.HistoryServerCapabilitiesMaxReturnDataValues, AttributeId = UaAttributeIds.Value }
        }
        }, cancellationToken);
        if (read.Results is not { Length: 4 } values || values.Any(value => value.StatusCode != UaStatusCodes.Good)
            || !values[0].Value!.Value.GetBoolean() || !values[1].Value!.Value.GetBoolean() || !values[2].Value!.Value.GetBoolean()
            || values[3].Value!.Value.GetUInt32() != 1024)
            throw new InvalidOperationException("The standard history capabilities do not match the installed memory provider.");
        var browsed = await client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[]
        {
            new BrowseDescription { NodeId = UaNodeIds.HistoryServerCapabilitiesAggregateFunctions, BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = UaNodeIds.Organizes, ResultMask = UaBrowseResultMasks.All },
            new BrowseDescription { NodeId = UaNodeIds.ServerCapabilitiesAggregateFunctions, BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = UaNodeIds.Organizes, ResultMask = UaBrowseResultMasks.All }
        }
        }, cancellationToken);
        if (browsed.Results is not { Length: 2 } results || results.Any(value => value.StatusCode != UaStatusCodes.Good)
            || results[0].References is not { Length: 37 } history || results[1].References is not { Length: 37 } live
            || history.Any(value => value.TypeDefinition.NodeId != UaNodeIds.AggregateFunctionType)
            || history.Single(value => value.BrowseName.Name == "Average").NodeId.NodeId != UaNodeIds.AggregateFunctionAverage
            || !history.Any(value => value.NodeId.NodeId == UaNodeIds.AggregateFunctionAnnotationCount)
            || !live.Any(value => value.NodeId.NodeId == UaNodeIds.AggregateFunctionAnnotationCount)
            || results.Any(value => value.ContinuationPoint is { Length: > 0 }))
            throw new InvalidOperationException("The standard history and live aggregate directories are incomplete or inconsistent.");
    }
}
