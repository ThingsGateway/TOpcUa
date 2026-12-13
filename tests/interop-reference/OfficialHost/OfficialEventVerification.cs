using System;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.InteropReference;

/// <summary>官方Client以自己的事件模型验证新Server实际报告、筛选修改和完整通知生命周期。</summary>
internal sealed class OfficialEventVerification
{
    /// <summary>筛选修改前后沿用相同监控项业务身份。</summary>
    private const uint ClientHandle = 43;
    /// <summary>真实方法返回的随机身份长度。</summary>
    private const int EventIdLength = 16;
    /// <summary>第一个筛选的严重度下界。</summary>
    private const ushort InitialThreshold = 700;
    /// <summary>修改后的更高下界排除旧筛选允许的事件。</summary>
    private const ushort ModifiedThreshold = 900;
    /// <summary>单个服务仍受独立五秒上限约束。</summary>
    private const uint ServiceTimeoutMilliseconds = 5000;
    /// <summary>借用已经验证身份和信任的官方真实通道。</summary>
    private readonly ITransportChannel _channel;
    /// <summary>事件订阅与服务请求始终归调用方原Session。</summary>
    private readonly NodeId _token;
    /// <summary>调用方统一取消整个场景。</summary>
    private readonly CancellationToken _cancellationToken;
    /// <summary>每次请求拥有独立递增的服务句柄。</summary>
    private uint _handle;

    /// <summary>只保存必要的真实通道上下文，不加载新驱动协议类型。</summary>
    private OfficialEventVerification(ITransportChannel channel, NodeId token, CancellationToken cancellationToken)
    {
        _channel = channel; _token = token; _cancellationToken = cancellationToken;
    }

    /// <summary>标准Server事件源和真实业务方法分别由调用方提供。</summary>
    internal static Task VerifyAsync(ITransportChannel channel, NodeId token, NodeId methodId, CancellationToken cancellationToken)
        => new OfficialEventVerification(channel, token, cancellationToken).RunAsync(methodId);

    /// <summary>每个允许事件独立关联远端EventId，过滤事件不能混入任何后继通知。</summary>
    private async Task RunAsync(NodeId methodId)
    {
        var created = await SendAsync<CreateSubscriptionResponse>(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 2,
            RequestedLifetimeCount = 1000,
            PublishingEnabled = true
        });
        var id = created.SubscriptionId;
        if (id == 0) throw new InvalidOperationException("The independent event subscription has an invalid identity.");
        var monitored = await SendAsync<CreateMonitoredItemsResponse>(new CreateMonitoredItemsRequest
        {
            SubscriptionId = id,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest {
                ItemToMonitor = new ReadValueId { NodeId = ObjectIds.Server, AttributeId = Attributes.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = Parameters(InitialThreshold) } }
        });
        if (monitored.Results.Count != 1 || monitored.Results[0].StatusCode != StatusCodes.Good || monitored.Results[0].MonitoredItemId == 0)
            throw new InvalidOperationException("The independent event monitor was not created exactly.");
        var firstId = await RaiseAsync(methodId, 750);
        var first = await NextAsync(id, firstId, 750);
        await ReplayAsync(id, first);
        await RaiseAsync(methodId, 500);
        var secondId = await RaiseAsync(methodId, 800);
        var second = await NextAsync(id, secondId, 800);
        if (second.SequenceNumber != first.SequenceNumber + 1)
            throw new InvalidOperationException("The independent event subscription did not preserve notification order.");
        var modified = await SendAsync<ModifyMonitoredItemsResponse>(new ModifyMonitoredItemsRequest
        {
            SubscriptionId = id,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToModify = new[] { new MonitoredItemModifyRequest {
                MonitoredItemId = monitored.Results[0].MonitoredItemId, RequestedParameters = Parameters(ModifiedThreshold) } }
        });
        if (modified.Results.Count != 1 || modified.Results[0].StatusCode != StatusCodes.Good)
            throw new InvalidOperationException("The independent event filter was not modified successfully.");
        await RaiseAsync(methodId, 800);
        var thirdId = await RaiseAsync(methodId, 950);
        var third = await NextAsync(id, thirdId, 950);
        if (third.SequenceNumber != second.SequenceNumber + 1)
            throw new InvalidOperationException("The independent modified event monitor restarted notification order.");
        var acknowledged = await SendAsync<PublishResponse>(new PublishRequest
        {
            SubscriptionAcknowledgements = new[] {
            new SubscriptionAcknowledgement { SubscriptionId = id, SequenceNumber = first.SequenceNumber } }
        });
        if (acknowledged.SubscriptionId != id || acknowledged.Results.Count != 1 || acknowledged.Results[0] != StatusCodes.Good)
            throw new InvalidOperationException("The independent event subscription did not acknowledge its first message.");
        await RequireAcknowledgedAsync(id, first.SequenceNumber);
        await ReplayAsync(id, second);
        await ReplayAsync(id, third);
        var deleted = await SendAsync<DeleteSubscriptionsResponse>(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { id } });
        if (deleted.Results.Count != 1 || deleted.Results[0] != StatusCodes.Good)
            throw new InvalidOperationException("The independent event subscription was not deleted exactly.");
        Console.WriteLine("EventServiceVerification: official client; selection, filtering, filter modification, event identities, replay and acknowledgement passed.");
    }

    /// <summary>所有字段选择和严重度比较均由官方标准扩展对象编码。</summary>
    private static MonitoringParameters Parameters(ushort threshold) => new()
    {
        ClientHandle = ClientHandle,
        QueueSize = 8,
        DiscardOldest = true,
        Filter = new ExtensionObject(new EventFilter
        {
            SelectClauses = new[] {
            Field("EventId"), Field("EventType"), Field("SourceNode"), Field("Time"), Field("Message"), Field("Severity") },
            WhereClause = new ContentFilter
            {
                Elements = new[] { new ContentFilterElement {
                FilterOperator = FilterOperator.GreaterThanOrEqual, FilterOperands = new[] {
                    new ExtensionObject(Field("Severity")), new ExtensionObject(new LiteralOperand { Value = Variant.From(threshold) }) } } }
            }
        })
    };

    /// <summary>使用具名标准类型与属性，字段BrowsePath属于标准零命名空间。</summary>
    private static SimpleAttributeOperand Field(string name) => new()
    {
        TypeDefinitionId = ObjectTypeIds.BaseEventType,
        AttributeId = Attributes.Value,
        BrowsePath = new[] { new QualifiedName(name) }
    };

    /// <summary>远端实际执行方法后返回EventId，后继事件不能只按严重度粗略匹配。</summary>
    private async Task<ByteString> RaiseAsync(NodeId methodId, ushort severity)
    {
        var response = await SendAsync<CallResponse>(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest {
            ObjectId = ObjectIds.Server, MethodId = methodId, InputArguments = new[] { Variant.From(severity) } } }
        });
        if (response.Results.Count != 1 || response.Results[0].StatusCode != StatusCodes.Good || response.Results[0].OutputArguments.Count != 1)
            throw new InvalidOperationException("The independent event method did not succeed exactly.");
        var id = response.Results[0].OutputArguments[0].GetByteString();
        if (id.Length != EventIdLength) throw new InvalidOperationException("The independent event method returned an invalid event identity.");
        return id;
    }

    /// <summary>保活有界跳过，准确字段顺序、身份、源、时标、本地化消息和严重度缺一即失败。</summary>
    private async Task<NotificationMessage> NextAsync(uint id, ByteString eventId, ushort severity)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var response = await SendAsync<PublishResponse>(new PublishRequest());
            var message = response.NotificationMessage;
            if (response.SubscriptionId != id || message.SequenceNumber == 0 || message.PublishTime == default)
                throw new InvalidOperationException("The independent event notification metadata is invalid.");
            if (message.NotificationData.Count == 0) continue;
            var notification = Event(message);
            var fields = notification.EventFields;
            if (notification.ClientHandle != ClientHandle || fields.Count != 6 || fields[0].GetByteString() != eventId
                || fields[1].GetNodeId() != ObjectTypeIds.BaseEventType || fields[2].GetNodeId() != ObjectIds.Server
                || fields[3].GetDateTime() == default || fields[4].GetLocalizedText().Text != "QuickStart event" || fields[5].GetUInt16() != severity)
                throw new InvalidOperationException("The independent event notification did not preserve selected fields or filtering.");
            return message;
        }
        throw new InvalidOperationException("The independent event monitor did not report the expected event.");
    }

    /// <summary>只接受一个标准事件扩展对象及一个事件，排除被筛掉事件混入同一批。</summary>
    private static EventFieldList Event(NotificationMessage message)
    {
        if (message.NotificationData.Count != 1 || !message.NotificationData[0].TryGetValue<EventNotificationList>(out var events)
            || events.Events.Count != 1)
            throw new InvalidOperationException("The independent event notification contains unexpected or unfiltered events.");
        return events.Events[0];
    }

    /// <summary>官方独立解码后逐字段比较完整缓存，不能由重新报告相同严重度的事件替代。</summary>
    private async Task ReplayAsync(uint id, NotificationMessage expected)
    {
        var response = await SendAsync<RepublishResponse>(new RepublishRequest { SubscriptionId = id, RetransmitSequenceNumber = expected.SequenceNumber });
        var actual = response.NotificationMessage;
        var one = Event(actual);
        var two = Event(expected);
        if (actual.SequenceNumber != expected.SequenceNumber || actual.PublishTime != expected.PublishTime || one.ClientHandle != two.ClientHandle
            || !one.EventFields.Span.SequenceEqual(two.EventFields.Span))
            throw new InvalidOperationException("The independent event replay changed a cached notification.");
    }

    /// <summary>确认副作用必须准确拒绝消息，不接受超时、断连或其他协议错误。</summary>
    private async Task RequireAcknowledgedAsync(uint id, uint sequence)
    {
        try { await SendAsync<RepublishResponse>(new RepublishRequest { SubscriptionId = id, RetransmitSequenceNumber = sequence }); }
        catch (ServiceResultException error) when (error.StatusCode == StatusCodes.BadMessageNotAvailable) { return; }
        throw new InvalidOperationException("The independent server retained an acknowledged event message.");
    }

    /// <summary>每个请求明确认证和句柄，只通过官方真实传输收发。</summary>
    private async Task<T> SendAsync<T>(IServiceRequest request) where T : class, IServiceResponse
    {
        request.RequestHeader = new RequestHeader
        {
            AuthenticationToken = _token,
            RequestHandle = ++_handle,
            Timestamp = DateTimeUtc.Now,
            TimeoutHint = ServiceTimeoutMilliseconds
        };
        var response = await _channel.SendRequestAsync(request, _cancellationToken);
        if (response.ResponseHeader.ServiceResult != StatusCodes.Good) throw new ServiceResultException(response.ResponseHeader.ServiceResult);
        return response as T ?? throw new InvalidOperationException("The independent event service returned an unexpected response type.");
    }
}
