using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>宿主一次导入权威状态，客户端沿标准事件、确认及刷新接口读取同一条件。</summary>
internal static class SampleConditionImport
{
    /// <summary>业务确认回调只保存宿主待处理状态，离开SDK审批后再导入，避免同一条件重入写入。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:topcua:condition-import");
        UaConditionUpdate? pending = null;
        var received = DateTime.UtcNow;
        var state = new UaConditionUpdate
        {
            Active = true,
            Acked = false,
            Retain = true,
            Time = received.AddSeconds(-2),
            ReceiveTime = received,
            SourceName = "Pump A",
            Message = new UaLocalizedText("Pressure exceeds the operating limit."),
            Comment = new UaLocalizedText("Detected by the host."),
            Severity = 800,
            Quality = UaStatusCodes.Good
        };
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new UaNodeId("pump-alarm", 1),
            Name = "PumpAlarm",
            OperationHandler = (operation, _) =>
            {
                if (operation.StandardMethodId == UaNodeIds.AcknowledgeableConditionTypeAcknowledge)
                    pending = state with
                    {
                        Acked = true,
                        Time = DateTime.UtcNow,
                        ReceiveTime = DateTime.UtcNow,
                        Comment = new UaLocalizedText("Confirmed by the host.")
                    };
                return UaStatusCodes.Good;
            }
        });
        var imported = condition.ImportState(state, cancellationToken: cancellationToken);
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        { RequestedPublishingInterval = 20, RequestedLifetimeCount = 300, RequestedMaxKeepAliveCount = 10, PublishingEnabled = true }, cancellationToken);
        var filter = UaConditionCache.CreateFilter();
        var eventTypeColumn = Array.FindIndex(filter.SelectClauses!, static clause => clause.BrowsePath is { Length: 1 }
            && clause.BrowsePath[0].Name == "EventType");
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = 1, QueueSize = 16, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(filter) }
            } }
        }, cancellationToken);
        if (created.Results is not { Length: 1 } || created.Results[0].StatusCode != UaStatusCodes.Good)
            throw new InvalidOperationException("The condition event item was not created.");
        var methods = new UaConditionClient(client);
        await methods.ConditionRefreshAsync(subscription.SubscriptionId, cancellationToken);
        var cache = new UaConditionCache();
        await ReadThroughRefreshAsync(client, subscription.SubscriptionId, eventTypeColumn, cache, cancellationToken);
        var snapshot = cache.GetSnapshot(subscription.SubscriptionId, 1).Single();
        if (!snapshot.EventId.Span.SequenceEqual(imported.EventId.Span) || snapshot.Time != state.Time
            || snapshot.ReceiveTime != state.ReceiveTime || snapshot.Comment != state.Comment || snapshot.Acked != false)
            throw new InvalidOperationException("The refreshed condition does not match the host snapshot.");
        await methods.AcknowledgeAsync(condition.NodeId, snapshot.EventId, new UaLocalizedText("Operator approval."), cancellationToken);
        if (pending == null) throw new InvalidOperationException("The host did not receive the acknowledgement.");
        state = pending;
        condition.ImportState(state, cancellationToken: cancellationToken);
        await methods.ConditionRefreshAsync(subscription.SubscriptionId, cancellationToken);
        await ReadThroughRefreshAsync(client, subscription.SubscriptionId, eventTypeColumn, cache, cancellationToken);
        snapshot = cache.GetSnapshot(subscription.SubscriptionId, 1).Single();
        if (snapshot.Acked != true || snapshot.Comment != state.Comment)
            throw new InvalidOperationException("The host confirmation was not imported.");
        condition.ImportState(state with { Active = false, Retain = false, Time = DateTime.UtcNow, ReceiveTime = DateTime.UtcNow },
            cancellationToken: cancellationToken);
        await methods.ConditionRefreshAsync(subscription.SubscriptionId, cancellationToken);
        await ReadThroughRefreshAsync(client, subscription.SubscriptionId, eventTypeColumn, cache, cancellationToken);
        if (cache.GetSnapshot(subscription.SubscriptionId, 1).Length != 0)
            throw new InvalidOperationException("The completed condition remains retained.");
        Console.WriteLine("PASS: host condition import, business timestamps, standard refresh, acknowledgement and completion.");
    }

    /// <summary>使用调用方已有Publish通道消费完整刷新标记及事件，结束标记后才读取缓存快照。</summary>
    private static async Task ReadThroughRefreshAsync(UaClient client, uint subscription, int eventTypeColumn, UaConditionCache cache, CancellationToken cancellationToken)
    {
        while (true)
        {
            var response = await client.PublishAsync(new PublishRequest(), cancellationToken);
            var complete = false;
            foreach (var extension in response.NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>())
                if (UaMessageEncoding.DecodeExtension(extension) is EventNotificationList events)
                    foreach (var value in events.Events ?? Array.Empty<EventFieldList>())
                    {
                        cache.Apply(subscription, value);
                        if (value.EventFields![eventTypeColumn].Value is UaNodeId type && type == UaNodeIds.RefreshEndEventType)
                            complete = true;
                    }
            if (complete) return;
        }
    }
}
