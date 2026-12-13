using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace TOpcUa.InteropReference;

/// <summary>官方Classic引擎经公开订阅API验证自动发布、确认、会话恢复或重建及远端资源删除。</summary>
internal static class OfficialClassicSubscriptionVerification
{
    /// <summary>基础会话场景使用的原始业务值，所有验证结束前恢复。</summary>
    private const double OriginalValue = 42.5;
    /// <summary>首次真实写入验证自动发布与原始服务器监控项的连续性。</summary>
    private const double ChangedValue = 52.5;
    /// <summary>连接仍有效时重连后的独立数据值。</summary>
    private const double LiveRecoveredValue = 62.5;
    /// <summary>关闭旧通道后恢复的独立数据值，与初值及前次变化均不同。</summary>
    private const double DisconnectedRecoveredValue = 72.5;

    /// <summary>Session生命周期由宿主拥有，本场景只创建和清理自身Classic订阅及监控项。</summary>
    internal static async Task VerifyAsync(ISession session, NodeId nodeId, ITelemetryContext telemetry, CancellationToken cancellationToken)
    {
        await WriteAsync(session, nodeId, OriginalValue, cancellationToken);
        var beforeCount = session.SubscriptionCount;
        using var subscription = new Subscription(telemetry)
        {
            PublishingInterval = 20,
            KeepAliveCount = 2,
            LifetimeCount = 1000,
            PublishingEnabled = true,
            TimestampsToReturn = TimestampsToReturn.Both
        };
        var item = new MonitoredItem(telemetry)
        {
            StartNodeId = nodeId,
            AttributeId = Attributes.Value,
            MonitoringMode = MonitoringMode.Reporting,
            SamplingInterval = 0,
            QueueSize = 4,
            DiscardOldest = true
        };
        var observer = new OfficialClassicSubscriptionObserver(subscription, item);
        var registered = session.AddSubscription(subscription);
        if (!registered) throw new InvalidOperationException("The official Classic subscription could not be registered.");
        session.Notification += observer.OnNotification;
        try
        {
            await subscription.CreateAsync(cancellationToken);
            subscription.AddItem(item);
            await subscription.ApplyChangesAsync(cancellationToken);
            await VerifyPendingCreateObservationAsync(session, subscription, item, cancellationToken);
            var first = await NextValueAsync(observer, OriginalValue, cancellationToken);
            if (!subscription.Created || !item.Created || first.SubscriptionId != subscription.Id || first.MonitoredItemId != item.ServerId
                || first.ClientHandle != item.ClientHandle || session.SubscriptionCount != beforeCount + 1 || session.GoodPublishRequestCount == 0)
                throw new InvalidOperationException("The official Classic subscription did not establish its actual server resources.");
            await WriteAsync(session, nodeId, ChangedValue, cancellationToken);
            var changed = await NextValueAsync(observer, ChangedValue, cancellationToken);
            RequireNext(first, changed);
            await NextKeepAliveAsync(observer, changed.SequenceNumber + 1, cancellationToken);
            await OfficialHighLevelSubscriptionVerification.RequireAcknowledgementAsync(session, first.SubscriptionId, first.SequenceNumber,
                token => NextKeepAliveAsync(observer, changed.SequenceNumber + 1, token), cancellationToken);
            await OfficialHighLevelSubscriptionVerification.RequireAcknowledgementAsync(session, changed.SubscriptionId, changed.SequenceNumber,
                token => NextKeepAliveAsync(observer, changed.SequenceNumber + 1, token), cancellationToken);
            if (Environment.GetEnvironmentVariable("OPCUA_INTEROP_SESSION_RECOVERY") == "true")
                changed = await RecoverAsync(session, nodeId, subscription, item, observer, changed, cancellationToken);
            if (!await session.RemoveSubscriptionAsync(subscription, cancellationToken))
                throw new InvalidOperationException("The official Classic subscription did not remove its registration.");
            registered = false;
            await RequireReplayFailureAsync(session, changed.SubscriptionId, changed.SequenceNumber, StatusCodes.BadSubscriptionIdInvalid, cancellationToken);
            await WriteAsync(session, nodeId, OriginalValue, cancellationToken);
            var restored = await session.ReadValueAsync(nodeId, cancellationToken);
            if (restored.StatusCode != StatusCodes.Good || restored.WrappedValue.GetDouble() != OriginalValue || session.SubscriptionCount != beforeCount)
                throw new InvalidOperationException("The official Classic subscription did not restore its business value and local ownership.");
        }
        finally
        {
            session.Notification -= observer.OnNotification;
            if (registered) await session.RemoveSubscriptionAsync(subscription, cancellationToken);
        }
        Console.WriteLine("ClassicSubscriptionVerification: official high-level Session; automatic publish, dispatch, acknowledgement, keepalive and deletion passed.");
    }

    /// <summary>用真实创建结果重现本地登记晚于初始回调的交错，同时确认错误句柄仍不能被登记结果接受。</summary>
    private static async Task VerifyPendingCreateObservationAsync(ISession session, Subscription subscription,
        MonitoredItem created, CancellationToken cancellationToken)
    {
        var pending = new MonitoredItem(created, copyClientHandle: true);
        if (pending.ServerId != 0 || pending.Created || created.ServerId == 0)
            throw new InvalidOperationException("The Classic observer creation-order regression did not begin with an unregistered local item.");
        var observer = new OfficialClassicSubscriptionObserver(subscription, pending);
        var now = DateTimeUtc.Now;
        var change = new MonitoredItemNotification
        {
            ClientHandle = pending.ClientHandle,
            Value = new DataValue(Variant.From(OriginalValue), StatusCodes.Good, now, now)
        };
        var message = new NotificationMessage
        {
            SequenceNumber = 1,
            PublishTime = now,
            NotificationData = new[] { new ExtensionObject(new DataChangeNotification { MonitoredItems = new[] { change } }) }
        };
        var notification = new NotificationEventArgs(subscription, message, default);
        observer.OnNotification(session, notification);
        created.Snapshot(out var registered);
        pending.Restore(registered);
        var observed = await observer.ReadAsync(cancellationToken);
        if (observed.SubscriptionId != subscription.Id || observed.MonitoredItemId != created.ServerId
            || observed.ClientHandle != created.ClientHandle || observed.Value != OriginalValue || observed.SequenceNumber != 1)
            throw new InvalidOperationException("The Classic observer lost the initial callback while local creation completed.");
        var invalid = new OfficialClassicSubscriptionObserver(subscription, pending);
        var unrelated = new MonitoredItemNotification
        {
            ClientHandle = pending.ClientHandle == uint.MaxValue ? pending.ClientHandle - 1 : pending.ClientHandle + 1,
            Value = change.Value
        };
        var invalidMessage = new NotificationMessage
        {
            SequenceNumber = message.SequenceNumber,
            PublishTime = message.PublishTime,
            NotificationData = new[] { new ExtensionObject(new DataChangeNotification { MonitoredItems = new[] { unrelated } }) }
        };
        invalid.OnNotification(session, new NotificationEventArgs(subscription, invalidMessage, default));
        try
        {
            await invalid.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException error) when (error.InnerException is InvalidOperationException)
        {
            return;
        }
        throw new InvalidOperationException("The Classic observer accepted an unrelated client handle after local registration.");
    }

    /// <summary>普通身份保留远端身份；匿名Sign重建会话后按实际转移或重建结果核对订阅，客户端对象继续消费后继变化。</summary>
    private static async Task<OfficialSubscriptionObserver.Observation> RecoverAsync(ISession session, NodeId nodeId,
        Subscription subscription, MonitoredItem item, OfficialClassicSubscriptionObserver observer,
        OfficialSubscriptionObserver.Observation previous, CancellationToken cancellationToken)
    {
        var recreate = session.Identity.TokenType == UserTokenType.Anonymous
            && session.ConfiguredEndpoint.Description.SecurityMode == MessageSecurityMode.Sign;
        foreach (var disconnected in new[] { false, true })
        {
            var sessionId = session.SessionId;
            var subscriptionId = subscription.Id;
            var itemId = item.ServerId;
            if (disconnected) await session.TransportChannel.CloseAsync(cancellationToken);
            await session.ReconnectAsync(null, null, cancellationToken);
            if (!subscription.Created || !item.Created || session.SessionId.IsNull
                || recreate == (session.SessionId == sessionId)
                || !recreate && (subscription.Id != subscriptionId || item.ServerId != itemId))
                throw new InvalidOperationException("The official Classic reconnect did not preserve or recreate its exact remote resources.");
            var expected = disconnected ? DisconnectedRecoveredValue : LiveRecoveredValue;
            await WriteAsync(session, nodeId, expected, cancellationToken);
            var current = await OfficialHighLevelSubscriptionVerification.NextRecoveredAsync(observer.ReadAsync, expected, previous, recreate, cancellationToken);
            if (current.SubscriptionId != subscription.Id || current.MonitoredItemId != item.ServerId)
                throw new InvalidOperationException("The official Classic recovered publish pump lost its actual remote resources.");
            await NextKeepAliveAsync(observer, current.SequenceNumber + 1, cancellationToken);
            await OfficialHighLevelSubscriptionVerification.RequireAcknowledgementAsync(session, current.SubscriptionId, current.SequenceNumber,
                token => NextKeepAliveAsync(observer, current.SequenceNumber + 1, token), cancellationToken);
            previous = current;
        }
        Console.WriteLine("ClassicSubscriptionLifecycleVerification: official high-level Session; live and disconnected reconnection restored session and monitored ownership with automatic publication.");
        return previous;
    }

    /// <summary>数据变化必须沿当前远端资源继续递增序号，不能把重建或句柄替换误认为恢复。</summary>
    private static void RequireNext(OfficialSubscriptionObserver.Observation previous, OfficialSubscriptionObserver.Observation current)
    {
        if (current.SubscriptionId != previous.SubscriptionId || current.MonitoredItemId != previous.MonitoredItemId
            || current.ClientHandle != previous.ClientHandle || current.SequenceNumber != previous.SequenceNumber + 1)
            throw new InvalidOperationException("The official Classic publish pump changed its monitored ownership or sequence.");
    }

    /// <summary>只跳过有界合法保活，第一个数据通知必须对应当前真实Write。</summary>
    private static async Task<OfficialSubscriptionObserver.Observation> NextValueAsync(OfficialClassicSubscriptionObserver observer,
        double expected, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var current = await observer.ReadAsync(cancellationToken);
            if (!current.Value.HasValue) continue;
            if (current.Value.Value != expected || current.ValueIndex != 0 || current.ValueCount != 1)
                throw new InvalidOperationException("The official Classic publish pump dispatched an unexpected Double value.");
            return current;
        }
        throw new InvalidOperationException("The official Classic publish pump did not dispatch its expected data value.");
    }

    /// <summary>准确后继保活证明自动泵仍在请求；确认到达需另行检查服务端的重传状态。</summary>
    private static async Task NextKeepAliveAsync(OfficialClassicSubscriptionObserver observer, uint sequence, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var current = await observer.ReadAsync(cancellationToken);
            if (current.Value.HasValue || current.SequenceNumber > sequence)
                throw new InvalidOperationException("The official Classic publish pump dispatched duplicate data or skipped its keepalive sequence.");
            if (current.SequenceNumber == sequence) return;
        }
        throw new InvalidOperationException("The official Classic publish pump did not dispatch its next keepalive.");
    }

    /// <summary>标准重传验证删除后的远端错误状态，不手工驱动Publish。</summary>
    private static async Task RequireReplayFailureAsync(ISession session, uint id, uint sequence, StatusCode expected, CancellationToken cancellationToken)
    {
        try { await session.RepublishAsync(null, id, sequence, cancellationToken); }
        catch (ServiceResultException error) when (error.StatusCode == expected) { return; }
        throw new InvalidOperationException("The official Classic publish pump did not acknowledge or delete its remote resources.");
    }

    /// <summary>真实写入同时核对服务级与逐项结果，通知值由自动事件独立确认。</summary>
    private static async Task WriteAsync(ISession session, NodeId nodeId, double value, CancellationToken cancellationToken)
    {
        var response = await session.WriteAsync(null, new[] { new WriteValue { NodeId = nodeId, AttributeId = Attributes.Value,
            Value = new DataValue(Variant.From(value)) } }, cancellationToken);
        if (response.ResponseHeader.ServiceResult != StatusCodes.Good || response.Results.Count != 1 || response.Results[0] != StatusCodes.Good)
            throw new InvalidOperationException("The official Classic subscription write did not succeed exactly.");
    }
}
