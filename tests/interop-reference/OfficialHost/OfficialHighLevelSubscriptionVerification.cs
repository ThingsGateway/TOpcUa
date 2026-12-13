using System;
using System.Threading;
using System.Threading.Tasks;

using MonitoredItemOptions = Opc.Ua.Client.Subscriptions.MonitoredItems.MonitoredItemOptions;
using SubscriptionOptions = Opc.Ua.Client.Subscriptions.SubscriptionOptions;

namespace TOpcUa.InteropReference;

/// <summary>官方公开V2订阅管理器独立完成自动Publish、确认、会话恢复或重建和标准删除。</summary>
internal static class OfficialHighLevelSubscriptionVerification
{
    /// <summary>高层Session基础流程期望的原始值，结束前恢复并独立读回。</summary>
    private const double OriginalValue = 42.5;
    /// <summary>通过真实Write引起的单次变化，不能由客户端回调直接伪造。</summary>
    private const double ChangedValue = 52.5;
    /// <summary>原连接仍存活时恢复后的独立业务变化。</summary>
    private const double LiveRecoveredValue = 62.5;
    /// <summary>关闭旧通道后恢复的业务变化，不能被前一通知重复满足。</summary>
    private const double DisconnectedRecoveredValue = 72.5;

    /// <summary>不调用原始Publish服务；所有通知和保活仅来自官方自动消费泵。</summary>
    internal static async Task VerifyAsync(ISession session, NodeId nodeId, CancellationToken cancellationToken)
    {
        if (!session.TryGetSubscriptionManager(out var manager))
            throw new InvalidOperationException("The official high-level session did not expose the configured V2 subscription manager.");
        await WriteAsync(session, nodeId, OriginalValue, cancellationToken);
        var beforeCount = manager.Count;
        var previousPooling = manager.PoolNotifications;
        manager.PoolNotifications = true;
        var observer = new OfficialSubscriptionObserver();
        var options = new OptionsMonitor<SubscriptionOptions>(new()
        {
            PublishingInterval = TimeSpan.FromMilliseconds(20),
            KeepAliveCount = 2,
            LifetimeCount = 1000,
            PublishingEnabled = true,
            DisableUnboundedItemMode = true
        });
        var subscription = manager.Add(observer, options);
        try
        {
            if (!subscription.MonitoredItems.TryAdd("interop-setpoint", new OptionsMonitor<MonitoredItemOptions>(new()
            {
                StartNodeId = nodeId,
                AttributeId = Attributes.Value,
                TimestampsToReturn = TimestampsToReturn.Both,
                MonitoringMode = MonitoringMode.Reporting,
                SamplingInterval = TimeSpan.Zero,
                QueueSize = 4,
                DiscardOldest = true
            }), out var item)
                || item == null)
                throw new InvalidOperationException("The official high-level monitor could not be registered.");
            var first = await NextValueAsync(observer, OriginalValue, cancellationToken);
            if (!subscription.Created || !item.Created || item.ServerId != first.MonitoredItemId || item.ClientHandle != first.ClientHandle
                || manager.Count != beforeCount + 1 || manager.GoodPublishRequestCount == 0)
                throw new InvalidOperationException("The official high-level subscription did not create its actual server resources.");
            await WriteAsync(session, nodeId, ChangedValue, cancellationToken);
            var changed = await NextValueAsync(observer, ChangedValue, cancellationToken);
            if (changed.SubscriptionId != first.SubscriptionId || changed.MonitoredItemId != first.MonitoredItemId
                || changed.ClientHandle != first.ClientHandle || changed.SequenceNumber != first.SequenceNumber + 1)
                throw new InvalidOperationException("The official publish pump restarted or replaced the original monitored resource.");
            var keepalive = await NextKeepAliveAsync(observer, changed.SequenceNumber + 1, cancellationToken);
            if (keepalive.PublishTime == default)
                throw new InvalidOperationException("The official publish pump did not preserve keepalive metadata.");
            await RequireAcknowledgementAsync(session, first.SubscriptionId, first.SequenceNumber,
                token => NextKeepAliveAsync(observer, changed.SequenceNumber + 1, token), cancellationToken);
            await RequireAcknowledgementAsync(session, first.SubscriptionId, changed.SequenceNumber,
                token => NextKeepAliveAsync(observer, changed.SequenceNumber + 1, token), cancellationToken);
            if (Environment.GetEnvironmentVariable("OPCUA_INTEROP_SESSION_RECOVERY") == "true")
            {
                var recreate = session.Identity.TokenType == UserTokenType.Anonymous
                    && session.ConfiguredEndpoint.Description.SecurityMode == MessageSecurityMode.Sign;
                foreach (var disconnected in new[] { false, true })
                {
                    var sessionId = session.SessionId;
                    if (disconnected) await session.TransportChannel.CloseAsync(cancellationToken);
                    await session.ReconnectAsync(null, null, cancellationToken);
                    if (session.SessionId.IsNull || recreate == (session.SessionId == sessionId))
                        throw new InvalidOperationException("The official V2 reconnect did not preserve or recreate its session identity.");
                    if (!subscription.Created || !item.Created)
                        throw new InvalidOperationException("The official V2 reconnect did not restore its monitored resources.");
                    var expected = disconnected ? DisconnectedRecoveredValue : LiveRecoveredValue;
                    await WriteAsync(session, nodeId, expected, cancellationToken);
                    var recovered = await NextRecoveredAsync(observer.ReadAsync, expected, changed, recreate, cancellationToken);
                    if (recovered.MonitoredItemId != item.ServerId)
                        throw new InvalidOperationException("The official V2 recovered publish pump lost the actual monitored item.");
                    await NextKeepAliveAsync(observer, recovered.SequenceNumber + 1, cancellationToken);
                    await RequireAcknowledgementAsync(session, recovered.SubscriptionId, recovered.SequenceNumber,
                        token => NextKeepAliveAsync(observer, recovered.SequenceNumber + 1, token), cancellationToken);
                    changed = recovered;
                }
                Console.WriteLine("HighLevelSubscriptionLifecycleVerification: official V2 subscription; live and disconnected reconnection restored session and monitored ownership with automatic publication.");
            }
            options.Configure(current => current with { Disabled = true });
            await observer.WaitDeletedAsync(cancellationToken);
            await RequireReplayFailureAsync(session, changed.SubscriptionId, changed.SequenceNumber, StatusCodes.BadSubscriptionIdInvalid, cancellationToken);
            await WriteAsync(session, nodeId, OriginalValue, cancellationToken);
            var restored = await session.ReadValueAsync(nodeId, cancellationToken);
            if (restored.StatusCode != StatusCodes.Good || restored.WrappedValue.GetDouble() != OriginalValue)
                throw new InvalidOperationException("The official high-level subscription verification did not restore its business value.");
        }
        finally
        {
            try { await subscription.DisposeAsync(); }
            finally { manager.PoolNotifications = previousPooling; }
        }
        if (manager.Count != beforeCount)
            throw new InvalidOperationException("The official high-level subscription did not release its local registration.");
        Console.WriteLine("HighLevelSubscriptionVerification: official high-level Session; automatic publish, pooled dispatch, acknowledgement, keepalive and deletion passed.");
    }

    /// <summary>恢复在八秒内等准确数据；重连退避期间的合法旧保活不消耗数据预算，批量值仍须保持完整序号与位置。</summary>
    internal static async Task<OfficialSubscriptionObserver.Observation> NextRecoveredAsync(
        Func<CancellationToken, ValueTask<OfficialSubscriptionObserver.Observation>> read, double expected,
        OfficialSubscriptionObserver.Observation previous, bool recreatedSession, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var baseline = previous;
        var initial = false;
        while (true)
        {
            var current = await read(timeout.Token);
            if (!current.Value.HasValue) continue;
            var sameSubscription = current.SubscriptionId == previous.SubscriptionId;
            if (current.ClientHandle != previous.ClientHandle || !sameSubscription && !recreatedSession
                || sameSubscription && current.MonitoredItemId != previous.MonitoredItemId)
                throw new InvalidOperationException("The recovered automatic publish pump changed its monitored ownership.");
            if (current.Value.Value != expected)
            {
                if (initial || current.Value != previous.Value
                    || current.ValueIndex != 0 || current.SequenceNumber != (sameSubscription ? previous.SequenceNumber + 1 : 1))
                    throw new InvalidOperationException("The recovered automatic publish pump dispatched an unexpected initial or repeated value.");
                baseline = current;
                initial = true;
                continue;
            }
            var follows = initial
                ? current.SubscriptionId == baseline.SubscriptionId && current.MonitoredItemId == baseline.MonitoredItemId
                    && (current.SequenceNumber == baseline.SequenceNumber
                        ? current.ValueIndex == baseline.ValueIndex + 1 && current.ValueCount == baseline.ValueCount
                        : baseline.ValueIndex + 1 == baseline.ValueCount && current.ValueIndex == 0
                            && current.SequenceNumber == baseline.SequenceNumber + 1)
                : current.ValueIndex == 0 && current.SequenceNumber == (sameSubscription ? previous.SequenceNumber + 1 : 1);
            if (!follows || current.ValueIndex + 1 != current.ValueCount)
                throw new InvalidOperationException("The recovered automatic publish pump lost an initial value or reset its sequence.");
            return current;
        }
    }

    /// <summary>只跳过有界合法保活，第一个数据消息必须匹配当前真实业务变化。</summary>
    private static async Task<OfficialSubscriptionObserver.Observation> NextValueAsync(OfficialSubscriptionObserver observer,
        double expected, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var value = await observer.ReadAsync(cancellationToken);
            if (!value.Value.HasValue) continue;
            if (value.Value.Value != expected || value.ValueIndex != 0 || value.ValueCount != 1)
                throw new InvalidOperationException("The official publish pump dispatched an unexpected monitored value.");
            return value;
        }
        throw new InvalidOperationException("The official publish pump did not dispatch the expected monitored value.");
    }

    /// <summary>合法后继保活证明自动泵继续工作；并发预提交的请求不保证已经携带前一数据消息的确认。</summary>
    private static async Task<OfficialSubscriptionObserver.Observation> NextKeepAliveAsync(OfficialSubscriptionObserver observer,
        uint expectedSequence, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var value = await observer.ReadAsync(cancellationToken);
            if (value.Value.HasValue)
                throw new InvalidOperationException("The official publish pump dispatched an unexpected duplicate data value.");
            if (value.SequenceNumber == expectedSequence) return value;
            if (value.SequenceNumber > expectedSequence)
                throw new InvalidOperationException("The official publish pump skipped an unexpected notification sequence.");
        }
        throw new InvalidOperationException("The official publish pump did not deliver its next keepalive.");
    }

    /// <summary>在自动泵推进期间等待服务端移除准确消息；只接受真实确认后的标准重传拒绝，不代发确认或依赖固定睡眠。</summary>
    internal static async Task RequireAcknowledgementAsync(ISession session, uint id, uint sequence,
        Func<CancellationToken, Task> waitForKeepAlive, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var pending = 0;
        while (true)
        {
            RepublishResponse replay;
            try { replay = await session.RepublishAsync(null, id, sequence, timeout.Token); }
            catch (ServiceResultException error) when (error.StatusCode == StatusCodes.BadMessageNotAvailable)
            {
                if (pending != 0)
                    Console.WriteLine($"AutomaticAcknowledgementVerification: subscription={id}; sequence={sequence}; pendingObservations={pending}; confirmed by exact BadMessageNotAvailable.");
                return;
            }
            if (replay.ResponseHeader.ServiceResult != StatusCodes.Good || replay.NotificationMessage.SequenceNumber != sequence
                || replay.NotificationMessage.PublishTime == default || replay.NotificationMessage.NotificationData.Count == 0)
                throw new InvalidOperationException("The pending automatic acknowledgement returned an unrelated or empty replay.");
            pending++;
            await waitForKeepAlive(timeout.Token);
        }
    }

    /// <summary>标准重传检查删除后的准确错误状态，绝不手工发送Publish及确认。</summary>
    private static async Task RequireReplayFailureAsync(ISession session, uint id, uint sequence, StatusCode expected,
        CancellationToken cancellationToken)
    {
        try { await session.RepublishAsync(null, id, sequence, cancellationToken); }
        catch (ServiceResultException error) when (error.StatusCode == expected) { return; }
        throw new InvalidOperationException("The official publish pump did not acknowledge or delete its server resources.");
    }

    /// <summary>服务和逐项写入结果均必须成功，副作用随后由官方回调或独立Read确认。</summary>
    private static async Task WriteAsync(ISession session, NodeId nodeId, double value, CancellationToken cancellationToken)
    {
        var response = await session.WriteAsync(null, new[] { new WriteValue { NodeId = nodeId, AttributeId = Attributes.Value,
            Value = new DataValue(Variant.From(value)) } }, cancellationToken);
        if (response.ResponseHeader.ServiceResult != StatusCodes.Good || response.Results.Count != 1 || response.Results[0] != StatusCodes.Good)
            throw new InvalidOperationException("The official high-level subscription write did not succeed exactly.");
    }
}
