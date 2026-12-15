using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 通过独立固定时间轴验证历史存储，预期值不由被测编码或查询算法生成。
/// </summary>
public sealed class HistoryStoreTests
{
    /// <summary>
    /// UTC 起点便于逐个核对包含、排除、反向和缺失边界。
    /// </summary>
    internal static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// 测试自己的业务身份，不使用未命名的标准 NodeId。
    /// </summary>
    internal static readonly UaNodeId NodeId = new("HistoryValue", 1);

    /// <summary>
    /// 作者和提交时刻与历史来源时刻分开，修改记录必须保留两者。
    /// </summary>
    internal static readonly UaHistoryUpdateContext Context = new("operator", Origin.AddDays(1));

    /// <summary>纯内存逐点删除只为归档和结果分配，预热后的持久化空钩子不能按点创建详情与数组。</summary>
    [Test]
    [NonParallelizable]
    public async Task MemoryTimestampDeletionAvoidsPersistenceAllocations()
    {
        const int count = 256;
        const int bytesPerArchivedValueBudget = 100;
        const int resultBudget = 4096;
        using var store = new UaMemoryHistoryStore();
        var values = Enumerable.Range(1, count).Select(static index => Value(index, index)).ToArray();
        var update = new UpdateDataDetails { NodeId = NodeId, PerformInsertReplace = PerformUpdateType.Insert, UpdateValues = values };
        var delete = new DeleteAtTimeDetails { NodeId = NodeId, ReqTimes = values.Select(static value => value.SourceTimestamp!.Value).ToArray() };
        await store.UpdateAsync(update, Context);
        await store.UpdateAsync(delete, Context);
        await store.UpdateAsync(new DeleteRawModifiedDetails
        {
            NodeId = NodeId,
            IsDeleteModified = true,
            StartTime = Origin,
            EndTime = Origin.AddSeconds(count + 1)
        }, Context);
        await store.UpdateAsync(update, Context);
        var measurementThread = Environment.CurrentManagedThreadId;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = await store.UpdateAsync(delete, Context);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(measurementThread));
        Assert.That(result.OperationResults, Has.Length.EqualTo(count));
        Assert.That(result.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(allocated, Is.LessThanOrEqualTo(count * bytesPerArchivedValueBudget + resultBudget));
        using var history = await store.OpenReaderAsync(NodeId, Range(0, count + 1, modified: true));
        var page = await history.ReadAsync(count);
        Assert.That(page.DataValues.Select(static value => value.Value!.Value.GetInt32()), Is.EqualTo(Enumerable.Range(1, count)));
        Assert.That(page.ModificationInfos!.Select(static value => value.UpdateType), Is.All.EqualTo(HistoryUpdateType.Delete));
    }

    /// <summary>
    /// 插入、替换和更新的逐值错误不能覆盖原值，修改读取返回被替换与被删除的旧版本。
    /// </summary>
    [Test]
    public async Task UpdatesAndDeletesPreservePriorValuesAndExactModificationMetadata()
    {
        using var store = new UaMemoryHistoryStore();
        var inserted = await Update(store, PerformUpdateType.Insert, Value(3, 30), Value(1, 10), Value(2, 20));
        Assert.That(inserted.OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.Good }));
        var duplicate = await Update(store, PerformUpdateType.Insert, Value(2, 999));
        Assert.That(duplicate.OperationResults, Is.EqualTo(new[] { UaStatusCodes.BadEntryExists }));
        var replacement = await Update(store, PerformUpdateType.Replace, Value(2, 22), Value(4, 40));
        Assert.That(replacement.OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadNoEntryExists }));
        var upsert = await Update(store, PerformUpdateType.Update, Value(2, 222), Value(4, 40));
        Assert.That(upsert.OperationResults, Is.EqualTo(new[] { UaStatusCodes.GoodEntryReplaced, UaStatusCodes.GoodEntryInserted }));
        var deleted = await store.UpdateAsync(new DeleteAtTimeDetails
        {
            NodeId = NodeId,
            ReqTimes = new[] { Origin.AddSeconds(1), Origin.AddSeconds(1), Origin.AddSeconds(9) }
        }, Context);
        Assert.That(deleted.OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadNoEntryExists, UaStatusCodes.BadNoEntryExists }));
        using var raw = await store.OpenReaderAsync(NodeId, Range(0, 5));
        var current = await raw.ReadAsync(20);
        Assert.That(current.DataValues.Select(item => item.Value!.Value.GetInt32()), Is.EqualTo(new[] { 222, 30, 40 }));
        Assert.That(current.DataValues[0].StatusCode, Is.EqualTo(UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianExtraData));
        Assert.That(current.DataValues[1].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        using var modified = await store.OpenReaderAsync(NodeId, Range(0, 5, modified: true));
        var history = await modified.ReadAsync(20);
        Assert.That(history.DataValues.Select(item => item.Value!.Value.GetInt32()), Is.EqualTo(new[] { 10, 20, 22 }));
        Assert.That(history.ModificationInfos!.Select(item => item.UpdateType), Is.EqualTo(new[]
            { HistoryUpdateType.Delete, HistoryUpdateType.Replace, HistoryUpdateType.Replace }));
        Assert.That(history.ModificationInfos!.Select(item => item.UserName), Is.All.EqualTo(Context.UserName));
        Assert.That(history.ModificationInfos!.Select(item => item.ModificationTime), Is.All.EqualTo(Context.ModificationTime));
        Assert.That(history.DataValues.Select(item => item.SourceTimestamp), Is.EqualTo(new[]
            { Origin.AddSeconds(1), Origin.AddSeconds(2), Origin.AddSeconds(2) }));
        Assert.That(history.HasMore, Is.False);
    }

    /// <summary>
    /// 返回边界按真实原始值查找，反向顺序保持一致，原区间外缺失边界使用明确品质。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task RawBoundsAndReverseOrderRetainExactSamples(bool reverse)
    {
        using var store = new UaMemoryHistoryStore();
        await Update(store, PerformUpdateType.Insert, Value(2, 20), Value(4, 40), Value(6, 60));
        using var reader = await store.OpenReaderAsync(NodeId, reverse ? Range(5, 3, true) : Range(3, 5, true));
        var page = await reader.ReadAsync(10);
        Assert.That(page.DataValues.Select(item => item.Value!.Value.GetInt32()), Is.EqualTo(reverse ? new[] { 60, 40, 20 } : new[] { 20, 40, 60 }));
        Assert.That(page.DataValues.Select(item => item.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        using var absent = await store.OpenReaderAsync(NodeId, Range(0, 8, true));
        var missing = await absent.ReadAsync(10);
        Assert.That(missing.DataValues.Select(item => item.StatusCode), Is.EqualTo(new[] { UaStatusCodes.BadBoundNotFound,
            UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.BadBoundNotFound }));
        Assert.That(missing.DataValues.First().SourceTimestamp, Is.EqualTo(Origin));
        Assert.That(missing.DataValues.Last().SourceTimestamp, Is.EqualTo(Origin.AddSeconds(8)));
    }

    /// <summary>
    /// 精确端点只出现一次；开放时间段依靠每页数量提供另一个必需参数。
    /// </summary>
    [Test]
    public async Task ExactEndpointsAndOpenRangesDoNotDuplicateOrTruncateTheQuery()
    {
        using var store = new UaMemoryHistoryStore();
        await Update(store, PerformUpdateType.Insert, Value(1, 10), Value(2, 20), Value(3, 30));
        using var exact = await store.OpenReaderAsync(NodeId, Range(1, 3, true));
        Assert.That((await exact.ReadAsync(10)).DataValues.Select(item => item.Value!.Value.GetInt32()), Is.EqualTo(new[] { 10, 20, 30 }));
        using var forward = await store.OpenReaderAsync(NodeId, new ReadRawModifiedDetails { StartTime = Origin.AddSeconds(2), NumValuesPerNode = 1 });
        var first = await forward.ReadAsync(1);
        Assert.That(first.DataValues[0].Value!.Value.GetInt32(), Is.EqualTo(20));
        Assert.That(first.HasMore, Is.True);
        Assert.That((await forward.ReadAsync(1)).DataValues[0].Value!.Value.GetInt32(), Is.EqualTo(30));
        using var backward = await store.OpenReaderAsync(NodeId, new ReadRawModifiedDetails { EndTime = Origin.AddSeconds(2), NumValuesPerNode = 10 });
        Assert.That((await backward.ReadAsync(10)).DataValues.Select(item => item.Value!.Value.GetInt32()), Is.EqualTo(new[] { 20, 10 }));
    }

    /// <summary>
    /// 存储接纳与读页都取得独占值，既有游标在更新、删除和存储关闭后仍保留原快照。
    /// </summary>
    [Test]
    public async Task SnapshotOwnershipSurvivesInputMutationLaterUpdatesAndStoreDisposal()
    {
        using var store = new UaMemoryHistoryStore();
        var input = new[] { 1, 2, 3 };
        var value = new UaDataValue(new UaVariant(UaBuiltInType.Int32, input, true), SourceTimestamp: Origin);
        await Update(store, PerformUpdateType.Insert, value);
        input[0] = 99;
        using var old = await store.OpenReaderAsync(NodeId, Range(-1, 1));
        var first = await old.ReadAsync(1);
        var output = (int[])first.DataValues[0].Value!.Value.Value!;
        Assert.That(output, Is.EqualTo(new[] { 1, 2, 3 }));
        output[1] = 88;
        using var stable = await store.OpenReaderAsync(NodeId, Range(-1, 1));
        await Update(store, PerformUpdateType.Replace, value with { Value = new UaVariant(UaBuiltInType.Int32, new[] { 7, 8, 9 }, true) });
        store.Dispose();
        Assert.That((int[])(await stable.ReadAsync(1)).DataValues[0].Value!.Value.Value!, Is.EqualTo(new[] { 1, 2, 3 }));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await store.OpenReaderAsync(NodeId, Range(-1, 1)));
    }

    /// <summary>
    /// 容量失败不能丢掉已存值；清除修改档案后预算可再次用于新时间点。
    /// </summary>
    [Test]
    public async Task CapacityAndModifiedDeletionPreserveDataAndReleaseBudget()
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions { MaximumValuesPerNode = 2, MaximumNodes = 1 });
        await Update(store, PerformUpdateType.Insert, Value(1, 10));
        await Update(store, PerformUpdateType.Replace, Value(1, 11));
        var refused = await Update(store, PerformUpdateType.Insert, Value(2, 20));
        Assert.That(refused.OperationResults, Is.EqualTo(new[] { UaStatusCodes.BadResourceUnavailable }));
        var purged = await store.UpdateAsync(new DeleteRawModifiedDetails
        {
            NodeId = NodeId,
            IsDeleteModified = true,
            StartTime = Origin,
            EndTime = Origin.AddSeconds(2)
        }, Context);
        Assert.That(purged.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Update(store, PerformUpdateType.Insert, Value(2, 20))).OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var other = await store.UpdateAsync(new UpdateDataDetails
        {
            NodeId = new UaNodeId("Other", 1),
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = new[] { Value(3, 30) }
        }, Context);
        Assert.That(other.OperationResults, Is.EqualTo(new[] { UaStatusCodes.BadResourceUnavailable }));
        using var reader = await store.OpenReaderAsync(NodeId, Range(0, 3));
        Assert.That((await reader.ReadAsync(10)).DataValues.Select(item => item.Value!.Value.GetInt32()), Is.EqualTo(new[] { 11, 20 }));
    }

    /// <summary>
    /// 来源时间缺失、非法操作和不足的范围参数均明确拒绝，并保留正常后继操作。
    /// </summary>
    [Test]
    public async Task InvalidInputsAndCancellationLeaveTheArchiveUsable()
    {
        using var store = new UaMemoryHistoryStore();
        var result = await Update(store, PerformUpdateType.Insert, new UaDataValue(UaVariant.FromInt32(9)), Value(1, 10));
        Assert.That(result.OperationResults, Is.EqualTo(new[] { UaStatusCodes.BadInvalidTimestamp, UaStatusCodes.Good }));
        var invalid = await Update(store, PerformUpdateType.Remove, Value(1, 99));
        Assert.That(invalid.StatusCode, Is.EqualTo(UaStatusCodes.BadHistoryOperationInvalid));
        var error = await Assert.ThrowsAsync<UaException>(async () => await store.OpenReaderAsync(NodeId, new ReadRawModifiedDetails { StartTime = Origin }));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadHistoryOperationInvalid));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await store.UpdateAsync(new DeleteAtTimeDetails
        { NodeId = NodeId, ReqTimes = new[] { Origin.AddSeconds(1) } }, Context, cancelled.Token));
        using var reader = await store.OpenReaderAsync(NodeId, Range(0, 2));
        Assert.That((await reader.ReadAsync(10)).DataValues.Single().Value!.Value.GetInt32(), Is.EqualTo(10));
    }

    /// <summary>
    /// 同一时间点的并发插入只有一次提交，后续读取必须得到其中一个完整值。
    /// </summary>
    [Test]
    public async Task ConcurrentInsertsCommitExactlyOneVersion()
    {
        using var store = new UaMemoryHistoryStore();
        var pending = Enumerable.Range(1, 16).Select(value => Task.Run(async () => await Update(store, PerformUpdateType.Insert, Value(1, value)))).ToArray();
        var results = await Task.WhenAll(pending);
        Assert.That(results.Count(item => item.OperationResults![0] == UaStatusCodes.Good), Is.EqualTo(1));
        Assert.That(results.Count(item => item.OperationResults![0] == UaStatusCodes.BadEntryExists), Is.EqualTo(15));
        using var reader = await store.OpenReaderAsync(NodeId, Range(0, 2));
        var page = await reader.ReadAsync(10);
        Assert.That(page.DataValues, Has.Length.EqualTo(1));
        Assert.That(page.DataValues[0].Value!.Value.GetInt32(), Is.InRange(1, 16));
    }

    /// <summary>
    /// 构造独立固定来源时刻的数值，不依赖服务器当前时钟。
    /// </summary>
    internal static UaDataValue Value(int second, int value) => new(UaVariant.FromInt32(value), SourceTimestamp: Origin.AddSeconds(second),
        ServerTimestamp: Origin.AddSeconds(second).AddMilliseconds(10));

    /// <summary>
    /// 构造显式两端范围，读取模式和边界请求各自独立。
    /// </summary>
    internal static ReadRawModifiedDetails Range(int start, int end, bool bounds = false, bool modified = false) => new()
    { StartTime = Origin.AddSeconds(start), EndTime = Origin.AddSeconds(end), ReturnBounds = bounds, IsReadModified = modified };

    /// <summary>
    /// 通过生产 provider API 执行一个节点的真实历史更新。
    /// </summary>
    internal static ValueTask<HistoryUpdateResult> Update(IUaHistoryStore store, PerformUpdateType mode, params UaDataValue[] values) => store.UpdateAsync(
        new UpdateDataDetails { NodeId = NodeId, PerformInsertReplace = mode, UpdateValues = values }, Context);
}
