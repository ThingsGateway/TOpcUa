using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>真实TCP条件样例，通过源生成方法及事件布局完成刷新、确认、复核和删除清除。</summary>
internal static class SampleConditions
{
    /// <summary>完整使用独立公开API，所有网络等待共用调用方期限，业务不符直接失败退出。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:topcua:condition-sample");
        var permitSuppression = false;
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("temperature-alarm", 1),
            Name = "TemperatureAlarm",
            EventType = UaNodeIds.ExclusiveLevelAlarmType,
            RequiresConfirmation = true,
            ReAlarmTime = TimeSpan.FromMinutes(1),
            OperationHandler = (operation, _) => operation.StandardMethodId == UaNodeIds.AlarmConditionTypeSuppress && !permitSuppression
                ? UaStatusCodes.BadInvalidState : UaStatusCodes.Good,
            Limits = new UaAlarmLimits { High = 80, HighHigh = 100 },
            Severity = 700
        });
        var active = condition.Evaluate(90, message: new UaLocalizedText("Temperature exceeds the high limit."));
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }, cancellationToken);
        const uint clientHandle = 17;
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters { ClientHandle = clientHandle,
                    QueueSize = 32, DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(UaConditionCache.CreateFilter()) }
            } }
        }, cancellationToken);
        if (created.Results is not { Length: 1 } || created.Results[0].StatusCode != UaStatusCodes.Good)
            throw new InvalidOperationException("The condition event item could not be created.");
        var methods = new UaConditionClient(client);
        var cache = new UaConditionCache();
        var stream = new UaPublishStream(client);
        stream.Track(subscription.SubscriptionId);
        await methods.ConditionRefresh2Async(subscription.SubscriptionId, created.Results[0].MonitoredItemId, cancellationToken);
        await using var notifications = stream.ReadAllAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (cache.RequiresRefresh(subscription.SubscriptionId, clientHandle))
            await ReceiveAsync(notifications, cache);
        var received = cache.GetSnapshot(subscription.SubscriptionId, clientHandle).Single();
        if (received.ConditionId != condition.NodeId || received.Acked != false || received.Active != true
            || !received.EventId.Span.SequenceEqual(active.EventId.Span)) throw new InvalidOperationException("The refreshed condition fields are incorrect.");
        condition.Evaluate(70);
        await methods.AcknowledgeAsync(received.ConditionId, received.EventId, new UaLocalizedText("Operator acknowledged."), cancellationToken);
        await methods.ConfirmAsync(received.ConditionId, received.EventId, new UaLocalizedText("Operator confirmed."), cancellationToken);
        while (cache.GetSnapshot(subscription.SubscriptionId, clientHandle).Length != 0)
            await ReceiveAsync(notifications, cache);
        var next = condition.Evaluate(110);
        while (!cache.GetSnapshot(subscription.SubscriptionId, clientHandle).Any(value => value.EventId.Span.SequenceEqual(next.EventId.Span)))
            await ReceiveAsync(notifications, cache);
        await methods.SilenceAsync(condition.NodeId, cancellationToken);
        var reminder = condition.ProcessReAlarm();
        while (!cache.GetSnapshot(subscription.SubscriptionId, clientHandle).Any(value => value.EventId.Span.SequenceEqual(reminder.EventId.Span)))
            await ReceiveAsync(notifications, cache);
        var reminded = cache.GetSnapshot(subscription.SubscriptionId, clientHandle).Single();
        if (reminded.Acked != false || reminded.Active != true || condition.ReAlarmRepeatCount != 1 || !condition.IsReAlarmEnabled)
            throw new InvalidOperationException("The explicit host reminder did not preserve the condition state.");
        await methods.AcknowledgeAsync(reminded.ConditionId, reminded.EventId, new UaLocalizedText("Operator acknowledged the reminder."), cancellationToken);
        await methods.ConfirmAsync(reminded.ConditionId, reminded.EventId, new UaLocalizedText("Operator confirmed the reminder."), cancellationToken);
        condition.ResetReAlarmRepeatCount();
        if (condition.ReAlarmRepeatCount != 0) throw new InvalidOperationException("The host reminder count could not be reset.");
        var beforeVeto = condition.Current;
        try
        {
            await methods.SuppressAsync(condition.NodeId, cancellationToken);
            throw new InvalidOperationException("The host veto was not enforced.");
        }
        catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadInvalidState) { }
        if (!condition.Current.EventId.Span.SequenceEqual(beforeVeto.EventId.Span))
            throw new InvalidOperationException("The rejected control operation changed the event identity.");
        permitSuppression = true;
        await methods.SuppressAsync(condition.NodeId, cancellationToken);
        if (!condition.Current.Suppressed) throw new InvalidOperationException("The approved control operation was not committed.");
        await methods.UnsuppressAsync(condition.NodeId, cancellationToken);
        await methods.TimedShelveAsync(condition.ShelvingStateId, 1000, cancellationToken);
        var statePath = new BrowsePath
        {
            StartingNode = condition.NodeId,
            RelativePath = new RelativePath
            {
                Elements = new[]
        {
            new RelativePathElement { ReferenceTypeId = UaNodeIds.HasComponent, IncludeSubtypes = true, TargetName = new UaQualifiedName(0, "ShelvingState") },
            new RelativePathElement { ReferenceTypeId = UaNodeIds.HasComponent, IncludeSubtypes = true, TargetName = new UaQualifiedName(0, "LastTransition") },
            new RelativePathElement { ReferenceTypeId = UaNodeIds.HasProperty, IncludeSubtypes = true, TargetName = new UaQualifiedName(0, "Id") }
        }
            }
        };
        var resolved = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest { BrowsePaths = new[] { statePath } }, cancellationToken);
        if (resolved.Results is not { Length: 1 } || resolved.Results[0].StatusCode != UaStatusCodes.Good || resolved.Results[0].Targets is not { Length: 1 })
            throw new InvalidOperationException("The generated transition metadata could not be resolved.");
        var transition = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
        {
            NodeId = resolved.Results[0].Targets![0].TargetId.NodeId, AttributeId = UaAttributeIds.Value
        } }
        }, cancellationToken);
        if (transition.Results is not { Length: 1 } || transition.Results[0].StatusCode != UaStatusCodes.Good
            || transition.Results[0].Value?.Value is not UaNodeId transitionId || transitionId != UaNodeIds.ShelvedStateMachineTypeUnshelvedToTimedShelved)
            throw new InvalidOperationException("The actual TCP transition metadata was incorrect.");
        await methods.UnshelveAsync(condition.ShelvingStateId, cancellationToken);
        server.Conditions.Remove(condition.NodeId);
        while (cache.GetSnapshot(subscription.SubscriptionId, clientHandle).Length != 0)
            await ReceiveAsync(notifications, cache);
        Console.WriteLine("PASS: condition refresh, generated methods, acknowledgement, confirmation, reactivation, host re-alarm, control veto, transition metadata and final removal over TCP.");
    }

    /// <summary>只有真实通知可推进业务状态，源生成流在下一次读取时按实际序号确认已消费消息。</summary>
    private static async Task ReceiveAsync(System.Collections.Generic.IAsyncEnumerator<UaPublishedNotification> notifications, UaConditionCache cache)
    {
        if (!await notifications.MoveNextAsync()) throw new InvalidOperationException("The condition notification stream ended before verification completed.");
        var notification = notifications.Current;
        foreach (var extension in notification.Message.NotificationData ?? Array.Empty<UaExtensionObject>())
            if (UaMessageEncoding.DecodeExtension(extension) is EventNotificationList events)
                foreach (var value in events.Events ?? Array.Empty<EventFieldList>()) cache.Apply(notification.SubscriptionId, value);
    }
}
