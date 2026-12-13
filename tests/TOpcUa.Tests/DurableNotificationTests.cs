using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 独立检查事件、聚合和数据项的完整检查点，避免只有订阅身份恢复而正文、溢出和计算网格丢失。
/// </summary>
public sealed class DurableNotificationTests
{
    /// <summary>
    /// 固定业务节点不使用标准数值编号，实时值仍由正式节点更新。
    /// </summary>
    private static readonly UaNodeId ValueId = new("durable-notification-value", 1);

    /// <summary>
    /// 两种丢弃方向、部分消费和再次溢出的交错保持原位置、原EventId及全部选择结果。
    /// </summary>
    [TestCase(true, TestName = "DurableEvents_DiscardOldestAndOverflow")]
    [TestCase(false, TestName = "DurableEvents_KeepOldestAndOverflow")]
    public void EventCheckpointRetainsExactOverflowPositionsAndEventIdentities(bool discardOldest)
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:durable-notifications");
        var parameters = new MonitoringParameters
        {
            QueueSize = 2,
            DiscardOldest = discardOldest,
            Filter = UaMessageEncoding.EncodeExtension(new EventFilter { SelectClauses = new[] { Field("EventType"), Field("Severity"), Field("EventId"), Field("Time") } })
        };
        var original = new UaEventMonitoredItemState(space, UaNodeIds.Server, clock);
        original.Configure(parameters, new UaSubscriptionOptions());
        original.Enqueue(Event(clock, 1));
        original.Enqueue(Event(clock, 2));
        original.Enqueue(Event(clock, 3));
        _ = original.Take(17);
        original.Enqueue(Event(clock, 4));
        original.Enqueue(Event(clock, 5));
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        original.WriteCheckpoint(ref writer);
        var restored = new UaEventMonitoredItemState(space, UaNodeIds.Server, clock);
        restored.Configure(parameters, new UaSubscriptionOptions());
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        restored.ReadCheckpoint(ref reader, new UaSubscriptionOptions().MaximumConditionRefreshEvents);
        reader.EnsureEnd();
        var expected = Drain(original);
        var actual = Drain(restored);
        Assert.That(actual.Select(fields => fields.EventFields![1].GetUInt16()), Is.EqualTo(discardOldest ? new ushort[] { 1, 4, 5 } : new ushort[] { 2, 1, 4, 1 }));
        Assert.That(actual.Select(fields => fields.EventFields![0].Value), Is.EqualTo(expected.Select(fields => fields.EventFields![0].Value)));
        Assert.That(actual.Select(fields => (byte[])fields.EventFields![2].Value!), Is.EqualTo(expected.Select(fields => (byte[])fields.EventFields![2].Value!)));
        Assert.That(actual.Select(fields => fields.EventFields![3].GetDateTime()), Is.EqualTo(expected.Select(fields => fields.EventFields![3].GetDateTime())));

    }

    /// <summary>
    /// 每个业务事件使用明确可区分的EventId，溢出事件仍由生产状态机生成其原始唯一身份。
    /// </summary>
    private static UaEvent Event(HandshakeClock clock, ushort severity) => new(UaNodeIds.BaseEventType, UaNodeIds.Server, "Source", clock.GetUtcNow().UtcDateTime,
        new UaLocalizedText("Checkpoint event"), severity, eventId: new byte[] { (byte)severity });

    /// <summary>
    /// 原始点和半开网格一起恢复，服务器默认品质配置改变不替换已经生效的聚合合同。
    /// </summary>
    [Test]
    public void AggregateCheckpointContinuesTheSameGridAndExplicitQualityConfiguration()
    {
        var clock = new HandshakeClock();
        var options = new UaSubscriptionOptions { MinimumProcessingInterval = 40 };
        var originalValues = new List<UaDataValue>();
        var filter = Filter(clock);
        var original = new UaAggregateMonitoredItemState(filter, 10, 4, true, options, clock.GetUtcNow().UtcDateTime, originalValues.Add);
        original.Sample(Value(clock, 0), clock.GetUtcNow().UtcDateTime);
        clock.Advance(TimeSpan.FromMilliseconds(20));
        original.Sample(Value(clock, 20), clock.GetUtcNow().UtcDateTime);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        original.WriteCheckpoint(ref writer);
        var restoredValues = new List<UaDataValue>();
        var changedDefaults = new UaSubscriptionOptions
        { MinimumProcessingInterval = 40, AggregateConfiguration = new UaAggregateOptions { PercentDataGood = 1, PercentDataBad = 1, TreatUncertainAsBad = false } };
        var restored = new UaAggregateMonitoredItemState(original.CreateFilter(), 10, 4, true, changedDefaults,
            clock.GetUtcNow().UtcDateTime, restoredValues.Add);
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        restored.ReadCheckpoint(ref reader, 0);
        reader.EnsureEnd();
        for (var point = 40; point <= 80; point += 20)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            original.Sample(Value(clock, point), clock.GetUtcNow().UtcDateTime);
            restored.Sample(Value(clock, point), clock.GetUtcNow().UtcDateTime);
        }
        Assert.That(restoredValues.Select(value => value.Value!.Value.GetDouble()), Is.EqualTo(new[] { 10d, 50d }));
        Assert.That(restoredValues, Is.EqualTo(originalValues));
        Assert.That(restored.NextStartTime, Is.EqualTo(original.NextStartTime));
    }

    /// <summary>
    /// 在途历史读取不能跨进程复活，丢失代次解除等待但第一完成区间必须明确报告输入丢失。
    /// </summary>
    [TestCase(false, TestName = "DurableAggregateLoss_InterruptedInitialHistory")]
    [TestCase(true, TestName = "DurableAggregateLoss_OfflineSamplingGap")]
    public void LostInputsReportBadDataLostRatherThanACompleteSuccessfulAggregate(bool offline)
    {
        var clock = new HandshakeClock();
        var options = new UaSubscriptionOptions { MinimumProcessingInterval = 40 };
        var original = new UaAggregateMonitoredItemState(Filter(clock), 10, 4, true, options, clock.GetUtcNow().UtcDateTime, _ => { });
        original.Sample(Value(clock, 0), clock.GetUtcNow().UtcDateTime);
        clock.Advance(TimeSpan.FromMilliseconds(20));
        original.Sample(Value(clock, 20), clock.GetUtcNow().UtcDateTime);
        if (!offline) Assert.That(original.BeginInitialHistory(clock.GetUtcNow().UtcDateTime), Is.True);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        original.WriteCheckpoint(ref writer);
        var values = new List<UaDataValue>();
        var restored = new UaAggregateMonitoredItemState(original.CreateFilter(), 10, 4, true, options, clock.GetUtcNow().UtcDateTime, values.Add);
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        restored.ReadCheckpoint(ref reader, offline ? 20 : 0);
        reader.EnsureEnd();
        Assert.That(restored.InitialHistoryPending, Is.False);
        clock.Advance(TimeSpan.FromMilliseconds(20));
        restored.Sample(Value(clock, 40), clock.GetUtcNow().UtcDateTime);
        Assert.That(values.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadDataLost));
        Assert.That(values.Single().Value, Is.Null);
        clock.Advance(TimeSpan.FromMilliseconds(40));
        restored.Sample(Value(clock, 80), clock.GetUtcNow().UtcDateTime);
        Assert.That(values.Last().StatusCode & UaStatusCodeMasks.CodeBits, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(values.Last().Value!.Value.GetDouble(), Is.EqualTo(40d));
    }

    /// <summary>
    /// 注释组合身份在无缺口恢复后继续支持去重和删除，离线或在途历史丢失则持续报告坏品质而非猜测零值。
    /// </summary>
    [TestCase("continuous", TestName = "DurableAnnotations_IdentitiesAndRemoval")]
    [TestCase("offline", TestName = "DurableAnnotations_OfflineGapStaysVisible")]
    [TestCase("pending", TestName = "DurableAnnotations_InterruptedHistoryStaysVisible")]
    public void AnnotationCheckpointPreservesIdentitiesAndNeverHidesAnUnrecoverableInputGap(string mode)
    {
        var clock = new HandshakeClock();
        var start = clock.GetUtcNow().UtcDateTime;
        var filter = new AggregateFilter
        {
            AggregateType = UaNodeIds.AggregateFunctionAnnotationCount,
            StartTime = start,
            ProcessingInterval = 40,
            AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
        };
        var options = new UaSubscriptionOptions { MinimumProcessingInterval = 40 };
        var original = new UaAggregateMonitoredItemState(filter, 10, 4, true, options, start, _ => { }, annotationAvailable: true);
        original.Sample(Value(clock, 0), start);
        var first = Annotation(start, 10, 1);
        var second = Annotation(start, 30, 2);
        original.UpdateAnnotations(new[] { first, second }, false);
        if (mode == "pending") Assert.That(original.BeginInitialHistory(start), Is.True);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        original.WriteCheckpoint(ref writer);
        var values = new List<UaDataValue>();
        var restored = new UaAggregateMonitoredItemState(original.CreateFilter(), 10, 4, true, options, start, values.Add, annotationAvailable: true);
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        restored.ReadCheckpoint(ref reader, mode == "offline" ? 10 : 0);
        reader.EnsureEnd();
        restored.UpdateAnnotations(new[] { first, second }, false);
        restored.UpdateAnnotations(new[] { first }, true);
        restored.UpdateAnnotations(new[] { Annotation(start, 35, 3) }, false);
        clock.Advance(TimeSpan.FromMilliseconds(40));
        restored.Sample(Value(clock, 40), clock.GetUtcNow().UtcDateTime);
        Assert.That(values.Single().SourceTimestamp, Is.EqualTo(start));
        if (mode == "continuous")
        {
            Assert.That(values.Single().StatusCode & UaStatusCodeMasks.CodeBits, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(values.Single().Value!.Value.GetInt32(), Is.EqualTo(2));
        }
        else
        {
            Assert.That(values.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadDataLost));
            Assert.That(values.Single().Value, Is.Null);
            clock.Advance(TimeSpan.FromMilliseconds(40));
            restored.Sample(Value(clock, 80), clock.GetUtcNow().UtcDateTime);
            Assert.That(values.Last().StatusCode, Is.EqualTo(UaStatusCodes.BadDataLost));
            Assert.That(values.Last().Value, Is.Null);
        }
    }

    /// <summary>
    /// 注释通过正式编码捕获不可变组合身份，文本不参与来源时刻和创建时刻的去重。
    /// </summary>
    private static UaHistoryAnnotation Annotation(DateTime start, int source, int created) => UaHistoryAnnotation.Capture(new UaDataValue(
        new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(new Annotation
        { AnnotationTime = start.AddMilliseconds(created), Message = "Durable annotation", UserName = "operator" })),
        SourceTimestamp: start.AddMilliseconds(source)));

    /// <summary>
    /// Sampling触发资格、关联身份、数值范围、死区基线和待重发标记都在相同检查点中恢复。
    /// </summary>
    [Test]
    public void DataItemCheckpointKeepsTriggerRangeDeadbandAndResendState()
    {
        var clock = new HandshakeClock();
        var options = new UaSubscriptionOptions();
        var space = new UaAddressSpace("urn:durable-notifications");
        var node = new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), default, UaNodeIds.Int32,
            new UaDataValue(new UaVariant(UaBuiltInType.Int32, new[] { 10, 20, 30 }, true)), valueRank: UaValueRanks.OneDimension);
        space.AddNode(node);
        var item = new UaMonitoredItemState(1, node, space, new MonitoredItemCreateRequest
        {
            ItemToMonitor = new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value, IndexRange = "1:2" },
            MonitoringMode = MonitoringMode.Sampling,
            RequestedParameters = new MonitoringParameters
            {
                SamplingInterval = 20,
                QueueSize = 4,
                ClientHandle = 17,
                Filter = UaMessageEncoding.EncodeExtension(new DataChangeFilter
                {
                    Trigger = DataChangeTrigger.StatusValue,
                    DeadbandType = (uint)DeadbandType.Absolute,
                    DeadbandValue = 5
                })
            }
        }, TimestampsToReturn.Source, 20, options, clock);
        item.Sample(clock, clock.GetTimestamp());
        item.Triggered = true;
        item.Links.Add(2);
        var restored = Restore(item, space, clock, options);
        Assert.That(restored.Triggered, Is.True);
        Assert.That(restored.Links, Is.EquivalentTo(new uint[] { 2 }));
        Assert.That((int[])restored.Take().Value.Value!.Value.Value!, Is.EqualTo(new[] { 20, 30 }));
        Assert.That(restored.HasNotifications, Is.False);
        node.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.Int32, new[] { 99, 21, 31 }, true)));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        Assert.That(restored.Sample(clock, clock.GetTimestamp()), Is.False);
        node.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.Int32, new[] { 99, 26, 31 }, true)));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        Assert.That(restored.Sample(clock, clock.GetTimestamp()), Is.True);
        restored.Triggered = true;
        Assert.That((int[])restored.Take().Value.Value!.Value.Value!, Is.EqualTo(new[] { 26, 31 }));
        restored.SetMode(MonitoringMode.Reporting);
        restored.ResendData();
        restored = Restore(restored, space, clock, options);
        Assert.That((int[])restored.Take().Value.Value!.Value.Value!, Is.EqualTo(new[] { 26, 31 }));
        Assert.That(restored.HasNotifications, Is.False);
    }

    /// <summary>
    /// 显式定义和状态正文必须完整消费，恢复只走已有生产读取入口。
    /// </summary>
    private static UaMonitoredItemState Restore(UaMonitoredItemState item, UaAddressSpace space, HandshakeClock clock, UaSubscriptionOptions options)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        item.WriteCheckpoint(ref writer, clock, clock.GetTimestamp());
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        var restored = UaMonitoredItemState.ReadCheckpoint(ref reader, space, clock, options, 20, 0, null, false,
            options.MaximumQueuedValues, options.MaximumAggregateItems, options.MaximumConditionRefreshEvents);
        reader.EnsureEnd();
        return restored;
    }

    /// <summary>
    /// 平均值使用标准聚合身份，默认品质在构造时捕获，网格间隔独立于发布周期。
    /// </summary>
    private static AggregateFilter Filter(HandshakeClock clock) => new()
    {
        AggregateType = UaNodeIds.AggregateFunctionAverage,
        StartTime = clock.GetUtcNow().UtcDateTime,
        ProcessingInterval = 40,
        AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
    };

    /// <summary>
    /// 原始值的来源时间由同一可推进时钟产生，不依赖实际执行速度。
    /// </summary>
    private static UaDataValue Value(HandshakeClock clock, int value) => new(UaVariant.FromInt32(value), SourceTimestamp: clock.GetUtcNow().UtcDateTime);

    /// <summary>
    /// 标准字段按完整限定名与Value属性选择，事件ID也通过正常过滤计划投影。
    /// </summary>
    private static SimpleAttributeOperand Field(string name) => new()
    {
        TypeDefinitionId = UaNodeIds.BaseEventType,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = new[] { new UaQualifiedName(0, name) }
    };

    /// <summary>
    /// 排空真实事件队列用于比较业务顺序与独占字段，不以内部计数替代消费结果。
    /// </summary>
    private static EventFieldList[] Drain(UaEventMonitoredItemState item)
    {
        var values = new List<EventFieldList>();
        while (item.HasNotifications) values.Add(item.Take(17));
        return values.ToArray();
    }
}
