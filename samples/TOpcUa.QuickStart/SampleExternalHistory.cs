using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>通过真实客户端演示外部数据页、SDK计算、事件过滤、续点释放和整请求拒绝。</summary>
internal static class SampleExternalHistory
{
    /// <summary>在调用者指定端点创建有界示例，所有等待使用同一取消令牌。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        var options = new UaHistoryOptions { PageSize = 1 };
        var provider = new SampleExternalHistoryStore(options);
        await using var server = new UaServer("urn:topcua:external-history")
        { HistoryStore = provider, HistoryOptions = options };
        server.AddressSpace.AddNode(new UaNode(SampleExternalHistoryStore.DataNode, NodeClass.Variable,
            new(1, "ExternalHistoryValue"), new("External history value"), UaNodeIds.Int32,
            new(UaVariant.FromInt32(0)), options: new UaNodeOptions
            { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead, Historizing = true }));
        server.AddressSpace.AddNode(new UaNode(SampleExternalHistoryStore.EventNode, NodeClass.Object,
            new(1, "ExternalHistoryEvents"), new("External history events"), eventNotifier: EventNotifierType.HistoryRead));
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        var origin = SampleExternalHistoryStore.Origin;
        var request = Request(new ReadAtTimeDetails
        {
            UseSimpleBounds = true,
            ReqTimes = [origin.AddMilliseconds(500), origin.AddSeconds(4)]
        }, SampleExternalHistoryStore.DataNode);
        var first = (await client.HistoryReadAsync(request, cancellationToken)).Results![0];
        if (SingleValue(first).Value!.Value.GetInt32() != 5 || first.ContinuationPoint is not { Length: > 0 })
            throw new InvalidOperationException("The first interpolated history page is invalid.");
        request.NodesToRead![0].ContinuationPoint = first.ContinuationPoint;
        var second = (await client.HistoryReadAsync(request, cancellationToken)).Results![0];
        if (SingleValue(second).Value!.Value.GetInt32() != 40 || second.ContinuationPoint is { Length: > 0 })
            throw new InvalidOperationException("The final at-time history page is invalid.");
        foreach (var item in new (UaNodeId Function, double Expected)[] { (UaNodeIds.AggregateFunctionCount, 2d),
            (UaNodeIds.AggregateFunctionMinimum, 20d), (UaNodeIds.AggregateFunctionMaximum, 30d),
            (UaNodeIds.AggregateFunctionAverage, 25d) })
        {
            var details = new ReadProcessedDetails
            {
                StartTime = origin.AddSeconds(2),
                EndTime = origin.AddSeconds(4),
                ProcessingInterval = 0,
                AggregateType = [item.Function],
                AggregateConfiguration = new() { UseServerCapabilitiesDefaults = true }
            };
            var value = SingleValue((await client.HistoryReadAsync(Request(details, SampleExternalHistoryStore.DataNode),
                cancellationToken)).Results![0]);
            if (Convert.ToDouble(value.Value!.Value.Value) != item.Expected)
                throw new InvalidOperationException("The processed history result is invalid.");
        }
        var eventRequest = Request(new ReadEventDetails
        {
            StartTime = origin,
            EndTime = origin.AddSeconds(10),
            Filter = EventFilter()
        }, SampleExternalHistoryStore.EventNode);
        var eventPage = (await client.HistoryReadAsync(eventRequest, cancellationToken)).Results![0];
        if (SingleSeverity(eventPage) != 600 || eventPage.ContinuationPoint is not { Length: > 0 })
            throw new InvalidOperationException("The first event history page is invalid.");
        var released = await client.HistoryReadAsync(new HistoryReadRequest
        {
            ReleaseContinuationPoints = true,
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = [new() { NodeId = SampleExternalHistoryStore.EventNode, ContinuationPoint = eventPage.ContinuationPoint }]
        }, cancellationToken);
        RequireGood(released.Results![0]);
        eventPage = (await client.HistoryReadAsync(eventRequest, cancellationToken)).Results![0];
        eventRequest.NodesToRead![0].ContinuationPoint = eventPage.ContinuationPoint;
        var eventTail = (await client.HistoryReadAsync(eventRequest, cancellationToken)).Results![0];
        if (SingleSeverity(eventTail) != 700 || eventTail.ContinuationPoint is { Length: > 0 })
            throw new InvalidOperationException("The event filter did not continue through the excluded middle page.");
        var rejected = false;
        try
        {
            await client.HistoryReadAsync(Request(new ReadAtTimeDetails
            { ReqTimes = new DateTime[SampleExternalHistoryStore.MaximumTimePoints + 1] }, SampleExternalHistoryStore.DataNode), cancellationToken);
        }
        catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadHistoryOperationInvalid)
        {
            rejected = true;
        }
        if (!rejected) throw new InvalidOperationException("The product request limit was not enforced.");
        var afterError = (await client.HistoryReadAsync(Request(new ReadAtTimeDetails { ReqTimes = [origin] },
            SampleExternalHistoryStore.DataNode), cancellationToken)).Results![0];
        if (SingleValue(afterError).Value!.Value.GetInt32() != 0)
            throw new InvalidOperationException("The session failed after the rejected history request.");
        Console.WriteLine("PASS: external history pages, interpolation, four aggregates, event filtering, continuation release and request validation.");
    }

    /// <summary>标准请求把详情交给同一协议编码器，不维护私有续点或过滤状态。</summary>
    private static HistoryReadRequest Request(HistoryReadDetails details, UaNodeId node) => new()
    {
        HistoryReadDetails = UaExtensionObject.FromModel(details),
        TimestampsToReturn = TimestampsToReturn.Both,
        NodesToRead = [new() { NodeId = node }]
    };

    /// <summary>分别核对节点状态和正文形状，服务头成功不能替代逐项成功。</summary>
    private static UaDataValue SingleValue(HistoryReadResult result)
    {
        RequireGood(result);
        if (UaMessageEncoding.DecodeExtension(result.HistoryData) is not HistoryData { DataValues.Length: 1 } data)
            throw new InvalidOperationException("The history response must contain exactly one value.");
        return data.DataValues[0];
    }

    /// <summary>每页只有一个被选择的Severity字段，未选字段不通过其他通道传递。</summary>
    private static ushort SingleSeverity(HistoryReadResult result)
    {
        RequireGood(result);
        if (UaMessageEncoding.DecodeExtension(result.HistoryData) is not HistoryEvent { Events.Length: 1 } data
            || data.Events[0].EventFields is not { Length: 1 } fields)
            throw new InvalidOperationException("The history response must contain one selected event field.");
        return fields[0].GetUInt16();
    }

    /// <summary>保留标准错误状态，不把坏结果转换成空的成功页。</summary>
    private static void RequireGood(HistoryReadResult result)
    {
        if (result.StatusCode != UaStatusCodes.Good)
            throw new UaException(result.StatusCode, "The external history operation failed.");
    }

    /// <summary>字段身份来自标准模型，where条件由SDK解释而不是由provider硬编码。</summary>
    private static EventFilter EventFilter() => new()
    {
        SelectClauses = [new() { TypeDefinitionId = UaNodeIds.BaseEventType,
            AttributeId = UaAttributeIds.Value, BrowsePath = [new(0, "Severity")] }],
        WhereClause = new ContentFilter
        {
            Elements = [new() { FilterOperator = FilterOperator.GreaterThan,
            FilterOperands = [UaExtensionObject.FromModel(new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType,
                AttributeId = UaAttributeIds.Value, BrowsePath = [new(0, "Severity")] }),
                UaExtensionObject.FromModel(new LiteralOperand { Value = UaVariant.FromUInt16(500) })] }]
        }
    };
}
