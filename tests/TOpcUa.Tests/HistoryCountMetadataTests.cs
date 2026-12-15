using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>通过真实历史存储验证元数据计数的品质、区间和快照合同。</summary>
public sealed class HistoryCountMetadataTests
{
    /// <summary>非坏计数结果携带计算信息位，坏品质结果保留原错误码。</summary>
    private const uint Calculated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated;

    /// <summary>好品质包含空值和历史信息位，嵌套值与字节正文均不影响计数。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task CountUsesQualityRegardlessOfPayloadOrUncertainPolicy(bool nested, bool treatUncertainAsBad)
    {
        using var store = new UaMemoryHistoryStore();
        var bytes = new byte[1024];
        var body = new UaVariant(UaBuiltInType.ByteString, bytes);
        var payload = nested ? new UaVariant(UaBuiltInType.Variant, new[] { body, UaVariant.FromUInt64(ulong.MaxValue) }, true) : body;
        var result = await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            HistoryStoreTests.Value(0, 0) with { Value = payload, StatusCode = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianExtraData },
            HistoryStoreTests.Value(2, 0) with { Value = payload, StatusCode = UaStatusCodes.Uncertain },
            HistoryStoreTests.Value(4, 0) with { Value = payload, StatusCode = UaStatusCodes.BadNoData },
            HistoryStoreTests.Value(6, 0) with { Value = payload },
            HistoryStoreTests.Value(8, 0) with { Value = null },
            HistoryStoreTests.Value(10, 0) with { Value = payload });
        Assert.That(result.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        bytes.AsSpan().Fill(255);
        var details = HistoryAggregateTests.Details(UaNodeIdValues.AggregateFunctionCount);
        details.AggregateConfiguration = new AggregateConfiguration
        { PercentDataGood = 60, PercentDataBad = 40, TreatUncertainAsBad = treatUncertainAsBad };
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var value = (await reader.ReadAsync(1)).DataValues.Single();
        Assert.That(value.Value!.Value.GetInt32(), Is.EqualTo(3));
        Assert.That(value.StatusCode, Is.EqualTo(Calculated));
        Assert.That(value.SourceTimestamp, Is.EqualTo(details.StartTime));
        Assert.That(value.ServerTimestamp, Is.EqualTo(details.StartTime));
    }

    /// <summary>同一品质比例先判好阈值，再判坏阈值；不确定点始终不增加好值计数。</summary>
    [TestCase(60, 40, UaStatusCodes.Good)]
    [TestCase(61, 40, UaStatusCodes.Bad)]
    [TestCase(61, 41, UaStatusCodes.UncertainDataSubNormal)]
    public async Task CountKeepsExactQualityThresholds(byte good, byte bad, uint expected)
    {
        using var store = new UaMemoryHistoryStore();
        var result = await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            HistoryStoreTests.Value(0, 1), HistoryStoreTests.Value(2, 2), HistoryStoreTests.Value(4, 3),
            HistoryStoreTests.Value(6, 4) with { StatusCode = UaStatusCodes.Uncertain },
            HistoryStoreTests.Value(8, 5) with { StatusCode = UaStatusCodes.Bad }, HistoryStoreTests.Value(10, 6));
        Assert.That(result.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        var details = HistoryAggregateTests.Details(UaNodeIdValues.AggregateFunctionCount);
        details.AggregateConfiguration = new AggregateConfiguration { PercentDataGood = good, PercentDataBad = bad };
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var value = (await reader.ReadAsync(1)).DataValues.Single();
        Assert.That(value.StatusCode, Is.EqualTo(expected == UaStatusCodes.Bad ? expected : expected | Calculated));
        if (expected == UaStatusCodes.Bad) Assert.That(value.Value, Is.Null);
        else Assert.That(value.Value!.Value.GetInt32(), Is.EqualTo(3));
    }

    /// <summary>正反向只包含各自的请求起点，分页不重复计入分界上的好值。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CountRetainsDirectionalHalfOpenEdges(bool reverse)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 1), HistoryStoreTests.Value(5, 2),
            HistoryStoreTests.Value(10, 3) with { StatusCode = UaStatusCodes.Bad });
        var details = HistoryAggregateTests.Details(UaNodeIdValues.AggregateFunctionCount);
        details.ProcessingInterval = 5000;
        details.AggregateConfiguration = new AggregateConfiguration { PercentDataGood = 0, PercentDataBad = 100 };
        if (reverse) (details.StartTime, details.EndTime) = (details.EndTime, details.StartTime);
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var first = await reader.ReadAsync(1);
        var second = await reader.ReadAsync(1);
        Assert.That(first.HasMore, Is.True);
        Assert.That(second.HasMore, Is.False);
        var values = first.DataValues.Concat(second.DataValues).ToArray();
        Assert.That(values.Select(static value => value.Value!.Value.GetInt32()), Is.EqualTo(reverse ? new[] { 0, 1 } : new[] { 1, 1 }));
        Assert.That(values.Select(static value => value.StatusCode), Is.All.EqualTo(Calculated));
        Assert.That(values.Select(static value => value.SourceTimestamp),
            Is.EqualTo(new[] { details.StartTime, details.StartTime.AddSeconds(reverse ? -5 : 5) }));
    }

    /// <summary>归档内部空窗为零，整体范围外为无数据，部分覆盖仍保留历史部分区间标志。</summary>
    [TestCase(2, 8, 0, Calculated)]
    [TestCase(-3, -1, -1, UaStatusCodes.BadNoData)]
    [TestCase(11, 13, -1, UaStatusCodes.BadNoData)]
    [TestCase(8, 12, 1, Calculated | UaStatusCodeMasks.HistorianPartial)]
    public async Task CountDistinguishesEmptyGapsOutsideDataAndPartialCoverage(int start, int end, int count, uint status)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 1), HistoryStoreTests.Value(10, 2));
        var details = HistoryAggregateTests.Details(UaNodeIdValues.AggregateFunctionCount);
        details.StartTime = HistoryStoreTests.Origin.AddSeconds(start);
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(end);
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var value = (await reader.ReadAsync(1)).DataValues.Single();
        Assert.That(value.StatusCode, Is.EqualTo(status));
        if (count < 0) Assert.That(value.Value, Is.Null);
        else Assert.That(value.Value!.Value.GetInt32(), Is.EqualTo(count));
        Assert.That(value.SourceTimestamp, Is.EqualTo(details.StartTime));
    }

    /// <summary>打开后的品质与配置快照不受后续替换影响，已取消取页不推进游标。</summary>
    [Test]
    public async Task CountKeepsSnapshotAcrossReplacementAndCancellation()
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 1),
            HistoryStoreTests.Value(5, 2) with { StatusCode = UaStatusCodes.Bad }, HistoryStoreTests.Value(10, 3));
        var details = HistoryAggregateTests.Details(UaNodeIdValues.AggregateFunctionCount);
        details.ProcessingInterval = 5000;
        details.AggregateConfiguration = new AggregateConfiguration { PercentDataGood = 0, PercentDataBad = 100 };
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        details.AggregateConfiguration.PercentDataGood = 100;
        details.AggregateType![0] = UaNodeIds.AggregateFunctionAverage;
        var first = await reader.ReadAsync(1);
        Assert.That(first.DataValues.Single().Value!.Value.GetInt32(), Is.EqualTo(1));
        await HistoryStoreTests.Update(store, PerformUpdateType.Replace, HistoryStoreTests.Value(5, 999));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await reader.ReadAsync(1, cancelled.Token));
        var second = await reader.ReadAsync(1);
        Assert.That(second.HasMore, Is.False);
        Assert.That(second.DataValues.Single().Value!.Value.GetInt32(), Is.EqualTo(0));
        Assert.That(second.DataValues.Single().StatusCode, Is.EqualTo(Calculated));
        Assert.That((await HistoryAggregateTests.Read(store, UaNodeIdValues.AggregateFunctionCount)).Value!.Value.GetInt32(), Is.EqualTo(2));
    }

    /// <summary>公开读取路径只保留快照与结果页开销，固定窗口不能重新引入逐值载荷解码。</summary>
    [Test]
    public async Task CountQueriesKeepAllocationWithinSnapshotAndPageBudget()
    {
        using var store = new UaMemoryHistoryStore();
        var values = Enumerable.Range(0, 1024).Select(static index => HistoryStoreTests.Value(index, 0)
            with
        { Value = new UaVariant(UaBuiltInType.ByteString, new byte[256]) }).ToArray();
        var inserted = await HistoryStoreTests.Update(store, PerformUpdateType.Insert, values);
        Assert.That(inserted.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        var details = HistoryAggregateTests.Details(UaNodeIdValues.AggregateFunctionCount);
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(1024);
        await ReadCountPagesAsync(store, details, 8);
        var measurementThread = Environment.CurrentManagedThreadId;
        var start = GC.GetAllocatedBytesForCurrentThread();
        var result = await ReadCountPagesAsync(store, details, 32);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(measurementThread));
        Assert.That(result, Is.EqualTo(32 * 1024));
        Assert.That(allocated, Is.LessThanOrEqualTo(32L * 32 * 1024), "Count queries must not decode each archived payload.");
    }

    /// <summary>内存provider的两个ValueTask同步完成，计量不跨线程且每个游标及时释放。</summary>
    private static async ValueTask<int> ReadCountPagesAsync(UaMemoryHistoryStore store, ReadProcessedDetails details, int count)
    {
        var total = 0;
        for (var index = 0; index < count; index++)
        {
            using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
            var page = await reader.ReadAsync(1);
            total += page.DataValues.Single().Value!.Value.GetInt32();
        }
        return total;
    }
}
