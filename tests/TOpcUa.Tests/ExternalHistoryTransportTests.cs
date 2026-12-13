using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>外部原始库经过公开组合reader、真实TCP和标准历史正文，验证最终消费者路径。</summary>
public sealed class ExternalHistoryTransportTests
{
    /// <summary>数据与事件分别使用具名业务节点。</summary>
    private static readonly UaNodeId Data = new("external-data", 1), Events = new("external-events", 1);

    /// <summary>同一连接完成时间点、四聚合、事件where、分页释放和服务故障后的正常请求。</summary>
    [Test]
    public async Task PublicProcessingReadersRoundTripAcrossTcp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var origin = ExternalHistoryProcessingTests.Origin;
        var options = new UaHistoryOptions { PageSize = 1 };
        var values = Enumerable.Range(0, 10).Select(static index => ExternalHistoryProcessingTests.Value(index, index * 10)).ToArray();
        var events = new[] { Event(1, 600), Event(2, 100), Event(3, 700) };
        var provider = new ExternalProcessingStore(values, events, options);
        await using var server = new UaServer { HistoryStore = provider, HistoryOptions = options };
        server.AddressSpace.AddNode(new UaNode(Data, NodeClass.Variable, new(1, "ExternalData"), new("ExternalData"),
            UaNodeIds.Int32, ExternalHistoryProcessingTests.Value(0, 0), options: new UaNodeOptions
            { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead, Historizing = true }));
        server.AddressSpace.AddNode(new UaNode(Events, NodeClass.Object, new(1, "ExternalEvents"), new("ExternalEvents"),
            eventNotifier: EventNotifierType.HistoryRead));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = "opc.tcp://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var atTime = new ReadAtTimeDetails { UseSimpleBounds = true, ReqTimes = [origin.AddMilliseconds(500), origin.AddSeconds(4)] };
        var request = Request(atTime, Data);
        var read = await client.HistoryReadAsync(request, timeout.Token);
        Assert.That(DataValues(read.Results![0]).Single().Value!.Value.GetInt32(), Is.EqualTo(5));
        Assert.That(provider.LastData!.Disposed, Is.True);
        request.NodesToRead![0].ContinuationPoint = read.Results[0].ContinuationPoint;
        var next = await client.HistoryReadAsync(request, timeout.Token);
        Assert.That(DataValues(next.Results![0]).Single().Value!.Value.GetInt32(), Is.EqualTo(40));
        Assert.That(next.Results[0].ContinuationPoint, Is.Null.Or.Empty);
        foreach (var entry in new[] { (UaNodeIdValues.AggregateFunctionCount, 2d), (UaNodeIdValues.AggregateFunctionMinimum, 20d),
            (UaNodeIdValues.AggregateFunctionMaximum, 30d), (UaNodeIdValues.AggregateFunctionAverage, 25d) })
        {
            var result = await client.HistoryReadAsync(Request(ExternalHistoryProcessingTests.Processed(entry.Item1, 2, 4, 0), Data), timeout.Token);
            var value = DataValues(result.Results![0]).Single();
            Assert.That(Convert.ToDouble(value.Value!.Value.Value), Is.EqualTo(entry.Item2));
            Assert.That(provider.LastData!.ReadValues, Is.EqualTo(3));
        }
        var invalid = Request(new ReadAtTimeDetails { ReqTimes = Enumerable.Repeat(origin, 5).ToArray() }, Data);
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.HistoryReadAsync(invalid, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadHistoryOperationInvalid));
        var filter = new EventFilter
        {
            SelectClauses = [new() { TypeDefinitionId = UaNodeIds.BaseEventType,
            AttributeId = UaAttributeIds.Value, BrowsePath = [new(0, "Severity")] }],
            WhereClause = new ContentFilter
            {
                Elements =
            [new() { FilterOperator = FilterOperator.GreaterThan, FilterOperands =
                [UaMessageEncoding.EncodeExtension(new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType,
                    AttributeId = UaAttributeIds.Value, BrowsePath = [new(0, "Severity")] }),
                 UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(500) })] }]
            }
        };
        var eventRequest = Request(new ReadEventDetails { StartTime = origin, EndTime = origin.AddSeconds(10), Filter = filter }, Events);
        var eventRead = await client.HistoryReadAsync(eventRequest, timeout.Token);
        var first = (HistoryEvent)UaMessageEncoding.DecodeExtension(eventRead.Results![0].HistoryData)!;
        Assert.That(first.Events!.Single().EventFields!.Single().GetUInt16(), Is.EqualTo(600));
        Assert.That(eventRead.Results[0].ContinuationPoint, Is.Not.Empty);
        var eventSource = provider.LastEvents!;
        var release = new HistoryReadRequest
        {
            ReleaseContinuationPoints = true,
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = [new() { NodeId = Events, ContinuationPoint = eventRead.Results[0].ContinuationPoint }]
        };
        Assert.That((await client.HistoryReadAsync(release, timeout.Token)).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(eventSource.Disposals, Is.EqualTo(1));
        Assert.That(DataValues((await client.HistoryReadAsync(Request(new ReadAtTimeDetails { ReqTimes = [origin] }, Data),
            timeout.Token)).Results![0]).Single().Value!.Value.GetInt32(), Is.Zero);
    }

    /// <summary>同一真实会话翻页时重新核对事件类型和来源权限，筛空页继续推进而不泄露字段。</summary>
    [TestCase("source")]
    [TestCase("type")]
    [TestCase("missing")]
    [TestCase("missing-type")]
    public async Task HistoricalEventsRecheckSourceAndTypeOnEveryNetworkPage(string change)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var options = new UaHistoryOptions { PageSize = 1, PreserveEventSourcePages = true };
        var sourceId = new UaNodeId("historical-alarm-source", 1);
        var typeId = new UaNodeId("historical-alarm-type", 1);
        var sourceRole = new UaNodeId("historical-source-role", 1);
        var typeRole = new UaNodeId("historical-type-role", 1);
        var roles = new[] { sourceRole, typeRole };
        var origin = ExternalHistoryProcessingTests.Origin;
        var events = Enumerable.Range(1, 3).Select(index => new UaEvent(typeId, sourceId, "source",
            origin.AddSeconds(index), new("private-event"), 600, eventId: [(byte)index])).ToArray();
        var provider = new ExternalProcessingStore([], events, options);
        await using var server = new UaServer
        {
            HistoryStore = provider,
            HistoryOptions = options,
            Authorization = new UaAuthorizationOptions { ResolveRoles = _ => Volatile.Read(ref roles) }
        };
        server.AddressSpace.AddNode(new UaNode(Events, NodeClass.Object, new(1, "History"), new("History"),
            eventNotifier: EventNotifierType.HistoryRead));
        var source = new UaNode(sourceId, NodeClass.Object, new(1, "Source"), new("Source"), options: new UaNodeOptions
        { RolePermissions = [new() { RoleId = sourceRole, Permissions = PermissionType.ReceiveEvents }] });
        server.AddressSpace.AddNode(source);
        server.AddressSpace.AddNode(new UaNode(typeId, NodeClass.ObjectType, new(1, "HistoricalAlarmType"), new("HistoricalAlarmType"),
            options: new UaNodeOptions { RolePermissions = [new() { RoleId = typeRole, Permissions = PermissionType.ReceiveEvents }] }));
        server.AddressSpace.AddReference(UaNodeIds.BaseEventType, UaNodeIds.HasSubtype, typeId);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = "opc.tcp://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var request = Request(new ReadEventDetails
        {
            StartTime = origin,
            EndTime = origin.AddSeconds(4),
            Filter = new EventFilter
            {
                SelectClauses = [new() { TypeDefinitionId = UaNodeIds.BaseEventType,
                AttributeId = UaAttributeIds.Value, BrowsePath = [new(0, "Message")] }]
            }
        }, Events);
        var first = (await client.HistoryReadAsync(request, timeout.Token)).Results![0];
        Assert.That(((HistoryEvent)UaMessageEncoding.DecodeExtension(first.HistoryData)!).Events, Has.Length.EqualTo(1));
        Assert.That(first.ContinuationPoint, Is.Not.Empty);
        if (change is "missing" or "missing-type") Assert.That(server.AddressSpace.DeleteNode(new()
        { NodeId = change == "missing" ? sourceId : typeId, DeleteTargetReferences = true }),
            Is.EqualTo(UaStatusCodes.Good));
        else Volatile.Write(ref roles, [change == "source" ? typeRole : sourceRole]);
        request.NodesToRead![0].ContinuationPoint = first.ContinuationPoint;
        var middle = (await client.HistoryReadAsync(request, timeout.Token)).Results![0];
        Assert.That(middle.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(((HistoryEvent)UaMessageEncoding.DecodeExtension(middle.HistoryData)!).Events, Is.Empty);
        Assert.That(middle.ContinuationPoint, Is.Not.Empty);
        request.NodesToRead[0].ContinuationPoint = middle.ContinuationPoint;
        var last = (await client.HistoryReadAsync(request, timeout.Token)).Results![0];
        Assert.That(last.StatusCode, Is.EqualTo(UaStatusCodes.GoodNoData));
        Assert.That(((HistoryEvent)UaMessageEncoding.DecodeExtension(last.HistoryData)!).Events, Is.Empty);
        Assert.That(last.ContinuationPoint, Is.Null.Or.Empty);
        Assert.That(provider.LastEvents!.Disposals, Is.EqualTo(1));
    }

    /// <summary>完整解码标准正文并检查单项状态，不能把服务头成功当成数据成功。</summary>
    private static UaHistoryValues DataValues(HistoryReadResult value)
    {
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return ((HistoryData)UaMessageEncoding.DecodeExtension(value.HistoryData)!).DataValues!;
    }
    /// <summary>每次请求只让SDK拥有标准详情和节点数组，不传自定义会话状态。</summary>
    private static HistoryReadRequest Request(HistoryReadDetails details, UaNodeId id) => new()
    {
        HistoryReadDetails = UaMessageEncoding.EncodeExtension(details),
        TimestampsToReturn = TimestampsToReturn.Both,
        NodesToRead = [new() { NodeId = id }]
    };
    /// <summary>输入事件保留固定来源、时间与严重度，where预期由独立常量表达。</summary>
    private static UaEvent Event(int second, ushort severity) => new(UaNodeIds.BaseEventType, Events, "events",
        ExternalHistoryProcessingTests.Origin.AddSeconds(second), new("event"), severity, eventId: [(byte)second]);
}
