using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.InteropIndependent;

/// <summary>新Client在官方Server逐步验证活动及保留订阅的真实跨Session转移，不重建监控项或重放业务写入。</summary>
internal static class SubscriptionTransferVerification
{
    /// <summary>两次转移沿用同一业务句柄，不能以新建监控项替代旧资源。</summary>
    private const uint ClientHandle = 31;
    /// <summary>自有测试服务器不会分配的错误订阅身份。</summary>
    private const uint UnknownId = uint.MaxValue;
    /// <summary>前置流程写入的值，转移结束恢复并由原Session再次读回。</summary>
    private const double OriginalValue = 44.5;
    /// <summary>活动转移后提交的真实变化，检查原监控项继续报告。</summary>
    private const double ChangedValue = 50.5;
    /// <summary>关闭但保留订阅后的真实变化，检查新Session接管后的后继采样。</summary>
    private const double RetainedValue = 51.5;

    /// <summary>原客户端由调用方拥有，创建的三个目标Session、订阅及业务变化均在本流程内收尾。</summary>
    internal static async Task VerifyAsync(UaClient original, UaNodeId nodeId, CancellationToken cancellationToken)
    {
        await ReadAsync(original, nodeId, OriginalValue, cancellationToken);
        var created = await original.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 1000,
            RequestedMaxKeepAliveCount = 2,
            PublishingEnabled = true
        }, cancellationToken);
        RequireGood(created.ResponseHeader.ServiceResult);
        var id = created.SubscriptionId;
        if (id == 0 || id == UnknownId)
            throw new InvalidOperationException("The official transfer fixture returned an invalid subscription identity.");
        var monitored = await original.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = id,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = nodeId, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters {
                    ClientHandle = ClientHandle, SamplingInterval = 0, QueueSize = 4, DiscardOldest = true } } }
        }, cancellationToken);
        RequireGood(monitored.ResponseHeader.ServiceResult);
        if (monitored.Results is not { Length: 1 } || monitored.Results[0].StatusCode != UaStatusCodes.Good || monitored.Results[0].MonitoredItemId == 0)
            throw new InvalidOperationException("The official transfer monitored item was not established.");
        var first = await NextDataAsync(original, id, OriginalValue, cancellationToken);
        if (original.UserIdentity != null || original.CertificateIdentity != null)
        {
            await using var denied = NewClient(original, anonymous: true);
            await denied.ConnectAsync(original.Endpoint!.AbsoluteUri, cancellationToken);
            await denied.OpenSessionAsync(cancellationToken);
            await TransferAsync(denied, id, true, UaStatusCodes.BadUserAccessDenied, cancellationToken);
            await ReadAsync(denied, nodeId, OriginalValue, cancellationToken);
            await ReplayAsync(original, id, first, cancellationToken);
            RequireGood((await denied.CloseSessionAsync(new() { DeleteSubscriptions = true }, cancellationToken)).ResponseHeader.ServiceResult);
            Console.WriteLine("SubscriptionTransferIdentityVerification: independent client; distinct valid identity refused and original subscription preserved.");
        }
        await using var target = NewClient(original);
        await target.ConnectAsync(original.Endpoint!.AbsoluteUri, cancellationToken);
        await target.OpenSessionAsync(cancellationToken);
        if (target.AuthenticationToken.IsNull || target.AuthenticationToken == original.AuthenticationToken)
            throw new InvalidOperationException("The official transfer target reused the source session identity.");
        var transferred = await TransferAsync(target, id, true, UaStatusCodes.Good, cancellationToken);
        RequireAvailable(transferred.AvailableSequenceNumbers, first.SequenceNumber);
        await ReplayAsync(target, id, first, cancellationToken);
        await RequireReplayFailureAsync(original, id, first.SequenceNumber, UaStatusCodes.BadSubscriptionIdInvalid, cancellationToken);
        var status = await original.PublishAsync(new(), cancellationToken);
        RequireGood(status.ResponseHeader.ServiceResult);
        if (status.SubscriptionId != id || status.NotificationMessage.NotificationData is not { Length: 1 }
            || UaMessageEncoding.DecodeExtension(status.NotificationMessage.NotificationData[0]) is not StatusChangeNotification { Status: UaStatusCodes.GoodSubscriptionTransferred })
            throw new InvalidOperationException("The official original session did not receive its subscription-transferred status.");
        await ReadAsync(original, nodeId, OriginalValue, cancellationToken);
        var resent = await NextDataAsync(target, id, OriginalValue, cancellationToken);
        if (resent.SequenceNumber <= first.SequenceNumber)
            throw new InvalidOperationException("The official live transfer restarted its notification sequence.");
        await WriteAsync(target, nodeId, ChangedValue, cancellationToken);
        var changed = await NextDataAsync(target, id, ChangedValue, cancellationToken);
        if (changed.SequenceNumber != resent.SequenceNumber + 1)
            throw new InvalidOperationException("The official transferred subscription did not preserve its next sequence.");
        var acknowledged = await target.PublishAsync(new()
        {
            SubscriptionAcknowledgements = new[] {
            new SubscriptionAcknowledgement { SubscriptionId = id, SequenceNumber = first.SequenceNumber } }
        }, cancellationToken);
        RequireGood(acknowledged.ResponseHeader.ServiceResult);
        if (acknowledged.SubscriptionId != id || acknowledged.Results is not { Length: 1 } || acknowledged.Results[0] != UaStatusCodes.Good)
            throw new InvalidOperationException("The official transferred subscription did not acknowledge its original message.");
        await RequireReplayFailureAsync(target, id, first.SequenceNumber, UaStatusCodes.BadMessageNotAvailable, cancellationToken);
        await ReplayAsync(target, id, resent, cancellationToken);
        await ReplayAsync(target, id, changed, cancellationToken);
        RequireGood((await target.CloseSessionAsync(new() { DeleteSubscriptions = false }, cancellationToken)).ResponseHeader.ServiceResult);
        await WriteAsync(original, nodeId, RetainedValue, cancellationToken);
        await using var retained = NewClient(original);
        await retained.ConnectAsync(original.Endpoint!.AbsoluteUri, cancellationToken);
        await retained.OpenSessionAsync(cancellationToken);
        var restored = await TransferAsync(retained, id, false, UaStatusCodes.Good, cancellationToken);
        RequireAvailable(restored.AvailableSequenceNumbers, resent.SequenceNumber, changed.SequenceNumber);
        await ReplayAsync(retained, id, resent, cancellationToken);
        await ReplayAsync(retained, id, changed, cancellationToken);
        var future = await NextDataAsync(retained, id, RetainedValue, cancellationToken);
        if (future.SequenceNumber != changed.SequenceNumber + 1)
            throw new InvalidOperationException("The official retained transfer restarted or lost its notification sequence.");
        var deleted = await retained.DeleteSubscriptionsAsync(new() { SubscriptionIds = new[] { id, UnknownId } }, cancellationToken);
        RequireGood(deleted.ResponseHeader.ServiceResult);
        if (deleted.Results is not { Length: 2 } || deleted.Results[0] != UaStatusCodes.Good || deleted.Results[1] != UaStatusCodes.BadSubscriptionIdInvalid)
            throw new InvalidOperationException("The official transferred subscription deletion returned incorrect per-item statuses.");
        await WriteAsync(retained, nodeId, OriginalValue, cancellationToken);
        await ReadAsync(retained, nodeId, OriginalValue, cancellationToken);
        await ReadAsync(original, nodeId, OriginalValue, cancellationToken);
        RequireGood((await retained.CloseSessionAsync(new() { DeleteSubscriptions = true }, cancellationToken)).ResponseHeader.ServiceResult);
        Console.WriteLine("SubscriptionTransferVerification: independent client; live and retained transfer, ownership, replay, initial values and future changes passed.");
    }

    /// <summary>目标应用和合法用户均与原Session一致；负向分支只选择服务器也允许的匿名身份。</summary>
    private static UaClient NewClient(UaClient original, bool anonymous = false)
        => new()
        {
            ApplicationUri = original.ApplicationUri,
            Security = original.Security,
            TimeProvider = original.TimeProvider,
            OperationTimeout = original.OperationTimeout,
            UserIdentity = anonymous ? null : original.UserIdentity,
            CertificateIdentity = anonymous ? null : original.CertificateIdentity
        };

    /// <summary>真实存在和错误ID混合转移，逐项检查且失败不能伪装成服务整体成功。</summary>
    private static async Task<TransferResult> TransferAsync(UaClient client, uint id, bool initial, uint expected, CancellationToken cancellationToken)
    {
        var response = await client.TransferSubscriptionsAsync(new() { SubscriptionIds = new[] { id, UnknownId }, SendInitialValues = initial }, cancellationToken);
        RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 2 } || response.Results[0].StatusCode != expected
            || response.Results[1].StatusCode != UaStatusCodes.BadSubscriptionIdInvalid)
            throw new InvalidOperationException("The official transfer returned incorrect per-item statuses.");
        return response.Results[0];
    }

    /// <summary>转移目录精确保留尚未确认的消息，确认过的旧序号不能重新出现。</summary>
    private static void RequireAvailable(uint[]? actual, params uint[] expected)
    {
        if (actual == null || actual.Length != expected.Length)
            throw new InvalidOperationException("The official transfer retransmission directory has an incorrect length.");
        foreach (var number in expected)
            if (Array.IndexOf(actual, number) < 0)
                throw new InvalidOperationException("The official transfer lost an unacknowledged sequence number.");
    }

    /// <summary>有界跳过保活，原句柄、单项Double、品质和双时标均必须保持。</summary>
    private static async Task<NotificationMessage> NextDataAsync(UaClient client, uint id, double expected, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var response = await client.PublishAsync(new(), cancellationToken);
            RequireGood(response.ResponseHeader.ServiceResult);
            var message = response.NotificationMessage;
            if (response.SubscriptionId != id || message.SequenceNumber == 0 || message.PublishTime == default)
                throw new InvalidOperationException("The official transferred subscription returned incorrect notification metadata.");
            if (message.NotificationData is not { Length: > 0 }) continue;
            if (message.NotificationData.Length != 1
                || UaMessageEncoding.DecodeExtension(message.NotificationData[0]) is not DataChangeNotification { MonitoredItems.Length: 1 } change
                || change.MonitoredItems[0] is not { ClientHandle: ClientHandle, Value.StatusCode: UaStatusCodes.Good } item
                || !item.Value.SourceTimestamp.HasValue || !item.Value.ServerTimestamp.HasValue
                || item.Value.Value is not { Type: UaBuiltInType.Double, IsArray: false } value || value.GetDouble() != expected)
                throw new InvalidOperationException("The official transferred notification did not preserve the expected monitored value.");
            return message;
        }
        throw new InvalidOperationException("The official transferred subscription did not publish the expected data.");
    }

    /// <summary>缓存的序号、时间、编码和完整正文逐字节保留，不以重新采样的同值结果代替。</summary>
    private static async Task ReplayAsync(UaClient client, uint id, NotificationMessage expected, CancellationToken cancellationToken)
    {
        var response = await client.RepublishAsync(new() { SubscriptionId = id, RetransmitSequenceNumber = expected.SequenceNumber }, cancellationToken);
        RequireGood(response.ResponseHeader.ServiceResult);
        var actual = response.NotificationMessage;
        if (actual.SequenceNumber != expected.SequenceNumber || actual.PublishTime != expected.PublishTime
            || actual.NotificationData is not { Length: 1 } || expected.NotificationData is not { Length: 1 }
            || actual.NotificationData[0].EncodingId != expected.NotificationData[0].EncodingId
            || actual.NotificationData[0].Encoding != expected.NotificationData[0].Encoding
            || actual.NotificationData[0].Body == null || expected.NotificationData[0].Body == null
            || !actual.NotificationData[0].Body.AsSpan().SequenceEqual(expected.NotificationData[0].Body))
            throw new InvalidOperationException("The official subscription transfer changed a cached notification.");
    }

    /// <summary>旧所有者和已确认消息分别准确拒绝，任意其它异常都不能充当授权或确认成功。</summary>
    private static async Task RequireReplayFailureAsync(UaClient client, uint id, uint sequence, uint expected, CancellationToken cancellationToken)
    {
        try { await client.RepublishAsync(new() { SubscriptionId = id, RetransmitSequenceNumber = sequence }, cancellationToken); }
        catch (UaException error) when (error.StatusCode == expected) { return; }
        throw new InvalidOperationException("The official server accepted an unavailable or foreign cached notification.");
    }

    /// <summary>每次读取都核对逐项品质及准确Double，以正常后继排除整体会话失效造成的假拒绝。</summary>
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
            throw new InvalidOperationException("The official transfer session did not read the expected business value.");
    }

    /// <summary>真实写入只提交一次，后继通知及独立读取共同确认副作用。</summary>
    private static async Task WriteAsync(UaClient client, UaNodeId nodeId, double value, CancellationToken cancellationToken)
    {
        var response = await client.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue { NodeId = nodeId,
            AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromDouble(value)) } }
        }, cancellationToken);
        RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } || response.Results[0] != UaStatusCodes.Good)
            throw new InvalidOperationException("The official transfer session did not commit its expected write.");
    }

    /// <summary>服务头严格要求Good，不吞掉任何服务级拒绝。</summary>
    private static void RequireGood(uint status)
    {
        if (status != UaStatusCodes.Good) throw new UaException(status, "The official subscription transfer service failed.");
    }
}
