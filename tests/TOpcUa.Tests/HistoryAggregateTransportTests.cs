using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 聚合与注释通过真实Foundation TCP及标准生成消息验证逐项选择、分页和属性路由。
/// </summary>
public sealed class HistoryAggregateTransportTests
{
    /// <summary>
    /// 标准Annotations属性使用独立身份，不能依赖父变量的字符串前缀定位存储。
    /// </summary>
    private static readonly UaNodeId AnnotationId = new("AnnotationProperty", 1);

    /// <summary>
    /// 同一请求的每个节点选择自己的函数，未知函数不影响其它分页，错误列表后仍能消费原快照。
    /// </summary>
    [Test]
    public async Task MixedFunctionsKeepIndependentPagesAndRecoverAfterListMismatch()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, Enumerable.Range(0, 6).Select(index => HistoryStoreTests.Value(index * 2, index * 2)).ToArray());
        await using var server = CreateServer(store);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var details = HistoryAggregateTests.Details(UaNodeIdValues.AggregateFunctionAverage);
        details.ProcessingInterval = 5000;
        details.AggregateType = new[] { UaNodeIds.AggregateFunctionAverage, UaNodeIds.AggregateFunctionMaximum2, UaNodeIds.Int32 };
        var first = await client.HistoryReadAsync(Request(details, HistoryStoreTests.NodeId, HistoryStoreTests.NodeId, HistoryStoreTests.NodeId), timeout.Token);
        Assert.That(first.Results!.Select(result => result.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.BadAggregateNotSupported }));
        Assert.That(Decode(first.Results![0]).DataValues!.Single().Value!.Value.GetDouble(), Is.EqualTo(2));
        Assert.That(Decode(first.Results![1]).DataValues!.Single().Value!.Value.GetInt32(), Is.EqualTo(5));
        Assert.That(first.Results![0].ContinuationPoint, Is.Not.Empty);
        Assert.That(first.Results![1].ContinuationPoint, Is.Not.Empty);
        var mismatch = Request(HistoryAggregateTests.Details(UaNodeIdValues.AggregateFunctionAverage), HistoryStoreTests.NodeId, HistoryStoreTests.NodeId);
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.HistoryReadAsync(mismatch, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadAggregateListMismatch));
        await HistoryStoreTests.Update(store, PerformUpdateType.Replace, HistoryStoreTests.Value(6, 600));
        details.AggregateType = new[] { UaNodeIds.AggregateFunctionAverage, UaNodeIds.AggregateFunctionMaximum2 };
        var continuation = Request(details, HistoryStoreTests.NodeId, HistoryStoreTests.NodeId);
        for (var index = 0; index < continuation.NodesToRead!.Length; index++)
            continuation.NodesToRead[index].ContinuationPoint = first.Results![index].ContinuationPoint;
        var second = await client.HistoryReadAsync(continuation, timeout.Token);
        Assert.That(Decode(second.Results![0]).DataValues!.Single().Value!.Value.GetDouble(), Is.EqualTo(7));
        Assert.That(Decode(second.Results![1]).DataValues!.Single().Value!.Value.GetInt32(), Is.EqualTo(10));
        Assert.That(second.Results!.All(result => result.ContinuationPoint is not { Length: > 0 }), Is.True);
        var fresh = await client.HistoryReadAsync(Request(HistoryAggregateTests.Details(UaNodeIdValues.AggregateFunctionMaximum), HistoryStoreTests.NodeId), timeout.Token);
        Assert.That(Decode(fresh.Results![0]).DataValues!.Single().Value!.Value.GetInt32(), Is.EqualTo(600));
    }

    /// <summary>
    /// 标准属性更新实际落入父变量独立注释流，普通原始历史保持原值，注释计数按父变量请求。
    /// </summary>
    [Test]
    public async Task AnnotationPropertiesRouteUpdatesAndPagesToTheirParentStream()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 123));
        await using var server = CreateServer(store);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var update = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[]
        {
            UaMessageEncoding.EncodeExtension(new UpdateStructureDataDetails { NodeId = AnnotationId, PerformInsertReplace = PerformUpdateType.Insert,
                UpdateValues = new[] { HistoryAnnotationTests.AnnotationValue(0, 100, "one"), HistoryStoreTests.Value(0, 999),
                    HistoryAnnotationTests.AnnotationValue(5, 100, "two") } })
        }
        }, timeout.Token);
        Assert.That(update.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(update.Results![0].OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadTypeMismatch, UaStatusCodes.Good }));
        var request = Request(HistoryStoreTests.Range(0, 10), AnnotationId);
        var first = (await client.HistoryReadAsync(request, timeout.Token)).Results![0];
        Assert.That(HistoryAnnotationTests.Decode(Decode(first).DataValues!.Single()).Message, Is.EqualTo("one"));
        request.NodesToRead![0].ContinuationPoint = first.ContinuationPoint;
        var second = (await client.HistoryReadAsync(request, timeout.Token)).Results![0];
        Assert.That(HistoryAnnotationTests.Decode(Decode(second).DataValues!.Single()).Message, Is.EqualTo("two"));
        Assert.That(second.ContinuationPoint, Is.Null.Or.Empty);
        var count = (await client.HistoryReadAsync(Request(HistoryAggregateTests.Details(UaNodeIdValues.AggregateFunctionAnnotationCount), HistoryStoreTests.NodeId), timeout.Token)).Results![0];
        Assert.That(Decode(count).DataValues!.Single().Value!.Value.GetInt32(), Is.EqualTo(2));
        var raw = (await client.HistoryReadAsync(Request(HistoryStoreTests.Range(0, 10), HistoryStoreTests.NodeId), timeout.Token)).Results![0];
        Assert.That(Decode(raw).DataValues!.Single().Value!.Value.GetInt32(), Is.EqualTo(123));
    }

    /// <summary>
    /// 安装父变量与标准HasProperty关系，历史权限由属性和父变量分别检查。
    /// </summary>
    private static UaServer CreateServer(IUaHistoryStore store)
    {
        var server = new UaServer { HistoryStore = store, HistoryOptions = new UaHistoryOptions { PageSize = 1 } };
        var options = new UaNodeOptions { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite, Historizing = true };
        server.AddressSpace.AddNode(new UaNode(HistoryStoreTests.NodeId, NodeClass.Variable, new UaQualifiedName(1, "Value"),
            new UaLocalizedText("Value"), UaNodeIds.Int32, HistoryStoreTests.Value(0, 0), options: options));
        server.AddressSpace.AddNode(new UaNode(AnnotationId, NodeClass.Variable, new UaQualifiedName(0, "Annotations"),
            new UaLocalizedText("Annotations"), new UaNodeId(UaDataTypeIds.Annotation),
            new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, Array.Empty<UaExtensionObject>(), true)),
            valueRank: UaValueRanks.OneDimension, typeDefinition: UaNodeIds.PropertyType, options: options));
        server.AddressSpace.AddReference(HistoryStoreTests.NodeId, UaNodeIds.HasProperty, AnnotationId);
        return server;
    }

    /// <summary>
    /// 节点数组与详情一同由标准codec进入客户端，便于验证列表长度和逐项错误。
    /// </summary>
    private static HistoryReadRequest Request(HistoryReadDetails details, params UaNodeId[] nodes) => new()
    {
        HistoryReadDetails = UaMessageEncoding.EncodeExtension(details),
        TimestampsToReturn = TimestampsToReturn.Both,
        NodesToRead = nodes.Select(id => new HistoryReadValueId { NodeId = id }).ToArray()
    };

    /// <summary>
    /// 成功状态与历史正文必须同时存在，不能将协议错误解码为空成功结果。
    /// </summary>
    private static HistoryData Decode(HistoryReadResult result)
    {
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return (HistoryData)UaMessageEncoding.DecodeExtension(result.HistoryData)!;
    }
}
