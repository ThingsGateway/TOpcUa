using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.InteropIndependent;

/// <summary>只用新驱动公开入口在官方服务器检查在线迁移、断线恢复和旧挑战拒绝，订阅正文必须跨通道保留。</summary>
internal static class SessionRecoveryVerification
{
    /// <summary>恢复过程保留同一业务句柄，不能通过重建监控项生成相似通知替代原订阅。</summary>
    private const uint ClientHandle = 23;
    /// <summary>基础互通流程已提交的确定值，恢复不能重新安装服务器初值。</summary>
    private const double OriginalValue = 44.5;
    /// <summary>断线恢复之后真实写入的不同值，证明恢复后仍可采样和发布。</summary>
    private const double ChangedValue = 48.5;

    /// <summary>借用原客户端，恢复得到的新通道、快照及最终订阅均在当前流程退出前释放。</summary>
    internal static async Task VerifyAsync(UaClient original, UaNodeId nodeId, CancellationToken cancellationToken)
    {
        var token = original.AuthenticationToken;
        var created = await original.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 2,
            RequestedLifetimeCount = 1000,
            PublishingEnabled = true
        }, cancellationToken);
        RequireGood(created.ResponseHeader.ServiceResult);
        var id = created.SubscriptionId;
        if (id == 0 || token.IsNull)
            throw new InvalidOperationException("The official recovery fixture did not establish subscription and session identities.");
        var monitored = await original.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = id,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest {
                ItemToMonitor = new ReadValueId { NodeId = nodeId, AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = ClientHandle, SamplingInterval = 0, QueueSize = 4, DiscardOldest = true }
            } }
        }, cancellationToken);
        RequireGood(monitored.ResponseHeader.ServiceResult);
        if (monitored.Results is not { Length: 1 } || monitored.Results[0].StatusCode != UaStatusCodes.Good || monitored.Results[0].MonitoredItemId == 0)
            throw new InvalidOperationException("The official recovery monitored item was not created.");
        var first = await NextDataAsync(original, id, OriginalValue, cancellationToken);
        if (original.Security?.SecurityMode == MessageSecurityMode.Sign && original.UserIdentity == null && original.CertificateIdentity == null)
        {
            await VerifyAnonymousSignRefusalAsync(original, nodeId, id, first, cancellationToken);
            return;
        }
        using var stale = original.CaptureSessionRecovery();
        await using var live = await original.ReconnectAsync(cancellationToken);
        if (live.AuthenticationToken != token)
            throw new InvalidOperationException("Live recovery replaced the original official session.");
        await RequireReplayAsync(live, id, first, cancellationToken);
        try { await ReadAsync(original, nodeId, OriginalValue, cancellationToken); }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadSecureChannelIdInvalid)
        {
            await ReadAsync(live, nodeId, OriginalValue, cancellationToken);
            await using var rejected = NewClient(live);
            await rejected.ConnectAsync(live.Endpoint!.AbsoluteUri, cancellationToken);
            try { await rejected.RecoverSessionAsync(stale, cancellationToken); }
            catch (UaException failure) when (failure.StatusCode == UaStatusCodes.BadApplicationSignatureInvalid)
            {
                if (!rejected.AuthenticationToken.IsNull)
                    throw new InvalidOperationException("The stale recovery retained authentication after rejection.");
                await ReadAsync(live, nodeId, OriginalValue, cancellationToken);
                await RequireReplayAsync(live, id, first, cancellationToken);
                using var recovery = live.CaptureSessionRecovery();
                await live.DisposeAsync();
                await using var disconnected = NewClient(original);
                await disconnected.ConnectAsync(original.Endpoint!.AbsoluteUri, cancellationToken);
                await disconnected.RecoverSessionAsync(recovery, cancellationToken);
                if (disconnected.AuthenticationToken != token)
                    throw new InvalidOperationException("Disconnected recovery replaced the original official session.");
                await ReadAsync(disconnected, nodeId, OriginalValue, cancellationToken);
                await RequireReplayAsync(disconnected, id, first, cancellationToken);
                await WriteAsync(disconnected, nodeId, ChangedValue, cancellationToken);
                var changed = await NextDataAsync(disconnected, id, ChangedValue, cancellationToken);
                if (changed.SequenceNumber != first.SequenceNumber + 1)
                    throw new InvalidOperationException("The official recovered subscription restarted its notification sequence.");
                await AcknowledgeAsync(disconnected, id, first, changed, cancellationToken);
                var deleted = await disconnected.DeleteSubscriptionsAsync(new() { SubscriptionIds = new[] { id } }, cancellationToken);
                RequireGood(deleted.ResponseHeader.ServiceResult);
                if (deleted.Results is not { Length: 1 } || deleted.Results[0] != UaStatusCodes.Good)
                    throw new InvalidOperationException("The official recovered subscription did not delete normally.");
                await WriteAsync(disconnected, nodeId, OriginalValue, cancellationToken);
                await ReadAsync(disconnected, nodeId, OriginalValue, cancellationToken);
                RequireGood((await disconnected.CloseSessionAsync(new() { DeleteSubscriptions = true }, cancellationToken)).ResponseHeader.ServiceResult);
                Console.WriteLine("SessionRecoveryVerification: independent client; live recovery, disconnected recovery, stale challenge rejection, acknowledgement and preserved subscription passed.");
                return;
            }
            throw new InvalidOperationException("The official server accepted a stale session recovery challenge.");
        }
        throw new InvalidOperationException("The official server accepted the previous channel after session recovery.");
    }

    /// <summary>只借用相同应用及用户身份，恢复不读取私有状态、不克隆服务器资源或重建逻辑会话。</summary>
    private static UaClient NewClient(UaClient source)
        => new()
        {
            ApplicationUri = source.ApplicationUri,
            Security = source.Security,
            UserIdentity = source.UserIdentity,
            CertificateIdentity = source.CertificateIdentity,
            OperationTimeout = source.OperationTimeout,
            TimeProvider = source.TimeProvider
        };

    /// <summary>匿名Sign迁移必须由官方服务精确拒绝，拒绝后的原订阅重传、发布及目标通道新建会话仍正常。</summary>
    private static async Task VerifyAnonymousSignRefusalAsync(UaClient original, UaNodeId nodeId, uint id, NotificationMessage first,
        CancellationToken cancellationToken)
    {
        using var recovery = original.CaptureSessionRecovery();
        await using var denied = NewClient(original);
        await denied.ConnectAsync(original.Endpoint!.AbsoluteUri, cancellationToken);
        try { await denied.RecoverSessionAsync(recovery, cancellationToken); }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadIdentityChangeNotSupported)
        {
            if (!denied.AuthenticationToken.IsNull)
                throw new InvalidOperationException("The anonymous Sign refusal retained authentication on the target channel.");
            await ReadAsync(original, nodeId, OriginalValue, cancellationToken);
            await RequireReplayAsync(original, id, first, cancellationToken);
            await WriteAsync(original, nodeId, ChangedValue, cancellationToken);
            var changed = await NextDataAsync(original, id, ChangedValue, cancellationToken);
            if (changed.SequenceNumber != first.SequenceNumber + 1)
                throw new InvalidOperationException("The anonymous Sign refusal changed the original subscription sequence.");
            await AcknowledgeAsync(original, id, first, changed, cancellationToken);
            var deleted = await original.DeleteSubscriptionsAsync(new() { SubscriptionIds = new[] { id } }, cancellationToken);
            RequireGood(deleted.ResponseHeader.ServiceResult);
            if (deleted.Results is not { Length: 1 } || deleted.Results[0] != UaStatusCodes.Good)
                throw new InvalidOperationException("The anonymous Sign owner could not delete its preserved subscription.");
            await WriteAsync(original, nodeId, OriginalValue, cancellationToken);
            await denied.OpenSessionAsync(cancellationToken);
            if (denied.AuthenticationToken == original.AuthenticationToken)
                throw new InvalidOperationException("The anonymous Sign target reused the original authentication token.");
            await ReadAsync(denied, nodeId, OriginalValue, cancellationToken);
            RequireGood((await denied.CloseSessionAsync(new() { DeleteSubscriptions = true }, cancellationToken)).ResponseHeader.ServiceResult);
            RequireGood((await original.CloseSessionAsync(new() { DeleteSubscriptions = true }, cancellationToken)).ResponseHeader.ServiceResult);
            Console.WriteLine("AnonymousSignRecoveryVerification: independent client; exact refusal and preserved original session passed.");
            return;
        }
        throw new InvalidOperationException("The official server allowed anonymous recovery to a Sign-only SecureChannel.");
    }

    /// <summary>恢复后准确确认原消息且拒绝重复确认，确认不能清除其它尚未确认的通知。</summary>
    private static async Task AcknowledgeAsync(UaClient client, uint id, NotificationMessage first, NotificationMessage changed,
        CancellationToken cancellationToken)
    {
        var response = await client.PublishAsync(new()
        {
            SubscriptionAcknowledgements = new[] {
            new SubscriptionAcknowledgement { SubscriptionId = id, SequenceNumber = first.SequenceNumber },
            new SubscriptionAcknowledgement { SubscriptionId = id, SequenceNumber = first.SequenceNumber }
        }
        }, cancellationToken);
        RequireGood(response.ResponseHeader.ServiceResult);
        if (response.SubscriptionId != id || response.Results is not { Length: 2 } results || results[0] != UaStatusCodes.Good
            || results[1] != UaStatusCodes.BadSequenceNumberUnknown || response.AvailableSequenceNumbers == null
            || Array.IndexOf(response.AvailableSequenceNumbers, first.SequenceNumber) >= 0
            || Array.IndexOf(response.AvailableSequenceNumbers, changed.SequenceNumber) < 0)
            throw new InvalidOperationException("The official recovered subscription did not preserve its acknowledgement state.");
        try { await client.RepublishAsync(new() { SubscriptionId = id, RetransmitSequenceNumber = first.SequenceNumber }, cancellationToken); }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadMessageNotAvailable)
        {
            await RequireReplayAsync(client, id, changed, cancellationToken);
            return;
        }
        throw new InvalidOperationException("The official recovered subscription retransmitted an acknowledged message.");
    }

    /// <summary>实际发布必须保留订阅身份、类型、句柄、双时标和确定值，不能把空保活当成数据。</summary>
    private static async Task<NotificationMessage> NextDataAsync(UaClient client, uint id, double expected, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var response = await client.PublishAsync(new PublishRequest(), cancellationToken);
            RequireGood(response.ResponseHeader.ServiceResult);
            if (response.SubscriptionId != id || response.NotificationMessage.SequenceNumber == 0 || response.NotificationMessage.PublishTime == default)
                throw new InvalidOperationException("The official recovery Publish returned incorrect message metadata.");
            if (response.NotificationMessage.NotificationData is not { Length: > 0 }) continue;
            if (response.NotificationMessage.NotificationData.Length != 1
                || UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData[0]) is not DataChangeNotification { MonitoredItems.Length: 1 } change
                || change.MonitoredItems[0] is not { ClientHandle: ClientHandle, Value.StatusCode: UaStatusCodes.Good } item
                || !item.Value.SourceTimestamp.HasValue || !item.Value.ServerTimestamp.HasValue
                || item.Value.Value is not { Type: UaBuiltInType.Double, IsArray: false } value || value.GetDouble() != expected)
                throw new InvalidOperationException("The official recovered notification did not preserve its monitored Double value.");
            return response.NotificationMessage;
        }
        throw new InvalidOperationException("The official recovered subscription did not produce the expected data.");
    }

    /// <summary>相同序号、发布时间、编码身份和正文必须原样恢复，不能以重新采样的等值结果代替未确认消息。</summary>
    private static async Task RequireReplayAsync(UaClient client, uint id, NotificationMessage original, CancellationToken cancellationToken)
    {
        var response = await client.RepublishAsync(new() { SubscriptionId = id, RetransmitSequenceNumber = original.SequenceNumber }, cancellationToken);
        RequireGood(response.ResponseHeader.ServiceResult);
        var actual = response.NotificationMessage;
        if (actual.SequenceNumber != original.SequenceNumber || actual.PublishTime != original.PublishTime
            || actual.NotificationData is not { Length: 1 } body || original.NotificationData is not { Length: 1 } expected
            || body[0].EncodingId != expected[0].EncodingId || body[0].Encoding != expected[0].Encoding
            || body[0].Body == null || expected[0].Body == null || !body[0].Body.AsSpan().SequenceEqual(expected[0].Body))
            throw new InvalidOperationException("The official session recovery changed its cached notification.");
    }

    /// <summary>业务读取同时确认服务、逐项状态、准确类型和值，不只检查恢复调用本身返回。</summary>
    private static async Task ReadAsync(UaClient client, UaNodeId nodeId, double expected, CancellationToken cancellationToken)
    {
        var response = await client.ReadAsync(new()
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = nodeId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good
            || response.Results[0].Value is not { Type: UaBuiltInType.Double, IsArray: false } value || value.GetDouble() != expected)
            throw new InvalidOperationException("The official recovered session did not preserve its business value.");
    }

    /// <summary>恢复后只提交一次写入，取消或失败不做不确定副作用重放。</summary>
    private static async Task WriteAsync(UaClient client, UaNodeId nodeId, double value, CancellationToken cancellationToken)
    {
        var response = await client.WriteAsync(new()
        {
            NodesToWrite = new[] {
            new WriteValue { NodeId = nodeId, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromDouble(value)) }
        }
        }, cancellationToken);
        RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } || response.Results[0] != UaStatusCodes.Good)
            throw new InvalidOperationException("The official recovered session did not commit its expected write.");
    }

    /// <summary>拒绝任意非Good服务头，恢复失败不能被正常模型或默认值掩盖。</summary>
    private static void RequireGood(uint status)
    {
        if (status != UaStatusCodes.Good) throw new UaException(status, "The official session recovery service failed.");
    }
}
