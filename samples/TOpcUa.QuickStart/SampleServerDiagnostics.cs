using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>独立TCP示例读取真实服务器、会话和订阅诊断，验证消息计数、停采恢复及最终资源归零。</summary>
internal static class SampleServerDiagnostics
{
    /// <summary>全部线上数据通过公开Read与订阅服务取得，宿主仅通过公开诊断入口控制采集。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:example:server-diagnostics"); await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, cancellationToken); await client.OpenSessionAsync(cancellationToken);
        var original = await ReadSessionAsync(client, cancellationToken);
        if (original.SessionId.IsNull || original.SessionId == client.AuthenticationToken || original.ClientDescription.ApplicationUri != client.ApplicationUri)
            throw new InvalidOperationException("Session diagnostics did not preserve the public session and client identity.");
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 100,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 100,
            PublishingEnabled = true
        }, cancellationToken);
        var summary = (ServerDiagnosticsSummaryDataType)UaMessageEncoding.DecodeExtension((UaExtensionObject)(await ReadAsync(client, UaNodeIds.ServerDiagnosticsSummary, cancellationToken)).Value!.Value.Value!)!;
        var current = await ReadSessionAsync(client, cancellationToken);
        if (summary.CurrentSessionCount != 1 || summary.CurrentSubscriptionCount != 1 || summary.CumulatedSubscriptionCount != 1
            || current.CurrentSubscriptionsCount != 1 || current.CreateSubscriptionCount.TotalCount != 1)
            throw new InvalidOperationException("Server and session diagnostics did not observe the real subscription.");
        var monitored = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = UaNodeIds.NamespaceArray,
                AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new() { ClientHandle = 1, SamplingInterval = 20, QueueSize = 2 } } }
        }, cancellationToken);
        if (monitored.Results is not [{ StatusCode: UaStatusCodes.Good }])
            throw new InvalidOperationException("The diagnostic sample monitored item was not created.");
        var message = await client.PublishAsync(new PublishRequest(), cancellationToken);
        if (message.SubscriptionId != subscription.SubscriptionId || message.NotificationMessage.NotificationData is not { Length: > 0 })
            throw new InvalidOperationException("The diagnostic sample did not receive its first data notification.");
        var replay = await client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            RetransmitSequenceNumber = message.NotificationMessage.SequenceNumber
        }, cancellationToken);
        if (!replay.NotificationMessage.NotificationData!.Single().Body!.AsSpan().SequenceEqual(message.NotificationMessage.NotificationData.Single().Body))
            throw new InvalidOperationException("The diagnostic sample replay changed the notification body.");
        var subscriptionBefore = await ReadSubscriptionAsync(client, cancellationToken);
        if (subscriptionBefore.SessionId != original.SessionId || subscriptionBefore.SubscriptionId != subscription.SubscriptionId
            || subscriptionBefore.MonitoredItemCount != 1 || subscriptionBefore.PublishRequestCount != 1
            || subscriptionBefore.RepublishRequestCount != 1 || subscriptionBefore.RepublishMessageCount != 1
            || subscriptionBefore.DataChangeNotificationsCount != 1 || subscriptionBefore.UnacknowledgedMessageCount != 1)
            throw new InvalidOperationException("Subscription diagnostics did not match the actual notification and replay.");
        server.Diagnostics.Enabled = false;
        var disabled = await ReadAsync(client, UaNodeIds.ServerDiagnosticsSummary, cancellationToken);
        if (disabled.StatusCode != UaStatusCodes.BadNotReadable || disabled.Value != null)
            throw new InvalidOperationException("Disabled diagnostics returned readable data.");
        if ((await ReadAsync(client, UaNodeIds.SubscriptionDiagnosticsArray, cancellationToken)).StatusCode != UaStatusCodes.BadNotReadable)
            throw new InvalidOperationException("Disabled subscription diagnostics returned readable data.");
        server.Diagnostics.Enabled = true;
        var restored = await ReadSessionAsync(client, cancellationToken);
        if (restored.SessionId != original.SessionId || restored.CreateSubscriptionCount.TotalCount != current.CreateSubscriptionCount.TotalCount)
            throw new InvalidOperationException("Collection restoration reset the session identity or counters.");
        var subscriptionAfter = await ReadSubscriptionAsync(client, cancellationToken);
        if (subscriptionAfter.SubscriptionId != subscriptionBefore.SubscriptionId
            || subscriptionAfter.PublishRequestCount != subscriptionBefore.PublishRequestCount
            || subscriptionAfter.RepublishMessageCount != subscriptionBefore.RepublishMessageCount)
            throw new InvalidOperationException("Collection restoration reset the subscription identity or counters.");
        var sampling = await ReadAsync(client, UaNodeIds.SamplingIntervalDiagnosticsArray, cancellationToken);
        if (sampling.StatusCode != UaStatusCodes.Good || sampling.Value?.Value is not UaExtensionObject[] { Length: 0 })
            throw new InvalidOperationException("Sampling diagnostics did not match the reference server's uncollected array.");
        var deleted = await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { subscription.SubscriptionId } }, cancellationToken);
        if (deleted.ResponseHeader.ServiceResult != UaStatusCodes.Good || deleted.Results is not [UaStatusCodes.Good])
            throw new InvalidOperationException("The diagnostic sample subscription did not close.");
        await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, cancellationToken);
        var final = server.Diagnostics.Summary;
        if (final.CurrentSessionCount != 0 || final.CurrentSubscriptionCount != 0 || final.CumulatedSessionCount != 1 || final.CumulatedSubscriptionCount != 1)
            throw new InvalidOperationException("Diagnostic resource accounting did not return to zero.");
        Console.WriteLine("Server diagnostics roundtrip passed; live session/subscription counters, notification replay, collection restoration and resource accounting verified.");
    }

    /// <summary>标准全服务器数组按当前会话筛选，示例只创建一个订阅，正文由源生成编解码器处理。</summary>
    private static async Task<SubscriptionDiagnosticsDataType> ReadSubscriptionAsync(UaClient client, CancellationToken cancellationToken)
    {
        var value = await ReadAsync(client, UaNodeIds.SubscriptionDiagnosticsArray, cancellationToken);
        if (value.StatusCode != UaStatusCodes.Good || value.Value is not { Type: UaBuiltInType.ExtensionObject, IsArray: true } variant
            || variant.Value is not UaExtensionObject[] { Length: 1 } values)
            throw new InvalidOperationException("The current subscription diagnostic array was invalid.");
        return (SubscriptionDiagnosticsDataType)UaMessageEncoding.DecodeExtension(values.Single())!;
    }

    /// <summary>当前普通会话数组应只包含自己的完整结构，正文使用源生成ExtensionObject解码。</summary>
    private static async Task<SessionDiagnosticsDataType> ReadSessionAsync(UaClient client, CancellationToken cancellationToken)
    {
        var value = await ReadAsync(client, UaNodeIds.SessionDiagnosticsArray, cancellationToken);
        if (value.StatusCode != UaStatusCodes.Good || value.Value is not { Type: UaBuiltInType.ExtensionObject, IsArray: true } variant
            || variant.Value is not UaExtensionObject[] { Length: 1 } values)
            throw new InvalidOperationException("The current session diagnostic array was invalid.");
        return (SessionDiagnosticsDataType)UaMessageEncoding.DecodeExtension(values.Single())!;
    }

    /// <summary>线上读取保持真实服务头和逐项结果，停采品质交给调用处明确验证。</summary>
    private static async Task<UaDataValue> ReadAsync(UaClient client, UaNodeId id, CancellationToken cancellationToken)
    {
        var response = await client.ReadAsync(new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value } } }, cancellationToken);
        if (response.ResponseHeader.ServiceResult != UaStatusCodes.Good || response.Results is not { Length: 1 })
            throw new InvalidOperationException("The diagnostic Read response was invalid.");
        return response.Results[0];
    }
}
