using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>
/// 使用同一公开 Client 建立监控项并消费可恢复通知流，样例结束显式删除自有订阅。
/// </summary>
internal static class SampleSubscriptions
{
    /// <summary>
    /// 验证初始通知与一次真实写入后的通知；流自身处理确认、保活和重传，不另建轮询任务。
    /// </summary>
    internal static async Task VerifyAsync(UaClient client, double initial, CancellationToken cancellationToken)
    {
        var created = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }, cancellationToken);
        try
        {
            var monitored = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
            {
                SubscriptionId = created.SubscriptionId,
                TimestampsToReturn = TimestampsToReturn.Both,
                ItemsToCreate = new[]
                {
                    new MonitoredItemCreateRequest
                    {
                        ItemToMonitor = new ReadValueId { NodeId = SampleModel.SetpointId, AttributeId = UaAttributeIds.Value },
                        MonitoringMode = MonitoringMode.Reporting,
                        RequestedParameters = new MonitoringParameters
                        {
                            ClientHandle = 1, SamplingInterval = 10, QueueSize = 8, DiscardOldest = true
                        }
                    }
                }
            }, cancellationToken);
            if (monitored.Results!.Single().StatusCode != UaStatusCodes.Good)
                throw new UaException(monitored.Results!.Single().StatusCode, "The sample monitored item was rejected.");
            var notifications = new UaPublishStream(client);
            notifications.Track(created.SubscriptionId);
            await using var reader = notifications.ReadAllAsync(cancellationToken).GetAsyncEnumerator();
            if (!await reader.MoveNextAsync() || Value(reader.Current, created.SubscriptionId) != initial)
                throw new InvalidOperationException("The initial subscription value is incorrect.");
            var firstSequence = reader.Current.Message.SequenceNumber;
            var written = await client.WriteAsync(new WriteRequest
            {
                NodesToWrite = new[]
                {
                    new WriteValue { NodeId = SampleModel.SetpointId, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromDouble(initial + 1)) }
                }
            }, cancellationToken);
            if (written.Results!.Single() != UaStatusCodes.Good)
                throw new UaException(written.Results!.Single(), "The sample subscription update was rejected.");
            if (!await reader.MoveNextAsync() || Value(reader.Current, created.SubscriptionId) != initial + 1
                || reader.Current.Message.SequenceNumber != firstSequence + 1)
                throw new InvalidOperationException("The changed subscription value or sequence is incorrect.");
            Console.WriteLine($"PASS: subscription Setpoint {initial} -> {initial + 1}; ordered notifications and deferred acknowledgement.");
        }
        finally
        {
            var deleted = await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest
            {
                SubscriptionIds = new[] { created.SubscriptionId }
            }, CancellationToken.None);
            if (deleted.Results!.Single() != UaStatusCodes.Good)
                throw new UaException(deleted.Results!.Single(), "The sample subscription could not be deleted.");
        }
    }

    /// <summary>
    /// 逐项检查实际订阅、扩展通知、业务句柄、品质和 Double 类型，连接成功或空保活均不能算作业务成功。
    /// </summary>
    private static double Value(UaPublishedNotification notification, uint subscriptionId)
    {
        if (notification.SubscriptionId != subscriptionId || notification.Message.NotificationData is not { Length: 1 } data
            || UaMessageEncoding.DecodeExtension(data[0]) is not DataChangeNotification { MonitoredItems.Length: 1 } change)
            throw new InvalidOperationException("The subscription did not return the expected data change notification.");
        var item = change.MonitoredItems[0];
        if (item.ClientHandle != 1 || item.Value.StatusCode != UaStatusCodes.Good || item.Value.Value is not { Type: UaBuiltInType.Double, IsArray: false } value)
            throw new InvalidOperationException("The sample notification has an invalid handle, status or value type.");
        return value.GetDouble();
    }
}
