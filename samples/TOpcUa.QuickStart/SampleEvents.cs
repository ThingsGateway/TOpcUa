using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>
/// 公开事件示例通过真实 UA 方法产生事件，再从标准 EventNotificationList 验证筛选、身份及顺序。
/// </summary>
internal static class SampleEvents
{
    /// <summary>
    /// 方法、参数属性及返回事件关联句柄使用具名业务身份。
    /// </summary>
    private static readonly UaNodeId RaiseId = new("RaiseEvent", 1), InputsId = new("RaiseEvent.InputArguments", 1),
        OutputsId = new("RaiseEvent.OutputArguments", 1);
    /// <summary>
    /// 随机身份长度与通知业务句柄属于示例合同，不是标准节点编号。
    /// </summary>
    private const int EventIdLength = 16;
    /// <summary>
    /// 监控项句柄用于识别本示例的事件流。
    /// </summary>
    private const uint ClientHandle = 21;

    /// <summary>
    /// 方法回调显式校验业务严重度，服务器报告不可变事件并返回同一 EventId，客户端可独立关联。
    /// </summary>
    internal static void Install(UaServer server)
    {
        var method = new UaMethod(new[]
        {
            new Argument { Name = "Severity", DataType = UaNodeIds.UInt16, ValueRank = UaValueRanks.Scalar }
        }, new[]
        {
            new Argument { Name = "EventId", DataType = UaNodeIds.ByteString, ValueRank = UaValueRanks.Scalar }
        }, (context, token) =>
        {
            token.ThrowIfCancellationRequested();
            var severity = context.InputArguments.Span[0].GetUInt16();
            if (severity is < UaEvent.MinimumSeverity or > UaEvent.MaximumSeverity)
                return ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadInvalidArgument });
            var id = RandomNumberGenerator.GetBytes(EventIdLength);
            server.ReportEvent(new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "QuickStart",
                server.TimeProvider.GetUtcNow().UtcDateTime, new UaLocalizedText("QuickStart event"), severity, eventId: id));
            return ValueTask.FromResult(new CallMethodResult { OutputArguments = new[] { new UaVariant(UaBuiltInType.ByteString, id) } });
        });
        server.AddressSpace.AddMethod(UaNodeIds.Server, new UaNode(RaiseId, NodeClass.Method,
            new UaQualifiedName(1, "RaiseEvent"), new UaLocalizedText("RaiseEvent"), method: method), InputsId, OutputsId);
    }

    /// <summary>
    /// 订阅 Server 事件并筛选 Severity，低严重度事件不会混入两个已关联 EventId 的业务通知。
    /// </summary>
    internal static async Task VerifyAsync(UaClient client, CancellationToken token)
    {
        var subscription = (await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }, token)).SubscriptionId;
        try
        {
            var filter = new EventFilter
            {
                SelectClauses = new[] { Field("EventId"), Field("Severity"), Field("Message") },
                WhereClause = new ContentFilter
                {
                    Elements = new[]
                    {
                        new ContentFilterElement
                        {
                            FilterOperator = FilterOperator.GreaterThanOrEqual,
                            FilterOperands = new[]
                            {
                                UaMessageEncoding.EncodeExtension(Field("Severity")),
                                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(500) })
                            }
                        }
                    }
                }
            };
            var monitored = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
            {
                SubscriptionId = subscription,
                TimestampsToReturn = TimestampsToReturn.Both,
                ItemsToCreate = new[]
                {
                    new MonitoredItemCreateRequest
                    {
                        ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                        MonitoringMode = MonitoringMode.Reporting,
                        RequestedParameters = new MonitoringParameters
                        {
                            ClientHandle = ClientHandle, QueueSize = 8, DiscardOldest = true,
                            Filter = UaMessageEncoding.EncodeExtension(filter)
                        }
                    }
                }
            }, token);
            if (monitored.Results!.Single().StatusCode != UaStatusCodes.Good)
                throw new UaException(monitored.Results!.Single().StatusCode, "The sample event monitor was rejected.");
            var notifications = new UaPublishStream(client);
            notifications.Track(subscription);
            await using var reader = notifications.ReadAllAsync(token).GetAsyncEnumerator();
            var first = await RaiseAsync(client, 700, token);
            await RequireEventAsync(reader, subscription, first, 700);
            await RaiseAsync(client, 400, token);
            var second = await RaiseAsync(client, 800, token);
            await RequireEventAsync(reader, subscription, second, 800);
            Console.WriteLine("PASS: event filter Severity >= 500; matched EventIds at 700 and 800; excluded 400.");
        }
        finally
        {
            var deleted = await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { subscription } }, CancellationToken.None);
            if (deleted.Results!.Single() != UaStatusCodes.Good)
                throw new UaException(deleted.Results!.Single(), "The sample event subscription could not be deleted.");
        }
    }

    /// <summary>
    /// 客户端通过标准 Call 服务触发真实服务器事件，返回身份用于独立核对通知而不是只等待任意事件。
    /// </summary>
    private static async Task<byte[]> RaiseAsync(UaClient client, ushort severity, CancellationToken token)
    {
        var response = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[]
            {
                new CallMethodRequest { ObjectId = UaNodeIds.Server, MethodId = RaiseId, InputArguments = new[] { UaVariant.FromUInt16(severity) } }
            }
        }, token);
        var result = response.Results!.Single();
        if (result.StatusCode != UaStatusCodes.Good || result.OutputArguments is not { Length: 1 }
            || result.OutputArguments[0] is not { Type: UaBuiltInType.ByteString, IsArray: false } value || value.Value is not byte[] id || id.Length != EventIdLength)
            throw new InvalidOperationException("The sample event method returned an invalid identity.");
        return id;
    }

    /// <summary>
    /// 实际事件字段顺序、业务句柄、EventId、严重度和本地化消息都必须匹配，保活由消费流内部处理。
    /// </summary>
    private static async Task RequireEventAsync(System.Collections.Generic.IAsyncEnumerator<UaPublishedNotification> reader,
        uint subscription, byte[] id, ushort severity)
    {
        if (!await reader.MoveNextAsync() || reader.Current.SubscriptionId != subscription
            || reader.Current.Message.NotificationData is not { Length: 1 } data
            || UaMessageEncoding.DecodeExtension(data[0]) is not EventNotificationList { Events.Length: 1 } list)
            throw new InvalidOperationException("The sample did not receive the expected event notification.");
        var item = list.Events[0];
        if (item.ClientHandle != ClientHandle || item.EventFields is not { Length: 3 } fields
            || fields[0].Value is not byte[] actual || !actual.AsSpan().SequenceEqual(id)
            || fields[1].Type != UaBuiltInType.UInt16 || fields[1].GetUInt16() != severity
            || fields[2].Value is not UaLocalizedText { Text: "QuickStart event" })
            throw new InvalidOperationException("The sample event fields or identity do not match the method result.");
    }

    /// <summary>
    /// 选择子句和 WhereClause 共用完整标准限定名。
    /// </summary>
    private static SimpleAttributeOperand Field(string name) => new()
    {
        TypeDefinitionId = UaNodeIds.BaseEventType,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = new[] { new UaQualifiedName(0, name) }
    };
}
