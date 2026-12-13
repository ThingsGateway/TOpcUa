using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.Validation;

/// <summary>
/// 真实TCP示例显式归档已有数据，再从过去起点创建实时聚合，首批通知同时包含已完成历史区间。
/// </summary>
internal static class SampleAggregateInitialHistory
{
    /// <summary>
    /// 独立历史变量与其它示例的普通实时源分开管理。
    /// </summary>
    private static readonly UaNodeId SignalId = new("AggregateInitialHistoryExample", 1);
    /// <summary>
    /// 客户端句柄只标识本例监控项，不代替服务器返回的监控身份。
    /// </summary>
    private const uint ClientHandle = 101;

    /// <summary>
    /// 宿主显式开放当前读取与历史读写，归档仍由HistoryUpdate提交。
    /// </summary>
    internal static void Install(UaServer server)
    {
        server.AddressSpace.AddNode(new UaNode(SignalId, NodeClass.Variable, new UaQualifiedName(1, "AggregateInitialHistoryExample"),
            new UaLocalizedText("AggregateInitialHistoryExample"), UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(40)),
            options: new UaNodeOptions { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite }));
    }

    /// <summary>
    /// 五个准确原始时刻构成两个完成区间，独立检查5和25的均值、完整品质、双时标及自有订阅清理。
    /// </summary>
    internal static async Task VerifyAsync(UaClient client, CancellationToken cancellationToken)
    {
        var start = DateTime.UtcNow.AddSeconds(-4);
        var inserted = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[] { UaMessageEncoding.EncodeExtension(new UpdateDataDetails
        {
            NodeId = SignalId, PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = Enumerable.Range(0, 5).Select(second => new UaDataValue(UaVariant.FromInt32(second * 10), SourceTimestamp: start.AddSeconds(second))).ToArray()
        }) }
        }, cancellationToken);
        if (inserted.Results is not { Length: 1 } changes || changes[0].StatusCode != UaStatusCodes.Good
            || changes[0].OperationResults is not { Length: 5 } statuses || statuses.Any(status => status != UaStatusCodes.Good))
            throw new InvalidOperationException("Aggregate initial history source insertion failed.");
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 100,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 1000,
            PublishingEnabled = true
        }, cancellationToken);
        try
        {
            var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
            {
                SubscriptionId = subscription.SubscriptionId,
                TimestampsToReturn = TimestampsToReturn.Both,
                ItemsToCreate = new[] { new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = SignalId, AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters { ClientHandle = ClientHandle, SamplingInterval = 500, QueueSize = 4, DiscardOldest = true,
                        Filter = UaMessageEncoding.EncodeExtension(new AggregateFilter { StartTime = start, AggregateType = UaNodeIds.AggregateFunctionAverage,
                            ProcessingInterval = 2000, AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true } }) }
                } }
            }, cancellationToken);
            if (created.Results is not { Length: 1 } items || items[0].StatusCode != UaStatusCodes.Good
                || UaMessageEncoding.DecodeExtension(items[0].FilterResult) is not AggregateFilterResult revised
                || revised.RevisedStartTime != start || revised.RevisedProcessingInterval != 2000)
                throw new InvalidOperationException("Aggregate initial history filter revision failed.");
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var published = await client.PublishAsync(new PublishRequest(), cancellationToken);
                if (published.NotificationMessage.NotificationData is not { Length: > 0 } bodies) continue;
                if (UaMessageEncoding.DecodeExtension(bodies[0]) is not DataChangeNotification { MonitoredItems: { Length: >= 2 } values })
                    throw new InvalidOperationException("Aggregate initial history did not return both completed intervals.");
                for (var index = 0; index < 2; index++)
                    if (values[index].ClientHandle != ClientHandle || values[index].Value.Value is not { Type: UaBuiltInType.Double } value
                        || value.GetDouble() != (index == 0 ? 5 : 25)
                        || values[index].Value.StatusCode != (UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated)
                        || values[index].Value.SourceTimestamp != start.AddSeconds(index * 2)
                        || values[index].Value.ServerTimestamp != start.AddSeconds((index + 1) * 2))
                        throw new InvalidOperationException("Aggregate initial history changed an exact value, quality or interval timestamp.");
                return;
            }
            throw new InvalidOperationException("Aggregate initial history produced only keep-alive responses.");
        }
        finally
        {
            var removed = await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { subscription.SubscriptionId } }, cancellationToken);
            if (removed.Results is not { Length: 1 } results || results[0] != UaStatusCodes.Good)
                throw new InvalidOperationException("Aggregate initial history subscription cleanup failed.");
        }
    }
}
