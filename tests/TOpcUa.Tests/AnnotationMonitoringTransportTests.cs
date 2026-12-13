using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过真实Foundation TCP验证标准Annotations属性、注释聚合初值、实时更新、逐项错误与重传恢复。
/// </summary>
public sealed class AnnotationMonitoringTransportTests
{
    /// <summary>
    /// 普通数据变量与注释属性使用独立业务身份，归档路由依靠标准HasProperty关系。
    /// </summary>
    private static readonly UaNodeId SignalId = new("LiveAnnotationSignal", 1);
    /// <summary>
    /// 属性身份不包含父变量前缀，防止实现误依赖字符串命名约定。
    /// </summary>
    private static readonly UaNodeId AnnotationId = new("SeparateAnnotationProperty", 1);
    /// <summary>
    /// 通知只用客户端句柄关联，不猜测服务器分配的监控项身份。
    /// </summary>
    private const uint ClientHandle = 105;
    /// <summary>
    /// 完整区间的好品质包含标准数据值信息类型及计算位。
    /// </summary>
    private const uint Calculated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated;

    /// <summary>
    /// 同来源多注释跨初值页进入准确区间，实时增删和拒绝不改变普通Value，重传正文与确认仍完整。
    /// </summary>
    [Test]
    public async Task StandardAnnotationUpdatesProduceExactInitialAndLiveCountsAndRecoverAfterRejectedValues()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        var clock = new HandshakeClock();
        var origin = clock.GetUtcNow().UtcDateTime;
        await using var server = new UaServer(timeProvider: clock) { HistoryStore = store, HistoryOptions = new UaHistoryOptions { PageSize = 1 } };
        var options = new UaNodeOptions { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite };
        var node = new UaNode(SignalId, NodeClass.Variable, new UaQualifiedName(1, "Signal"), new UaLocalizedText("Signal"), UaNodeIds.Int32,
            new UaDataValue(UaVariant.FromInt32(40), SourceTimestamp: origin.AddSeconds(4)), options: options);
        server.AddressSpace.AddNode(node);
        server.AddressSpace.AddNode(new UaNode(AnnotationId, NodeClass.Variable, new UaQualifiedName(0, "Annotations"), new UaLocalizedText("Annotations"),
            new UaNodeId(UaDataTypeIds.Annotation), new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, Array.Empty<UaExtensionObject>(), true)),
            valueRank: UaValueRanks.OneDimension, typeDefinition: UaNodeIds.PropertyType, options: options));
        server.AddressSpace.AddReference(SignalId, UaNodeIds.HasProperty, AnnotationId);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var raw = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[] { UaMessageEncoding.EncodeExtension(new UpdateDataDetails
        {
            NodeId = SignalId, PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = Enumerable.Range(0, 5).Select(second => new UaDataValue(UaVariant.FromInt32(second * 10), SourceTimestamp: origin.AddSeconds(second))).ToArray()
        }) }
        }, timeout.Token);
        Assert.That(raw.Results!.Single().OperationResults, Is.EqualTo(Enumerable.Repeat(UaStatusCodes.Good, 5)));
        var archived = await Update(client, PerformUpdateType.Insert, timeout.Token, Annotation(origin, 0, 100), Annotation(origin, 0, 200),
            Annotation(origin, 1, 100), Annotation(origin, 3, 100), Annotation(origin, 4, 100));
        Assert.That(archived.OperationResults, Is.EqualTo(Enumerable.Repeat(UaStatusCodes.Good, 5)));
        clock.Advance(TimeSpan.FromSeconds(4));
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 1000,
            RequestedLifetimeCount = 10000,
            PublishingEnabled = true
        }, timeout.Token);
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = SignalId, AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = ClientHandle, SamplingInterval = 1000, QueueSize = 4, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(new AggregateFilter { AggregateType = UaNodeIds.AggregateFunctionAnnotationCount,
                        StartTime = origin, ProcessingInterval = 2000, AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true } })
                }
            } }
        }, timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var filter = (AggregateFilterResult)UaMessageEncoding.DecodeExtension(created.Results![0].FilterResult)!;
        Assert.That(filter.RevisedStartTime, Is.EqualTo(origin));
        Assert.That(filter.RevisedProcessingInterval, Is.EqualTo(2000));
        var first = await Publish(server, client, clock, timeout.Token);
        var initial = Notifications(first);
        Assert.That(initial, Has.Length.EqualTo(2));
        Check(initial[0], 3, origin, origin.AddSeconds(2));
        Check(initial[1], 1, origin.AddSeconds(2), origin.AddSeconds(4));
        var mixed = await Update(client, PerformUpdateType.Insert, timeout.Token, Annotation(origin, 5, 100), Annotation(origin, 5, 200),
            new UaDataValue(UaVariant.FromInt32(999), SourceTimestamp: origin.AddSeconds(5)), Annotation(origin, 6, 100));
        Assert.That(mixed.OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.BadTypeMismatch, UaStatusCodes.Good }));
        Assert.That((await Update(client, PerformUpdateType.Remove, timeout.Token, Annotation(origin, 5, 200))).OperationResults,
            Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That((await Update(client, PerformUpdateType.Insert, timeout.Token, Annotation(origin, 5, 100))).OperationResults,
            Is.EqualTo(new[] { UaStatusCodes.BadEntryExists }));
        Advance(server, node, clock, origin, 5);
        Advance(server, node, clock, origin, 6);
        var second = await Publish(server, client, clock, timeout.Token);
        Check(Notifications(second).Single(), 2, origin.AddSeconds(4), origin.AddSeconds(6));
        var repeated = await client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            RetransmitSequenceNumber = first.NotificationMessage.SequenceNumber
        }, timeout.Token);
        Assert.That(repeated.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(first.NotificationMessage.NotificationData!.Single().Body));
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[] { new ReadValueId { NodeId = SignalId, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(read.Results!.Single().Value!.Value.GetInt32(), Is.EqualTo(60));
        Advance(server, node, clock, origin, 7);
        Advance(server, node, clock, origin, 8);
        var acknowledged = await client.PublishAsync(new PublishRequest
        {
            SubscriptionAcknowledgements = new[]
            { new SubscriptionAcknowledgement { SubscriptionId = subscription.SubscriptionId, SequenceNumber = first.NotificationMessage.SequenceNumber } }
        }, timeout.Token);
        Assert.That(acknowledged.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Check(Notifications(acknowledged).Single(), 1, origin.AddSeconds(6), origin.AddSeconds(8));
        Assert.That(acknowledged.AvailableSequenceNumbers, Does.Not.Contain(first.NotificationMessage.SequenceNumber));
        Assert.That((await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { subscription.SubscriptionId } }, timeout.Token)).Results,
            Is.EqualTo(new[] { UaStatusCodes.Good }));
    }

    /// <summary>
    /// 注释来源时间与正文创建时间分别编码，多创建时刻不会被错误合并为单个原始数据点。
    /// </summary>
    private static UaDataValue Annotation(DateTime origin, int source, int created) => new(new UaVariant(UaBuiltInType.ExtensionObject,
        UaMessageEncoding.EncodeExtension(new Annotation { AnnotationTime = origin.AddSeconds(created), Message = "annotation", UserName = "author" })),
        SourceTimestamp: origin.AddSeconds(source));

    /// <summary>
    /// 所有更新必须经标准属性路由进入生产provider，不能直接向聚合过滤器推入测试数据。
    /// </summary>
    private static async Task<HistoryUpdateResult> Update(UaClient client, PerformUpdateType mode, CancellationToken cancellationToken, params UaDataValue[] values)
    {
        var response = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[]
            { UaMessageEncoding.EncodeExtension(new UpdateStructureDataDetails { NodeId = AnnotationId, PerformInsertReplace = mode, UpdateValues = values }) }
        }, cancellationToken);
        Assert.That(response.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return response.Results![0];
    }

    /// <summary>
    /// 真实节点来源时间与单调时钟一同推进，定时器只能看到当前测试已提交的状态。
    /// </summary>
    private static void Advance(UaServer server, UaNode node, HandshakeClock clock, DateTime origin, int second)
    {
        clock.Advance(origin.AddSeconds(second) - clock.GetUtcNow().UtcDateTime);
        node.UpdateValue(new UaDataValue(UaVariant.FromInt32(second * 10), SourceTimestamp: origin.AddSeconds(second)));
        server.Subscriptions.ProcessDueWork();
    }

    /// <summary>
    /// 新订阅允许合法空保活，最多推进三个发布周期后必须得到实际注释通知。
    /// </summary>
    private static async Task<PublishResponse> Publish(UaServer server, UaClient client, HandshakeClock clock, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            server.Subscriptions.ProcessDueWork();
            var response = await client.PublishAsync(new PublishRequest(), cancellationToken);
            if (response.NotificationMessage.NotificationData is { Length: > 0 }) return response;
        }
        throw new InvalidOperationException("Expected annotation count notifications over TCP.");
    }

    /// <summary>
    /// 每个线上结果必须是实际DataChange正文，不能把空发布响应当成成功计数。
    /// </summary>
    private static MonitoredItemNotification[] Notifications(PublishResponse response)
        => ((DataChangeNotification)UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData!.Single())!).MonitoredItems!;

    /// <summary>
    /// 类型、句柄、完整品质和半开区间双时标共同构成注释计数对外合同。
    /// </summary>
    private static void Check(MonitoredItemNotification notification, int expected, DateTime start, DateTime end)
    {
        Assert.That(notification.ClientHandle, Is.EqualTo(ClientHandle));
        var value = notification.Value;
        Assert.That(value.Value!.Value.Type, Is.EqualTo(UaBuiltInType.Int32));
        Assert.That(value.Value.Value.GetInt32(), Is.EqualTo(expected));
        Assert.That(value.StatusCode, Is.EqualTo(Calculated));
        Assert.That(value.SourceTimestamp, Is.EqualTo(start));
        Assert.That(value.ServerTimestamp, Is.EqualTo(end));
    }
}
