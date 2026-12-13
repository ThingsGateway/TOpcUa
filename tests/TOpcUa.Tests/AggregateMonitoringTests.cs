using System;
using System.Linq;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 用可控时间核对监控聚合的独立手算向量、参数修订、原始所有权、队列和过滤器生命周期。
/// </summary>
public sealed class AggregateMonitoringTests
{
    /// <summary>
    /// 手算结果同时检查完整品质位，不能把错误历史标记掩盖为Good严重级别。
    /// </summary>
    private const uint Calculated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated;
    /// <summary>
    /// 时间轴和采样调度使用相同的独占时钟。
    /// </summary>
    private HandshakeClock _clock = null!;
    /// <summary>
    /// 每个用例独占的模型和数值节点，不依赖其他用例的队列。
    /// </summary>
    private UaAddressSpace _space = null!;
    /// <summary>
    /// 业务源可以通过正式节点更新入口设置准确来源时刻。
    /// </summary>
    private UaNode _node = null!;
    /// <summary>
    /// 固定本用例区间网格的UTC起点。
    /// </summary>
    private DateTime _origin;

    /// <summary>
    /// 新建独立实例，所有时间推进均由测试完成。
    /// </summary>
    [SetUp]
    public void CreateState()
    {
        _clock = new HandshakeClock();
        _origin = _clock.GetUtcNow().UtcDateTime;
        _space = new UaAddressSpace("urn:aggregate-monitoring-tests");
        _node = new UaNode(new UaNodeId("Signal", 1), NodeClass.Variable, new UaQualifiedName(1, "Signal"), new UaLocalizedText("Signal"),
            UaNodeIds.Int32, Value(0), writable: true);
        _space.AddNode(_node);
    }

    /// <summary>
    /// 所有实时数据函数使用独立手算六点向量；来源时间按函数保留，服务器时间必须为区间终点。
    /// </summary>
    [TestCase(UaNodeIdValues.AggregateFunctionInterpolative, 0, UaBuiltInType.Int32, 0, UaStatusCodes.Good)]
    [TestCase(UaNodeIdValues.AggregateFunctionAverage, 4, UaBuiltInType.Double, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionTimeAverage, 5, UaBuiltInType.Double, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionTimeAverage2, 5, UaBuiltInType.Double, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionTotal, 50, UaBuiltInType.Double, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionTotal2, 50, UaBuiltInType.Double, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionMinimum, 0, UaBuiltInType.Int32, 0, UaStatusCodes.Good)]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximum, 8, UaBuiltInType.Int32, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionMinimumActualTime, 0, UaBuiltInType.Int32, 0, UaStatusCodes.Good)]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximumActualTime, 8, UaBuiltInType.Int32, 8000, UaStatusCodes.Good)]
    [TestCase(UaNodeIdValues.AggregateFunctionRange, 8, UaBuiltInType.Int32, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionMinimum2, 0, UaBuiltInType.Int32, 0, UaStatusCodes.Good)]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximum2, 10, UaBuiltInType.Int32, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionMinimumActualTime2, 0, UaBuiltInType.Int32, 0, UaStatusCodes.Good)]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximumActualTime2, 10, UaBuiltInType.Int32, 9999,
        UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated)]
    [TestCase(UaNodeIdValues.AggregateFunctionRange2, 10, UaBuiltInType.Int32, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionCount, 5, UaBuiltInType.Int32, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionDurationInStateZero, 2000, UaBuiltInType.Double, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionDurationInStateNonZero, 8000, UaBuiltInType.Double, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionNumberOfTransitions, 5, UaBuiltInType.Int32, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionStart, 0, UaBuiltInType.Int32, 0, UaStatusCodes.Good)]
    [TestCase(UaNodeIdValues.AggregateFunctionEnd, 8, UaBuiltInType.Int32, 8000, UaStatusCodes.Good)]
    [TestCase(UaNodeIdValues.AggregateFunctionDelta, 8, UaBuiltInType.Int32, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionStartBound, 0, UaBuiltInType.Int32, 0, UaStatusCodes.Good)]
    [TestCase(UaNodeIdValues.AggregateFunctionEndBound, 10, UaBuiltInType.Int32, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionDeltaBounds, 10, UaBuiltInType.Int32, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionDurationGood, 10000, UaBuiltInType.Double, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionDurationBad, 0, UaBuiltInType.Double, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionPercentGood, 100, UaBuiltInType.Double, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionPercentBad, 0, UaBuiltInType.Double, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionWorstQuality, 0, UaBuiltInType.StatusCode, 0, Calculated | UaStatusCodeMasks.HistorianMultipleValues)]
    [TestCase(UaNodeIdValues.AggregateFunctionWorstQuality2, 0, UaBuiltInType.StatusCode, 0, Calculated | UaStatusCodeMasks.HistorianMultipleValues)]
    [TestCase(UaNodeIdValues.AggregateFunctionVariancePopulation, 8, UaBuiltInType.Double, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionVarianceSample, 10, UaBuiltInType.Double, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionStandardDeviationPopulation, 2.8284271247461903, UaBuiltInType.Double, 0, Calculated)]
    [TestCase(UaNodeIdValues.AggregateFunctionStandardDeviationSample, 3.1622776601683795, UaBuiltInType.Double, 0, Calculated)]
    public void EveryLiveAggregatePreservesTheExactValueTypeQualityAndIntervalEnd(uint function, double expected, UaBuiltInType type,
        int sourceMilliseconds, uint status)
    {
        var item = CreateItem(function, sampling: 2000, processing: 10000);
        item.Sample(_clock, _clock.GetTimestamp());
        Assert.That(item.HasNotifications, Is.False);
        for (var second = 2; second <= 10; second += 2)
        {
            _clock.Advance(TimeSpan.FromSeconds(2));
            _node.UpdateValue(Value(second * 1000, second));
            item.Sample(_clock, _clock.GetTimestamp());
        }
        Assert.That(item.HasNotifications, Is.True);
        var result = item.Take().Value;
        Assert.That(result.Value, Is.Not.Null);
        Assert.That(result.Value!.Value.Type, Is.EqualTo(type));
        var number = type switch
        {
            UaBuiltInType.Int32 => result.Value.Value.GetInt32(),
            UaBuiltInType.StatusCode => result.Value.Value.GetStatusCode(),
            _ => result.Value.Value.GetDouble()
        };
        Assert.That(number, Is.EqualTo(expected).Within(1e-12));
        Assert.That(result.StatusCode, Is.EqualTo(status));
        Assert.That(result.SourceTimestamp, Is.EqualTo(_origin.AddMilliseconds(sourceMilliseconds)));
        Assert.That(result.ServerTimestamp, Is.EqualTo(_origin.AddSeconds(10)));
        Assert.That(item.HasNotifications, Is.False);
    }

    /// <summary>
    /// 修订起点保持客户端网格，修订间隔至少两倍采样，默认配置与结果正文都不借用客户端对象。
    /// </summary>
    [Test]
    public void RevisionRetainsTheRequestedGridAndCapturesIndependentQualityDefaults()
    {
        _clock.Advance(TimeSpan.FromMilliseconds(5555));
        var filter = Filter(UaNodeIdValues.AggregateFunctionAverage, 1);
        var item = CreateItem(filter, sampling: 500, queueSize: 3);
        var result = (AggregateFilterResult)UaMessageEncoding.DecodeExtension(item.FilterResult)!;
        Assert.That(result.RevisedProcessingInterval, Is.EqualTo(1000));
        Assert.That(result.RevisedStartTime, Is.EqualTo(_origin.AddSeconds(3)));
        Assert.That(result.RevisedAggregateConfiguration.PercentDataGood, Is.EqualTo(100));
        Assert.That(result.RevisedAggregateConfiguration.UseServerCapabilitiesDefaults, Is.False);
        filter.AggregateConfiguration.PercentDataGood = 101;
        result.RevisedAggregateConfiguration.PercentDataGood = 1;
        item.FilterResult.Body![0] ^= 1;
        var fresh = (AggregateFilterResult)UaMessageEncoding.DecodeExtension(item.FilterResult)!;
        Assert.That(fresh.RevisedAggregateConfiguration.PercentDataGood, Is.EqualTo(100));
        Assert.That(fresh.RevisedStartTime, Is.EqualTo(_origin.AddSeconds(3)));
    }

    /// <summary>
    /// 等价修改与失败修改都保留未完成区间，修改句柄后通知仍包含修改前的原始样本。
    /// </summary>
    [Test]
    public void EquivalentAndRejectedChangesPreserveTheUnfinishedInterval()
    {
        var filter = Filter(UaNodeIdValues.AggregateFunctionAverage, 2000);
        var item = CreateItem(filter, 1000);
        Sample(item, 0, 0);
        Sample(item, 1000, 10);
        var invalid = Parameters(Filter(UaNodeIdValues.AggregateFunctionAnnotationCount, 2000), 1000, 4);
        Assert.That(Assert.Throws<UaException>(() => item.Configure(invalid, TimestampsToReturn.Both, 20, new UaSubscriptionOptions()))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadAggregateNotSupported));
        var change = Parameters(filter, 1000, 4);
        change.ClientHandle = 55;
        item.Configure(change, TimestampsToReturn.Both, 20, new UaSubscriptionOptions());
        Sample(item, 2000, 20);
        var notification = item.Take();
        Assert.That(notification.ClientHandle, Is.EqualTo(55));
        Assert.That(notification.Value.Value!.Value.GetDouble(), Is.EqualTo(5));
        Assert.That(notification.Value.SourceTimestamp, Is.EqualTo(_origin));
        Assert.That(notification.Value.ServerTimestamp, Is.EqualTo(_origin.AddSeconds(2)));
    }

    /// <summary>
    /// 每个完整半开区间都报告，即使结果相同；普通队列仍执行两种溢出方向。
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void CompletedIntervalsUseTheExistingQueueDirectionAndOverflow(bool discardOldest)
    {
        var item = CreateItem(Filter(UaNodeIdValues.AggregateFunctionAverage, 2000), 1000, 2, discardOldest);
        for (var second = 0; second <= 6; second++) Sample(item, second * 1000, second);
        var first = item.Take().Value;
        var last = item.Take().Value;
        Assert.That(first.Value!.Value.GetDouble(), Is.EqualTo(discardOldest ? 2.5 : 0.5));
        Assert.That(last.Value!.Value.GetDouble(), Is.EqualTo(4.5));
        Assert.That(first.SourceTimestamp, Is.EqualTo(_origin.AddSeconds(discardOldest ? 2 : 0)));
        Assert.That(last.ServerTimestamp, Is.EqualTo(_origin.AddSeconds(6)));
        Assert.That((discardOldest ? first : last).StatusCode, Is.EqualTo(Calculated | UaStatusCodeMasks.Overflow));
        Assert.That(item.HasNotifications, Is.False);
    }

    /// <summary>
    /// 重复与倒序来源点不被重复计数，禁用后重新启用不会把停用前的原始值拼入新区间。
    /// </summary>
    [Test]
    public void DuplicateSourceTimesAndDisabledPeriodsCannotInventRawSamples()
    {
        var item = CreateItem(UaNodeIdValues.AggregateFunctionCount, 1000, 2000);
        Sample(item, 0, 10);
        _clock.Advance(TimeSpan.FromSeconds(1));
        item.Sample(_clock, _clock.GetTimestamp());
        _clock.Advance(TimeSpan.FromSeconds(1));
        _node.UpdateValue(Value(-1000, 999));
        item.Sample(_clock, _clock.GetTimestamp());
        Assert.That(item.Take().Value.Value!.Value.GetInt32(), Is.EqualTo(1));
        item.SetMode(MonitoringMode.Disabled);
        _clock.Advance(TimeSpan.FromSeconds(3));
        item.SetMode(MonitoringMode.Reporting);
        _node.UpdateValue(Value(5000, 50));
        item.Sample(_clock, _clock.GetTimestamp());
        Sample(item, 6000, 60);
        var result = item.Take().Value;
        Assert.That(result.Value!.Value.GetInt32(), Is.EqualTo(1));
        Assert.That(result.SourceTimestamp, Is.EqualTo(_origin.AddSeconds(4)));
        Assert.That(result.StatusCode, Is.EqualTo(Calculated | UaStatusCodeMasks.HistorianPartial));
    }

    /// <summary>
    /// 相邻UInt64高位样本直接进入生成数值路径，极差不能经Double公共域丢失最低位。
    /// </summary>
    [Test]
    public void AdjacentUInt64ValuesKeepTheirExactLiveRange()
    {
        var item = CreateItem(UaNodeIdValues.AggregateFunctionRange, 1000, 2000);
        for (var index = 0; index <= 2; index++)
        {
            if (index != 0) _clock.Advance(TimeSpan.FromSeconds(1));
            _node.UpdateValue(Value(index * 1000) with { Value = UaVariant.FromUInt64(ulong.MaxValue - 2 + (ulong)index) });
            item.Sample(_clock, _clock.GetTimestamp());
        }
        var result = item.Take().Value;
        Assert.That(result.Value!.Value.Type, Is.EqualTo(UaBuiltInType.UInt64));
        Assert.That(result.Value.Value.GetUInt64(), Is.EqualTo(1UL));
        Assert.That(result.StatusCode, Is.EqualTo(Calculated));
    }

    /// <summary>
    /// 输入正文预算失败必须出现在业务品质中，不能输出经过静默裁剪的平均数。
    /// </summary>
    [Test]
    public void RawByteBudgetProducesAnExplicitIntervalFailure()
    {
        var item = CreateItem(Filter(UaNodeIdValues.AggregateFunctionAverage, 2000), 1000,
            options: new UaSubscriptionOptions { MaximumAggregateBytesPerItem = 1 });
        Sample(item, 0, 10);
        Sample(item, 1000, 20);
        Sample(item, 2000, 30);
        var result = item.Take().Value;
        Assert.That(result.Value, Is.Null);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyOperations));
        Assert.That(result.ServerTimestamp, Is.EqualTo(_origin.AddSeconds(2)));
    }

    /// <summary>
    /// 调度跨越五万个区间仍保留正确队列边缘和丢失标记，不用补造原始点来填充空区间。
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void ALongSchedulerGapKeepsTheCorrectQueueEdgesAndReportsOverflow(bool discardOldest)
    {
        var item = CreateItem(Filter(UaNodeIdValues.AggregateFunctionAverage, 2000), 1000, 2, discardOldest);
        Sample(item, 0, 10);
        Sample(item, 100000000, 20);
        var first = item.Take().Value;
        var last = item.Take().Value;
        Assert.That(first.SourceTimestamp, Is.EqualTo(_origin.AddMilliseconds(discardOldest ? 99996000 : 0)));
        Assert.That(last.SourceTimestamp, Is.EqualTo(_origin.AddMilliseconds(99998000)));
        Assert.That(last.ServerTimestamp, Is.EqualTo(_origin.AddMilliseconds(100000000)));
        Assert.That((discardOldest ? first : last).StatusCode & UaStatusCodeMasks.Overflow, Is.EqualTo(UaStatusCodeMasks.Overflow));
        if (!discardOldest) Assert.That(first.Value!.Value.GetDouble(), Is.EqualTo(10));
        Assert.That(last.StatusCode & UaStatusCodeMasks.CodeBits, Is.EqualTo(UaStatusCodes.BadNoData));
        Assert.That(item.HasNotifications, Is.False);
    }

    /// <summary>
    /// 归档入口同步取得数组所有权，外部修改原始数组和已交付结果均不能污染未完成区间的边界。
    /// </summary>
    [Test]
    public void RawArraysAndDeliveredValuesDoNotShareTheLiveAggregateSnapshot()
    {
        var original = new[] { 1, 2 };
        _node.UpdateValue(Value(0) with { Value = new UaVariant(UaBuiltInType.Int32, original, true) });
        var item = CreateItem(UaNodeIdValues.AggregateFunctionStart, 1000, 2000);
        item.Sample(_clock, _clock.GetTimestamp());
        original[0] = 999;
        _clock.Advance(TimeSpan.FromSeconds(1));
        _node.UpdateValue(Value(1000) with { Value = new UaVariant(UaBuiltInType.Int32, new[] { 3, 4 }, true) });
        item.Sample(_clock, _clock.GetTimestamp());
        _clock.Advance(TimeSpan.FromSeconds(1));
        _node.UpdateValue(Value(2000) with { Value = new UaVariant(UaBuiltInType.Int32, new[] { 5, 6 }, true) });
        item.Sample(_clock, _clock.GetTimestamp());
        var first = (int[])item.Take().Value.Value!.Value.Value!;
        Assert.That(first, Is.EqualTo(new[] { 1, 2 }));
        first[0] = 777;
        _clock.Advance(TimeSpan.FromSeconds(2));
        _node.UpdateValue(Value(4000) with { Value = new UaVariant(UaBuiltInType.Int32, new[] { 7, 8 }, true) });
        item.Sample(_clock, _clock.GetTimestamp());
        Assert.That((int[])item.Take().Value.Value!.Value.Value!, Is.EqualTo(new[] { 5, 6 }));
    }

    /// <summary>
    /// 零、负值及非有限处理间隔按共同下界修订，缺省来源时间使用真实采样时刻。
    /// </summary>
    [TestCase(0d)]
    [TestCase(-1d)]
    [TestCase(double.NaN)]
    [TestCase(double.PositiveInfinity)]
    public void UnspecifiedIntervalsAndSourceTimesUseTheRevisedSamplingContract(double processing)
    {
        var item = CreateItem(Filter(UaNodeIdValues.AggregateFunctionCount, processing), 500);
        _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(1), SourceTimestamp: DateTime.MinValue));
        item.Sample(_clock, _clock.GetTimestamp());
        _clock.Advance(TimeSpan.FromMilliseconds(500));
        item.Sample(_clock, _clock.GetTimestamp());
        _clock.Advance(TimeSpan.FromMilliseconds(500));
        item.Sample(_clock, _clock.GetTimestamp());
        var result = item.Take().Value;
        Assert.That(result.Value!.Value.GetInt32(), Is.EqualTo(2));
        Assert.That(result.StatusCode, Is.EqualTo(Calculated));
        Assert.That(result.ServerTimestamp, Is.EqualTo(_origin.AddSeconds(1)));
    }

    /// <summary>
    /// 不合法函数、品质和时间请求在安装前拒绝，不能分配正常监控项再异步静默失败。
    /// </summary>
    [TestCase("function", UaStatusCodes.BadAggregateNotSupported)]
    [TestCase("quality", UaStatusCodes.BadAggregateConfigurationRejected)]
    [TestCase("interval", UaStatusCodes.BadAggregateInvalidInputs)]
    [TestCase("sample_budget", UaStatusCodes.BadAggregateInvalidInputs)]
    [TestCase("attribute", UaStatusCodes.BadFilterNotAllowed)]
    public void InvalidFiltersAreRejectedBeforeInstallation(string scenario, uint expected)
    {
        var filter = Filter(UaNodeIdValues.AggregateFunctionAverage, 2000);
        if (scenario == "function") filter.AggregateType = new UaNodeId("unknown-function", 1);
        if (scenario == "quality")
        {
            filter.AggregateConfiguration.UseServerCapabilitiesDefaults = false;
            filter.AggregateConfiguration.PercentDataGood = 101;
        }
        if (scenario == "interval") filter.ProcessingInterval = double.MaxValue;
        if (scenario == "sample_budget") filter.ProcessingInterval = 10000000;
        var request = Request(filter, 1000, 4);
        if (scenario == "attribute") request.ItemToMonitor.AttributeId = UaAttributeIds.DisplayName;
        var exception = Assert.Throws<UaException>(() => new UaMonitoredItemState(1, _node, _space, request,
            TimestampsToReturn.Both, 20, new UaSubscriptionOptions(), _clock));
        Assert.That(exception!.StatusCode, Is.EqualTo(expected));
    }

    /// <summary>
    /// 创建、普通项转换、删除和订阅退场共用聚合数量预算，失败转换不改变普通项。
    /// </summary>
    [Test]
    public void AggregateCapacityIsReclaimedByConversionDeletionAndSubscriptionRemoval()
    {
        using var manager = new UaSubscriptionManager(_space, _clock, new UaSubscriptionOptions { MaximumAggregateItems = 1 });
        var session = new UaNodeId("aggregate-owner");
        var header = new RequestHeader { AuthenticationToken = session };
        var subscription = manager.Create(new CreateSubscriptionRequest { RequestHeader = header, RequestedPublishingInterval = 20 }).SubscriptionId;
        var filter = Filter(UaNodeIdValues.AggregateFunctionAverage, 2000);
        var normal = Request(filter, 1000, 4);
        normal.RequestedParameters.Filter = default;
        var created = manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = header,
            SubscriptionId = subscription,
            ItemsToCreate = new[] { Request(filter, 1000, 4), Request(filter, 1000, 4), normal }
        });
        var results = created.Results!;
        Assert.That(results.Select(value => value.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadTooManyMonitoredItems, UaStatusCodes.Good }));
        var change = new ModifyMonitoredItemsRequest
        {
            RequestHeader = header,
            SubscriptionId = subscription,
            ItemsToModify = new[] { new MonitoredItemModifyRequest { MonitoredItemId = results[2].MonitoredItemId,
                RequestedParameters = Parameters(filter, 1000, 4) } }
        };
        Assert.That(manager.ModifyItems(change).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyMonitoredItems));
        Assert.That(manager.DeleteItems(new DeleteMonitoredItemsRequest
        {
            RequestHeader = header,
            SubscriptionId = subscription,
            MonitoredItemIds = new[] { results[0].MonitoredItemId }
        }).Results!.Single(), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(manager.ModifyItems(change).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        change.ItemsToModify![0].RequestedParameters.Filter = default;
        Assert.That(manager.ModifyItems(change).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        change.ItemsToModify[0].RequestedParameters.Filter = UaMessageEncoding.EncodeExtension(filter);
        Assert.That(manager.ModifyItems(change).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(manager.Delete(new DeleteSubscriptionsRequest { RequestHeader = header, SubscriptionIds = new[] { subscription } }).Results!.Single(), Is.EqualTo(UaStatusCodes.Good));
        subscription = manager.Create(new CreateSubscriptionRequest { RequestHeader = header }).SubscriptionId;
        Assert.That(manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = header,
            SubscriptionId = subscription,
            ItemsToCreate = new[] { Request(filter, 1000, 4) }
        }).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 注释属性按真实正文计数，同一创建身份重复采样不重复计数，右边界留给后继区间。
    /// </summary>
    [Test]
    public void AnnotationPropertyCountsDistinctAnnotationsAndPreservesHalfOpenInterval()
    {
        var id = new UaNodeId("annotations", 1);
        var node = new UaNode(id, NodeClass.Variable, new UaQualifiedName(0, "Annotations"), new UaLocalizedText("Annotations"),
            new UaNodeId(UaDataTypeIds.Annotation), new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, Array.Empty<UaExtensionObject>(), true)),
            valueRank: UaValueRanks.OneDimension, typeDefinition: UaNodeIds.PropertyType);
        _space.AddNode(node);
        var request = Request(Filter(UaNodeIdValues.AggregateFunctionAnnotationCount, 2000), 1000, 4);
        request.ItemToMonitor.NodeId = id;
        var item = new UaMonitoredItemState(1, node, _space, request, TimestampsToReturn.Both, 20, new UaSubscriptionOptions(), _clock);
        var first = UaMessageEncoding.EncodeExtension(new Annotation { Message = "first", UserName = "test", AnnotationTime = _origin });
        var second = UaMessageEncoding.EncodeExtension(new Annotation { Message = "second", UserName = "test", AnnotationTime = _origin.AddTicks(1) });
        node.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, new[] { first, first, second }, true), SourceTimestamp: _origin));
        item.Sample(_clock, _clock.GetTimestamp());
        _clock.Advance(TimeSpan.FromSeconds(2));
        node.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, new[] { first }, true), SourceTimestamp: _origin.AddSeconds(2)));
        item.Sample(_clock, _clock.GetTimestamp());
        var value = item.Take().Value;
        Assert.That(value.Value!.Value.Type, Is.EqualTo(UaBuiltInType.Int32));
        Assert.That(value.Value.Value.GetInt32(), Is.EqualTo(2));
        Assert.That(value.StatusCode, Is.EqualTo(Calculated));
        Assert.That(value.SourceTimestamp, Is.EqualTo(_origin));
        Assert.That(value.ServerTimestamp, Is.EqualTo(_origin.AddSeconds(2)));
    }

    /// <summary>
    /// 业务值具有显式来源时间，服务器时标由正式采样入口设置。
    /// </summary>
    private UaDataValue Value(int milliseconds, int number = 0) => new(UaVariant.FromInt32(number), SourceTimestamp: _origin.AddMilliseconds(milliseconds));

    /// <summary>
    /// 按绝对场景时间推进同一单调时钟并执行正式采样，不依赖墙钟延迟。
    /// </summary>
    private void Sample(UaMonitoredItemState item, int milliseconds, int number)
    {
        _clock.Advance(_origin.AddMilliseconds(milliseconds) - _clock.GetUtcNow().UtcDateTime);
        _node.UpdateValue(Value(milliseconds, number));
        item.Sample(_clock, _clock.GetTimestamp());
    }

    /// <summary>
    /// 固定请求起点，品质默认值由服务器配置提供。
    /// </summary>
    private AggregateFilter Filter(uint function, double processing) => new()
    {
        AggregateType = new UaNodeId(function),
        StartTime = _origin,
        ProcessingInterval = processing,
        AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
    };

    /// <summary>
    /// 监控参数经过生产源生成Binary往返后安装，不把可变过滤对象借给内部状态。
    /// </summary>
    private static MonitoringParameters Parameters(AggregateFilter filter, double sampling, uint queueSize, bool discardOldest = true) => new()
    {
        ClientHandle = 7,
        SamplingInterval = sampling,
        QueueSize = queueSize,
        DiscardOldest = discardOldest,
        Filter = UaMessageEncoding.EncodeExtension(filter)
    };

    /// <summary>
    /// 根据聚合过滤器、采样周期和队列策略建立监视项请求。
    /// </summary>
    private MonitoredItemCreateRequest Request(AggregateFilter filter, double sampling, uint queueSize, bool discardOldest = true) => new()
    {
        ItemToMonitor = new ReadValueId { NodeId = _node.NodeId, AttributeId = UaAttributeIds.Value },
        MonitoringMode = MonitoringMode.Reporting,
        RequestedParameters = Parameters(filter, sampling, queueSize, discardOldest)
    };

    /// <summary>
    /// 为普通手算场景使用相同默认配置，处理间隔与采样间隔分别提供。
    /// </summary>
    private UaMonitoredItemState CreateItem(uint function, double sampling = 1000, double processing = 2000) => CreateItem(Filter(function, processing), sampling);

    /// <summary>
    /// 可显式调整资源预算与队列，但不替换被测过滤器实现。
    /// </summary>
    private UaMonitoredItemState CreateItem(AggregateFilter filter, double sampling, uint queueSize = 4, bool discardOldest = true,
        UaSubscriptionOptions? options = null) => new(1, _node, _space, Request(filter, sampling, queueSize, discardOldest),
            TimestampsToReturn.Both, 20, options ?? new UaSubscriptionOptions(), _clock);
}
