using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.TransportBenchmarks;

/// <summary>持久负载跨越真实服务器销毁、磁盘恢复及新会话接管。</summary>
internal sealed partial class CandidateClient
{
    /// <summary>保留未确认正文，关闭原会话后从新实例重传并继续发布，最后删除实际订阅。</summary>
    private async ValueTask PersistenceRestartAsync(int iteration, CancellationToken cancellationToken)
    {
        var endpoint = _client.Endpoint!.AbsoluteUri;
        _sequence = 0;
        _recoveryMessage = null;
        _subscription = await CreateSubscriptionAsync(true, cancellationToken);
        var hours = await new UaSubscriptionClient(_client).SetSubscriptionDurableAsync(_subscription, 1, cancellationToken);
        if (hours == 0) throw new InvalidOperationException("The subscription was not made durable.");
        var write = await _client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
        {
            NodeId = _nodes[0], AttributeId = UaAttributeIds.Value,
            Value = new UaDataValue(UaVariant.FromDouble(VariableValue(iteration * 2 + 1, 0)))
        } }
        }, cancellationToken);
        Good(write.ResponseHeader.ServiceResult);
        RequireStatuses(write.Results, 1);
        await CreateMonitoredItemsAsync(MonitoringMode.Reporting, cancellationToken);
        await ConsumeChangesAsync(iteration * 2 + 1, cancellationToken);
        var saved = _recoveryMessage ?? throw new InvalidOperationException("The durable notification was not captured.");
        var subscription = _subscription;
        var closed = await _client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = false }, cancellationToken);
        Good(closed.ResponseHeader.ServiceResult);
        await _client.DisposeAsync();
        await PersistenceContract.RestartAsync(iteration, cancellationToken);
        _client = _security?.CreateClient() ?? new UaClient { ApplicationUri = TransportContract.ClientUri, RequestedSessionTimeout = TransportContract.SessionTimeout, OperationTimeout = TransportContract.OperationTimeout };
        await ConnectAsync(endpoint, cancellationToken);
        _subscription = subscription;
        var transferred = await _client.TransferSubscriptionsAsync(new TransferSubscriptionsRequest
        { SubscriptionIds = new[] { subscription }, SendInitialValues = false }, cancellationToken);
        Good(transferred.ResponseHeader.ServiceResult);
        if (transferred.Results is not { Length: 1 } results) throw new InvalidOperationException("The durable transfer response is incomplete.");
        Good(results[0].StatusCode);
        if (Array.IndexOf(results[0].AvailableSequenceNumbers ?? Array.Empty<uint>(), saved.SequenceNumber) < 0)
            throw new InvalidOperationException("The durable retransmission sequence was lost.");
        var replay = await _client.RepublishAsync(new RepublishRequest
        { SubscriptionId = subscription, RetransmitSequenceNumber = saved.SequenceNumber }, cancellationToken);
        Good(replay.ResponseHeader.ServiceResult);
        VerifyReplay(saved, replay.NotificationMessage);
        _sequence = saved.SequenceNumber;
        write = await _client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
        {
            NodeId = _nodes[0], AttributeId = UaAttributeIds.Value,
            Value = new UaDataValue(UaVariant.FromDouble(VariableValue(iteration * 2 + 2, 0)))
        } }
        }, cancellationToken);
        Good(write.ResponseHeader.ServiceResult);
        RequireStatuses(write.Results, 1);
        await ConsumeChangesAsync(iteration * 2 + 2, cancellationToken);
        var deleted = await _client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest
        { SubscriptionIds = new[] { subscription } }, cancellationToken);
        Good(deleted.ResponseHeader.ServiceResult);
        RequireStatuses(deleted.Results, 1);
        _subscription = _sequence = 0;
        _recoveryMessage = null;
    }
}
