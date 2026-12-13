using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.Validation;

/// <summary>
/// 用真实TCP与系统调度展示AggregateFilter、修订结果、区间通知和显式释放，无反射或专用测试状态。
/// </summary>
internal static class SampleAggregateMonitoring
{
    /// <summary>
    /// 示例源没有固定SourceTimestamp，每次采样使用实际UTC，常量值便于独立核对平均数。
    /// </summary>
    private static readonly UaNodeId SignalId = new("AggregateExampleSignal", 1);

    /// <summary>
    /// 聚合读取不依赖历史归档，宿主仍显式安装实际业务变量。
    /// </summary>
    internal static void Install(UaServer server)
    {
        server.AddressSpace.AddNode(new UaNode(SignalId, NodeClass.Variable, new UaQualifiedName(1, "AggregateExampleSignal"),
            new UaLocalizedText("AggregateExampleSignal"), UaNodeIds.Double, new UaDataValue(UaVariant.FromDouble(25))));
    }

    /// <summary>
    /// 忽略空保活直到取得完整区间，核对平均值和区间双时标后删除本例自有订阅。
    /// </summary>
    internal static async Task VerifyAsync(UaClient client, CancellationToken cancellationToken)
    {
        var start = DateTime.UtcNow;
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 100,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 100,
            PublishingEnabled = true
        }, cancellationToken);
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = SignalId, AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = 1, QueueSize = 2, DiscardOldest = true, SamplingInterval = 100,
                    Filter = UaMessageEncoding.EncodeExtension(new AggregateFilter { AggregateType = UaNodeIds.AggregateFunctionAverage,
                        StartTime = start, ProcessingInterval = 1000,
                        AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true } }) }
            } }
        }, cancellationToken);
        if (created.Results is not { Length: 1 } results || results[0].StatusCode != UaStatusCodes.Good
            || UaMessageEncoding.DecodeExtension(results[0].FilterResult) is not AggregateFilterResult revised
            || revised.RevisedProcessingInterval != 1000 || revised.RevisedStartTime != start)
            throw new InvalidOperationException("Aggregate monitoring parameter revision failed.");
        var complete = false;
        for (var attempt = 0; attempt < 4 && !complete; attempt++)
        {
            var published = await client.PublishAsync(new PublishRequest(), cancellationToken);
            if (published.NotificationMessage.NotificationData is not { Length: > 0 } bodies) continue;
            if (UaMessageEncoding.DecodeExtension(bodies[0]) is not DataChangeNotification { MonitoredItems: { Length: 1 } notifications })
                throw new InvalidOperationException("Aggregate monitoring returned an unexpected notification.");
            var item = notifications[0];
            if (item.ClientHandle != 1 || item.Value.Value?.GetDouble() != 25
                || item.Value.StatusCode != (UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated)
                || item.Value.SourceTimestamp != start || item.Value.ServerTimestamp != start.AddSeconds(1))
                throw new InvalidOperationException($"Aggregate monitoring value, quality or interval timestamps are incorrect: handle={item.ClientHandle}, "
                    + $"value={item.Value.Value?.Value}, status={item.Value.StatusCode}, source={item.Value.SourceTimestamp:O}, "
                    + $"server={item.Value.ServerTimestamp:O}, expectedStart={start:O}.");
            complete = true;
        }
        if (!complete) throw new InvalidOperationException("Aggregate monitoring did not return a completed interval.");
        var deleted = await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest
        { SubscriptionIds = new[] { subscription.SubscriptionId } }, cancellationToken);
        if (deleted.Results is not { Length: 1 } statuses || statuses[0] != UaStatusCodes.Good)
            throw new InvalidOperationException("Aggregate monitoring subscription cleanup failed.");
    }
}
