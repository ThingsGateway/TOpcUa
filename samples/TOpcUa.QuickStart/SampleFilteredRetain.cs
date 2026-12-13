using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>两个独立TCP客户端使用不同严重度过滤，验证专属退出、共享原事件和缓存重新进入。</summary>
internal static class SampleFilteredRetain
{
    /// <summary>每个客户端只有一个事件项，固定句柄用于各自独立的条件缓存。</summary>
    private const uint ClientHandle = 21;

    /// <summary>通过公开服务和真实事件正文完成两轮匹配/退出，任何字段、数量或缓存错误都立即失败。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:topcua:filtered-retain-sample");
        var condition = server.Conditions.Create(new UaConditionOptions
        { NodeId = new("filtered-temperature-alarm", 1), Name = "FilteredTemperatureAlarm", SupportsFilteredRetain = true });
        await server.StartAsync(endpoint, cancellationToken);
        await using var narrow = new UaClient();
        await using var broad = new UaClient();
        var narrowSubscription = await MonitorAsync(narrow, endpoint, 700, cancellationToken);
        var broadSubscription = await MonitorAsync(broad, endpoint, UaEvent.MinimumSeverity, cancellationToken);
        var narrowCache = new UaConditionCache();
        var broadCache = new UaConditionCache();
        var capability = await narrow.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ConditionTypeSupportsFilteredRetain, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        if (capability.Results is not { Length: 1 } || capability.Results[0].StatusCode != UaStatusCodes.Good
            || capability.Results[0].Value is not { } supported || !supported.GetBoolean())
            throw new InvalidOperationException("The server did not expose the standard filtered retain capability.");
        for (var cycle = 0; cycle < 2; cycle++)
        {
            var inside = condition.SetActive(true, severity: (ushort)(800 + cycle));
            await ReceiveAsync(narrow, narrowSubscription, narrowCache, inside.EventId, true, cancellationToken);
            await ReceiveAsync(broad, broadSubscription, broadCache, inside.EventId, true, cancellationToken);
            var outside = condition.SetActive(true, severity: (ushort)(600 - cycle));
            await ReceiveAsync(narrow, narrowSubscription, narrowCache, outside.EventId, false, cancellationToken);
            await ReceiveAsync(broad, broadSubscription, broadCache, outside.EventId, true, cancellationToken);
            if (narrowCache.GetSnapshot(narrowSubscription, ClientHandle).Length != 0
                || broadCache.GetSnapshot(broadSubscription, ClientHandle).Length != 1 || !condition.Current.Retain)
                throw new InvalidOperationException("The client-specific clear modified another client or the server condition.");
            var farther = condition.SetActive(true, severity: (ushort)(500 - cycle));
            await ReceiveAsync(broad, broadSubscription, broadCache, farther.EventId, true, cancellationToken);
            var keepAlive = await narrow.PublishAsync(new PublishRequest(), cancellationToken);
            if (keepAlive.NotificationMessage.NotificationData is { Length: > 0 })
                throw new InvalidOperationException("The filtered condition produced more than one trailing clear.");
        }
        Console.WriteLine("PASS: two TCP sessions, standard capability, client-specific retain, original EventId, isolated caches, one trailing clear and reentry.");
    }

    /// <summary>正式过滤计划保留源生成选择布局，宽窄客户端仅在where的严重度下界不同。</summary>
    private static async Task<uint> MonitorAsync(UaClient client, string endpoint, ushort minimum, CancellationToken cancellationToken)
    {
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 1,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }, cancellationToken);
        var filter = UaConditionCache.CreateFilter();
        filter.WhereClause = new ContentFilter
        {
            Elements = new[] { new ContentFilterElement
        {
            FilterOperator = FilterOperator.GreaterThanOrEqual, FilterOperands = new[]
            {
                UaMessageEncoding.EncodeExtension(new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value,
                    BrowsePath = new[] { new UaQualifiedName(0, "Severity") } }),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(minimum) })
            }
        } }
        };
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters { ClientHandle = ClientHandle,
                    QueueSize = 16, DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(filter) }
            } }
        }, cancellationToken);
        if (created.Results is not { Length: 1 } || created.Results[0].StatusCode != UaStatusCodes.Good)
            throw new InvalidOperationException("The filtered condition event item could not be created.");
        return subscription.SubscriptionId;
    }

    /// <summary>跳过合法空保活，实际事件必须恰好一条且保留服务器EventId；缓存只消费真实网络结果。</summary>
    private static async Task ReceiveAsync(UaClient client, uint subscription, UaConditionCache cache, ReadOnlyMemory<byte> eventId,
        bool retain, CancellationToken cancellationToken)
    {
        PublishResponse response;
        do { response = await client.PublishAsync(new PublishRequest(), cancellationToken); }
        while (response.NotificationMessage.NotificationData is not { Length: > 0 });
        if (response.SubscriptionId != subscription || response.NotificationMessage.NotificationData.Length != 1
            || UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData[0]) is not EventNotificationList { Events.Length: 1 } events)
            throw new InvalidOperationException("The filtered condition notification shape is invalid.");
        var value = events.Events.Single();
        var decoded = UaConditionEvent.Decode(value);
        if (value.ClientHandle != ClientHandle || decoded.Retain != retain || !decoded.EventId.Span.SequenceEqual(eventId.Span))
            throw new InvalidOperationException("The client-specific condition retain or event identity is incorrect.");
        cache.Apply(subscription, value);
    }
}
