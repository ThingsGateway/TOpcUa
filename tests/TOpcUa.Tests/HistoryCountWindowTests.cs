using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>验证Count裁剪快照后的全局覆盖范围、方向、配额与游标所有权。</summary>
public sealed class HistoryCountWindowTests
{
    /// <summary>好品质计数继续携带原有历史计算标志。</summary>
    private const uint Calculated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated;

    /// <summary>窗口内部没有记录不等于全库没有数据，端点和部分覆盖按原方向判定。</summary>
    [TestCase(0, 10, 2, Calculated)]
    [TestCase(10, 0, 2, Calculated)]
    [TestCase(1, 4, 0, Calculated)]
    [TestCase(4, 1, 0, Calculated)]
    [TestCase(-2, 2, 1, Calculated | UaStatusCodeMasks.HistorianPartial)]
    [TestCase(2, -2, 1, Calculated | UaStatusCodeMasks.HistorianPartial)]
    [TestCase(8, 12, 1, Calculated | UaStatusCodeMasks.HistorianPartial)]
    [TestCase(12, 8, 1, Calculated | UaStatusCodeMasks.HistorianPartial)]
    [TestCase(-2, -1, -1, UaStatusCodes.BadNoData)]
    [TestCase(-1, -2, -1, UaStatusCodes.BadNoData)]
    [TestCase(11, 12, -1, UaStatusCodes.BadNoData)]
    [TestCase(12, 11, -1, UaStatusCodes.BadNoData)]
    [TestCase(-1, 0, 0, Calculated)]
    [TestCase(0, -1, 1, Calculated)]
    [TestCase(10, 11, 1, Calculated | UaStatusCodeMasks.HistorianPartial)]
    [TestCase(11, 10, 0, Calculated | UaStatusCodeMasks.HistorianPartial)]
    public async Task WindowPreservesCoverageAndDirectionalEndpoints(int start, int end, int expected, uint status)
    {
        using var store = new UaMemoryHistoryStore();
        var result = await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            HistoryStoreTests.Value(0, 1), HistoryStoreTests.Value(5, 2), HistoryStoreTests.Value(10, 3));
        Assert.That(result.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        var details = HistoryAggregateTests.Details(UaNodeIdValues.AggregateFunctionCount);
        details.StartTime = HistoryStoreTests.Origin.AddSeconds(start);
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(end);
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var page = await reader.ReadAsync(1);
        Assert.That(page.HasMore, Is.False);
        var value = page.DataValues.Single();
        Assert.That(value.SourceTimestamp, Is.EqualTo(details.StartTime));
        Assert.That(value.StatusCode, Is.EqualTo(status));
        if (expected < 0) Assert.That(value.Value, Is.Null);
        else Assert.That(value.Value!.Value.GetInt32(), Is.EqualTo(expected));
    }

    /// <summary>Count 按窗口内记录检查预算，窗口扩展至第二条记录时拒绝整次请求。</summary>
    [Test]
    public async Task CountChargesOnlyTheSelectedWindow()
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions { MaximumProcessedRawValues = 1 });
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 1), HistoryStoreTests.Value(10, 2));
        var details = HistoryAggregateTests.Details(UaNodeIdValues.AggregateFunctionCount);
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(1);
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var count = (await reader.ReadAsync(1)).DataValues.Single();
        Assert.That(count.StatusCode, Is.EqualTo(Calculated));
        Assert.That(count.Value!.Value.GetInt32(), Is.EqualTo(1));

        details.EndTime = HistoryStoreTests.Origin.AddSeconds(11);
        var exception = await Assert.ThrowsAsync<UaException>(async () => { using var oversized = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details); });
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyOperations));
    }

    /// <summary>删除归档与释放原存储不改变打开游标的记录、覆盖时间和后继页。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ClippedCursorKeepsSnapshotAfterDeletionAndStoreDisposal(bool reverse)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            HistoryStoreTests.Value(0, 1), HistoryStoreTests.Value(5, 2), HistoryStoreTests.Value(10, 3), HistoryStoreTests.Value(20, 4));
        var details = HistoryAggregateTests.Details(UaNodeIdValues.AggregateFunctionCount);
        details.StartTime = HistoryStoreTests.Origin.AddSeconds(reverse ? 12 : 2);
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(reverse ? 2 : 12);
        details.ProcessingInterval = 5000;
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        await store.UpdateAsync(new DeleteRawModifiedDetails
        {
            NodeId = HistoryStoreTests.NodeId,
            StartTime = HistoryStoreTests.Origin,
            EndTime = HistoryStoreTests.Origin.AddSeconds(21)
        },
            new UaHistoryUpdateContext("count-window-test", HistoryStoreTests.Origin.AddDays(1)));
        store.Dispose();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await reader.ReadAsync(1, cancelled.Token));
        var first = await reader.ReadAsync(1);
        var second = await reader.ReadAsync(1);
        Assert.That(first.HasMore, Is.True);
        Assert.That(second.HasMore, Is.False);
        Assert.That(first.DataValues.Single().Value!.Value.GetInt32(), Is.EqualTo(1));
        Assert.That(second.DataValues.Single().Value!.Value.GetInt32(), Is.EqualTo(1));
        Assert.That(first.DataValues.Single().StatusCode, Is.EqualTo(Calculated));
        Assert.That(second.DataValues.Single().StatusCode, Is.EqualTo(Calculated));
    }

    /// <summary>固定四值窗口的快照与分配预算不随全库一万条正文增长。</summary>
    [Test]
    public async Task NarrowWindowStaysWithinSnapshotAndAllocationBudget()
    {
        using var store = new UaMemoryHistoryStore();
        var values = Enumerable.Range(0, 10000).Select(static index => HistoryStoreTests.Value(index, index)).ToArray();
        var inserted = await HistoryStoreTests.Update(store, PerformUpdateType.Insert, values);
        Assert.That(inserted.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        var details = HistoryAggregateTests.Details(UaNodeIdValues.AggregateFunctionCount);
        details.StartTime = HistoryStoreTests.Origin.AddSeconds(5000);
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(5004);
        await ReadWindowsAsync(store, details, 8);
        var measurementThread = Environment.CurrentManagedThreadId;
        var start = GC.GetAllocatedBytesForCurrentThread();
        var sum = await ReadWindowsAsync(store, details, 32);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(measurementThread));
        Assert.That(sum, Is.EqualTo(128));
        Assert.That(allocated, Is.LessThanOrEqualTo(32L * 8192), "A four-value window must not allocate a whole-series snapshot.");
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        Assert.That(reader.RetainedBytes, Is.LessThan(4096), "The cursor must not retain unrelated archived payloads.");
    }

    /// <summary>内存提供器同步完成两个ValueTask，每次计量都释放所拥有的快照。</summary>
    private static async ValueTask<int> ReadWindowsAsync(UaMemoryHistoryStore store, ReadProcessedDetails details, int count)
    {
        var sum = 0;
        for (var index = 0; index < count; index++)
        {
            using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
            sum += (await reader.ReadAsync(1)).DataValues.Single().Value!.Value.GetInt32();
        }
        return sum;
    }
}
