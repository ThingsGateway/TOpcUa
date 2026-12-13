using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>
/// 展示独立宿主导出恢复输入、真实断线后重建通道、重传原通知及显式关闭会话。
/// </summary>
internal static class SampleSessionRecovery
{
    /// <summary>
    /// 回环示例显式使用 None，认证 Token、订阅和通知序号必须跨两次连接迁移保持一致。
    /// </summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer(SampleModel.ApplicationUri);
        SampleModel.Install(server);
        await server.StartAsync(endpoint, cancellationToken);
        await using var first = new UaClient();
        await first.ConnectAsync(endpoint, cancellationToken);
        await first.OpenSessionAsync(cancellationToken);
        var token = first.AuthenticationToken;
        var subscription = await first.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 1000,
            RequestedMaxKeepAliveCount = 10,
            PublishingEnabled = true
        }, cancellationToken);
        var item = await first.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = SampleModel.SetpointId, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = 1, SamplingInterval = 0, QueueSize = 4, DiscardOldest = true }
            } }
        }, cancellationToken);
        if (item.Results?.Single().StatusCode != UaStatusCodes.Good)
            throw new InvalidOperationException("The recovery sample could not monitor Setpoint.");
        var initial = await first.PublishAsync(new PublishRequest(), cancellationToken);
        using var recovery = first.CaptureSessionRecovery();
        await first.DisposeAsync();
        await using var second = new UaClient();
        await second.ConnectAsync(endpoint, cancellationToken);
        await second.RecoverSessionAsync(recovery, cancellationToken);
        if (second.AuthenticationToken != token)
            throw new InvalidOperationException("Recovery created a different logical session.");
        var replay = await second.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            RetransmitSequenceNumber = initial.NotificationMessage.SequenceNumber
        }, cancellationToken);
        if (replay.NotificationMessage.SequenceNumber != initial.NotificationMessage.SequenceNumber
            || !replay.NotificationMessage.NotificationData!.Single().Body!.AsSpan()
                .SequenceEqual(initial.NotificationMessage.NotificationData!.Single().Body))
            throw new InvalidOperationException("Recovery did not preserve the original notification.");
        var written = await second.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
        {
            NodeId = SampleModel.SetpointId, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromDouble(45.5))
        } }
        }, cancellationToken);
        if (written.Results?.Single() != UaStatusCodes.Good)
            throw new InvalidOperationException("The recovered session could not write Setpoint.");
        await using var third = await second.ReconnectAsync(cancellationToken);
        var read = await third.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
        {
            NodeId = SampleModel.SetpointId, AttributeId = UaAttributeIds.Value
        } }
        }, cancellationToken);
        var value = read.Results?.Single();
        if (third.AuthenticationToken != token || value?.StatusCode != UaStatusCodes.Good
            || value.Value.Value?.Type != UaBuiltInType.Double || value.Value.Value.Value.GetDouble() != 45.5)
            throw new InvalidOperationException("The second recovery did not preserve Setpoint and the original session.");
        await third.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, cancellationToken);
        Console.WriteLine("PASS: disconnected recovery kept the session, subscription and exact replay; a second channel recovered Setpoint 45.5.");
    }
}
