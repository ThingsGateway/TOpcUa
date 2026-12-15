using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>差值流式计算保留半开边界、完整解码、有限数值资格、精度以及游标快照。</summary>
public sealed class HistoryDeltaEndpointTests
{
    /// <summary>包含独占记录引用及两个端点的纯数值公开查询上限，不允许恢复整窗数据值数组。</summary>
    private const int MaximumBytesPerQuery = 24_576;

    /// <summary>正反向改变区间归属，减法仍按时间升序执行。</summary>
    [TestCase(false, 30)]
    [TestCase(true, 40)]
    public async Task DirectionSelectsTheSameHalfOpenRange(bool reverse, int expected)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, Number(0, 0), Number(1, 10),
            Number(3, 40), Number(5, 80), Number(10, 100));
        var details = Details(reverse ? 5 : 1, reverse ? 1 : 5);
        var result = await Read(store, details);
        Assert.That(result.Value!.Value.GetInt32(), Is.EqualTo(expected));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated));
        Assert.That(result.SourceTimestamp, Is.EqualTo(details.StartTime));
        Assert.That(result.ServerTimestamp, Is.EqualTo(details.StartTime));
    }

    /// <summary>中间非数值、非有限及非好品质不改变已经有效的两端品质。</summary>
    [Test]
    public async Task InteriorInvalidValuesDoNotDowngradeGoodEndpoints()
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, Number(0, 10), Number(1, 0) with { Value = null },
            Number(2, 0) with { Value = UaVariant.FromDouble(double.NaN) },
            Number(3, 0) with { Value = new UaVariant(UaBuiltInType.ByteString, new byte[4096]) },
            Number(4, 90) with { StatusCode = UaStatusCodes.BadNoData }, Number(5, 50), Number(10, 100));
        var result = await Read(store, Details(0, 10));
        Assert.That(result.Value!.Value.GetInt32(), Is.EqualTo(40));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated));
    }

    /// <summary>跳过两边无效样本后保留UInt64相邻极值差，不转换成Double再相减。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task SkippedEdgesRetainIntegerPrecisionAndUncertainStatus(bool reverse)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            Number(0, 1) with { Value = new UaVariant(UaBuiltInType.Int32, new[] { 1, 2 }, true) },
            Number(1, 1) with { StatusCode = UaStatusCodes.Uncertain },
            Number(2, 0) with { Value = UaVariant.FromUInt64(ulong.MaxValue - 3) },
            Number(3, 0) with { Value = UaVariant.FromDouble(double.PositiveInfinity) },
            Number(4, 0) with { Value = UaVariant.FromUInt64(ulong.MaxValue) },
            Number(5, 1) with { StatusCode = UaStatusCodes.BadNoData },
            Number(6, 0) with { Value = default(UaVariant) }, Number(10, 100));
        var result = await Read(store, Details(reverse ? 7 : 0, reverse ? 0 : 7));
        Assert.That(result.Value!.Value.Type, Is.EqualTo(UaBuiltInType.UInt64));
        Assert.That(result.Value.Value.GetUInt64(), Is.EqualTo(3));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.UncertainDataSubNormal
            | UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated));
    }

    /// <summary>缺少有效端点保持NoData，空内部窗口和全非数值窗口不能伪造零差值。</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public async Task NoEligibleEndpointReturnsNoData(int scenario)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, Number(0, 0), Number(10, 100));
        if (scenario != 0)
            await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
                Number(3, 1) with { Value = scenario == 1 ? null : new UaVariant(UaBuiltInType.ByteString, new byte[128]) },
                Number(5, 1) with { StatusCode = UaStatusCodes.BadNoData });
        var result = await Read(store, Details(2, 8));
        Assert.That(result.Value, Is.Null);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
    }

    /// <summary>只有一个有效点时差值为同类型零，跳过外围无效点仍降低品质。</summary>
    [Test]
    public async Task OneEligiblePointIsUsedForBothEnds()
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            Number(0, 0) with { Value = null }, Number(3, 0) with { Value = UaVariant.FromInt64(long.MaxValue) },
            Number(5, 0) with { Value = UaVariant.FromDouble(double.NegativeInfinity) }, Number(10, 100));
        var result = await Read(store, Details(0, 10));
        Assert.That(result.Value!.Value.Type, Is.EqualTo(UaBuiltInType.Int64));
        Assert.That(result.Value.Value.GetInt64(), Is.Zero);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.UncertainDataSubNormal
            | UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated));
    }

    /// <summary>两端类型不一致及布尔值继续由既有减法合同拒绝。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task EligibleButIncompatibleEndpointsRemainTypeErrors(bool boolean)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            Number(0, 1) with { Value = boolean ? UaVariant.FromBoolean(false) : UaVariant.FromInt32(1) },
            Number(5, 2) with { Value = boolean ? UaVariant.FromBoolean(true) : UaVariant.FromInt64(2) }, Number(10, 100));
        var result = await Read(store, Details(0, 10));
        Assert.That(result.Value, Is.Null);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
    }

    /// <summary>非空区间的预先取消必须先于端点减法失败，空区间保留原无数据行为。</summary>
    [Test]
    public void CancellationPrecedesEndpointTypeFailure()
    {
        var timeline = new UaAggregateTimeline(new[] { new UaHistoryRecord(Number(0, 1)),
            new UaHistoryRecord(Number(5, 1) with { Value = UaVariant.FromInt64(2) }) }, CancellationToken.None);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => UaAggregateCalculator.Compute(UaNodeIdValues.AggregateFunctionDelta,
            timeline, HistoryStoreTests.Origin, HistoryStoreTests.Origin.AddSeconds(10), false, false,
            new UaAggregateOptions(), canceled.Token));
        var empty = UaAggregateCalculator.Compute(UaNodeIdValues.AggregateFunctionDelta, timeline,
            HistoryStoreTests.Origin.AddSeconds(1), HistoryStoreTests.Origin.AddSeconds(2), false, false,
            new UaAggregateOptions(), canceled.Token);
        Assert.That(empty.StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
    }

    /// <summary>分页使用打开时的归档快照，替换、原始数组修改和取消均不能改变未读页。</summary>
    [Test]
    public async Task PagingPreservesSnapshotAcrossReplacementAndCancellation()
    {
        using var store = new UaMemoryHistoryStore();
        var original = new byte[256];
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, Number(0, 1), Number(2, 3),
            Number(3, 0) with { Value = new UaVariant(UaBuiltInType.ByteString, original) },
            Number(5, 10), Number(7, 30), Number(10, 100));
        var details = Details(0, 10);
        details.ProcessingInterval = 5000;
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        Assert.That((await reader.ReadAsync(1)).DataValues[0].Value!.Value.GetInt32(), Is.EqualTo(2));
        await HistoryStoreTests.Update(store, PerformUpdateType.Replace, Number(7, 70));
        Array.Fill(original, (byte)99);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await reader.ReadAsync(1, canceled.Token));
        var last = await reader.ReadAsync(1);
        Assert.That(last.HasMore, Is.False);
        Assert.That(last.DataValues[0].Value!.Value.GetInt32(), Is.EqualTo(20));
        var fresh = await Read(store, Details(5, 10));
        Assert.That(fresh.Value!.Value.GetInt32(), Is.EqualTo(60));
    }

    /// <summary>固定分配预算覆盖纯数值窗口，正文仍逐条校验而不保存整窗数据值数组。</summary>
    [Test]
    public async Task QueryDoesNotMaterializeTheWholeWindow()
    {
        using var store = new UaMemoryHistoryStore();
        var values = Enumerable.Range(0, 1024).Select(static index => Number(index, index)).ToArray();
        var inserted = await HistoryStoreTests.Update(store, PerformUpdateType.Insert, values);
        Assert.That(inserted.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        var details = Details(0, 1024);
        await ReadRepeatedAsync(store, details, 12);
        var measurementThread = Environment.CurrentManagedThreadId;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = await ReadRepeatedAsync(store, details, 16);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(measurementThread));
        Assert.That(result, Is.EqualTo(1023));
        Assert.That(allocated, Is.LessThan(16 * MaximumBytesPerQuery), "Delta should allocate the snapshot and endpoints without materializing the whole window.");
    }

    /// <summary>编码时合法的大文本数组仍可能超出解码预算，中间值和坏品质值都必须保留原失败结果。</summary>
    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public async Task EveryBodyRetainsItsDecodeBudget(bool badQuality)
    {
        const int textCount = 600_000;
        const int textLength = 64;
        var text = new string('x', textLength);
        var payload = new string[textCount];
        Array.Fill(payload, text);
        using var store = new UaMemoryHistoryStore();
        var result = await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            Number(0, 1), Number(badQuality ? 1 : 3, 0) with
            {
                Value = new UaVariant(UaBuiltInType.String, payload, true),
                StatusCode = badQuality ? UaStatusCodes.BadNoData : UaStatusCodes.Good
            }, Number(5, 7), Number(10, 10));
        Assert.That(result.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        var value = await Read(store, Details(0, 10));
        Assert.That(value.Value, Is.Null);
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>Int64相减超出原类型时沿用生成入口的Double扩宽，不能误报失败或截断。</summary>
    [Test]
    public async Task IntegralOverflowKeepsTheExistingWidening()
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            Number(0, 0) with { Value = UaVariant.FromInt64(long.MinValue) },
            Number(5, 0) with { Value = UaVariant.FromInt64(long.MaxValue) }, Number(10, 0));
        var result = await Read(store, Details(0, 10));
        Assert.That(result.Value!.Value.Type, Is.EqualTo(UaBuiltInType.Double));
        Assert.That(result.Value.Value.GetDouble(), Is.EqualTo((double)((decimal)long.MaxValue - long.MinValue)));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated));
    }

    /// <summary>Float差值超出其存储范围时保留已有失败品质，不能使用只供Range的Double回退。</summary>
    [Test]
    public async Task FloatOverflowKeepsTheExistingFailureStatus()
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            Number(0, 0) with { Value = UaVariant.FromFloat(-float.MaxValue) },
            Number(5, 0) with { Value = UaVariant.FromFloat(float.MaxValue) }, Number(10, 0));
        var result = await Read(store, Details(0, 10));
        Assert.That(result.Value, Is.Null);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
    }

    /// <summary>构造带有效双时标的Int32原始归档值。</summary>
    private static UaDataValue Number(int second, int value) => HistoryStoreTests.Value(second, value);

    /// <summary>采用既有服务器配置，固定只请求标准Delta。</summary>
    private static ReadProcessedDetails Details(int start, int end)
    {
        var details = HistoryAggregateTests.Details(UaNodeIdValues.AggregateFunctionDelta);
        details.StartTime = HistoryStoreTests.Origin.AddSeconds(start);
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(end);
        return details;
    }

    /// <summary>通过公开游标读取完整单窗，并断言没有漏读后继页。</summary>
    private static async Task<UaDataValue> Read(IUaHistoryStore store, ReadProcessedDetails details)
    {
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var page = await reader.ReadAsync(1);
        Assert.That(page.HasMore, Is.False);
        Assert.That(page.DataValues, Has.Length.EqualTo(1));
        return page.DataValues[0];
    }

    /// <summary>计量循环只读取差值，输入及断言对象均位于分配窗口外。</summary>
    private static async ValueTask<int> ReadRepeatedAsync(UaMemoryHistoryStore store, ReadProcessedDetails details, int count)
    {
        var value = 0;
        for (var index = 0; index < count; index++)
        {
            using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
            value = (await reader.ReadAsync(1)).DataValues[0].Value!.Value.GetInt32();
        }
        return value;
    }
}
