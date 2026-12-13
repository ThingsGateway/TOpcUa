using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 真实Foundation TCP验证聚合过滤结果、区间发布、重传、确认及修改错误后的精确后继业务。
/// </summary>
public sealed class AggregateMonitoringTransportTests
{
    /// <summary>
    /// 聚合源使用独立业务身份，测试不依赖标准裸编号。
    /// </summary>
    private static readonly UaNodeId SignalId = new("AggregateSignal", 1);

    /// <summary>
    /// 停止更新来源时间后仍通过真实TCP得到准确外推积分，重传保留原始品质和区间边界。
    /// </summary>
    [Test]
    public async Task UnchangedSourceTimesPublishExactExtrapolatedIntegralsAndRepublishTheirBodies()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        var origin = clock.GetUtcNow().UtcDateTime;
        await using var server = new UaServer(timeProvider: clock)
        {
            SubscriptionOptions = new UaSubscriptionOptions { AggregateConfiguration = new UaAggregateOptions { UseSlopedExtrapolation = true } }
        };
        var node = new UaNode(SignalId, NodeClass.Variable, new UaQualifiedName(1, "ExtrapolatedSignal"), new UaLocalizedText("ExtrapolatedSignal"),
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(0), SourceTimestamp: origin));
        server.AddressSpace.AddNode(node);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 1000,
            RequestedLifetimeCount = 10000,
            PublishingEnabled = true
        }, timeout.Token);
        var mean = Parameters(UaNodeIds.AggregateFunctionTimeAverage, origin);
        var total = Parameters(UaNodeIds.AggregateFunctionTotal, origin);
        total.ClientHandle = 78;
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { Item(mean), Item(total) }
        }, timeout.Token);
        Assert.That(created.Results!.Select(item => item.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good }));
        clock.Advance(TimeSpan.FromSeconds(1));
        node.UpdateValue(new UaDataValue(UaVariant.FromInt32(10), SourceTimestamp: origin.AddSeconds(1)));
        server.Subscriptions.ProcessDueWork();
        clock.Advance(TimeSpan.FromSeconds(1));
        server.Subscriptions.ProcessDueWork();
        clock.Advance(TimeSpan.FromSeconds(2));
        server.Subscriptions.ProcessDueWork();
        var published = await client.PublishAsync(new PublishRequest(), timeout.Token);
        var changes = (DataChangeNotification)UaMessageEncoding.DecodeExtension(published.NotificationMessage.NotificationData!.Single())!;
        Assert.That(changes.MonitoredItems, Has.Length.EqualTo(4));
        foreach (var handle in new uint[] { 77, 78 })
        {
            var values = changes.MonitoredItems!.Where(item => item.ClientHandle == handle).Select(item => item.Value).ToArray();
            Assert.That(values.Select(value => value.Value!.Value.Type), Is.All.EqualTo(UaBuiltInType.Double));
            Assert.That(values.Select(value => value.Value!.Value.GetDouble()), Is.EqualTo(handle == 77 ? new[] { 10d, 30d } : new[] { 20d, 60d }));
            Assert.That(values.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.UncertainDataSubNormal
                | UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated));
            Assert.That(values.Select(value => value.SourceTimestamp), Is.EqualTo(new[] { origin, origin.AddSeconds(2) }));
            Assert.That(values.Select(value => value.ServerTimestamp), Is.EqualTo(new[] { origin.AddSeconds(2), origin.AddSeconds(4) }));
        }
        var repeated = await client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            RetransmitSequenceNumber = published.NotificationMessage.SequenceNumber
        }, timeout.Token);
        Assert.That(repeated.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(published.NotificationMessage.NotificationData!.Single().Body));
        Assert.That((await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { subscription.SubscriptionId } }, timeout.Token)).Results,
            Is.EqualTo(new[] { UaStatusCodes.Good }));
    }

    /// <summary>
    /// 真实客户端创建过去起点的聚合时立即取得两段归档结果，完整正文经TCP重传仍保持相同字节。
    /// </summary>
    [Test]
    public async Task HistoricalInitialIntervalsArePublishedAndRepublishedThroughGeneratedServices()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var history = new UaMemoryHistoryStore();
        var clock = new HandshakeClock();
        var origin = clock.GetUtcNow().UtcDateTime;
        await using var server = new UaServer(timeProvider: clock) { HistoryStore = history, HistoryOptions = new UaHistoryOptions { PageSize = 1 } };
        server.AddressSpace.AddNode(new UaNode(SignalId, NodeClass.Variable, new UaQualifiedName(1, "InitialAggregate"), new UaLocalizedText("InitialAggregate"),
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(999), SourceTimestamp: origin.AddSeconds(4)),
            options: new UaNodeOptions { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite }));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var updated = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[] { UaMessageEncoding.EncodeExtension(new UpdateDataDetails
        {
            NodeId = SignalId, PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = Enumerable.Range(0, 5).Select(second => new UaDataValue(UaVariant.FromInt32(second * 10), SourceTimestamp: origin.AddSeconds(second))).ToArray()
        }) }
        }, timeout.Token);
        Assert.That(updated.Results!.Single().OperationResults, Is.EqualTo(Enumerable.Repeat(UaStatusCodes.Good, 5)));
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
            ItemsToCreate = new[] { Item(Parameters(UaNodeIds.AggregateFunctionAverage, origin)) }
        }, timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var filter = (AggregateFilterResult)UaMessageEncoding.DecodeExtension(created.Results![0].FilterResult)!;
        Assert.That(filter.RevisedStartTime, Is.EqualTo(origin));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var published = await client.PublishAsync(new PublishRequest(), timeout.Token);
        Assert.That(published.NotificationMessage.NotificationData, Has.Length.EqualTo(1));
        var notification = (DataChangeNotification)UaMessageEncoding.DecodeExtension(published.NotificationMessage.NotificationData![0])!;
        var values = notification.MonitoredItems!;
        Assert.That(values.Select(item => item.ClientHandle), Is.EqualTo(new uint[] { 77, 77 }));
        Assert.That(values.Select(item => item.Value.Value!.Value.Type), Is.All.EqualTo(UaBuiltInType.Double));
        Assert.That(values.Select(item => item.Value.Value!.Value.GetDouble()), Is.EqualTo(new[] { 5.0, 25.0 }));
        Assert.That(values.Select(item => item.Value.StatusCode), Is.All.EqualTo(UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated));
        Assert.That(values.Select(item => item.Value.SourceTimestamp), Is.EqualTo(new[] { origin, origin.AddSeconds(2) }));
        Assert.That(values.Select(item => item.Value.ServerTimestamp), Is.EqualTo(new[] { origin.AddSeconds(2), origin.AddSeconds(4) }));
        var repeated = await client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            RetransmitSequenceNumber = published.NotificationMessage.SequenceNumber
        }, timeout.Token);
        Assert.That(repeated.NotificationMessage.NotificationData![0].Body, Is.EqualTo(published.NotificationMessage.NotificationData[0].Body));
        Assert.That((await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { subscription.SubscriptionId } }, timeout.Token)).Results,
            Is.EqualTo(new[] { UaStatusCodes.Good }));
    }

    /// <summary>
    /// 端到端区间和ServerTimestamp经过真实源生成线编码；错误修改不能覆盖已成功提交的Maximum过滤器。
    /// </summary>
    [Test]
    public async Task GeneratedAggregateServicesPublishRepublishAndRecoverAfterRejectedModification()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        var origin = clock.GetUtcNow().UtcDateTime;
        await using var server = new UaServer(timeProvider: clock);
        var node = new UaNode(SignalId, NodeClass.Variable, new UaQualifiedName(1, "AggregateSignal"), new UaLocalizedText("AggregateSignal"),
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(0), SourceTimestamp: origin));
        server.AddressSpace.AddNode(node);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 1000,
            PublishingEnabled = true
        }, timeout.Token);
        var parameters = Parameters(UaNodeIds.AggregateFunctionAverage, origin);
        var invalid = Parameters(new UaNodeId("missing-aggregate", 1), origin);
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { Item(parameters), Item(invalid) }
        }, timeout.Token);
        var results = created.Results!;
        Assert.That(results.Select(value => value.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadAggregateNotSupported }));
        var revised = (AggregateFilterResult)UaMessageEncoding.DecodeExtension(results[0].FilterResult)!;
        Assert.That(revised.RevisedProcessingInterval, Is.EqualTo(2000));
        Assert.That(revised.RevisedStartTime, Is.EqualTo(origin));
        Assert.That(revised.RevisedAggregateConfiguration.PercentDataBad, Is.EqualTo(100));
        Advance(server, clock, node, 10);
        Advance(server, clock, node, 20);
        var first = await client.PublishAsync(new PublishRequest(), timeout.Token);
        Check(first, 5, origin, origin.AddSeconds(2), UaBuiltInType.Double);
        var replay = await client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            RetransmitSequenceNumber = first.NotificationMessage.SequenceNumber
        }, timeout.Token);
        Assert.That(replay.NotificationMessage.NotificationData![0].Body, Is.EqualTo(first.NotificationMessage.NotificationData![0].Body));
        var modified = await client.ModifyMonitoredItemsAsync(new ModifyMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToModify = new[]
            {
                new MonitoredItemModifyRequest { MonitoredItemId = results[0].MonitoredItemId,
                    RequestedParameters = Parameters(UaNodeIds.AggregateFunctionMaximum, origin.AddSeconds(2)) },
                new MonitoredItemModifyRequest { MonitoredItemId = results[0].MonitoredItemId, RequestedParameters = invalid }
            }
        }, timeout.Token);
        Assert.That(modified.Results!.Select(value => value.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadAggregateNotSupported }));
        Advance(server, clock, node, 30);
        Advance(server, clock, node, 40);
        var second = await client.PublishAsync(new PublishRequest
        {
            SubscriptionAcknowledgements = new[]
            { new SubscriptionAcknowledgement { SubscriptionId = subscription.SubscriptionId, SequenceNumber = first.NotificationMessage.SequenceNumber } }
        }, timeout.Token);
        Check(second, 30, origin.AddSeconds(2), origin.AddSeconds(4), UaBuiltInType.Int32);
        Assert.That(second.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(second.AvailableSequenceNumbers, Is.EqualTo(new[] { second.NotificationMessage.SequenceNumber }));
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[] { new ReadValueId { NodeId = SignalId, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(read.Results!.Single().Value!.Value.GetInt32(), Is.EqualTo(40));
        Assert.That((await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest
        { SubscriptionIds = new[] { subscription.SubscriptionId } }, timeout.Token)).Results!.Single(), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 过滤器通过源生成扩展正文发送，客户端句柄和队列独立于服务器监控项身份。
    /// </summary>
    private static MonitoringParameters Parameters(UaNodeId function, DateTime start) => new()
    {
        ClientHandle = 77,
        QueueSize = 4,
        DiscardOldest = true,
        SamplingInterval = 1000,
        Filter = UaMessageEncoding.EncodeExtension(new AggregateFilter
        {
            AggregateType = function,
            StartTime = start,
            ProcessingInterval = 2000,
            AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
        })
    };

    /// <summary>
    /// 所有请求监控同一真实Value属性，错误只由过滤器造成。
    /// </summary>
    private static MonitoredItemCreateRequest Item(MonitoringParameters parameters) => new()
    {
        ItemToMonitor = new ReadValueId { NodeId = SignalId, AttributeId = UaAttributeIds.Value },
        MonitoringMode = MonitoringMode.Reporting,
        RequestedParameters = parameters
    };

    /// <summary>
    /// 单调推进后发布带准确来源时标的实际业务值，再驱动同一服务器调度入口。
    /// </summary>
    private static void Advance(UaServer server, HandshakeClock clock, UaNode node, int value)
    {
        clock.Advance(TimeSpan.FromSeconds(1));
        node.UpdateValue(new UaDataValue(UaVariant.FromInt32(value), SourceTimestamp: clock.GetUtcNow().UtcDateTime));
        server.Subscriptions.ProcessDueWork();
    }

    /// <summary>
    /// 同时核对扩展正文、句柄、精确类型、品质和双时标，空保活不能冒充通过。
    /// </summary>
    private static void Check(PublishResponse response, double expected, DateTime source, DateTime server, UaBuiltInType type)
    {
        Assert.That(response.NotificationMessage.NotificationData, Has.Length.EqualTo(1));
        var body = UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData![0]);
        Assert.That(body, Is.TypeOf<DataChangeNotification>());
        var notification = ((DataChangeNotification)body!).MonitoredItems!.Single();
        Assert.That(notification.ClientHandle, Is.EqualTo(77));
        Assert.That(notification.Value.Value!.Value.Type, Is.EqualTo(type));
        Assert.That(type == UaBuiltInType.Double ? notification.Value.Value.Value.GetDouble() : notification.Value.Value.Value.GetInt32(), Is.EqualTo(expected));
        Assert.That(notification.Value.StatusCode, Is.EqualTo(UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated));
        Assert.That(notification.Value.SourceTimestamp, Is.EqualTo(source));
        Assert.That(notification.Value.ServerTimestamp, Is.EqualTo(server));
    }
}
