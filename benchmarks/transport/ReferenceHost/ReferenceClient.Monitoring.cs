using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.TransportBenchmarks;

/// <summary>使用官方真实监控队列验证溢出方向、采样模式和慢消费，操作结束后删除完整订阅。</summary>
internal sealed partial class ReferenceClient
{
    /// <summary>创建独占监控资源并送入完整写入序列，恢复点位于资源及通知已存在之后。</summary>
    private async ValueTask MonitorWorkloadAsync(int iteration, CancellationToken cancellationToken)
    {
        await WriteMonitorValuesAsync(iteration, 0, cancellationToken);
        var subscription = await CreateSubscriptionAsync(true, cancellationToken);
        try
        {
            var items = new MonitoredItemCreateRequest[_batchSize];
            for (var index = 0; index < items.Length; index++)
                items[index] = new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = _nodes[index], AttributeId = Attributes.Value },
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = (uint)index + 1,
                        SamplingInterval = TransportContract.PublishingInterval,
                        QueueSize = MonitorContract.QueueSize,
                        DiscardOldest = _workload != "MonitorQueueNewest"
                    }
                };
            var created = (CreateMonitoredItemsResponse)await _discovery!.TransportChannel.SendRequestAsync(new CreateMonitoredItemsRequest { RequestHeader = Header(), SubscriptionId = subscription, TimestampsToReturn = TimestampsToReturn.Neither, ItemsToCreate = items }, cancellationToken);
            Good(created.ResponseHeader.ServiceResult);
            if (created.Results.Count != _batchSize)
                throw new InvalidOperationException("The monitor creation response is incomplete.");
            var ids = new uint[_batchSize];
            var unique = new HashSet<uint>();
            var interval = 0d;
            for (var index = 0; index < ids.Length; index++)
            {
                var result = created.Results[index];
                Good(result.StatusCode);
                if (result.MonitoredItemId == 0 || !unique.Add(result.MonitoredItemId)
                    || result.RevisedQueueSize != MonitorContract.QueueSize)
                    throw new InvalidOperationException("The monitored item queue was not created with the declared capacity.");
                _ = MonitorContract.SampleDelay(result.RevisedSamplingInterval);
                interval = Math.Max(interval, result.RevisedSamplingInterval);
                ids[index] = result.MonitoredItemId;
            }
            var sequence = await DrainMonitorAsync(subscription, 0, iteration, true, cancellationToken);
            if (_workload == "MonitorSampling")
            {
                var changed = (SetMonitoringModeResponse)await _discovery!.TransportChannel.SendRequestAsync(new SetMonitoringModeRequest { RequestHeader = Header(), SubscriptionId = subscription, MonitoredItemIds = ids, MonitoringMode = MonitoringMode.Sampling }, cancellationToken);
                Good(changed.ResponseHeader.ServiceResult);
                RequireStatuses(changed.Results, _batchSize);
            }
            else if (_workload != "MonitorSlowConsumer")
            {
                var paused = (SetPublishingModeResponse)await _discovery!.TransportChannel.SendRequestAsync(new SetPublishingModeRequest { RequestHeader = Header(), SubscriptionIds = new[] { subscription }, PublishingEnabled = false }, cancellationToken);
                Good(paused.ResponseHeader.ServiceResult);
                RequireStatuses(paused.Results, 1);
            }
            var delay = MonitorContract.SampleDelay(interval);
            for (var write = 1; write <= MonitorContract.Writes(_workload); write++)
            {
                await WriteMonitorValuesAsync(iteration, write, cancellationToken);
                await WaitMonitorSamplingAsync(iteration, write, cancellationToken);
                await Task.Delay(delay, cancellationToken);
                if (write == 1) await InjectFaultAsync(cancellationToken);
            }
            if (_workload == "MonitorSampling")
            {
                var silent = (PublishResponse)await _discovery!.TransportChannel.SendRequestAsync(new PublishRequest { RequestHeader = Header(), SubscriptionAcknowledgements = sequence == 0 ? default : (ArrayOf<SubscriptionAcknowledgement>)new[] { new SubscriptionAcknowledgement { SubscriptionId = subscription, SequenceNumber = sequence } } }, cancellationToken);
                Good(silent.ResponseHeader.ServiceResult);
                RequireStatuses(silent.Results, sequence == 0 ? 0 : 1);
                if (silent.SubscriptionId != subscription || silent.NotificationMessage.NotificationData.Count > 0)
                    throw new InvalidOperationException("A sampling-only monitored item published a data notification.");
                sequence = 0;
                var resumed = (SetMonitoringModeResponse)await _discovery!.TransportChannel.SendRequestAsync(new SetMonitoringModeRequest { RequestHeader = Header(), SubscriptionId = subscription, MonitoredItemIds = ids, MonitoringMode = MonitoringMode.Reporting }, cancellationToken);
                Good(resumed.ResponseHeader.ServiceResult);
                RequireStatuses(resumed.Results, _batchSize);
            }
            else if (_workload != "MonitorSlowConsumer")
            {
                var resumed = (SetPublishingModeResponse)await _discovery!.TransportChannel.SendRequestAsync(new SetPublishingModeRequest { RequestHeader = Header(), SubscriptionIds = new[] { subscription }, PublishingEnabled = true }, cancellationToken);
                Good(resumed.ResponseHeader.ServiceResult);
                RequireStatuses(resumed.Results, 1);
            }
            await DrainMonitorAsync(subscription, sequence, iteration, false, cancellationToken);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var deleted = (DeleteSubscriptionsResponse)await _discovery!.TransportChannel.SendRequestAsync(new DeleteSubscriptionsRequest { RequestHeader = Header(), SubscriptionIds = new[] { subscription } }, cleanup.Token);
            Good(deleted.ResponseHeader.ServiceResult);
            RequireStatuses(deleted.Results, 1);
        }
    }

    /// <summary>等待官方原监控项读取每个写入值，双方使用同一线上采样边界。</summary>
    private async ValueTask WaitMonitorSamplingAsync(int iteration, int write, CancellationToken cancellationToken)
    {
        var response = (CallResponse)await _discovery!.TransportChannel.SendRequestAsync(new CallRequest
        {
            RequestHeader = Header(),
            MethodsToCall = new[] { new CallMethodRequest
            {
                ObjectId = _calculator, MethodId = new NodeId(MonitorContract.SamplingMethod, _calculator.NamespaceIndex),
                InputArguments = new[] { Variant.From(iteration), Variant.From(write), Variant.From(_nodeOffset), Variant.From(_batchSize) }
            } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1 || response.Results[0].StatusCode != StatusCodes.Good
            || response.Results[0].OutputArguments.Count != 1 || response.Results[0].OutputArguments[0].GetInt32() != _batchSize)
            throw new InvalidOperationException("The monitored items did not confirm the complete sampled batch.");
    }

    /// <summary>每项都产生不同的新值，线上写入的所有返回状态均须成功。</summary>
    private async ValueTask WriteMonitorValuesAsync(int iteration, int write, CancellationToken cancellationToken)
    {
        var values = new WriteValue[_batchSize];
        for (var index = 0; index < values.Length; index++)
            values[index] = new WriteValue
            {
                NodeId = _nodes[index],
                AttributeId = Attributes.Value,
                Value = new DataValue(Variant.From(MonitorContract.Value(iteration, write, index)))
            };
        var response = (WriteResponse)await _discovery!.TransportChannel.SendRequestAsync(new WriteRequest { RequestHeader = Header(), NodesToWrite = values }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        RequireStatuses(response.Results, _batchSize);
    }

    /// <summary>按句柄逐个消费队列中的值和溢出位，保活不计数据，重复或缺失通知均失败。</summary>
    private async ValueTask<uint> DrainMonitorAsync(uint subscription, uint sequence, int iteration, bool initial, CancellationToken cancellationToken)
    {
        var expected = initial ? 1 : _workload == "MonitorSampling" ? 3 : 4;
        var positions = new int[_batchSize];
        var overflows = new bool[_batchSize];
        var received = 0;
        for (var attempt = 0; received < expected * _batchSize && attempt < TransportContract.MaximumPublishResponses; attempt++)
        {
            var response = (PublishResponse)await _discovery!.TransportChannel.SendRequestAsync(new PublishRequest { RequestHeader = Header(), SubscriptionAcknowledgements = sequence == 0 ? default : (ArrayOf<SubscriptionAcknowledgement>)new[] { new SubscriptionAcknowledgement { SubscriptionId = subscription, SequenceNumber = sequence } } }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            RequireStatuses(response.Results, sequence == 0 ? 0 : 1);
            sequence = 0;
            if (response.SubscriptionId != subscription || response.NotificationMessage.SequenceNumber == 0
                || response.NotificationMessage.PublishTime == default)
                throw new InvalidOperationException("The monitor publish metadata is invalid.");
            if (response.NotificationMessage.NotificationData.Count == 0) continue;
            foreach (var extension in response.NotificationMessage.NotificationData)
            {
                if (!extension.TryGetValue<DataChangeNotification>(out var notification))
                    throw new InvalidOperationException("The monitor publish response contains an unexpected notification.");
                foreach (var item in notification.MonitoredItems)
                {
                    var index = checked((int)item.ClientHandle - 1);
                    if ((uint)index >= (uint)_batchSize || positions[index] >= expected)
                        throw new InvalidOperationException("The monitor publish response contains an unknown or excess item.");
                    var status = item.Value.StatusCode.Code;
                    if ((status & ~0x480u) != 0 || item.Value.SourceTimestamp != default
                        || item.Value.ServerTimestamp != default)
                        throw new InvalidOperationException("The monitor publish response changed its quality or timestamps.");
                    var write = initial ? 0 : MonitorContract.ExpectedWrite(_workload, positions[index]);
                    var value = item.Value.WrappedValue;
                    if (value.TypeInfo.BuiltInType != BuiltInType.Double || value.TypeInfo.ValueRank != ValueRanks.Scalar
                        || value.GetDouble() != MonitorContract.Value(iteration, write, index))
                        throw new InvalidOperationException($"The monitored queue retained an incorrect value or order: workload={_workload}, initial={initial}, item={index}, position={positions[index]}, expected={MonitorContract.Value(iteration, write, index)}, actual={value}.");
                    overflows[index] |= (status & 0x80u) != 0;
                    positions[index]++;
                    received++;
                }
            }
            sequence = response.NotificationMessage.SequenceNumber;
        }
        for (var index = 0; index < positions.Length; index++)
            if (positions[index] != expected || overflows[index] != (!initial && _workload != "MonitorSampling"))
                throw new InvalidOperationException("The monitored queue is incomplete or has an incorrect overflow flag.");
        return sequence;
    }
}

