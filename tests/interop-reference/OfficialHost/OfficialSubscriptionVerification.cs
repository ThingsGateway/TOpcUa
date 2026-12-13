using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.InteropReference;

/// <summary>官方客户端使用独立标准模型验证新服务器的订阅服务与完整通知生命周期。</summary>
internal sealed class OfficialSubscriptionVerification
{
    /// <summary>Reporting触发项的业务句柄，不使用服务器分配的监控项编号充当句柄。</summary>
    private const uint TriggerHandle = 17;
    /// <summary>链接项创建时的业务句柄，用于检查修改后的旧句柄不会泄漏到通知。</summary>
    private const uint OriginalLinkedHandle = 18;
    /// <summary>链接项修改后应在线上通知出现的独立业务句柄。</summary>
    private const uint LinkedHandle = 19;
    /// <summary>新建自有服务器不会分配的负向身份。</summary>
    private const uint UnknownId = uint.MaxValue;
    /// <summary>先前业务流程已写入的值，订阅验证结束后必须恢复。</summary>
    private const double OriginalValue = 44.5;
    /// <summary>本次真实节点写入的值，不能仅依据Write响应推定通知内容。</summary>
    private const double ChangedValue = 46.5;
    /// <summary>移除触发链接后的独立变化，用来证明Sampling项不会再随触发项发布。</summary>
    private const double AfterUnlinkValue = 47.5;
    /// <summary>服务级等待期限与运行器总期限分别约束单个请求和整体资源生命周期。</summary>
    private const uint ServiceTimeoutMilliseconds = 5000;
    /// <summary>当前官方客户端已拥有的物理通道，不为测试绕过服务器建立进程内适配。</summary>
    private readonly ITransportChannel _channel;
    /// <summary>所属Session的认证令牌，其他Session的通知不能替代本次结果。</summary>
    private readonly NodeId _token;
    /// <summary>调用方控制整组验收和清理的取消期限。</summary>
    private readonly CancellationToken _cancellationToken;
    /// <summary>独立递增的服务句柄，不与通道层请求编号混用。</summary>
    private uint _requestHandle;

    /// <summary>只借用调用方已验证的通道与身份，订阅由当前流程独占。</summary>
    private OfficialSubscriptionVerification(ITransportChannel channel, NodeId token, CancellationToken cancellationToken)
    {
        _channel = channel;
        _token = token;
        _cancellationToken = cancellationToken;
    }

    /// <summary>真实官方协议对象完成全部断言后，才输出可核对的整组完成记录。</summary>
    internal static Task VerifyAsync(ITransportChannel channel, NodeId token, NodeId triggerId, CancellationToken cancellationToken)
        => new OfficialSubscriptionVerification(channel, token, cancellationToken).RunAsync(triggerId);

    /// <summary>混合逐项失败不能影响合法项，发布、确认、重传与删除均检查真实线上结果。</summary>
    private async Task RunAsync(NodeId triggerId)
    {
        await RequireSummaryAsync(0, 0);
        await RequireDiagnosticFieldsAsync(0, 0);
        var state = await SendAsync<ReadResponse>(new ReadRequest
        {
            RequestHeader = Header(),
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[] { new ReadValueId { NodeId = VariableIds.Server_ServerStatus_State, AttributeId = Attributes.Value } }
        });
        if (state.Results.Count != 1 || state.Results[0].StatusCode != StatusCodes.Good
            || state.Results[0].ServerTimestamp == default || state.Results[0].WrappedValue.GetInt32() != (int)ServerState.Running)
            throw new InvalidOperationException("The independent state read did not return the running server value and server timestamp.");
        var sourceTimestamp = state.Results[0].SourceTimestamp;
        var subscription = await SendAsync<CreateSubscriptionResponse>(new CreateSubscriptionRequest
        {
            RequestHeader = Header(),
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 2,
            RequestedLifetimeCount = 100,
            PublishingEnabled = true
        });
        var id = subscription.SubscriptionId;
        if (id == 0 || id == UnknownId || !double.IsFinite(subscription.RevisedPublishingInterval)
            || subscription.RevisedPublishingInterval <= 0 || subscription.RevisedMaxKeepAliveCount == 0
            || subscription.RevisedLifetimeCount < (ulong)subscription.RevisedMaxKeepAliveCount * 3)
            throw new InvalidOperationException("The independent subscription returned invalid revised parameters.");
        await RequireSummaryAsync(1, 1);
        var created = await SendAsync<CreateMonitoredItemsResponse>(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] {
                Item(triggerId, TriggerHandle, MonitoringMode.Reporting),
                Item(VariableIds.Server_ServerStatus_State, OriginalLinkedHandle, MonitoringMode.Disabled),
                Item(new NodeId("missing-subscription-source", triggerId.NamespaceIndex), UnknownId, MonitoringMode.Reporting)
            }
        });
        var results = created.Results.Memory.ToArray();
        RequireStatuses(results.Select(item => item.StatusCode).ToArray(), StatusCodes.Good, StatusCodes.Good, StatusCodes.BadNodeIdUnknown);
        var trigger = results[0].MonitoredItemId;
        var linked = results[1].MonitoredItemId;
        if (trigger == 0 || linked == 0 || trigger == linked)
            throw new InvalidOperationException("The independent server reused a monitored-item identity.");
        await RequireDiagnosticFieldsAsync(1, 2);
        var first = await NextDataAsync(id);
        var initial = Changes(first.NotificationMessage);
        if (initial.Length != 1)
            throw new InvalidOperationException("A disabled independent item produced an initial notification.");
        RequireValue(initial[0], OriginalValue);
        await RequireReplayAsync(id, first.NotificationMessage);
        var unchanged = await SendAsync<TransferSubscriptionsResponse>(new TransferSubscriptionsRequest
        {
            RequestHeader = Header(),
            SubscriptionIds = new[] { id, UnknownId },
            SendInitialValues = true
        });
        RequireStatuses(unchanged.Results.Memory.ToArray().Select(item => item.StatusCode).ToArray(), StatusCodes.BadNothingToDo, StatusCodes.BadSubscriptionIdInvalid);
        await RequireReplayAsync(id, first.NotificationMessage);

        var modified = await SendAsync<ModifyMonitoredItemsResponse>(new ModifyMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToModify = new[] {
                new MonitoredItemModifyRequest { MonitoredItemId = linked, RequestedParameters = Parameters(LinkedHandle) },
                new MonitoredItemModifyRequest { MonitoredItemId = UnknownId, RequestedParameters = Parameters(UnknownId) }
            }
        });
        RequireStatuses(modified.Results.Memory.ToArray().Select(item => item.StatusCode).ToArray(), StatusCodes.Good, StatusCodes.BadMonitoredItemIdInvalid);
        var samplingInterval = modified.Results[0].RevisedSamplingInterval;
        if (!double.IsFinite(samplingInterval) || samplingInterval < 0 || modified.Results[0].RevisedQueueSize == 0)
            throw new InvalidOperationException("The independent monitored-item revision returned invalid sampling parameters.");
        var monitoring = await SendAsync<SetMonitoringModeResponse>(new SetMonitoringModeRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            MonitoringMode = MonitoringMode.Sampling,
            MonitoredItemIds = new[] { linked, UnknownId }
        });
        RequireStatuses(monitoring.Results.Memory.ToArray(), StatusCodes.Good, StatusCodes.BadMonitoredItemIdInvalid);
        var triggering = await SendAsync<SetTriggeringResponse>(new SetTriggeringRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            TriggeringItemId = trigger,
            LinksToAdd = new[] { linked, UnknownId }
        });
        RequireStatuses(triggering.AddResults.Memory.ToArray(), StatusCodes.Good, StatusCodes.BadMonitoredItemIdInvalid);
        if (triggering.RemoveResults.Count != 0)
            throw new InvalidOperationException("The independent SetTriggering returned results for unrequested removals.");
        var revised = await SendAsync<ModifySubscriptionResponse>(new ModifySubscriptionRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            RequestedPublishingInterval = 30,
            RequestedMaxKeepAliveCount = 2,
            RequestedLifetimeCount = 100
        });
        if (!double.IsFinite(revised.RevisedPublishingInterval) || revised.RevisedPublishingInterval <= 0
            || revised.RevisedMaxKeepAliveCount == 0 || revised.RevisedLifetimeCount < (ulong)revised.RevisedMaxKeepAliveCount * 3)
            throw new InvalidOperationException("The independent ModifySubscription returned invalid revised parameters.");
        await RequireSummaryAsync(1, 1);
        await SetPublishingAsync(id, false);
        await WriteAsync(triggerId, ChangedValue);
        var disabled = await SendAsync<PublishResponse>(new PublishRequest
        {
            RequestHeader = Header(),
            SubscriptionAcknowledgements = new[] {
            new SubscriptionAcknowledgement { SubscriptionId = id, SequenceNumber = first.NotificationMessage.SequenceNumber },
            new SubscriptionAcknowledgement { SubscriptionId = id, SequenceNumber = UnknownId }
        }
        });
        RequireStatuses(disabled.Results.Memory.ToArray(), StatusCodes.Good, StatusCodes.BadSequenceNumberUnknown);
        if (disabled.SubscriptionId != id || disabled.NotificationMessage.NotificationData.Count != 0)
            throw new InvalidOperationException("The disabled independent subscription sent data instead of a keepalive.");
        await RequireFailureAsync(new RepublishRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            RetransmitSequenceNumber = first.NotificationMessage.SequenceNumber
        }, StatusCodes.BadMessageNotAvailable);
        await SetPublishingAsync(id, true);

        var seen = new HashSet<uint>();
        var previousSequence = first.NotificationMessage.SequenceNumber;
        for (var attempt = 0; attempt < 8 && seen.Count != 2; attempt++)
        {
            var published = await NextDataAsync(id);
            if (published.NotificationMessage.SequenceNumber != previousSequence + 1
                || !published.AvailableSequenceNumbers.Memory.Span.Contains(published.NotificationMessage.SequenceNumber))
                throw new InvalidOperationException("The independent notification sequence or retransmission inventory is incorrect.");
            previousSequence = published.NotificationMessage.SequenceNumber;
            foreach (var item in Changes(published.NotificationMessage))
            {
                if (item.ClientHandle == TriggerHandle)
                {
                    RequireValue(item, ChangedValue);
                    seen.Add(TriggerHandle);
                }
                else
                {
                    RequireState(item, sourceTimestamp);
                    seen.Add(LinkedHandle);
                }
            }
            await RequireReplayAsync(id, published.NotificationMessage);
        }
        if (!seen.SetEquals(new[] { TriggerHandle, LinkedHandle }))
            throw new InvalidOperationException("The independent trigger did not release the sampling item with its modified handle.");
        var removed = await SendAsync<SetTriggeringResponse>(new SetTriggeringRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            TriggeringItemId = trigger,
            LinksToRemove = new[] { linked, UnknownId }
        });
        RequireStatuses(removed.RemoveResults.Memory.ToArray(), StatusCodes.Good, StatusCodes.BadMonitoredItemIdInvalid);
        if (removed.AddResults.Count != 0)
            throw new InvalidOperationException("The independent SetTriggering returned results for unrequested additions.");
        var stopped = await SendAsync<SetMonitoringModeResponse>(new SetMonitoringModeRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            MonitoringMode = MonitoringMode.Disabled,
            MonitoredItemIds = new[] { linked }
        });
        RequireStatuses(stopped.Results.Memory.ToArray(), StatusCodes.Good);
        var sampled = await SendAsync<SetMonitoringModeResponse>(new SetMonitoringModeRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            MonitoringMode = MonitoringMode.Sampling,
            MonitoredItemIds = new[] { linked }
        });
        RequireStatuses(sampled.Results.Memory.ToArray(), StatusCodes.Good);
        await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(samplingInterval, revised.RevisedPublishingInterval) * 2), _cancellationToken);
        await WriteAsync(triggerId, AfterUnlinkValue);
        var unlinked = Changes((await NextDataAsync(id)).NotificationMessage);
        if (unlinked.Length != 1)
            throw new InvalidOperationException("The removed independent trigger link still released the sampling item.");
        RequireValue(unlinked[0], AfterUnlinkValue);
        var reporting = await SendAsync<SetMonitoringModeResponse>(new SetMonitoringModeRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            MonitoringMode = MonitoringMode.Reporting,
            MonitoredItemIds = new[] { linked }
        });
        RequireStatuses(reporting.Results.Memory.ToArray(), StatusCodes.Good);
        var released = Changes((await NextDataAsync(id)).NotificationMessage);
        if (released.Length != 1)
            throw new InvalidOperationException("The independent sampling item did not resume as one reporting notification.");
        RequireState(released[0], sourceTimestamp);
        var deletedItems = await SendAsync<DeleteMonitoredItemsResponse>(new DeleteMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            MonitoredItemIds = new[] { trigger, linked, UnknownId }
        });
        RequireStatuses(deletedItems.Results.Memory.ToArray(), StatusCodes.Good, StatusCodes.Good, StatusCodes.BadMonitoredItemIdInvalid);
        var staleItem = await SendAsync<SetMonitoringModeResponse>(new SetMonitoringModeRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            MonitoringMode = MonitoringMode.Reporting,
            MonitoredItemIds = new[] { trigger, linked }
        });
        RequireStatuses(staleItem.Results.Memory.ToArray(), StatusCodes.BadMonitoredItemIdInvalid, StatusCodes.BadMonitoredItemIdInvalid);
        var deleted = await SendAsync<DeleteSubscriptionsResponse>(new DeleteSubscriptionsRequest
        {
            RequestHeader = Header(),
            SubscriptionIds = new[] { id, UnknownId }
        });
        RequireStatuses(deleted.Results.Memory.ToArray(), StatusCodes.Good, StatusCodes.BadSubscriptionIdInvalid);
        await RequireSummaryAsync(0, 0);
        var staleSubscription = await SendAsync<SetPublishingModeResponse>(new SetPublishingModeRequest
        {
            RequestHeader = Header(),
            PublishingEnabled = true,
            SubscriptionIds = new[] { id }
        });
        RequireStatuses(staleSubscription.Results.Memory.ToArray(), StatusCodes.BadSubscriptionIdInvalid);
        await RequireFailureAsync(new PublishRequest { RequestHeader = Header() }, StatusCodes.BadNoSubscription);
        await WriteAsync(triggerId, OriginalValue);
        var read = await SendAsync<ReadResponse>(new ReadRequest
        {
            RequestHeader = Header(),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = triggerId, AttributeId = Attributes.Value } }
        });
        if (read.Results.Count != 1 || read.Results[0].StatusCode != StatusCodes.Good || read.Results[0].WrappedValue.GetDouble() != OriginalValue)
            throw new InvalidOperationException("The independent session did not recover its value after subscription deletion.");
        Console.WriteLine("SubscriptionServiceVerification: official client; monitoring, triggering, publish, republish, acknowledgement and deletion passed.");
        Console.WriteLine("DiagnosticSummaryVerification: official client; exact structure and UInt32 fields across create, modify and delete passed.");
        await RequireDiagnosticFieldsAsync(0, 0);
        Console.WriteLine("DiagnosticFieldVerification: official client; session fields, service counters and arrays matched their structures; security access verified.");
    }

    /// <summary>官方客户端核对诊断字段与完整结构一致；未加密通道须隐藏安全实例并拒绝标准数组读取。</summary>
    private async Task RequireDiagnosticFieldsAsync(uint subscriptions, uint items)
    {
        var array = await SendAsync<ReadResponse>(new ReadRequest
        {
            RequestHeader = Header(),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionDiagnosticsArray,
                AttributeId = Attributes.Value } }
        });
        if (array.Results.Count != 1 || array.Results[0].StatusCode != StatusCodes.Good)
            throw new InvalidOperationException("The official client could not read its diagnostic array.");
        var sessions = array.Results[0].WrappedValue.GetExtensionObjectArray();
        if (sessions.Count != 1 || !sessions[0].TryGetValue<SessionDiagnosticsDataType>(out var session))
            throw new InvalidOperationException("The official client did not receive exactly its own diagnostic session.");
        var parents = await BrowseDiagnosticChildrenAsync(session.SessionId);
        var diagnostic = await RequireDiagnosticFieldsAsync<SessionDiagnosticsDataType>(parents["SessionDiagnostics"], new[] {
            (nameof(SessionDiagnosticsDataType.SessionId), BuiltInType.NodeId, ValueRanks.Scalar, (Func<Variant, SessionDiagnosticsDataType, bool>)
                ((value, data) => value.GetNodeId() == data.SessionId)),
            (nameof(SessionDiagnosticsDataType.SessionName), BuiltInType.String, ValueRanks.Scalar,
                (value, data) => value.GetString() == data.SessionName),
            (nameof(SessionDiagnosticsDataType.ClientDescription), BuiltInType.ExtensionObject, ValueRanks.Scalar,
                (value, data) => value.GetExtensionObject().TryGetValue<ApplicationDescription>(out var description) && description.IsEqual(data.ClientDescription)),
            (nameof(SessionDiagnosticsDataType.LocaleIds), BuiltInType.String, ValueRanks.OneDimension,
                (value, data) => value.GetStringArray().IsNull == data.LocaleIds.IsNull && value.GetStringArray().Memory.Span.SequenceEqual(data.LocaleIds.Memory.Span)),
            (nameof(SessionDiagnosticsDataType.ActualSessionTimeout), BuiltInType.Double, ValueRanks.Scalar,
                (value, data) => value.GetDouble() == data.ActualSessionTimeout),
            (nameof(SessionDiagnosticsDataType.MaxResponseMessageSize), BuiltInType.UInt32, ValueRanks.Scalar,
                (value, data) => value.GetUInt32() == data.MaxResponseMessageSize),
            (nameof(SessionDiagnosticsDataType.ClientConnectionTime), BuiltInType.DateTime, ValueRanks.Scalar,
                (value, data) => value.GetDateTime() == data.ClientConnectionTime),
            (nameof(SessionDiagnosticsDataType.ClientLastContactTime), BuiltInType.DateTime, ValueRanks.Scalar,
                (value, data) => value.GetDateTime() == data.ClientLastContactTime),
            (nameof(SessionDiagnosticsDataType.CurrentSubscriptionsCount), BuiltInType.UInt32, ValueRanks.Scalar,
                (value, data) => value.GetUInt32() == data.CurrentSubscriptionsCount),
            (nameof(SessionDiagnosticsDataType.CurrentMonitoredItemsCount), BuiltInType.UInt32, ValueRanks.Scalar,
                (value, data) => value.GetUInt32() == data.CurrentMonitoredItemsCount),
            (nameof(SessionDiagnosticsDataType.CurrentPublishRequestsInQueue), BuiltInType.UInt32, ValueRanks.Scalar,
                (value, data) => value.GetUInt32() == data.CurrentPublishRequestsInQueue),
            (nameof(SessionDiagnosticsDataType.TotalRequestCount), BuiltInType.ExtensionObject, ValueRanks.Scalar,
                (value, data) => CounterMatches(value, data.TotalRequestCount)),
            (nameof(SessionDiagnosticsDataType.ReadCount), BuiltInType.ExtensionObject, ValueRanks.Scalar,
                (value, data) => CounterMatches(value, data.ReadCount)),
            (nameof(SessionDiagnosticsDataType.UnauthorizedRequestCount), BuiltInType.UInt32, ValueRanks.Scalar,
                (value, data) => value.GetUInt32() == data.UnauthorizedRequestCount) });
        if (diagnostic.SessionId != session.SessionId || diagnostic.CurrentSubscriptionsCount != subscriptions
            || diagnostic.CurrentMonitoredItemsCount != items)
            throw new InvalidOperationException("The official diagnostic fields did not track their actual session resources.");
        if (_channel.EndpointDescription.SecurityMode != MessageSecurityMode.SignAndEncrypt)
        {
            if (parents.ContainsKey("SessionSecurityDiagnostics"))
                throw new InvalidOperationException("The unencrypted official client could browse its protected security diagnostics.");
            var denied = await SendAsync<ReadResponse>(new ReadRequest
            {
                RequestHeader = Header(),
                NodesToRead = new[] {
                new ReadValueId { NodeId = VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionSecurityDiagnosticsArray,
                    AttributeId = Attributes.Value } }
            });
            if (denied.Results.Count != 1 || denied.Results[0].StatusCode != StatusCodes.BadSecurityModeInsufficient
                || !denied.Results[0].WrappedValue.IsNull)
                throw new InvalidOperationException("The unencrypted official client was not denied access to security diagnostics.");
            return;
        }
        var security = await RequireDiagnosticFieldsAsync<SessionSecurityDiagnosticsDataType>(parents["SessionSecurityDiagnostics"], new[] {
            (nameof(SessionSecurityDiagnosticsDataType.SessionId), BuiltInType.NodeId, ValueRanks.Scalar, (Func<Variant, SessionSecurityDiagnosticsDataType, bool>)
                ((value, data) => value.GetNodeId() == data.SessionId)),
            (nameof(SessionSecurityDiagnosticsDataType.ClientUserIdOfSession), BuiltInType.String, ValueRanks.Scalar,
                (value, data) => value.GetString() == data.ClientUserIdOfSession),
            (nameof(SessionSecurityDiagnosticsDataType.ClientUserIdHistory), BuiltInType.String, ValueRanks.OneDimension,
                (value, data) => value.GetStringArray().Memory.Span.SequenceEqual(data.ClientUserIdHistory.Memory.Span)),
            (nameof(SessionSecurityDiagnosticsDataType.AuthenticationMechanism), BuiltInType.String, ValueRanks.Scalar,
                (value, data) => value.GetString() == data.AuthenticationMechanism),
            (nameof(SessionSecurityDiagnosticsDataType.Encoding), BuiltInType.String, ValueRanks.Scalar,
                (value, data) => value.GetString() == data.Encoding),
            (nameof(SessionSecurityDiagnosticsDataType.TransportProtocol), BuiltInType.String, ValueRanks.Scalar,
                (value, data) => value.GetString() == data.TransportProtocol),
            (nameof(SessionSecurityDiagnosticsDataType.SecurityMode), BuiltInType.Int32, ValueRanks.Scalar,
                (value, data) => value.GetInt32() == (int)data.SecurityMode),
            (nameof(SessionSecurityDiagnosticsDataType.SecurityPolicyUri), BuiltInType.String, ValueRanks.Scalar,
                (value, data) => value.GetString() == data.SecurityPolicyUri),
            (nameof(SessionSecurityDiagnosticsDataType.ClientCertificate), BuiltInType.ByteString, ValueRanks.Scalar,
                (value, data) => value.GetByteString().Span.SequenceEqual(data.ClientCertificate.Span)) });
        if (security.SessionId != session.SessionId || security.SecurityMode != MessageSecurityMode.SignAndEncrypt)
            throw new InvalidOperationException("The official security diagnostic structure has the wrong session or channel mode.");
    }

    /// <summary>所有定位均使用官方 Browse 服务和返回的 NodeId，不依赖独立服务器的私有节点命名。</summary>
    private async Task<Dictionary<string, NodeId>> BrowseDiagnosticChildrenAsync(NodeId parent)
    {
        var response = await SendAsync<BrowseResponse>(new BrowseRequest
        {
            RequestHeader = Header(),
            NodesToBrowse = new[] {
            new BrowseDescription { NodeId = parent, BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.HasComponent, IncludeSubtypes = true, ResultMask = (uint)BrowseResultMask.All } }
        });
        if (response.Results.Count != 1 || response.Results[0].StatusCode != StatusCodes.Good || !response.Results[0].ContinuationPoint.IsEmpty)
            throw new InvalidOperationException("The official client could not browse a complete diagnostic instance.");
        return response.Results[0].References.Memory.ToArray().ToDictionary(item => item.BrowseName.Name!,
            item => ExpandedNodeId.ToNodeId(item.NodeId, _channel.MessageContext.NamespaceUris), StringComparer.Ordinal);
    }

    /// <summary>同一个 Read 请求同时读取根结构及子字段，防止请求计数自身变化造成伪差异。</summary>
    private async Task<T> RequireDiagnosticFieldsAsync<T>(NodeId parent,
        (string Name, BuiltInType Type, int Rank, Func<Variant, T, bool> Matches)[] fields) where T : class, IEncodeable
    {
        var children = await BrowseDiagnosticChildrenAsync(parent);
        var reads = new List<ReadValueId> { new() { NodeId = parent, AttributeId = Attributes.Value } };
        foreach (var field in fields) reads.Add(new ReadValueId { NodeId = children[field.Name], AttributeId = Attributes.Value });
        var response = await SendAsync<ReadResponse>(new ReadRequest
        {
            RequestHeader = Header(),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = reads.ToArray()
        });
        if (response.Results.Count != reads.Count || response.Results[0].StatusCode != StatusCodes.Good
            || !response.Results[0].WrappedValue.GetExtensionObject().TryGetValue<T>(out var data))
            throw new InvalidOperationException("The official client could not decode the diagnostic structure.");
        for (var index = 0; index < fields.Length; index++)
        {
            var result = response.Results[index + 1];
            var field = fields[index];
            if (result.StatusCode != StatusCodes.Good || result.WrappedValue.TypeInfo.BuiltInType != field.Type
                || result.WrappedValue.TypeInfo.ValueRank != field.Rank || !field.Matches(result.WrappedValue, data))
                throw new InvalidOperationException("A diagnostic field differs from its official decoded structure: " + field.Name);
        }
        return data;
    }

    /// <summary>服务计数使用官方嵌套结构解码，同时核对总数和失败数。</summary>
    private static bool CounterMatches(Variant value, ServiceCounterDataType expected)
        => value.GetExtensionObject().TryGetValue<ServiceCounterDataType>(out var actual)
            && actual.TotalCount == expected.TotalCount && actual.ErrorCount == expected.ErrorCount;

    /// <summary>
    /// 官方解码器读取同一批标准结构与子字段，精确检查实际订阅数量、不同周期数和 UInt32 线类型。
    /// </summary>
    private async Task RequireSummaryAsync(uint subscriptions, uint intervals)
    {
        var response = await SendAsync<ReadResponse>(new ReadRequest
        {
            RequestHeader = Header(),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] {
                new ReadValueId { NodeId = VariableIds.Server_ServerDiagnostics_ServerDiagnosticsSummary, AttributeId = Attributes.Value },
                new ReadValueId { NodeId = VariableIds.Server_ServerDiagnostics_ServerDiagnosticsSummary_CurrentSubscriptionCount, AttributeId = Attributes.Value },
                new ReadValueId { NodeId = VariableIds.Server_ServerDiagnostics_ServerDiagnosticsSummary_PublishingIntervalCount, AttributeId = Attributes.Value } }
        });
        if (response.Results.Count != 3 || response.Results[0].StatusCode != StatusCodes.Good
            || !response.Results[0].WrappedValue.GetExtensionObject().TryGetValue<ServerDiagnosticsSummaryDataType>(out var summary)
            || summary.CurrentSubscriptionCount != subscriptions || summary.PublishingIntervalCount != intervals)
            throw new InvalidOperationException("The independent diagnostic summary did not preserve the actual subscription and interval counts.");
        for (var index = 1; index < response.Results.Count; index++)
        {
            var value = response.Results[index];
            if (value.StatusCode != StatusCodes.Good || value.WrappedValue.TypeInfo.BuiltInType != BuiltInType.UInt32
                || value.WrappedValue.TypeInfo.ValueRank != ValueRanks.Scalar
                || value.WrappedValue.GetUInt32() != (index == 1 ? subscriptions : intervals))
                throw new InvalidOperationException("An independent diagnostic UInt32 field differs from its structured summary.");
        }
    }

    /// <summary>全部调用使用官方通道和服务对象，错误服务头或错误响应类型立即停止当前验收。</summary>
    private async Task<T> SendAsync<T>(IServiceRequest request) where T : IServiceResponse
    {
        var response = await _channel.SendRequestAsync(request, _cancellationToken);
        if (response.ResponseHeader.ServiceResult != StatusCodes.Good)
            throw new ServiceResultException(response.ResponseHeader.ServiceResult);
        return response is T result ? result : throw new InvalidOperationException("The independent subscription response type is incorrect.");
    }

    /// <summary>保活允许为空，但实际数据及非零消息身份必须在有界尝试内到达。</summary>
    private async Task<PublishResponse> NextDataAsync(uint id)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var response = await SendAsync<PublishResponse>(new PublishRequest { RequestHeader = Header() });
            if (response.SubscriptionId != id || response.NotificationMessage.SequenceNumber == 0 || response.NotificationMessage.PublishTime == default)
                throw new InvalidOperationException("The independent Publish returned invalid subscription or message metadata.");
            if (response.NotificationMessage.NotificationData.Count != 0) return response;
        }
        throw new InvalidOperationException("The independent subscription did not produce the expected data notification.");
    }

    /// <summary>标准官方解码器实际解开ExtensionObject，拒绝空数据变化和意外的通知类型。</summary>
    private static MonitoredItemNotification[] Changes(NotificationMessage message)
    {
        if (message.NotificationData.Count != 1 || !message.NotificationData[0].TryGetValue<DataChangeNotification>(out var change)
            || change.MonitoredItems.Count == 0)
            throw new InvalidOperationException("The independent Publish did not contain the expected data-change body.");
        return change.MonitoredItems.Memory.ToArray();
    }

    /// <summary>准确句柄、品质、双时标和Double共同证明Reporting项实际完成采样及通知。</summary>
    private static void RequireValue(MonitoredItemNotification item, double expected)
    {
        if (item.ClientHandle != TriggerHandle || item.Value.StatusCode != StatusCodes.Good
            || item.Value.SourceTimestamp == default || item.Value.ServerTimestamp == default || item.Value.WrappedValue.GetDouble() != expected)
            throw new InvalidOperationException("The independent data notification lost its handle, quality, timestamps or Double value.");
    }

    /// <summary>来源时间存在性与公开Read一致；动态刷新和独立来源时钟不要求与服务器时标排序。</summary>
    private static void RequireState(MonitoredItemNotification item, DateTimeUtc sourceTimestamp)
    {
        if (item.ClientHandle != LinkedHandle || item.Value.StatusCode != StatusCodes.Good
            || item.Value.ServerTimestamp == default || (item.Value.SourceTimestamp == default) != (sourceTimestamp == default)
            || item.Value.WrappedValue.GetInt32() != (int)ServerState.Running)
            throw new InvalidOperationException($"The independent linked item is incorrect: handle={item.ClientHandle}, status={item.Value.StatusCode}, "
                + $"source={item.Value.SourceTimestamp}, server={item.Value.ServerTimestamp}, value={item.Value.WrappedValue}.");
    }

    /// <summary>重传不能重新生成采样数据或发布时间，逐项核对标准官方解码后的完整值。</summary>
    private async Task RequireReplayAsync(uint id, NotificationMessage original)
    {
        var replay = await SendAsync<RepublishResponse>(new RepublishRequest
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            RetransmitSequenceNumber = original.SequenceNumber
        });
        var message = replay.NotificationMessage;
        if (message.SequenceNumber != original.SequenceNumber || message.PublishTime != original.PublishTime)
            throw new InvalidOperationException("The independent Republish changed its original sequence or publish time.");
        var actual = Changes(message);
        var expected = Changes(original);
        if (actual.Length != expected.Length)
            throw new InvalidOperationException("The independent Republish changed its notification count.");
        for (var index = 0; index < expected.Length; index++)
        {
            var one = actual[index];
            var two = expected[index];
            if (one.ClientHandle != two.ClientHandle || one.Value.StatusCode != two.Value.StatusCode
                || one.Value.SourceTimestamp != two.Value.SourceTimestamp || one.Value.ServerTimestamp != two.Value.ServerTimestamp
                || one.Value.SourcePicoseconds != two.Value.SourcePicoseconds || one.Value.ServerPicoseconds != two.Value.ServerPicoseconds
                || !one.Value.WrappedValue.Equals(two.Value.WrappedValue))
                throw new InvalidOperationException("The independent Republish changed an original monitored value.");
        }
    }

    /// <summary>通道抛出的服务异常与线上ServiceFault均必须保留同一个准确协议状态。</summary>
    private async Task RequireFailureAsync(IServiceRequest request, StatusCode expected)
    {
        StatusCode actual;
        try { actual = (await _channel.SendRequestAsync(request, _cancellationToken)).ResponseHeader.ServiceResult; }
        catch (ServiceResultException error) { actual = error.StatusCode; }
        if (actual != expected)
            throw new InvalidOperationException($"The independent subscription service returned {actual}, expected {expected}.");
    }

    /// <summary>同批未知订阅的错误不能掩盖对真实订阅的发布状态修改。</summary>
    private async Task SetPublishingAsync(uint id, bool enabled)
    {
        var response = await SendAsync<SetPublishingModeResponse>(new SetPublishingModeRequest
        {
            RequestHeader = Header(),
            PublishingEnabled = enabled,
            SubscriptionIds = new[] { id, UnknownId }
        });
        RequireStatuses(response.Results.Memory.ToArray(), StatusCodes.Good, StatusCodes.BadSubscriptionIdInvalid);
    }

    /// <summary>每次写入检查准确服务和逐项状态，最终另行读取验证恢复。</summary>
    private async Task WriteAsync(NodeId id, double value)
    {
        var response = await SendAsync<WriteResponse>(new WriteRequest
        {
            RequestHeader = Header(),
            NodesToWrite = new[] {
            new WriteValue { NodeId = id, AttributeId = Attributes.Value, Value = new DataValue(Variant.From(value)) }
        }
        });
        RequireStatuses(response.Results.Memory.ToArray(), StatusCodes.Good);
    }

    /// <summary>每个服务保留独立请求头及当前Session，不从其他运行进程借用认证。</summary>
    private RequestHeader Header()
        => new() { AuthenticationToken = _token, RequestHandle = ++_requestHandle, Timestamp = DateTimeUtc.Now, TimeoutHint = ServiceTimeoutMilliseconds };

    /// <summary>采样为最快受支持间隔，保留有界队列供触发释放已有真实样本。</summary>
    private static MonitoringParameters Parameters(uint handle)
        => new() { ClientHandle = handle, SamplingInterval = 0, QueueSize = 4, DiscardOldest = true };

    /// <summary>显式节点属性和监控模式用于区分普通Read、禁用项与可触发采样项。</summary>
    private static MonitoredItemCreateRequest Item(NodeId id, uint handle, MonitoringMode mode)
        => new()
        {
            ItemToMonitor = new ReadValueId { NodeId = id, AttributeId = Attributes.Value },
            MonitoringMode = mode,
            RequestedParameters = Parameters(handle)
        };

    /// <summary>逐项状态的数量、顺序及准确错误均是外部协议合同。</summary>
    private static void RequireStatuses(StatusCode[] actual, params StatusCode[] expected)
    {
        if (!actual.AsSpan().SequenceEqual(expected))
            throw new InvalidOperationException("The independent subscription service returned incorrect per-item statuses: " + string.Join(",", actual) + ".");
    }
}
