using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Opc.Ua;
using Opc.Ua.Client;

namespace TGateway.OpcUa.InteropReference;

/// <summary>官方Session通过公开重连入口恢复新服务器会话，生成服务接口独占消费订阅，避免其它Publish泵代收通知。</summary>
internal static class OfficialSessionRecoveryVerification
{
    /// <summary>恢复前后的业务句柄固定，不以重建监控项的结果掩盖原订阅丢失。</summary>
    private const uint ClientHandle = 29;
    /// <summary>高层Session基础场景保持的服务器初值，恢复必须继续读回相同Double。</summary>
    private const double OriginalValue = 42.5;
    /// <summary>两次通道恢复后的实际写入值，只有真实后继通知才能证明恢复完整。</summary>
    private const double ChangedValue = 49.5;

    /// <summary>原Session由调用方拥有；当前流程清理自有订阅和业务值，不接管Session的最终关闭。</summary>
    internal static async Task VerifyAsync(ISession session, NodeId nodeId, CancellationToken cancellationToken)
    {
        if (session.Identity.TokenType == UserTokenType.Anonymous && session.ConfiguredEndpoint.Description.SecurityMode == MessageSecurityMode.Sign)
        {
            await VerifyAnonymousSignRecreationAsync(session, nodeId, cancellationToken);
            return;
        }
        var sessionId = session.SessionId;
        await WriteAsync(session, nodeId, OriginalValue, cancellationToken);
        await ReadAsync(session, nodeId, OriginalValue, cancellationToken);
        var header = new RequestHeader();
        var created = await session.CreateSubscriptionAsync(header, 20, 1000, 2, 0, true, 0, cancellationToken);
        RequireGood(created.ResponseHeader.ServiceResult);
        var token = header.AuthenticationToken;
        if (sessionId.IsNull || token.IsNull || created.SubscriptionId == 0)
            throw new InvalidOperationException("The independent recovery fixture did not establish session and subscription identities.");
        var id = created.SubscriptionId;
        var monitored = await session.CreateMonitoredItemsAsync(null, id, TimestampsToReturn.Both,
            new[] { new MonitoredItemCreateRequest {
                ItemToMonitor = new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = ClientHandle, SamplingInterval = 0, QueueSize = 4, DiscardOldest = true }
            } }, cancellationToken);
        RequireGood(monitored.ResponseHeader.ServiceResult);
        if (monitored.Results.Count != 1 || monitored.Results[0].StatusCode != StatusCodes.Good || monitored.Results[0].MonitoredItemId == 0)
            throw new InvalidOperationException("The independent recovery monitored item was not created.");
        var first = await NextDataAsync(session, id, OriginalValue, cancellationToken);
        foreach (var disconnected in new[] { false, true })
        {
            if (disconnected) await session.TransportChannel.CloseAsync(cancellationToken);
            await session.ReconnectAsync(null, null, cancellationToken);
            var recoveredHeader = new RequestHeader();
            var replay = await session.RepublishAsync(recoveredHeader, id, first.SequenceNumber, cancellationToken);
            RequireGood(replay.ResponseHeader.ServiceResult);
            if (session.SessionId != sessionId || recoveredHeader.AuthenticationToken != token)
                throw new InvalidOperationException("The official Session recovery replaced the original independent session.");
            RequireReplay(replay.NotificationMessage, first);
            await ReadAsync(session, nodeId, OriginalValue, cancellationToken);
        }
        await WriteAsync(session, nodeId, ChangedValue, cancellationToken);
        var changed = await NextDataAsync(session, id, ChangedValue, cancellationToken);
        if (changed.SequenceNumber != first.SequenceNumber + 1)
            throw new InvalidOperationException("The independent recovered subscription restarted its notification sequence.");
        await AcknowledgeAsync(session, id, first, changed, cancellationToken);
        var deleted = await session.DeleteSubscriptionsAsync(null, new[] { id }, cancellationToken);
        RequireGood(deleted.ResponseHeader.ServiceResult);
        if (deleted.Results.Count != 1 || deleted.Results[0] != StatusCodes.Good)
            throw new InvalidOperationException("The independent recovered subscription did not delete normally.");
        await WriteAsync(session, nodeId, OriginalValue, cancellationToken);
        await ReadAsync(session, nodeId, OriginalValue, cancellationToken);
        Console.WriteLine("SessionRecoveryVerification: official high-level Session; live recovery, disconnected recovery, acknowledgement and preserved subscription passed.");
    }

    /// <summary>官方匿名Sign重连按规范重建Session，两次重连都须更换公开身份并保持真实业务值。</summary>
    private static async Task VerifyAnonymousSignRecreationAsync(ISession session, NodeId nodeId, CancellationToken cancellationToken)
    {
        var previousSession = session.SessionId;
        var previousHeader = new RequestHeader();
        var initial = await session.ReadAsync(previousHeader, 0, TimestampsToReturn.Neither,
            new[] { new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value } }, cancellationToken);
        RequireGood(initial.ResponseHeader.ServiceResult);
        await ReadAsync(session, nodeId, OriginalValue, cancellationToken);
        var previousToken = previousHeader.AuthenticationToken;
        foreach (var disconnected in new[] { false, true })
        {
            if (disconnected) await session.TransportChannel.CloseAsync(cancellationToken);
            await session.ReconnectAsync(null, null, cancellationToken);
            var header = new RequestHeader();
            var read = await session.ReadAsync(header, 0, TimestampsToReturn.Neither,
                new[] { new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value } }, cancellationToken);
            RequireGood(read.ResponseHeader.ServiceResult);
            if (session.SessionId.IsNull || session.SessionId == previousSession || header.AuthenticationToken.IsNull
                || header.AuthenticationToken == previousToken || read.Results.Count != 1 || read.Results[0].StatusCode != StatusCodes.Good
                || read.Results[0].WrappedValue.GetDouble() != OriginalValue)
                throw new InvalidOperationException("The official anonymous Sign reconnect did not recreate its session with fresh identities.");
            previousSession = session.SessionId;
            previousToken = header.AuthenticationToken;
        }
        await WriteAsync(session, nodeId, ChangedValue, cancellationToken);
        await ReadAsync(session, nodeId, ChangedValue, cancellationToken);
        await WriteAsync(session, nodeId, OriginalValue, cancellationToken);
        await ReadAsync(session, nodeId, OriginalValue, cancellationToken);
        Console.WriteLine("SessionRecreationVerification: official high-level Session; anonymous Sign live and disconnected recreation with fresh identities passed.");
    }

    /// <summary>恢复后准确确认旧消息并拒绝重复确认，已确认正文不能重传，新消息仍须保留。</summary>
    private static async Task AcknowledgeAsync(ISession session, uint id, NotificationMessage first, NotificationMessage changed,
        CancellationToken cancellationToken)
    {
        var response = await session.PublishAsync(null, new[] {
            new SubscriptionAcknowledgement { SubscriptionId = id, SequenceNumber = first.SequenceNumber },
            new SubscriptionAcknowledgement { SubscriptionId = id, SequenceNumber = first.SequenceNumber }
        }, cancellationToken);
        RequireGood(response.ResponseHeader.ServiceResult);
        if (response.SubscriptionId != id || response.Results.Count != 2 || response.Results[0] != StatusCodes.Good
            || response.Results[1] != StatusCodes.BadSequenceNumberUnknown
            || response.AvailableSequenceNumbers.Contains(first.SequenceNumber) || !response.AvailableSequenceNumbers.Contains(changed.SequenceNumber))
            throw new InvalidOperationException("The independent recovered subscription did not preserve its acknowledgement state.");
        try { await session.RepublishAsync(null, id, first.SequenceNumber, cancellationToken); }
        catch (ServiceResultException error) when (error.StatusCode == StatusCodes.BadMessageNotAvailable)
        {
            var replay = await session.RepublishAsync(null, id, changed.SequenceNumber, cancellationToken);
            RequireGood(replay.ResponseHeader.ServiceResult);
            RequireReplay(replay.NotificationMessage, changed);
            return;
        }
        throw new InvalidOperationException("The independent recovered subscription retransmitted an acknowledged message.");
    }

    /// <summary>解开官方独立解码后的实际通知，同时检查唯一项、句柄、Double类型、品质及双时标。</summary>
    private static DataChangeNotification Changes(NotificationMessage message)
    {
        if (message.NotificationData.Count != 1 || !message.NotificationData[0].TryGetValue<DataChangeNotification>(out var change)
            || change.MonitoredItems.Count != 1)
            throw new InvalidOperationException("The independent recovery notification did not contain one data-change item.");
        return change;
    }

    /// <summary>有界跳过合法保活，原订阅身份、非零序号及确定数据必须同时成立。</summary>
    private static async Task<NotificationMessage> NextDataAsync(ISession session, uint id, double expected, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var response = await session.PublishAsync(null, default, cancellationToken);
            RequireGood(response.ResponseHeader.ServiceResult);
            if (response.SubscriptionId != id || response.NotificationMessage.SequenceNumber == 0 || response.NotificationMessage.PublishTime == default)
                throw new InvalidOperationException("The independent recovery Publish returned incorrect message metadata.");
            if (response.NotificationMessage.NotificationData.Count == 0) continue;
            var item = Changes(response.NotificationMessage).MonitoredItems[0];
            if (item.ClientHandle != ClientHandle || item.Value.StatusCode != StatusCodes.Good
                || item.Value.SourceTimestamp == default || item.Value.ServerTimestamp == default || item.Value.WrappedValue.GetDouble() != expected)
                throw new InvalidOperationException("The independent recovered notification did not preserve its monitored Double value.");
            return response.NotificationMessage;
        }
        throw new InvalidOperationException("The independent recovered subscription did not produce the expected data.");
    }

    /// <summary>原始通知的全部值字段、精确时标、序号和发布时间保持不变，不使用普通Read代替重传。</summary>
    private static void RequireReplay(NotificationMessage actual, NotificationMessage expected)
    {
        var one = Changes(actual).MonitoredItems[0];
        var two = Changes(expected).MonitoredItems[0];
        if (actual.SequenceNumber != expected.SequenceNumber || actual.PublishTime != expected.PublishTime
            || one.ClientHandle != two.ClientHandle || one.Value.StatusCode != two.Value.StatusCode
            || one.Value.SourceTimestamp != two.Value.SourceTimestamp || one.Value.ServerTimestamp != two.Value.ServerTimestamp
            || one.Value.SourcePicoseconds != two.Value.SourcePicoseconds || one.Value.ServerPicoseconds != two.Value.ServerPicoseconds
            || !one.Value.WrappedValue.Equals(two.Value.WrappedValue))
            throw new InvalidOperationException("The independent session recovery changed its cached notification.");
    }

    /// <summary>官方高层读取确认实际业务仍可使用，返回任意好值或默认值都不能替代确定Double。</summary>
    private static async Task ReadAsync(ISession session, NodeId nodeId, double expected, CancellationToken cancellationToken)
    {
        var value = await session.ReadValueAsync(nodeId, cancellationToken);
        if (value.StatusCode != StatusCodes.Good || value.WrappedValue.GetDouble() != expected)
            throw new InvalidOperationException("The independent recovered session did not preserve its business value.");
    }

    /// <summary>一次提交真实写入并核对服务和逐项状态，业务变化另由发布和读取验证。</summary>
    private static async Task WriteAsync(ISession session, NodeId nodeId, double value, CancellationToken cancellationToken)
    {
        var response = await session.WriteAsync(null,
            new[] { new WriteValue { NodeId = nodeId, AttributeId = Attributes.Value, Value = new DataValue(Variant.From(value)) } }, cancellationToken);
        RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1 || response.Results[0] != StatusCodes.Good)
            throw new InvalidOperationException("The independent recovered session did not commit its expected write.");
    }

    /// <summary>公开官方服务返回的每个头都必须精确Good，不能吞掉会话恢复错误。</summary>
    private static void RequireGood(StatusCode status)
    {
        if (status != StatusCodes.Good) throw new ServiceResultException(status);
    }
}
