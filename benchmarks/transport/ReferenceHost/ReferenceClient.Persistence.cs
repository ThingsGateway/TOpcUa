using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.TransportBenchmarks;

/// <summary>官方持久负载使用原生标准方法、磁盘队列和新会话接管同一业务订阅。</summary>
internal sealed partial class ReferenceClient
{
    /// <summary>捕获完整未确认通知，实际重建服务器后验证原序号、正文和恢复后的新变化。</summary>
    private async ValueTask PersistenceRestartAsync(int iteration, CancellationToken cancellationToken)
    {
        _sequence = 0;
        _recoveryMessage = null;
        _subscription = await CreateSubscriptionAsync(true, cancellationToken);
        var channel = _discovery!.TransportChannel;
        var durable = (CallResponse)await channel.SendRequestAsync(new CallRequest
        {
            RequestHeader = Header(),
            MethodsToCall = new[] { new CallMethodRequest
            {
                ObjectId = ObjectIds.Server, MethodId = MethodIds.Server_SetSubscriptionDurable,
                InputArguments = new[] { Variant.From(_subscription), Variant.From(1u) }
            } }
        }, cancellationToken);
        Good(durable.ResponseHeader.ServiceResult);
        if (durable.Results.Count != 1 || durable.Results[0].OutputArguments.Count != 1)
            throw new InvalidOperationException("The durable method response is incomplete.");
        Good(durable.Results[0].StatusCode);
        if (durable.Results[0].OutputArguments[0].GetUInt32() == 0)
            throw new InvalidOperationException("The subscription was not made durable.");
        var write = (WriteResponse)await channel.SendRequestAsync(new WriteRequest
        {
            RequestHeader = Header(),
            NodesToWrite = new[] { new WriteValue { NodeId = _nodes[0], AttributeId = Attributes.Value,
                Value = new DataValue(Variant.From(VariableValue(iteration * 2 + 1, 0))) } }
        }, cancellationToken);
        Good(write.ResponseHeader.ServiceResult);
        RequireStatuses(write.Results, 1);
        await CreateMonitoredItemsAsync(MonitoringMode.Reporting, cancellationToken);
        await ConsumeChangesAsync(iteration * 2 + 1, cancellationToken);
        var saved = _recoveryMessage ?? throw new InvalidOperationException("The durable notification was not captured.");
        var subscription = _subscription;
        var closed = (CloseSessionResponse)await channel.SendRequestAsync(new CloseSessionRequest
        { RequestHeader = Header(), DeleteSubscriptions = false }, cancellationToken);
        Good(closed.ResponseHeader.ServiceResult);
        _discovery.Dispose();
        _discovery = null;
        if (_application != null) { await _application.DisposeAsync(); _application = null; }
        await PersistenceContract.RestartAsync(iteration, cancellationToken);
        await ConnectAsync(_endpoint!, cancellationToken);
        channel = _discovery!.TransportChannel;
        _subscription = subscription;
        var transferred = (TransferSubscriptionsResponse)await channel.SendRequestAsync(new TransferSubscriptionsRequest
        { RequestHeader = Header(), SubscriptionIds = new[] { subscription }, SendInitialValues = false }, cancellationToken);
        Good(transferred.ResponseHeader.ServiceResult);
        if (transferred.Results.Count != 1) throw new InvalidOperationException("The durable transfer response is incomplete.");
        Good(transferred.Results[0].StatusCode);
        if (!transferred.Results[0].AvailableSequenceNumbers.Contains(saved.SequenceNumber))
            throw new InvalidOperationException("The durable retransmission sequence was lost.");
        var replay = (RepublishResponse)await channel.SendRequestAsync(new RepublishRequest
        { RequestHeader = Header(), SubscriptionId = subscription, RetransmitSequenceNumber = saved.SequenceNumber }, cancellationToken);
        Good(replay.ResponseHeader.ServiceResult);
        if (!saved.IsEqual(replay.NotificationMessage)) throw new InvalidOperationException("The durable notification changed after restart.");
        _sequence = saved.SequenceNumber;
        write = (WriteResponse)await channel.SendRequestAsync(new WriteRequest
        {
            RequestHeader = Header(),
            NodesToWrite = new[] { new WriteValue { NodeId = _nodes[0], AttributeId = Attributes.Value,
                Value = new DataValue(Variant.From(VariableValue(iteration * 2 + 2, 0))) } }
        }, cancellationToken);
        Good(write.ResponseHeader.ServiceResult);
        RequireStatuses(write.Results, 1);
        await ConsumeChangesAsync(iteration * 2 + 2, cancellationToken);
        var deleted = (DeleteSubscriptionsResponse)await channel.SendRequestAsync(new DeleteSubscriptionsRequest
        { RequestHeader = Header(), SubscriptionIds = new[] { subscription } }, cancellationToken);
        Good(deleted.ResponseHeader.ServiceResult);
        RequireStatuses(deleted.Results, 1);
        _subscription = _sequence = 0;
        _recoveryMessage = null;
    }
}
