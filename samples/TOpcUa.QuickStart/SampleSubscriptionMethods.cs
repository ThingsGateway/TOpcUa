using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>
/// 真实TCP示例查询对应监控句柄并请求旧值重发，通过正常Publish及Republish验证精确结果。
/// </summary>
internal static class SampleSubscriptionMethods
{
    /// <summary>
    /// 示例业务值的独立身份，标准方法及属性继续使用源生成常量。
    /// </summary>
    private static readonly UaNodeId SourceId = new("SubscriptionValue", 1);

    /// <summary>
    /// 消费端的业务关联句柄，必须与查询目录和两次数据通知一致。
    /// </summary>
    private const uint ClientHandle = 41;

    /// <summary>
    /// 宿主和客户端都由本例拥有，任何失败均释放会话、监听及订阅，不依赖Gateway宿主。
    /// </summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:TOpcUa:SubscriptionMethods");
        server.AddressSpace.AddNode(new UaNode(SourceId, NodeClass.Variable, new UaQualifiedName(1, "SubscriptionValue"), default,
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(17), SourceTimestamp: DateTime.UtcNow)));
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 100,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }, cancellationToken);
        try
        {
            var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
            {
                SubscriptionId = subscription.SubscriptionId,
                TimestampsToReturn = TimestampsToReturn.Both,
                ItemsToCreate = new[]
                {
                    new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = SourceId, AttributeId = UaAttributeIds.Value },
                        MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters
                        { ClientHandle = ClientHandle, SamplingInterval = 20, QueueSize = 2, DiscardOldest = true } }
                }
            }, cancellationToken);
            var item = created.Results?.Single() ?? throw new InvalidOperationException("The monitor result is missing.");
            if (item.StatusCode != UaStatusCodes.Good) throw new UaException(item.StatusCode, "The sample monitor could not be created.");
            var methods = new UaSubscriptionClient(client);
            var handles = await methods.GetMonitoredItemsAsync(subscription.SubscriptionId, cancellationToken);
            if (!handles.ServerHandles.Span.SequenceEqual(new[] { item.MonitoredItemId }) || !handles.ClientHandles.Span.SequenceEqual(new[] { ClientHandle }))
                throw new InvalidOperationException("The standard method returned different monitored item handles.");
            var initial = await client.PublishAsync(new PublishRequest(), cancellationToken);
            CheckValue(initial);
            await methods.ResendDataAsync(subscription.SubscriptionId, cancellationToken);
            var resent = await client.PublishAsync(new PublishRequest(), cancellationToken);
            CheckValue(resent);
            if (resent.NotificationMessage.SequenceNumber != initial.NotificationMessage.SequenceNumber + 1 || resent.MoreNotifications
                || !resent.NotificationMessage.NotificationData!.Single().Body!.AsSpan().SequenceEqual(initial.NotificationMessage.NotificationData!.Single().Body))
                throw new InvalidOperationException("The resent value or notification sequence differs from the expected contract.");
            var replay = await client.RepublishAsync(new RepublishRequest
            {
                SubscriptionId = subscription.SubscriptionId,
                RetransmitSequenceNumber = resent.NotificationMessage.SequenceNumber
            }, cancellationToken);
            if (!replay.NotificationMessage.NotificationData!.Single().Body!.AsSpan().SequenceEqual(resent.NotificationMessage.NotificationData!.Single().Body))
                throw new InvalidOperationException("The resent notification could not be republished exactly.");
            Console.WriteLine("PASS: GetMonitoredItems paired exact handles; ResendData delivered the unchanged value with a new replayable sequence.");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var removed = await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest
            { SubscriptionIds = new[] { subscription.SubscriptionId } }, cleanup.Token);
            if (removed.Results?.Single() != UaStatusCodes.Good)
                throw new InvalidOperationException("The sample subscription could not be deleted.");
        }
    }

    /// <summary>
    /// 同时验证通知类别、唯一句柄及实际值，保活不能计为数据重发成功。
    /// </summary>
    private static void CheckValue(PublishResponse response)
    {
        if (response.ResponseHeader.ServiceResult != UaStatusCodes.Good || response.NotificationMessage.NotificationData is not { Length: 1 }
            || UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData[0]) is not DataChangeNotification data
            || data.MonitoredItems is not { Length: 1 } items || items[0].ClientHandle != ClientHandle
            || items[0].Value.StatusCode != UaStatusCodes.Good || items[0].Value.Value?.GetInt32() != 17)
            throw new InvalidOperationException("The sample publish did not contain the exact monitored value.");
    }
}
