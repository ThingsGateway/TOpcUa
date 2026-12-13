using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.InteropIndependent;

/// <summary>新客户端仅通过公开服务在官方服务器验证订阅、采样触发、确认与重传。</summary>
internal static class SubscriptionVerification
{
    /// <summary>Reporting项的业务句柄与服务器分配的监控项身份相互独立。</summary>
    private const uint TriggerHandle = 17;
    /// <summary>链接项创建时的句柄，后续通知必须改用修改后的句柄。</summary>
    private const uint OriginalLinkedHandle = 18;
    /// <summary>修改成功后的链接项句柄，用实际通知证明参数已提交。</summary>
    private const uint LinkedHandle = 19;
    /// <summary>本轮自有服务器不会分配的负向身份，禁止与真实结果混淆。</summary>
    private const uint UnknownId = uint.MaxValue;
    /// <summary>前置业务已经写入的值，验证结束恢复以供同通道会话检查。</summary>
    private const double OriginalValue = 44.5;
    /// <summary>真实写入的第二个值，触发项必须报告这一变化。</summary>
    private const double ChangedValue = 46.5;
    /// <summary>移除链接之后的独立变化，用来证明Sampling项不能再被原触发项释放。</summary>
    private const double AfterUnlinkValue = 47.5;

    /// <summary>每一步检查准确服务及逐项状态，退出前删除订阅并独立读取恢复值。</summary>
    internal static async Task VerifyAsync(IUaServiceTransport client, UaNodeId triggerId, CancellationToken cancellationToken)
    {
        var state = await client.ReadAsync(new()
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        RequireGood(state.ResponseHeader.ServiceResult);
        if (state.Results is not { Length: 1 } || state.Results[0].StatusCode != UaStatusCodes.Good
            || !state.Results[0].ServerTimestamp.HasValue
            || state.Results[0].Value is not { Type: UaBuiltInType.Int32, IsArray: false } running || running.GetInt32() != (int)ServerState.Running)
            throw new InvalidOperationException("The official state read did not return the running server value and server timestamp.");
        var sourceTimestamp = state.Results[0].SourceTimestamp;
        var subscription = await client.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 2,
            RequestedLifetimeCount = 100,
            PublishingEnabled = true
        }, cancellationToken);
        RequireGood(subscription.ResponseHeader.ServiceResult);
        var id = subscription.SubscriptionId;
        if (id == 0 || id == UnknownId || !double.IsFinite(subscription.RevisedPublishingInterval)
            || subscription.RevisedPublishingInterval <= 0 || subscription.RevisedMaxKeepAliveCount == 0
            || subscription.RevisedLifetimeCount < (ulong)subscription.RevisedMaxKeepAliveCount * 3)
            throw new InvalidOperationException("The official subscription returned invalid revised parameters.");
        var created = await client.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = id,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] {
                Item(triggerId, TriggerHandle, MonitoringMode.Reporting),
                Item(UaNodeIds.ServerStatusState, OriginalLinkedHandle, MonitoringMode.Disabled),
                Item(new UaNodeId("missing-subscription-source", triggerId.NamespaceIndex), UnknownId, MonitoringMode.Reporting)
            }
        }, cancellationToken);
        RequireGood(created.ResponseHeader.ServiceResult);
        if (created.Results is not { Length: 3 } results)
            throw new InvalidOperationException("The official monitored-item result count is incorrect.");
        RequireStatuses(results.Select(item => item.StatusCode).ToArray(), UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.BadNodeIdUnknown);
        var trigger = results[0].MonitoredItemId;
        var linked = results[1].MonitoredItemId;
        if (trigger == 0 || linked == 0 || trigger == linked)
            throw new InvalidOperationException("The official server reused a monitored-item identity.");

        var first = await NextDataAsync(client, id, cancellationToken);
        var initial = Changes(first.NotificationMessage);
        if (initial.Length != 1)
            throw new InvalidOperationException("A disabled monitored item produced an initial notification.");
        RequireValue(initial[0], TriggerHandle, OriginalValue);
        await RequireReplayAsync(client, id, first.NotificationMessage, cancellationToken);
        var unchanged = await client.TransferSubscriptionsAsync(new()
        {
            SubscriptionIds = new[] { id, UnknownId },
            SendInitialValues = true
        }, cancellationToken);
        RequireGood(unchanged.ResponseHeader.ServiceResult);
        RequireStatuses(unchanged.Results?.Select(item => item.StatusCode).ToArray(), UaStatusCodes.BadNothingToDo, UaStatusCodes.BadSubscriptionIdInvalid);
        await RequireReplayAsync(client, id, first.NotificationMessage, cancellationToken);

        var modified = await client.ModifyMonitoredItemsAsync(new()
        {
            SubscriptionId = id,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToModify = new[] {
                new MonitoredItemModifyRequest { MonitoredItemId = linked, RequestedParameters = Parameters(LinkedHandle) },
                new MonitoredItemModifyRequest { MonitoredItemId = UnknownId, RequestedParameters = Parameters(UnknownId) }
            }
        }, cancellationToken);
        RequireGood(modified.ResponseHeader.ServiceResult);
        RequireStatuses(modified.Results?.Select(item => item.StatusCode).ToArray(), UaStatusCodes.Good, UaStatusCodes.BadMonitoredItemIdInvalid);
        var samplingInterval = modified.Results![0].RevisedSamplingInterval;
        if (!double.IsFinite(samplingInterval) || samplingInterval < 0 || modified.Results[0].RevisedQueueSize == 0)
            throw new InvalidOperationException("The official monitored-item revision returned invalid sampling parameters.");
        var monitoring = await client.SetMonitoringModeAsync(new()
        {
            SubscriptionId = id,
            MonitoringMode = MonitoringMode.Sampling,
            MonitoredItemIds = new[] { linked, UnknownId }
        }, cancellationToken);
        RequireGood(monitoring.ResponseHeader.ServiceResult);
        RequireStatuses(monitoring.Results, UaStatusCodes.Good, UaStatusCodes.BadMonitoredItemIdInvalid);
        var triggering = await client.SetTriggeringAsync(new()
        {
            SubscriptionId = id,
            TriggeringItemId = trigger,
            LinksToAdd = new[] { linked, UnknownId }
        }, cancellationToken);
        RequireGood(triggering.ResponseHeader.ServiceResult);
        RequireStatuses(triggering.AddResults, UaStatusCodes.Good, UaStatusCodes.BadMonitoredItemIdInvalid);
        if (triggering.RemoveResults is { Length: > 0 })
            throw new InvalidOperationException("SetTriggering returned results for unrequested removals.");

        var revised = await client.ModifySubscriptionAsync(new()
        {
            SubscriptionId = id,
            RequestedPublishingInterval = 30,
            RequestedMaxKeepAliveCount = 2,
            RequestedLifetimeCount = 100
        }, cancellationToken);
        RequireGood(revised.ResponseHeader.ServiceResult);
        if (!double.IsFinite(revised.RevisedPublishingInterval) || revised.RevisedPublishingInterval <= 0
            || revised.RevisedMaxKeepAliveCount == 0 || revised.RevisedLifetimeCount < (ulong)revised.RevisedMaxKeepAliveCount * 3)
            throw new InvalidOperationException("ModifySubscription returned invalid revised parameters.");
        await SetPublishingAsync(client, id, false, cancellationToken);
        await WriteAsync(client, triggerId, ChangedValue, cancellationToken);
        var disabled = await client.PublishAsync(new()
        {
            SubscriptionAcknowledgements = new[] {
            new SubscriptionAcknowledgement { SubscriptionId = id, SequenceNumber = first.NotificationMessage.SequenceNumber },
            new SubscriptionAcknowledgement { SubscriptionId = id, SequenceNumber = UnknownId }
        }
        }, cancellationToken);
        RequireGood(disabled.ResponseHeader.ServiceResult);
        RequireStatuses(disabled.Results, UaStatusCodes.Good, UaStatusCodes.BadSequenceNumberUnknown);
        if (disabled.SubscriptionId != id || disabled.NotificationMessage.NotificationData is { Length: > 0 })
            throw new InvalidOperationException("The disabled subscription sent data instead of a keepalive.");
        await RequireMissingReplayAsync(client, id, first.NotificationMessage.SequenceNumber, cancellationToken);
        await SetPublishingAsync(client, id, true, cancellationToken);

        var seen = new HashSet<uint>();
        var previousSequence = first.NotificationMessage.SequenceNumber;
        for (var attempt = 0; attempt < 8 && seen.Count != 2; attempt++)
        {
            var published = await NextDataAsync(client, id, cancellationToken);
            if (published.NotificationMessage.SequenceNumber != previousSequence + 1
                || published.AvailableSequenceNumbers == null || !published.AvailableSequenceNumbers.Contains(published.NotificationMessage.SequenceNumber))
                throw new InvalidOperationException("The official notification sequence or retransmission inventory is incorrect.");
            previousSequence = published.NotificationMessage.SequenceNumber;
            foreach (var item in Changes(published.NotificationMessage))
            {
                if (item.ClientHandle == TriggerHandle)
                {
                    RequireValue(item, TriggerHandle, ChangedValue);
                    seen.Add(TriggerHandle);
                }
                else
                {
                    RequireState(item, sourceTimestamp);
                    seen.Add(LinkedHandle);
                }
            }
            await RequireReplayAsync(client, id, published.NotificationMessage, cancellationToken);
        }
        if (!seen.SetEquals(new[] { TriggerHandle, LinkedHandle }))
            throw new InvalidOperationException("The official trigger did not release the sampling item with its modified handle.");

        var removed = await client.SetTriggeringAsync(new()
        {
            SubscriptionId = id,
            TriggeringItemId = trigger,
            LinksToRemove = new[] { linked, UnknownId }
        }, cancellationToken);
        RequireGood(removed.ResponseHeader.ServiceResult);
        RequireStatuses(removed.RemoveResults, UaStatusCodes.Good, UaStatusCodes.BadMonitoredItemIdInvalid);
        if (removed.AddResults is { Length: > 0 })
            throw new InvalidOperationException("SetTriggering returned results for unrequested additions.");
        var stopped = await client.SetMonitoringModeAsync(new()
        {
            SubscriptionId = id,
            MonitoringMode = MonitoringMode.Disabled,
            MonitoredItemIds = new[] { linked }
        }, cancellationToken);
        RequireGood(stopped.ResponseHeader.ServiceResult);
        RequireStatuses(stopped.Results, UaStatusCodes.Good);
        var sampled = await client.SetMonitoringModeAsync(new()
        {
            SubscriptionId = id,
            MonitoringMode = MonitoringMode.Sampling,
            MonitoredItemIds = new[] { linked }
        }, cancellationToken);
        RequireGood(sampled.ResponseHeader.ServiceResult);
        RequireStatuses(sampled.Results, UaStatusCodes.Good);
        await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(samplingInterval, revised.RevisedPublishingInterval) * 2), cancellationToken);
        await WriteAsync(client, triggerId, AfterUnlinkValue, cancellationToken);
        var unlinked = Changes((await NextDataAsync(client, id, cancellationToken)).NotificationMessage);
        if (unlinked.Length != 1)
            throw new InvalidOperationException("The removed official trigger link still released the sampling item.");
        RequireValue(unlinked[0], TriggerHandle, AfterUnlinkValue);
        var reporting = await client.SetMonitoringModeAsync(new()
        {
            SubscriptionId = id,
            MonitoringMode = MonitoringMode.Reporting,
            MonitoredItemIds = new[] { linked }
        }, cancellationToken);
        RequireGood(reporting.ResponseHeader.ServiceResult);
        RequireStatuses(reporting.Results, UaStatusCodes.Good);
        var released = Changes((await NextDataAsync(client, id, cancellationToken)).NotificationMessage);
        if (released.Length != 1)
            throw new InvalidOperationException("The official sampling item did not resume as one reporting notification.");
        RequireState(released[0], sourceTimestamp);
        var deletedItems = await client.DeleteMonitoredItemsAsync(new()
        {
            SubscriptionId = id,
            MonitoredItemIds = new[] { trigger, linked, UnknownId }
        }, cancellationToken);
        RequireGood(deletedItems.ResponseHeader.ServiceResult);
        RequireStatuses(deletedItems.Results, UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.BadMonitoredItemIdInvalid);
        var staleItem = await client.SetMonitoringModeAsync(new()
        {
            SubscriptionId = id,
            MonitoringMode = MonitoringMode.Reporting,
            MonitoredItemIds = new[] { trigger, linked }
        }, cancellationToken);
        RequireGood(staleItem.ResponseHeader.ServiceResult);
        RequireStatuses(staleItem.Results, UaStatusCodes.BadMonitoredItemIdInvalid, UaStatusCodes.BadMonitoredItemIdInvalid);
        var deleted = await client.DeleteSubscriptionsAsync(new() { SubscriptionIds = new[] { id, UnknownId } }, cancellationToken);
        RequireGood(deleted.ResponseHeader.ServiceResult);
        RequireStatuses(deleted.Results, UaStatusCodes.Good, UaStatusCodes.BadSubscriptionIdInvalid);
        var staleSubscription = await client.SetPublishingModeAsync(new() { PublishingEnabled = true, SubscriptionIds = new[] { id } }, cancellationToken);
        RequireGood(staleSubscription.ResponseHeader.ServiceResult);
        RequireStatuses(staleSubscription.Results, UaStatusCodes.BadSubscriptionIdInvalid);
        try { await client.PublishAsync(new PublishRequest(), cancellationToken); }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadNoSubscription)
        {
            await WriteAsync(client, triggerId, OriginalValue, cancellationToken);
            var read = await client.ReadAsync(new()
            {
                TimestampsToReturn = TimestampsToReturn.Neither,
                NodesToRead = new[] { new ReadValueId { NodeId = triggerId, AttributeId = UaAttributeIds.Value } }
            }, cancellationToken);
            RequireGood(read.ResponseHeader.ServiceResult);
            if (read.Results is not { Length: 1 } || read.Results[0].StatusCode != UaStatusCodes.Good || read.Results[0].Value?.GetDouble() != OriginalValue)
                throw new InvalidOperationException("The official session did not recover its business value after subscription deletion.");
            Console.WriteLine("SubscriptionServiceVerification: independent client; monitoring, triggering, publish, republish, acknowledgement and deletion passed.");
            return;
        }
        throw new InvalidOperationException("The official server accepted Publish after its last subscription was deleted.");
    }

    /// <summary>同一采样参数用于创建及修改，队列保留触发前的真实样本。</summary>
    private static MonitoringParameters Parameters(uint handle)
        => new() { ClientHandle = handle, SamplingInterval = 0, QueueSize = 4, DiscardOldest = true };

    /// <summary>创建监控项时明确节点属性与模式，不能把节点读取成功当成订阅成功。</summary>
    private static MonitoredItemCreateRequest Item(UaNodeId id, uint handle, MonitoringMode mode)
        => new()
        {
            ItemToMonitor = new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value },
            MonitoringMode = mode,
            RequestedParameters = Parameters(handle)
        };

    /// <summary>跳过合法空保活但保留有界尝试，返回值必须含实际数据及非零通知序号。</summary>
    private static async Task<PublishResponse> NextDataAsync(IUaServiceTransport client, uint id, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var response = await client.PublishAsync(new PublishRequest(), cancellationToken);
            RequireGood(response.ResponseHeader.ServiceResult);
            if (response.SubscriptionId != id || response.NotificationMessage.SequenceNumber == 0 || response.NotificationMessage.PublishTime == default)
                throw new InvalidOperationException("The official Publish returned invalid subscription or message metadata.");
            if (response.NotificationMessage.NotificationData is { Length: > 0 }) return response;
        }
        throw new InvalidOperationException("The official subscription did not produce the expected data notification.");
    }

    /// <summary>解码真实线上扩展通知，任何额外通知类型或空数据变化均视为不符。</summary>
    private static MonitoredItemNotification[] Changes(NotificationMessage message)
    {
        if (message.NotificationData is not { Length: 1 } data
            || UaMessageEncoding.DecodeExtension(data[0]) is not DataChangeNotification { MonitoredItems.Length: > 0 } change)
            throw new InvalidOperationException("The official Publish did not contain the expected data-change body.");
        return change.MonitoredItems;
    }

    /// <summary>品质、双时标、标量类型与实际值共同证明通知来自真实节点采样。</summary>
    private static void RequireValue(MonitoredItemNotification item, uint handle, double expected)
    {
        if (item.ClientHandle != handle || item.Value.StatusCode != UaStatusCodes.Good
            || !item.Value.SourceTimestamp.HasValue || !item.Value.ServerTimestamp.HasValue
            || item.Value.Value is not { Type: UaBuiltInType.Double, IsArray: false } value || value.GetDouble() != expected)
            throw new InvalidOperationException("The official data-change notification lost its handle, quality, timestamps or Double value.");
    }

    /// <summary>状态通知保留公开读取的来源时间存在性；动态刷新和独立来源时钟不要求与服务器时标排序。</summary>
    private static void RequireState(MonitoredItemNotification item, DateTime? sourceTimestamp)
    {
        if (item.ClientHandle != LinkedHandle || item.Value.StatusCode != UaStatusCodes.Good
            || !item.Value.ServerTimestamp.HasValue || item.Value.SourceTimestamp.HasValue != sourceTimestamp.HasValue
            || item.Value.Value is not { Type: UaBuiltInType.Int32, IsArray: false } value || value.GetInt32() != (int)ServerState.Running)
            throw new InvalidOperationException($"The official linked item is incorrect: handle={item.ClientHandle}, status={item.Value.StatusCode}, "
                + $"source={item.Value.SourceTimestamp}, server={item.Value.ServerTimestamp}, value={item.Value.Value}.");
    }

    /// <summary>未确认消息的序号、发布时间及完整独占扩展正文字节必须保持不变。</summary>
    private static async Task RequireReplayAsync(IUaServiceTransport client, uint id, NotificationMessage original, CancellationToken cancellationToken)
    {
        var replay = await client.RepublishAsync(new() { SubscriptionId = id, RetransmitSequenceNumber = original.SequenceNumber }, cancellationToken);
        RequireGood(replay.ResponseHeader.ServiceResult);
        var message = replay.NotificationMessage;
        if (message.SequenceNumber != original.SequenceNumber || message.PublishTime != original.PublishTime
            || message.NotificationData is not { Length: 1 } body || original.NotificationData is not { Length: 1 } expected
            || body[0].EncodingId != expected[0].EncodingId || body[0].Encoding != expected[0].Encoding
            || body[0].Body == null || expected[0].Body == null || !body[0].Body.AsSpan().SequenceEqual(expected[0].Body))
            throw new InvalidOperationException("The official Republish did not preserve the original notification bytes and metadata.");
    }

    /// <summary>确认后必须精确丢失原消息，不能用任意错误或空重传作为成功。</summary>
    private static async Task RequireMissingReplayAsync(IUaServiceTransport client, uint id, uint sequence, CancellationToken cancellationToken)
    {
        try { await client.RepublishAsync(new() { SubscriptionId = id, RetransmitSequenceNumber = sequence }, cancellationToken); }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadMessageNotAvailable) { return; }
        throw new InvalidOperationException("The official server retained an acknowledged message in its retransmission queue.");
    }

    /// <summary>同批合法及未知订阅分别返回状态，错误项不能回滚合法发布状态。</summary>
    private static async Task SetPublishingAsync(IUaServiceTransport client, uint id, bool enabled, CancellationToken cancellationToken)
    {
        var response = await client.SetPublishingModeAsync(new() { PublishingEnabled = enabled, SubscriptionIds = new[] { id, UnknownId } }, cancellationToken);
        RequireGood(response.ResponseHeader.ServiceResult);
        RequireStatuses(response.Results, UaStatusCodes.Good, UaStatusCodes.BadSubscriptionIdInvalid);
    }

    /// <summary>每次真实写入同时检查服务与逐项结果，不以发送成功推定节点发生变化。</summary>
    private static async Task WriteAsync(IUaServiceTransport client, UaNodeId id, double value, CancellationToken cancellationToken)
    {
        var response = await client.WriteAsync(new()
        {
            NodesToWrite = new[] {
            new WriteValue { NodeId = id, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromDouble(value)) }
        }
        }, cancellationToken);
        RequireGood(response.ResponseHeader.ServiceResult);
        RequireStatuses(response.Results, UaStatusCodes.Good);
    }

    /// <summary>结果数量、顺序及精确状态均属于协议断言，空结果不算通过。</summary>
    private static void RequireStatuses(uint[]? actual, params uint[] expected)
    {
        if (actual == null || !actual.AsSpan().SequenceEqual(expected))
            throw new InvalidOperationException("The official subscription service returned incorrect per-item statuses: "
                + (actual == null ? "null" : string.Join(",", actual.Select(value => value.ToString("X8")))) + ".");
    }

    /// <summary>订阅服务头必须准确成功，逐项成功不能替代服务级失败。</summary>
    private static void RequireGood(uint status)
    {
        if (status != UaStatusCodes.Good) throw new UaException(status, "The official subscription service failed.");
    }
}
