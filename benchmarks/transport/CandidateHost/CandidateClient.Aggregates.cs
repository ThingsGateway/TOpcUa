using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.TransportBenchmarks;

/// <summary>实时聚合完整经过写入、采样、标准聚合监控、Publish、Republish和订阅删除。</summary>
internal sealed partial class CandidateClient
{
    /// <summary>每次新建处理窗口，精确消费唯一完整区间；历史接口不参与输入或结果获取。</summary>
    private async ValueTask LiveAggregateAsync(CancellationToken cancellationToken)
    {
        var function = _workload.Substring("LiveAggregate.".Length);
        var expected = AggregateInputs.Get(function);
        var node = new UaNodeId(function == "AnnotationCount" ? LiveAggregateContract.AnnotationNodeName : LiveAggregateContract.NodeName, _nodes[0].NamespaceIndex);
        var start = LiveAggregateContract.StartTime();
        await WriteAggregateSampleAsync(node, 0, start, cancellationToken);
        var subscription = await CreateSubscriptionAsync(true, cancellationToken);
        try
        {
            var created = await _client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
            {
                SubscriptionId = subscription,
                TimestampsToReturn = TimestampsToReturn.Both,
                ItemsToCreate = new[] { new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = node, AttributeId = UaAttributeIds.Value },
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = 1, SamplingInterval = LiveAggregateContract.SamplingInterval,
                        QueueSize = 16, DiscardOldest = false,
                        Filter = UaMessageEncoding.EncodeExtension(new AggregateFilter
                        {
                            AggregateType = expected.Function, StartTime = start, ProcessingInterval = LiveAggregateContract.Interval,
                            AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = false,
                                TreatUncertainAsBad = true, PercentDataBad = 100, PercentDataGood = 100 }
                        })
                    }
                } }
            }, cancellationToken);
            Good(created.ResponseHeader.ServiceResult);
            if (created.Results is not { Length: 1 } results) throw new InvalidOperationException("The aggregate monitor response is incomplete.");
            Good(results[0].StatusCode);
            if (results[0].RevisedSamplingInterval != LiveAggregateContract.SamplingInterval || results[0].RevisedQueueSize < 16
                || UaMessageEncoding.DecodeExtension(results[0].FilterResult) is not AggregateFilterResult filter
                || filter.RevisedStartTime != start || filter.RevisedProcessingInterval != LiveAggregateContract.Interval)
                throw new InvalidOperationException("The aggregate monitoring contract was revised.");
            for (var index = 1; index < HistoryContract.AggregateSampleCount; index++)
            {
                var sourceTime = start.AddMilliseconds(index * LiveAggregateContract.Interval / 5);
                await LiveAggregateContract.WaitUntilAsync(sourceTime.AddMilliseconds(-20), cancellationToken);
                await WriteAggregateSampleAsync(node, index * 2, sourceTime, cancellationToken);
            }
            await LiveAggregateContract.WaitUntilAsync(start.AddMilliseconds(LiveAggregateContract.Interval + 30), cancellationToken);
            var count = 0;
            uint sequence = 0;
            for (var attempt = 0; count == 0 && attempt < TransportContract.MaximumPublishResponses; attempt++)
            {
                var response = await _client.PublishAsync(new PublishRequest(), cancellationToken);
                Good(response.ResponseHeader.ServiceResult);
                if (response.SubscriptionId != subscription || response.NotificationMessage.SequenceNumber == 0)
                    throw new InvalidOperationException("The aggregate notification belongs to another subscription.");
                var message = response.NotificationMessage;
                foreach (var extension in message.NotificationData ?? Array.Empty<UaExtensionObject>())
                {
                    if (UaMessageEncoding.DecodeExtension(extension) is not DataChangeNotification { MonitoredItems: { } changes })
                        throw new InvalidOperationException("The aggregate notification has the wrong body type.");
                    foreach (var item in changes)
                    {
                        if (++count != 1 || item.ClientHandle != 1 || item.Value.Value is not { IsArray: false } value
                            || value.Type != expected.Type || item.Value.StatusCode != expected.Status
                            || item.Value.SourceTimestamp != start.AddMilliseconds(LiveAggregateContract.ExpectedMilliseconds(expected.Milliseconds))
                            || item.Value.ServerTimestamp != start.AddMilliseconds(LiveAggregateContract.Interval))
                            throw new InvalidOperationException($"The live aggregate metadata changed: function={function}, count={count}, handle={item.ClientHandle}, value={item.Value.Value}, quality={item.Value.StatusCode:X8}, source={item.Value.SourceTimestamp:O}, expectedSource={start.AddMilliseconds(LiveAggregateContract.ExpectedMilliseconds(expected.Milliseconds)):O}, server={item.Value.ServerTimestamp:O}, expectedServer={start.AddMilliseconds(LiveAggregateContract.Interval):O}.");
                        var number = expected.Type switch
                        {
                            UaBuiltInType.Int32 => value.GetInt32(),
                            UaBuiltInType.StatusCode => value.GetStatusCode(),
                            _ => value.GetDouble()
                        };
                        if (!double.IsFinite(number) || Math.Abs(number - LiveAggregateContract.ExpectedNumber(function, expected.Value)) > 1e-10)
                            throw new InvalidOperationException($"The live aggregate value changed: function={function}, expected={LiveAggregateContract.ExpectedNumber(function, expected.Value)}, actual={number}.");
                    }
                }
                if (count == 0) continue;
                sequence = message.SequenceNumber;
                var replay = await _client.RepublishAsync(new RepublishRequest
                {
                    SubscriptionId = subscription,
                    RetransmitSequenceNumber = sequence
                }, cancellationToken);
                Good(replay.ResponseHeader.ServiceResult);
                VerifyReplay(message, replay.NotificationMessage);
            }
            if (count != 1) throw new InvalidOperationException("The live aggregate did not deliver its complete interval.");
            var acknowledged = await _client.PublishAsync(new PublishRequest
            {
                SubscriptionAcknowledgements = new[]
                { new SubscriptionAcknowledgement { SubscriptionId = subscription, SequenceNumber = sequence } }
            }, cancellationToken);
            Good(acknowledged.ResponseHeader.ServiceResult);
            RequireStatuses(acknowledged.Results, 1);
        }
        finally
        {
            var deleted = await _client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { subscription } }, cancellationToken);
            Good(deleted.ResponseHeader.ServiceResult);
            RequireStatuses(deleted.Results, 1);
        }
    }

    /// <summary>实时源由真实Write服务提交准确来源时间，不调用历史更新或本地节点捷径。</summary>
    private async ValueTask WriteAggregateSampleAsync(UaNodeId node, int number, DateTime time, CancellationToken cancellationToken)
    {
        // 注释负载每次提交一个有独立创建时刻的真实正文，其余函数继续提交 Int32。
        var value = _workload == "LiveAggregate.AnnotationCount"
            ? new UaVariant(UaBuiltInType.ExtensionObject, new[] { UaMessageEncoding.EncodeExtension(new Annotation
                { Message = "Live annotation " + number, UserName = "benchmark", AnnotationTime = time }) }, true)
            : UaVariant.FromInt32(number);
        var response = await _client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
        {
            NodeId = node, AttributeId = UaAttributeIds.Value,
            Value = new UaDataValue(value, SourceTimestamp: time)
        } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        RequireStatuses(response.Results, 1);
    }
}
