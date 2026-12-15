using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 通过公开历史provider核对独立手算聚合向量、半开区间、品质配置、精度和稳定分页。
/// </summary>
public sealed class HistoryAggregateTests
{
    /// <summary>
    /// 标准计算信息位用于完整状态断言，避免只检查严重级别而遗漏聚合合同。
    /// </summary>
    private const uint Calculated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated;

    /// <summary>
    /// 极值出现在多个样本时的附加标记。
    /// </summary>
    private const uint Multiple = UaStatusCodeMasks.HistorianMultipleValues;

    /// <summary>
    /// 有效实际时刻由区间外端点内移时，结果必须明确标记插值。
    /// </summary>
    private const uint Interpolated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated;

    /// <summary>数值统计仅分配游标索引和单页，逐条消费完整正文后核对平均值及总体方差。</summary>
    [TestCase(UaNodeIdValues.AggregateFunctionAverage, 511.5)]
    [TestCase(UaNodeIdValues.AggregateFunctionVariancePopulation, 87381.25)]
    [NonParallelizable]
    public async Task StatisticsUseOnePassOverOwnedRecords(uint function, double expected)
    {
        const int count = 1024;
        using var store = new UaMemoryHistoryStore();
        var values = Enumerable.Range(0, count).Select(static index => HistoryStoreTests.Value(index, index)).ToArray();
        var inserted = await HistoryStoreTests.Update(store, PerformUpdateType.Insert, values);
        Assert.That(inserted.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        var details = Details(function);
        details.StartTime = HistoryStoreTests.Origin;
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(count);
        details.ProcessingInterval = 0;
        var value = 0d;
        for (var warmup = 0; warmup < 12; warmup++)
        {
            using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
            await reader.ReadAsync(1);
        }
        var measurementThread = Environment.CurrentManagedThreadId;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var iteration = 0; iteration < 16; iteration++)
        {
            using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
            var page = await reader.ReadAsync(1);
            value = page.DataValues[0].Value!.Value.GetDouble();
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(measurementThread));
        Assert.That(value, Is.EqualTo(expected).Within(1e-7));
        Assert.That(allocated, Is.LessThan(16 * 24_576L));
    }

    /// <summary>窄窗只持有四个原始点；旧游标跨存储释放仍按原方向返回两页，品质使用打开时的全库覆盖。</summary>
    [TestCase(UaNodeIdValues.AggregateFunctionAverage, false, 20.5, 22.5)]
    [TestCase(UaNodeIdValues.AggregateFunctionAverage, true, 23.5, 21.5)]
    [TestCase(UaNodeIdValues.AggregateFunctionDelta, false, 1, 1)]
    [TestCase(UaNodeIdValues.AggregateFunctionDelta, true, 1, 1)]
    [TestCase(UaNodeIdValues.AggregateFunctionVariancePopulation, false, 0.25, 0.25)]
    [TestCase(UaNodeIdValues.AggregateFunctionVarianceSample, true, 0.5, 0.5)]
    [TestCase(UaNodeIdValues.AggregateFunctionStandardDeviationPopulation, true, 0.5, 0.5)]
    [TestCase(UaNodeIdValues.AggregateFunctionStandardDeviationSample, false, 0.7071067811865476, 0.7071067811865476)]
    public async Task NumericSnapshotOwnsOnlyWindowAndPreservesCoverage(uint function, bool reverse, double first, double last)
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions { MaximumProcessedRawValues = 4 });
        var values = Enumerable.Range(0, 128).Select(static i => HistoryStoreTests.Value(i, i)).ToArray();
        var inserted = await HistoryStoreTests.Update(store, PerformUpdateType.Insert, values);
        Assert.That(inserted.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        var details = Details(function);
        details.StartTime = HistoryStoreTests.Origin.AddSeconds(reverse ? 24 : 20);
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(reverse ? 20 : 24);
        details.ProcessingInterval = 2000;
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        store.Dispose();
        for (var index = 0; index < 2; index++)
        {
            var page = await reader.ReadAsync(1);
            Assert.That(page.HasMore, Is.EqualTo(index == 0));
            var value = page.DataValues.Single();
            var timestamp = details.StartTime.AddSeconds(index * (reverse ? -2 : 2));
            Assert.That(value.SourceTimestamp, Is.EqualTo(timestamp));
            Assert.That(value.ServerTimestamp, Is.EqualTo(timestamp));
            Assert.That(value.StatusCode, Is.EqualTo(Calculated));
            var numeric = value.Value!.Value;
            var expected = index == 0 ? first : last;
            if (function == UaNodeIdValues.AggregateFunctionDelta)
                Assert.That(numeric.GetInt32(), Is.EqualTo((int)expected));
            else
                Assert.That(numeric.GetDouble(), Is.EqualTo(expected).Within(1e-12));
        }
        Assert.That(reader.RetainedBytes, Is.LessThan(1024), "A four-point window must not retain the other archived values.");
    }

    /// <summary>
    /// 六点线性时间轴的每个函数均有手算值、输出类型、品质及来源时刻的独立预期。
    /// </summary>
    [TestCase(UaNodeIdValues.AggregateFunctionInterpolative, 0, UaBuiltInType.Int32, 0, UaStatusCodes.Good, TestName = "Aggregate_Good_Interpolative")]
    [TestCase(UaNodeIdValues.AggregateFunctionAverage, 4, UaBuiltInType.Double, 0, Calculated, TestName = "Aggregate_Good_Average")]
    [TestCase(UaNodeIdValues.AggregateFunctionTimeAverage, 5, UaBuiltInType.Double, 0, Calculated, TestName = "Aggregate_Good_TimeAverage")]
    [TestCase(UaNodeIdValues.AggregateFunctionTimeAverage2, 5, UaBuiltInType.Double, 0, Calculated, TestName = "Aggregate_Good_TimeAverage2")]
    [TestCase(UaNodeIdValues.AggregateFunctionTotal, 50, UaBuiltInType.Double, 0, Calculated, TestName = "Aggregate_Good_Total")]
    [TestCase(UaNodeIdValues.AggregateFunctionTotal2, 50, UaBuiltInType.Double, 0, Calculated, TestName = "Aggregate_Good_Total2")]
    [TestCase(UaNodeIdValues.AggregateFunctionMinimum, 0, UaBuiltInType.Int32, 0, UaStatusCodes.Good, TestName = "Aggregate_Good_Minimum")]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximum, 8, UaBuiltInType.Int32, 0, Calculated, TestName = "Aggregate_Good_Maximum")]
    [TestCase(UaNodeIdValues.AggregateFunctionMinimumActualTime, 0, UaBuiltInType.Int32, 0, UaStatusCodes.Good, TestName = "Aggregate_Good_MinimumActualTime")]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximumActualTime, 8, UaBuiltInType.Int32, 8000, UaStatusCodes.Good, TestName = "Aggregate_Good_MaximumActualTime")]
    [TestCase(UaNodeIdValues.AggregateFunctionRange, 8, UaBuiltInType.Int32, 0, Calculated, TestName = "Aggregate_Good_Range")]
    [TestCase(UaNodeIdValues.AggregateFunctionMinimum2, 0, UaBuiltInType.Int32, 0, UaStatusCodes.Good, TestName = "Aggregate_Good_Minimum2")]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximum2, 10, UaBuiltInType.Int32, 0, Calculated, TestName = "Aggregate_Good_Maximum2")]
    [TestCase(UaNodeIdValues.AggregateFunctionMinimumActualTime2, 0, UaBuiltInType.Int32, 0, UaStatusCodes.Good, TestName = "Aggregate_Good_MinimumActualTime2")]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximumActualTime2, 10, UaBuiltInType.Int32, 9999, Interpolated, TestName = "Aggregate_Good_MaximumActualTime2")]
    [TestCase(UaNodeIdValues.AggregateFunctionRange2, 10, UaBuiltInType.Int32, 0, Calculated, TestName = "Aggregate_Good_Range2")]
    [TestCase(UaNodeIdValues.AggregateFunctionCount, 5, UaBuiltInType.Int32, 0, Calculated, TestName = "Aggregate_Good_Count")]
    [TestCase(UaNodeIdValues.AggregateFunctionDurationInStateZero, 2000, UaBuiltInType.Double, 0, Calculated, TestName = "Aggregate_Good_DurationInStateZero")]
    [TestCase(UaNodeIdValues.AggregateFunctionDurationInStateNonZero, 8000, UaBuiltInType.Double, 0, Calculated, TestName = "Aggregate_Good_DurationInStateNonZero")]
    [TestCase(UaNodeIdValues.AggregateFunctionNumberOfTransitions, 5, UaBuiltInType.Int32, 0, Calculated, TestName = "Aggregate_Good_NumberOfTransitions")]
    [TestCase(UaNodeIdValues.AggregateFunctionStart, 0, UaBuiltInType.Int32, 0, UaStatusCodes.Good, TestName = "Aggregate_Good_Start")]
    [TestCase(UaNodeIdValues.AggregateFunctionEnd, 8, UaBuiltInType.Int32, 8000, UaStatusCodes.Good, TestName = "Aggregate_Good_End")]
    [TestCase(UaNodeIdValues.AggregateFunctionDelta, 8, UaBuiltInType.Int32, 0, Calculated, TestName = "Aggregate_Good_Delta")]
    [TestCase(UaNodeIdValues.AggregateFunctionStartBound, 0, UaBuiltInType.Int32, 0, UaStatusCodes.Good, TestName = "Aggregate_Good_StartBound")]
    [TestCase(UaNodeIdValues.AggregateFunctionEndBound, 10, UaBuiltInType.Int32, 0, Calculated, TestName = "Aggregate_Good_EndBound")]
    [TestCase(UaNodeIdValues.AggregateFunctionDeltaBounds, 10, UaBuiltInType.Int32, 0, Calculated, TestName = "Aggregate_Good_DeltaBounds")]
    [TestCase(UaNodeIdValues.AggregateFunctionDurationGood, 10000, UaBuiltInType.Double, 0, Calculated, TestName = "Aggregate_Good_DurationGood")]
    [TestCase(UaNodeIdValues.AggregateFunctionDurationBad, 0, UaBuiltInType.Double, 0, Calculated, TestName = "Aggregate_Good_DurationBad")]
    [TestCase(UaNodeIdValues.AggregateFunctionPercentGood, 100, UaBuiltInType.Double, 0, Calculated, TestName = "Aggregate_Good_PercentGood")]
    [TestCase(UaNodeIdValues.AggregateFunctionPercentBad, 0, UaBuiltInType.Double, 0, Calculated, TestName = "Aggregate_Good_PercentBad")]
    [TestCase(UaNodeIdValues.AggregateFunctionWorstQuality, 0, UaBuiltInType.StatusCode, 0, Calculated | Multiple, TestName = "Aggregate_Good_WorstQuality")]
    [TestCase(UaNodeIdValues.AggregateFunctionWorstQuality2, 0, UaBuiltInType.StatusCode, 0, Calculated | Multiple, TestName = "Aggregate_Good_WorstQuality2")]
    [TestCase(UaNodeIdValues.AggregateFunctionStandardDeviationPopulation, 2.8284271247461903, UaBuiltInType.Double, 0, Calculated, TestName = "Aggregate_Good_StandardDeviationPopulation")]
    [TestCase(UaNodeIdValues.AggregateFunctionStandardDeviationSample, 3.1622776601683795, UaBuiltInType.Double, 0, Calculated, TestName = "Aggregate_Good_StandardDeviationSample")]
    [TestCase(UaNodeIdValues.AggregateFunctionVariancePopulation, 8, UaBuiltInType.Double, 0, Calculated, TestName = "Aggregate_Good_VariancePopulation")]
    [TestCase(UaNodeIdValues.AggregateFunctionVarianceSample, 10, UaBuiltInType.Double, 0, Calculated, TestName = "Aggregate_Good_VarianceSample")]
    public async Task EveryDataAggregateKeepsItsValueTypeStatusAndTimestamp(uint function, double expected, UaBuiltInType type, int milliseconds, uint status)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, Enumerable.Range(0, 6).Select(index => HistoryStoreTests.Value(index * 2, index * 2)).ToArray());
        var result = await Read(store, function);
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
        Assert.That(result.SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin.AddMilliseconds(milliseconds)));
        var preservesRaw = function is UaNodeIdValues.AggregateFunctionInterpolative or UaNodeIdValues.AggregateFunctionStart
            or UaNodeIdValues.AggregateFunctionEnd or UaNodeIdValues.AggregateFunctionStartBound;
        Assert.That(result.ServerTimestamp, Is.EqualTo(HistoryStoreTests.Origin.AddMilliseconds(milliseconds + (preservesRaw ? 10 : 0))));
    }

    /// <summary>
    /// 相同有限输入的平均数必须精确保留原值，重复加权不能随样本数量产生舍入漂移。
    /// </summary>
    [TestCase(3)]
    [TestCase(10)]
    [TestCase(100)]
    public async Task ConstantAverageRetainsTheExactFiniteValue(int samples)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, Enumerable.Range(0, samples + 1)
            .Select(index => HistoryStoreTests.Value(index, 0) with { Value = UaVariant.FromDouble(25) }).ToArray());
        var details = Details(UaNodeIdValues.AggregateFunctionAverage);
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(samples);
        details.ProcessingInterval = samples * 1000;
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var result = (await reader.ReadAsync(1)).DataValues.Single();
        Assert.That(result.Value!.Value.GetDouble(), Is.EqualTo(25d));
        Assert.That(result.StatusCode, Is.EqualTo(Calculated));
    }

    /// <summary>极大正负输入的标准差仍可表示，样本与总体按各自分母计算。</summary>
    [TestCase(UaNodeIdValues.AggregateFunctionStandardDeviationPopulation, 1d)]
    [TestCase(UaNodeIdValues.AggregateFunctionStandardDeviationSample, 1.4142135623730951d)]
    public async Task DeviationAvoidsIntermediateSquareOverflow(uint function, double factor)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            HistoryStoreTests.Value(0, 0) with { Value = UaVariant.FromDouble(-1e200) },
            HistoryStoreTests.Value(1, 0) with { Value = UaVariant.FromDouble(1e200) },
            HistoryStoreTests.Value(10, 0));
        var result = await Read(store, function);
        Assert.That(result.Value!.Value.GetDouble() / 1e200, Is.EqualTo(factor).Within(1e-14));
        Assert.That(result.StatusCode, Is.EqualTo(Calculated));
    }

    /// <summary>
    /// 两个方向分别包含请求起点并排除请求终点，恰在区间分界的原始值不得重复或丢失。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task DirectionalHalfOpenIntervalsOwnEveryExactBoundaryOnce(bool reverse)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 0), HistoryStoreTests.Value(5, 5), HistoryStoreTests.Value(10, 10));
        var details = Details(UaNodeIdValues.AggregateFunctionAverage);
        details.ProcessingInterval = 5000;
        if (reverse) (details.StartTime, details.EndTime) = (details.EndTime, details.StartTime);
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var page = await reader.ReadAsync(2);
        Assert.That(page.HasMore, Is.False);
        Assert.That(page.DataValues.Select(value => value.Value!.Value.GetDouble()), Is.EqualTo(reverse ? new[] { 10d, 5d } : new[] { 0d, 5d }));
        Assert.That(page.DataValues.Select(value => value.SourceTimestamp), Is.EqualTo(new[] { details.StartTime, details.StartTime.AddSeconds(reverse ? -5 : 5) }));
    }

    /// <summary>
    /// 源数组、请求配置及后继写入都不能改变已打开聚合游标，取消前一页不会推进位置。
    /// </summary>
    [Test]
    public async Task PagingCapturesConfigurationAndRecordsBeforeConcurrentReplacement()
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 0), HistoryStoreTests.Value(5, 5), HistoryStoreTests.Value(10, 10));
        var details = Details(UaNodeIdValues.AggregateFunctionAverage);
        details.ProcessingInterval = 5000;
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        details.AggregateType![0] = UaNodeIds.AggregateFunctionMaximum;
        details.AggregateConfiguration.PercentDataGood = 101;
        var first = await reader.ReadAsync(1);
        Assert.That(first.HasMore, Is.True);
        Assert.That(first.DataValues[0].Value!.Value.GetDouble(), Is.EqualTo(0));
        await HistoryStoreTests.Update(store, PerformUpdateType.Replace, HistoryStoreTests.Value(5, 999));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await reader.ReadAsync(1, cancelled.Token));
        var second = await reader.ReadAsync(1);
        Assert.That(second.HasMore, Is.False);
        Assert.That(second.DataValues[0].Value!.Value.GetDouble(), Is.EqualTo(5));
        Assert.That((await Read(store, UaNodeIdValues.AggregateFunctionMaximum)).Value!.Value.GetInt32(), Is.EqualTo(999));
    }

    /// <summary>
    /// 相邻UInt64极值在极值选择、极差和首末差中保留最低位，不能被Double公共域抹平。
    /// </summary>
    [TestCase(UaNodeIdValues.AggregateFunctionMinimum)]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximum)]
    [TestCase(UaNodeIdValues.AggregateFunctionRange)]
    [TestCase(UaNodeIdValues.AggregateFunctionDelta)]
    public async Task AdjacentUInt64ExtremesKeepExactSelectionAndDifferences(uint function)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            HistoryStoreTests.Value(0, 0) with { Value = UaVariant.FromUInt64(ulong.MaxValue - 2) },
            HistoryStoreTests.Value(5, 0) with { Value = UaVariant.FromUInt64(ulong.MaxValue - 1) },
            HistoryStoreTests.Value(10, 0) with { Value = UaVariant.FromUInt64(ulong.MaxValue) });
        var result = await Read(store, function);
        Assert.That(result.Value!.Value.Type, Is.EqualTo(UaBuiltInType.UInt64));
        Assert.That(result.Value.Value.GetUInt64(), Is.EqualTo(function == UaNodeIdValues.AggregateFunctionMinimum ? ulong.MaxValue - 2
            : function == UaNodeIdValues.AggregateFunctionMaximum ? ulong.MaxValue - 1 : 1UL));
    }

    /// <summary>
    /// 好值阈值包含等号且先于坏值阈值，坏结果清空值而不返回仍可误用的平均数。
    /// </summary>
    [TestCase(49, 50, UaStatusCodes.Good)]
    [TestCase(50, 50, UaStatusCodes.Good)]
    [TestCase(51, 50, UaStatusCodes.Bad)]
    [TestCase(51, 51, UaStatusCodes.UncertainDataSubNormal)]
    public async Task ValueQualityThresholdsHaveExactBoundaries(byte percentGood, byte percentBad, uint expected)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 10),
            HistoryStoreTests.Value(5, 999) with { StatusCode = UaStatusCodes.BadNoData }, HistoryStoreTests.Value(10, 20));
        var details = Details(UaNodeIdValues.AggregateFunctionAverage);
        details.AggregateConfiguration = new AggregateConfiguration { PercentDataGood = percentGood, PercentDataBad = percentBad };
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var value = (await reader.ReadAsync(1)).DataValues[0];
        Assert.That(value.StatusCode, Is.EqualTo(expected | Calculated));
        if (expected == UaStatusCodes.Bad) Assert.That(value.Value, Is.Null);
        else Assert.That(value.Value!.Value.GetDouble(), Is.EqualTo(10));
    }

    /// <summary>
    /// 阶梯模式的简单边界极值排除晚端原始值，持续零/非零仍按实际状态持续时间积分。
    /// </summary>
    [Test]
    public async Task SteppedBoundsExcludeTheLateEndpointAndRetainStateDurations()
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions { Stepped = true });
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 0), HistoryStoreTests.Value(5, 5), HistoryStoreTests.Value(10, 100));
        Assert.That((await Read(store, UaNodeIdValues.AggregateFunctionMaximum2)).Value!.Value.GetInt32(), Is.EqualTo(5));
        Assert.That((await Read(store, UaNodeIdValues.AggregateFunctionTimeAverage2)).Value!.Value.GetDouble(), Is.EqualTo(2.5));
        Assert.That((await Read(store, UaNodeIdValues.AggregateFunctionDurationInStateNonZero)).Value!.Value.GetDouble(), Is.EqualTo(5000));
    }

    /// <summary>
    /// 零间隔按整段计算；NaN、无穷、负数、亚刻度、超额区间及坏配置均在读取前拒绝，正常后继仍可用。
    /// </summary>
    [Test]
    public async Task InvalidRequestsAreBoundedAndDoNotPoisonLaterReads()
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions { MaximumProcessedIntervals = 2 });
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 10), HistoryStoreTests.Value(10, 20));
        foreach (var interval in new[] { double.NaN, double.PositiveInfinity, -1d, 0.00001d })
        {
            var details = Details(UaNodeIdValues.AggregateFunctionAverage);
            details.ProcessingInterval = interval;
            var error = await Assert.ThrowsAsync<UaException>(async () => await store.OpenReaderAsync(HistoryStoreTests.NodeId, details));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadAggregateInvalidInputs));
        }
        var excessive = Details(UaNodeIdValues.AggregateFunctionAverage);
        excessive.ProcessingInterval = 1000;
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await store.OpenReaderAsync(HistoryStoreTests.NodeId, excessive)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTooManyOperations));
        var invalidConfiguration = Details(UaNodeIdValues.AggregateFunctionAverage);
        invalidConfiguration.AggregateConfiguration = new AggregateConfiguration { PercentDataGood = 101 };
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await store.OpenReaderAsync(HistoryStoreTests.NodeId, invalidConfiguration)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadAggregateConfigurationRejected));
        Assert.That((await Read(store, UaNodeIdValues.AggregateFunctionAverage)).Value!.Value.GetDouble(), Is.EqualTo(10));
    }

    /// <summary>
    /// 普通极值明确接纳不确定点，简单边界版本按配置剔除；两者不能合并为同一算法分支。
    /// </summary>
    [Test]
    public async Task ClassicAndSimpleExtremaKeepTheirDifferentUncertainRules()
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions
        { AggregateConfiguration = new UaAggregateOptions { TreatUncertainAsBad = true, PercentDataGood = 0, PercentDataBad = 100 } });
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 1),
            HistoryStoreTests.Value(4, -100) with { StatusCode = UaStatusCodes.Uncertain }, HistoryStoreTests.Value(8, 4), HistoryStoreTests.Value(10, 5));
        var classic = await Read(store, UaNodeIdValues.AggregateFunctionMinimum);
        Assert.That(classic.Value!.Value.GetInt32(), Is.EqualTo(-100));
        Assert.That(classic.StatusCode, Is.EqualTo(UaStatusCodes.UncertainDataSubNormal | Calculated));
        var bounded = await Read(store, UaNodeIdValues.AggregateFunctionMinimum2);
        Assert.That(bounded.Value!.Value.GetInt32(), Is.EqualTo(1));
        Assert.That(bounded.StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 平均/计数/统计定义只使用好值，即使配置允许不确定点也不能把它们算入；Delta只考察端点搜索。
    /// </summary>
    [Test]
    public async Task GoodOnlyAggregatesExcludeUncertainValuesEvenWhenConfigurationAllowsThem()
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions { AggregateConfiguration = new UaAggregateOptions { TreatUncertainAsBad = false } });
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 2),
            HistoryStoreTests.Value(4, 100) with { StatusCode = UaStatusCodes.Uncertain }, HistoryStoreTests.Value(8, 4), HistoryStoreTests.Value(10, 8));
        var average = await Read(store, UaNodeIdValues.AggregateFunctionAverage);
        Assert.That(average.Value!.Value.GetDouble(), Is.EqualTo(3));
        Assert.That(average.StatusCode, Is.EqualTo(UaStatusCodes.UncertainDataSubNormal | Calculated));
        var count = await Read(store, UaNodeIdValues.AggregateFunctionCount);
        Assert.That(count.Value!.Value.GetInt32(), Is.EqualTo(2));
        Assert.That(count.StatusCode, Is.EqualTo(UaStatusCodes.UncertainDataSubNormal | Calculated));
        var variance = await Read(store, UaNodeIdValues.AggregateFunctionVariancePopulation);
        Assert.That(variance.Value!.Value.GetDouble(), Is.EqualTo(1));
        Assert.That(variance.StatusCode, Is.EqualTo(UaStatusCodes.UncertainDataSubNormal | Calculated));
        var delta = await Read(store, UaNodeIdValues.AggregateFunctionDelta);
        Assert.That(delta.Value!.Value.GetInt32(), Is.EqualTo(2));
        Assert.That(delta.StatusCode, Is.EqualTo(Calculated));
    }

    /// <summary>
    /// 不确定持续时间不属于好或坏，品质时间函数不受TreatUncertainAsBad改写，输出单位分别为毫秒和百分数。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task QualityDurationsPreserveTheThirdUncertainPartition(bool treatUncertainAsBad)
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions
        { AggregateConfiguration = new UaAggregateOptions { TreatUncertainAsBad = treatUncertainAsBad } });
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 1),
            HistoryStoreTests.Value(2, 2) with { StatusCode = UaStatusCodes.Uncertain }, HistoryStoreTests.Value(5, 3) with { StatusCode = UaStatusCodes.BadNoData },
            HistoryStoreTests.Value(8, 4), HistoryStoreTests.Value(10, 5));
        Assert.That((await Read(store, UaNodeIdValues.AggregateFunctionDurationGood)).Value!.Value.GetDouble(), Is.EqualTo(4000));
        Assert.That((await Read(store, UaNodeIdValues.AggregateFunctionDurationBad)).Value!.Value.GetDouble(), Is.EqualTo(3000));
        Assert.That((await Read(store, UaNodeIdValues.AggregateFunctionPercentGood)).Value!.Value.GetDouble(), Is.EqualTo(40));
        Assert.That((await Read(store, UaNodeIdValues.AggregateFunctionPercentBad)).Value!.Value.GetDouble(), Is.EqualTo(30));
    }

    /// <summary>
    /// 空归档不是零平均，单点总体/样本方差为零，实际覆盖完整的短尾区间不标记Partial。
    /// </summary>
    [Test]
    public async Task EmptySingletonAndShortFinalIntervalsRemainDistinct()
    {
        using var store = new UaMemoryHistoryStore();
        var empty = await Read(store, UaNodeIdValues.AggregateFunctionAverage);
        Assert.That(empty.StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
        Assert.That(empty.Value, Is.Null);
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 7), HistoryStoreTests.Value(10, 99));
        foreach (var function in new[] { UaNodeIdValues.AggregateFunctionVarianceSample, UaNodeIdValues.AggregateFunctionVariancePopulation })
            Assert.That((await Read(store, function)).Value!.Value.GetDouble(), Is.EqualTo(0));
        var details = Details(UaNodeIdValues.AggregateFunctionCount);
        details.ProcessingInterval = 6000;
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var values = (await reader.ReadAsync(2)).DataValues;
        Assert.That(values.Select(value => value.Value!.Value.GetInt32()), Is.EqualTo(new[] { 1, 0 }));
        Assert.That(values[0].StatusCode, Is.EqualTo(Calculated));
        Assert.That(values[1].StatusCode, Is.EqualTo(Calculated));
        Assert.That(values[1].SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin.AddSeconds(6)));
    }

    /// <summary>
    /// 无符号数据下降时差值扩宽成有符号类型，不能饱和成零或发生无符号回绕。
    /// </summary>
    [Test]
    public async Task NegativeUnsignedDeltaWidensAndExtremeMeanRemainsFinite()
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 0) with { Value = UaVariant.FromUInt32(uint.MaxValue) },
            HistoryStoreTests.Value(5, 0) with { Value = UaVariant.FromUInt32(0) }, HistoryStoreTests.Value(10, 0) with { Value = UaVariant.FromUInt32(0) });
        var delta = await Read(store, UaNodeIdValues.AggregateFunctionDelta);
        Assert.That(delta.Value!.Value.Type, Is.EqualTo(UaBuiltInType.Int64));
        Assert.That(delta.Value.Value.GetInt64(), Is.EqualTo(-(long)uint.MaxValue));
        await HistoryStoreTests.Update(store, PerformUpdateType.Replace, HistoryStoreTests.Value(0, 0) with { Value = UaVariant.FromDouble(double.MaxValue) },
            HistoryStoreTests.Value(5, 0) with { Value = UaVariant.FromDouble(double.MaxValue) }, HistoryStoreTests.Value(10, 0) with { Value = UaVariant.FromDouble(double.MaxValue) });
        var average = await Read(store, UaNodeIdValues.AggregateFunctionAverage);
        Assert.That(average.Value!.Value.GetDouble(), Is.EqualTo(double.MaxValue));
        Assert.That(average.StatusCode, Is.EqualTo(Calculated));
    }

    /// <summary>
    /// 十种数值经过真实编码归档后，极值与非溢出差值保留原类型，晚端点不混入当前半开区间。
    /// </summary>
    [TestCase(UaBuiltInType.SByte)]
    [TestCase(UaBuiltInType.Byte)]
    [TestCase(UaBuiltInType.Int16)]
    [TestCase(UaBuiltInType.UInt16)]
    [TestCase(UaBuiltInType.Int32)]
    [TestCase(UaBuiltInType.UInt32)]
    [TestCase(UaBuiltInType.Int64)]
    [TestCase(UaBuiltInType.UInt64)]
    [TestCase(UaBuiltInType.Float)]
    [TestCase(UaBuiltInType.Double)]
    public async Task EveryNumericAggregatePathRetainsExactTypeAndHalfOpenSelection(UaBuiltInType type)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            HistoryStoreTests.Value(0, 0) with { Value = Number(type, 2) },
            HistoryStoreTests.Value(5, 0) with { Value = Number(type, 9) },
            HistoryStoreTests.Value(10, 0) with { Value = Number(type, 100) });
        foreach (var (function, expected) in new[] { (UaNodeIdValues.AggregateFunctionMinimum, 2),
            (UaNodeIdValues.AggregateFunctionMaximum, 9), (UaNodeIdValues.AggregateFunctionRange, 7), (UaNodeIdValues.AggregateFunctionDelta, 7) })
        {
            var actual = await Read(store, function);
            Assert.That(actual.Value!.Value.Type, Is.EqualTo(type));
            Assert.That(actual.Value.Value.Value, Is.EqualTo(Number(type, expected).Value));
            Assert.That(actual.StatusCode, Is.EqualTo(function == UaNodeIdValues.AggregateFunctionMinimum ? UaStatusCodes.Good : Calculated));
            Assert.That(actual.SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin));
        }
    }

    /// <summary>
    /// Float差值溢出必须明确失败，范围允许扩宽成Double且不能产生正无穷或丢失最终品质。
    /// </summary>
    [Test]
    public async Task FloatDeltaOverflowIsRejectedWhileRangeWidensToFiniteDouble()
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            HistoryStoreTests.Value(0, 0) with { Value = UaVariant.FromFloat(-float.MaxValue) },
            HistoryStoreTests.Value(5, 0) with { Value = UaVariant.FromFloat(float.MaxValue) },
            HistoryStoreTests.Value(10, 0) with { Value = UaVariant.FromFloat(float.MaxValue) });
        var delta = await Read(store, UaNodeIdValues.AggregateFunctionDelta);
        Assert.That(delta.Value, Is.Null);
        Assert.That(delta.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(delta.SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin));
        var range = await Read(store, UaNodeIdValues.AggregateFunctionRange);
        Assert.That(range.Value!.Value.Type, Is.EqualTo(UaBuiltInType.Double));
        Assert.That(range.Value.Value.GetDouble(), Is.EqualTo(2d * float.MaxValue));
        Assert.That(range.StatusCode, Is.EqualTo(Calculated));
    }

    /// <summary>
    /// 按指定的 UA 内置类型构造标量，使各数值类型进入对应的聚合路径。
    /// </summary>
    private static UaVariant Number(UaBuiltInType type, int number) => type switch
    {
        UaBuiltInType.SByte => UaVariant.FromSByte((sbyte)number),
        UaBuiltInType.Byte => UaVariant.FromByte((byte)number),
        UaBuiltInType.Int16 => UaVariant.FromInt16((short)number),
        UaBuiltInType.UInt16 => UaVariant.FromUInt16((ushort)number),
        UaBuiltInType.Int32 => UaVariant.FromInt32(number),
        UaBuiltInType.UInt32 => UaVariant.FromUInt32((uint)number),
        UaBuiltInType.Int64 => UaVariant.FromInt64(number),
        UaBuiltInType.UInt64 => UaVariant.FromUInt64((ulong)number),
        UaBuiltInType.Float => UaVariant.FromFloat(number),
        UaBuiltInType.Double => UaVariant.FromDouble(number),
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    /// <summary>
    /// 公共provider详情按单节点函数构造，零间隔表示整个固定范围，默认品质显式来自服务器配置。
    /// </summary>
    internal static ReadProcessedDetails Details(uint function) => new()
    {
        StartTime = HistoryStoreTests.Origin,
        EndTime = HistoryStoreTests.Origin.AddSeconds(10),
        AggregateType = new[] { new UaNodeId(function) },
        AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
    };

    /// <summary>
    /// 通过真实存储入口读取单个聚合区间，必须完整消耗且不能隐藏错误为空结果。
    /// </summary>
    internal static async Task<UaDataValue> Read(IUaHistoryStore store, uint function)
    {
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, Details(function));
        var page = await reader.ReadAsync(1);
        Assert.That(page.HasMore, Is.False);
        Assert.That(page.DataValues, Has.Length.EqualTo(1));
        return page.DataValues[0];
    }
}
