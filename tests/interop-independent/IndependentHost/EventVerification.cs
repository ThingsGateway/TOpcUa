using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.InteropIndependent;

/// <summary>新Client对官方Server验证事件筛选、选择字段、筛选修改、重传正文和确认。</summary>
internal static class EventVerification
{
    /// <summary>监控项始终沿用同一业务句柄，不以新建监控项替代筛选修改。</summary>
    private const uint ClientHandle = 41;
    /// <summary>事件方法返回十六字节身份，用来关联独立Publish而非只等待任意事件。</summary>
    private const int EventIdLength = 16;
    /// <summary>首轮筛选的严重度下界。</summary>
    private const ushort InitialThreshold = 700;
    /// <summary>修改筛选后采用更高下界，旧筛选允许的事件必须被排除。</summary>
    private const ushort ModifiedThreshold = 900;

    /// <summary>仅使用标准服务和当前真实命名空间，所有事件均由远端方法实际报告。</summary>
    internal static async Task VerifyAsync(UaClient client, ushort namespaceIndex, CancellationToken cancellationToken)
    {
        var source = new UaNodeId("EventSource", namespaceIndex);
        var method = new UaNodeId("RaiseEvent", namespaceIndex);
        var created = await client.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 2,
            RequestedLifetimeCount = 1000,
            PublishingEnabled = true
        }, cancellationToken);
        RequireGood(created.ResponseHeader.ServiceResult);
        var id = created.SubscriptionId;
        if (id == 0) throw new InvalidOperationException("The official event subscription has an invalid identity.");
        var monitored = await client.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = id,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId {
                NodeId = source, AttributeId = UaAttributeIds.EventNotifier }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = ClientHandle, QueueSize = 8, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(Filter(InitialThreshold)) } } }
        }, cancellationToken);
        RequireGood(monitored.ResponseHeader.ServiceResult);
        if (monitored.Results is not { Length: 1 } || monitored.Results[0].StatusCode != UaStatusCodes.Good || monitored.Results[0].MonitoredItemId == 0)
            throw new InvalidOperationException("The official event monitor was not created exactly.");
        var firstId = await RaiseAsync(client, source, method, 750, cancellationToken);
        var first = await NextAsync(client, id, source, firstId, 750, cancellationToken);
        await ReplayAsync(client, id, first, cancellationToken);
        await RaiseAsync(client, source, method, 500, cancellationToken);
        var secondId = await RaiseAsync(client, source, method, 800, cancellationToken);
        var second = await NextAsync(client, id, source, secondId, 800, cancellationToken);
        if (second.SequenceNumber != first.SequenceNumber + 1)
            throw new InvalidOperationException("The official event subscription did not preserve its notification order.");
        var modified = await client.ModifyMonitoredItemsAsync(new()
        {
            SubscriptionId = id,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToModify = new[] { new MonitoredItemModifyRequest { MonitoredItemId = monitored.Results[0].MonitoredItemId,
                RequestedParameters = new MonitoringParameters { ClientHandle = ClientHandle, QueueSize = 8, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(Filter(ModifiedThreshold)) } } }
        }, cancellationToken);
        RequireGood(modified.ResponseHeader.ServiceResult);
        if (modified.Results is not { Length: 1 } || modified.Results[0].StatusCode != UaStatusCodes.Good)
            throw new InvalidOperationException("The official event filter was not modified successfully.");
        await RaiseAsync(client, source, method, 800, cancellationToken);
        var thirdId = await RaiseAsync(client, source, method, 950, cancellationToken);
        var third = await NextAsync(client, id, source, thirdId, 950, cancellationToken);
        if (third.SequenceNumber != second.SequenceNumber + 1)
            throw new InvalidOperationException("The official modified event monitor restarted its notification order.");
        var acknowledged = await client.PublishAsync(new()
        {
            SubscriptionAcknowledgements = new[] {
            new SubscriptionAcknowledgement { SubscriptionId = id, SequenceNumber = first.SequenceNumber } }
        }, cancellationToken);
        RequireGood(acknowledged.ResponseHeader.ServiceResult);
        if (acknowledged.SubscriptionId != id || acknowledged.Results is not { Length: 1 } || acknowledged.Results[0] != UaStatusCodes.Good)
            throw new InvalidOperationException("The official event subscription did not acknowledge its original message.");
        await RequireAcknowledgedAsync(client, id, first.SequenceNumber, cancellationToken);
        await ReplayAsync(client, id, second, cancellationToken);
        await ReplayAsync(client, id, third, cancellationToken);
        var deleted = await client.DeleteSubscriptionsAsync(new() { SubscriptionIds = new[] { id } }, cancellationToken);
        RequireGood(deleted.ResponseHeader.ServiceResult);
        if (deleted.Results is not { Length: 1 } || deleted.Results[0] != UaStatusCodes.Good)
            throw new InvalidOperationException("The official event subscription was not deleted exactly.");
        Console.WriteLine("EventServiceVerification: independent client; selection, filtering, filter modification, event identities, replay and acknowledgement passed.");
    }

    /// <summary>选择字段保留标准顺序，WhereClause由标准结构扩展对象编码。</summary>
    private static EventFilter Filter(ushort threshold) => new()
    {
        SelectClauses = new[] { Field("EventId"), Field("EventType"), Field("SourceNode"), Field("Time"), Field("Message"), Field("Severity") },
        WhereClause = new ContentFilter
        {
            Elements = new[] { new ContentFilterElement {
            FilterOperator = FilterOperator.GreaterThanOrEqual, FilterOperands = new[] {
                UaMessageEncoding.EncodeExtension(Field("Severity")),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(threshold) }) } } }
        }
    };

    /// <summary>所有字段均解析标准BaseEventType的Value属性，不使用厂商固定数字编号。</summary>
    private static SimpleAttributeOperand Field(string name) => new()
    {
        TypeDefinitionId = UaNodeIds.BaseEventType,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = new[] { new UaQualifiedName(0, name) }
    };

    /// <summary>通过真实Call产生远端随机EventId，后继通知必须逐字节匹配。</summary>
    private static async Task<byte[]> RaiseAsync(UaClient client, UaNodeId source, UaNodeId method, ushort severity, CancellationToken cancellationToken)
    {
        var response = await client.CallAsync(new()
        {
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = source, MethodId = method,
            InputArguments = new[] { UaVariant.FromUInt16(severity) } } }
        }, cancellationToken);
        RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good
            || response.Results[0].OutputArguments is not { Length: 1 } outputs || outputs[0] is not
            {
                Type: UaBuiltInType.ByteString, IsArray: false, Value: byte[] id
            } || id.Length != EventIdLength)
            throw new InvalidOperationException("The official event method did not return the expected identity.");
        return id;
    }

    /// <summary>合法保活有界跳过；通知必须保持准确句柄、字段类型、EventId、源、时间、消息和严重度。</summary>
    private static async Task<NotificationMessage> NextAsync(UaClient client, uint id, UaNodeId source, byte[] eventId,
        ushort severity, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var response = await client.PublishAsync(new(), cancellationToken);
            RequireGood(response.ResponseHeader.ServiceResult);
            var message = response.NotificationMessage;
            if (response.SubscriptionId != id || message.SequenceNumber == 0 || message.PublishTime == default)
                throw new InvalidOperationException("The official event notification metadata is invalid.");
            if (message.NotificationData is not { Length: > 0 }) continue;
            if (message.NotificationData.Length != 1 || UaMessageEncoding.DecodeExtension(message.NotificationData[0]) is not EventNotificationList
                {
                    Events.Length: 1
                } events || events.Events[0].ClientHandle != ClientHandle || events.Events[0].EventFields is not { Length: 6 } fields
                || fields[0] is not { Type: UaBuiltInType.ByteString, IsArray: false, Value: byte[] actualId } || !actualId.AsSpan().SequenceEqual(eventId)
                || fields[1] is not { Type: UaBuiltInType.NodeId, IsArray: false, Value: UaNodeId eventType } || eventType != UaNodeIds.BaseEventType
                || fields[2] is not { Type: UaBuiltInType.NodeId, IsArray: false, Value: UaNodeId actualSource } || actualSource != source
                || fields[3] is not { Type: UaBuiltInType.DateTime, IsArray: false, Value: DateTime time } || time == default
                || fields[4] is not { Type: UaBuiltInType.LocalizedText, IsArray: false, Value: UaLocalizedText { Text: "Interop event" } }
                || fields[5] is not { Type: UaBuiltInType.UInt16, IsArray: false } || fields[5].GetUInt16() != severity)
                throw new InvalidOperationException("The official event notification did not preserve its selected fields or filtering.");
            return message;
        }
        throw new InvalidOperationException("The official event monitor did not report the expected event.");
    }

    /// <summary>重传必须保持原始编码正文和元数据，重新报告同值事件不能替代。</summary>
    private static async Task ReplayAsync(UaClient client, uint id, NotificationMessage expected, CancellationToken cancellationToken)
    {
        var response = await client.RepublishAsync(new() { SubscriptionId = id, RetransmitSequenceNumber = expected.SequenceNumber }, cancellationToken);
        RequireGood(response.ResponseHeader.ServiceResult);
        var actual = response.NotificationMessage;
        if (actual.SequenceNumber != expected.SequenceNumber || actual.PublishTime != expected.PublishTime || actual.NotificationData is not { Length: 1 }
            || actual.NotificationData[0].EncodingId != expected.NotificationData![0].EncodingId || actual.NotificationData[0].Encoding != expected.NotificationData[0].Encoding
            || actual.NotificationData[0].Body == null || expected.NotificationData[0].Body == null
            || !actual.NotificationData[0].Body.AsSpan().SequenceEqual(expected.NotificationData[0].Body))
            throw new InvalidOperationException("The official event replay changed the cached notification.");
    }

    /// <summary>确认副作用必须准确BadMessageNotAvailable，超时、断连及任意其它错误均失败。</summary>
    private static async Task RequireAcknowledgedAsync(UaClient client, uint id, uint sequence, CancellationToken cancellationToken)
    {
        try { await client.RepublishAsync(new() { SubscriptionId = id, RetransmitSequenceNumber = sequence }, cancellationToken); }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadMessageNotAvailable) { return; }
        throw new InvalidOperationException("The official server retained an acknowledged event message.");
    }

    /// <summary>服务头只接受准确Good，拒绝不能用后继非空数组掩盖。</summary>
    private static void RequireGood(uint status)
    {
        if (status != UaStatusCodes.Good) throw new UaException(status, "The official event service did not succeed.");
    }
}
