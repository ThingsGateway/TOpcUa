using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.Validation;

/// <summary>
/// 独立注释流经标准属性归档，实时AnnotationCount复用源生成服务和普通Publish生命周期。
/// </summary>
internal static class SampleAnnotationMonitoring
{
    /// <summary>
    /// 普通值和注释流共享父变量身份，普通值始终保持整数而不存放注释正文。
    /// </summary>
    private static readonly UaNodeId SignalId = new("AnnotatedExample", 1);
    /// <summary>
    /// 标准属性使用独立业务身份，父变量由HasProperty关系定位。
    /// </summary>
    private static readonly UaNodeId AnnotationId = new("ExampleAnnotations", 1);
    /// <summary>
    /// 通知句柄属于本例，不能用它替代服务器返回的监控项标识。
    /// </summary>
    private const uint ClientHandle = 106;

    /// <summary>
    /// 父变量及标准Annotations属性分别开放历史权限，实际存储仍由服务器宿主提供。
    /// </summary>
    internal static void Install(UaServer server)
    {
        var options = new UaNodeOptions { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite };
        server.AddressSpace.AddNode(new UaNode(SignalId, NodeClass.Variable, new UaQualifiedName(1, "AnnotatedExample"), new UaLocalizedText("AnnotatedExample"),
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(40)), options: options));
        server.AddressSpace.AddNode(new UaNode(AnnotationId, NodeClass.Variable, new UaQualifiedName(0, "Annotations"), new UaLocalizedText("Annotations"),
            new UaNodeId(UaDataTypeIds.Annotation), new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, Array.Empty<UaExtensionObject>(), true)),
            valueRank: UaValueRanks.OneDimension, typeDefinition: UaNodeIds.PropertyType, options: options));
        server.AddressSpace.AddReference(SignalId, UaNodeIds.HasProperty, AnnotationId);
    }

    /// <summary>
    /// 首批区间应有3和1条注释；后继两条实时注释删除其中一条后只发布1，普通Value及重传保持独立。
    /// </summary>
    internal static async Task VerifyAsync(UaClient client, CancellationToken cancellationToken)
    {
        var start = DateTime.UtcNow.AddSeconds(-4);
        var data = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[] { UaMessageEncoding.EncodeExtension(new UpdateDataDetails
        {
            NodeId = SignalId, PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = Enumerable.Range(0, 5).Select(second => new UaDataValue(UaVariant.FromInt32(second * 10), SourceTimestamp: start.AddSeconds(second))).ToArray()
        }) }
        }, cancellationToken);
        if (data.Results is not { Length: 1 } raw || raw[0].OperationResults is not { Length: 5 } states || states.Any(state => state != UaStatusCodes.Good))
            throw new InvalidOperationException("The annotation example could not archive its ordinary data timeline.");
        await Update(client, PerformUpdateType.Insert, cancellationToken, Annotation(start, 0, 100), Annotation(start, 0, 200),
            Annotation(start, 1, 100), Annotation(start, 3, 100));
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 100,
            RequestedMaxKeepAliveCount = 2,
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
                RequestedParameters = new MonitoringParameters { ClientHandle = ClientHandle, QueueSize = 4, SamplingInterval = 100, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(new AggregateFilter { AggregateType = UaNodeIds.AggregateFunctionAnnotationCount,
                        StartTime = start, ProcessingInterval = 2000, AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true } }) }
            } }
        }, cancellationToken);
        if (created.Results is not { Length: 1 } results || results[0].StatusCode != UaStatusCodes.Good
            || UaMessageEncoding.DecodeExtension(results[0].FilterResult) is not AggregateFilterResult revised
            || revised.RevisedStartTime != start || revised.RevisedProcessingInterval != 2000)
            throw new InvalidOperationException("The AnnotationCount monitored item was not created with the requested grid.");
        var first = await NextData(client, cancellationToken);
        var values = ((DataChangeNotification)UaMessageEncoding.DecodeExtension(first.NotificationMessage.NotificationData!.Single())!).MonitoredItems!;
        if (values.Length != 2) throw new InvalidOperationException("Annotation initial history must contain exactly two completed intervals.");
        Check(values[0], 3, start, start.AddSeconds(2));
        Check(values[1], 1, start.AddSeconds(2), start.AddSeconds(4));
        await Update(client, PerformUpdateType.Insert, cancellationToken, Annotation(start, 4, 100), Annotation(start, 4, 200));
        await Update(client, PerformUpdateType.Remove, cancellationToken, Annotation(start, 4, 200));
        var next = await NextData(client, cancellationToken);
        var live = ((DataChangeNotification)UaMessageEncoding.DecodeExtension(next.NotificationMessage.NotificationData!.Single())!).MonitoredItems!;
        if (live.Length != 1) throw new InvalidOperationException("Annotation live monitoring must publish exactly one completed interval.");
        Check(live[0], 1, start.AddSeconds(4), start.AddSeconds(6));
        var repeated = await client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            RetransmitSequenceNumber = first.NotificationMessage.SequenceNumber
        }, cancellationToken);
        if (!repeated.NotificationMessage.NotificationData!.Single().Body!.AsSpan().SequenceEqual(first.NotificationMessage.NotificationData!.Single().Body))
            throw new InvalidOperationException("Annotation count republishing changed the original notification body.");
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = SignalId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        if (read.Results is not { Length: 1 } current || current[0].Value?.GetInt32() != 40)
            throw new InvalidOperationException("Annotation history changed the ordinary parent value.");
        var deleted = await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { subscription.SubscriptionId } }, cancellationToken);
        if (deleted.Results is not { Length: 1 } cleanup || cleanup[0] != UaStatusCodes.Good)
            throw new InvalidOperationException("Annotation monitoring subscription cleanup failed.");
    }

    /// <summary>
    /// 来源时刻与创建时刻独立组成注释身份，相同来源的不同创建时刻必须分别计数。
    /// </summary>
    private static UaDataValue Annotation(DateTime start, int source, int created) => new(new UaVariant(UaBuiltInType.ExtensionObject,
        UaMessageEncoding.EncodeExtension(new Annotation { AnnotationTime = start.AddSeconds(created), Message = "measurement note", UserName = "example" })),
        SourceTimestamp: start.AddSeconds(source));

    /// <summary>
    /// 增改删都通过标准Annotations属性路由，并同时核对服务结果与每个组合身份的实际结果。
    /// </summary>
    private static async Task Update(UaClient client, PerformUpdateType mode, CancellationToken cancellationToken, params UaDataValue[] values)
    {
        var response = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[]
            { UaMessageEncoding.EncodeExtension(new UpdateStructureDataDetails { NodeId = AnnotationId, PerformInsertReplace = mode, UpdateValues = values }) }
        }, cancellationToken);
        if (response.Results is not { Length: 1 } results || results[0].StatusCode != UaStatusCodes.Good
            || results[0].OperationResults is not { } states || states.Length != values.Length || states.Any(state => state != UaStatusCodes.Good))
            throw new InvalidOperationException("The annotation example did not commit every requested annotation identity.");
    }

    /// <summary>
    /// 合法保活不算作计数通知，真实发布等待受调用方预算和有限轮数共同约束。
    /// </summary>
    private static async Task<PublishResponse> NextData(UaClient client, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var response = await client.PublishAsync(new PublishRequest(), cancellationToken);
            if (response.NotificationMessage.NotificationData is { Length: > 0 }) return response;
        }
        throw new InvalidOperationException("Annotation monitoring did not publish a completed interval within its budget.");
    }

    /// <summary>
    /// 完整计数合同同时包含Int32类型、关联句柄、准确品质及区间双时标。
    /// </summary>
    private static void Check(MonitoredItemNotification notification, int expected, DateTime start, DateTime end)
    {
        var value = notification.Value;
        if (notification.ClientHandle != ClientHandle || value.Value is not { Type: UaBuiltInType.Int32 } number || number.GetInt32() != expected
            || value.StatusCode != (UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated)
            || value.SourceTimestamp != start || value.ServerTimestamp != end)
            throw new InvalidOperationException("AnnotationCount returned an incorrect count, type, quality or interval timestamp.");
    }
}
