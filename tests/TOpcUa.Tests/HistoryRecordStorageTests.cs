using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 通过公开历史提交和读页验证共享审计事实的分配预算与快照独立性。
/// </summary>
public sealed class HistoryRecordStorageTests
{
    /// <summary>充分预热后按实际归档行数约束分配，避免逐行重复保存整份提交元数据。</summary>
    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public async Task BatchDeletionStoresAuditMetadataOnce(bool range)
    {
        const int count = 512;
        const int bytesPerRecord = 56;
        const int fixedBytes = 256;
        using var store = new UaMemoryHistoryStore();
        var values = Enumerable.Range(1, count).Select(static index => HistoryStoreTests.Value(index, index)).ToArray();
        var insert = new UpdateDataDetails
        {
            NodeId = HistoryStoreTests.NodeId,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = values
        };
        HistoryUpdateDetails delete = range
            ? new DeleteRawModifiedDetails
            {
                NodeId = HistoryStoreTests.NodeId,
                StartTime = HistoryStoreTests.Origin,
                EndTime = HistoryStoreTests.Origin.AddSeconds(count + 1)
            }
            : new DeleteAtTimeDetails
            {
                NodeId = HistoryStoreTests.NodeId,
                ReqTimes = values.Select(static value => value.SourceTimestamp!.Value).ToArray()
            };
        var purge = new DeleteRawModifiedDetails
        {
            NodeId = HistoryStoreTests.NodeId,
            IsDeleteModified = true,
            StartTime = HistoryStoreTests.Origin,
            EndTime = HistoryStoreTests.Origin.AddSeconds(count + 1)
        };
        for (var warmup = 0; warmup < 2; warmup++)
        {
            await store.UpdateAsync(insert, HistoryStoreTests.Context);
            await store.UpdateAsync(delete, HistoryStoreTests.Context);
            await store.UpdateAsync(purge, HistoryStoreTests.Context);
        }
        await store.UpdateAsync(insert, HistoryStoreTests.Context);
        var measurementThread = Environment.CurrentManagedThreadId;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = await store.UpdateAsync(delete, HistoryStoreTests.Context);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(measurementThread));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        if (!range)
        {
            Assert.That(result.OperationResults, Has.Length.EqualTo(count));
            Assert.That(result.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        }
        Assert.That(allocated, Is.LessThanOrEqualTo(count * bytesPerRecord + fixedBytes));
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId,
            HistoryStoreTests.Range(0, count + 1, modified: true));
        var page = await reader.ReadAsync(count);
        Assert.That(page.DataValues.Select(static value => value.Value!.Value.GetInt32()), Is.EqualTo(Enumerable.Range(1, count)));
        Assert.That(page.ModificationInfos!.Select(static item => item.UserName), Is.All.EqualTo(HistoryStoreTests.Context.UserName));
        Assert.That(page.ModificationInfos!.Select(static item => item.ModificationTime), Is.All.EqualTo(HistoryStoreTests.Context.ModificationTime));
        Assert.That(page.ModificationInfos!.Select(static item => item.UpdateType), Is.All.EqualTo(HistoryUpdateType.Delete));
        Assert.That(page.HasMore, Is.False);
    }

    /// <summary>不同提交的审计事实独立，旧游标在后继修改、关闭存储及消费端改写后仍返回原版本。</summary>
    [Test]
    public async Task AuditSnapshotsRetainTheirCommitAndIndependentResults()
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            HistoryStoreTests.Value(1, 10), HistoryStoreTests.Value(2, 20));
        var first = new UaHistoryUpdateContext("first", HistoryStoreTests.Origin.AddDays(1));
        var second = new UaHistoryUpdateContext("second", HistoryStoreTests.Origin.AddDays(2));
        var third = new UaHistoryUpdateContext(null, HistoryStoreTests.Origin.AddDays(3));
        await store.UpdateAsync(new UpdateDataDetails
        {
            NodeId = HistoryStoreTests.NodeId,
            PerformInsertReplace = PerformUpdateType.Replace,
            UpdateValues = [HistoryStoreTests.Value(1, 11), HistoryStoreTests.Value(2, 22)]
        }, first);
        using var original = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 3, modified: true));
        await store.UpdateAsync(new UpdateDataDetails
        {
            NodeId = HistoryStoreTests.NodeId,
            PerformInsertReplace = PerformUpdateType.Replace,
            UpdateValues = [HistoryStoreTests.Value(1, 111)]
        }, second);
        await store.UpdateAsync(new DeleteAtTimeDetails
        {
            NodeId = HistoryStoreTests.NodeId,
            ReqTimes = [HistoryStoreTests.Origin.AddSeconds(2)]
        }, third);
        using var latest = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 3, modified: true));
        store.Dispose();
        var earlierPage = await original.ReadAsync(2);
        Assert.That(earlierPage.DataValues.Select(static value => value.Value!.Value.GetInt32()), Is.EqualTo(new[] { 10, 20 }));
        Assert.That(earlierPage.ModificationInfos!.Select(static item => item.UserName), Is.EqualTo(new[] { "first", "first" }));
        earlierPage.ModificationInfos![0].UserName = "consumer";
        Assert.That(earlierPage.ModificationInfos[1].UserName, Is.EqualTo("first"));
        var currentPage = await latest.ReadAsync(4);
        Assert.That(currentPage.DataValues.Select(static value => value.Value!.Value.GetInt32()), Is.EqualTo(new[] { 11, 10, 22, 20 }));
        Assert.That(currentPage.ModificationInfos!.Select(static item => item.UserName), Is.EqualTo(new[] { "second", "first", null, "first" }));
        Assert.That(currentPage.ModificationInfos!.Select(static item => item.ModificationTime),
            Is.EqualTo(new[] { second.ModificationTime, first.ModificationTime, third.ModificationTime, first.ModificationTime }));
        Assert.That(currentPage.ModificationInfos!.Select(static item => item.UpdateType),
            Is.EqualTo(new[] { HistoryUpdateType.Replace, HistoryUpdateType.Replace, HistoryUpdateType.Delete, HistoryUpdateType.Replace }));
        Assert.That(currentPage.HasMore, Is.False);
    }

    /// <summary>游标预算包含审计对象和作者存储；内容相同的独立提交仍各自占用保留量。</summary>
    [TestCase(1, false)]
    [TestCase(16, false)]
    [TestCase(16, true)]
    public async Task ModifiedSnapshotIncludesAuditStorage(int count, bool separateCommits)
    {
        const int authorLength = 257;
        const int auditStorageOverhead = 64;
        using var store = new UaMemoryHistoryStore();
        var values = Enumerable.Range(1, count).Select(static index => HistoryStoreTests.Value(index, index)).ToArray();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, values);
        using var raw = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, count + 1));
        if (separateCommits)
        {
            foreach (var value in values)
                await store.UpdateAsync(new DeleteAtTimeDetails
                {
                    NodeId = HistoryStoreTests.NodeId,
                    ReqTimes = [value.SourceTimestamp!.Value]
                }, new UaHistoryUpdateContext(new string('a', authorLength), HistoryStoreTests.Context.ModificationTime));
        }
        else
            await store.UpdateAsync(new DeleteAtTimeDetails
            {
                NodeId = HistoryStoreTests.NodeId,
                ReqTimes = values.Select(static value => value.SourceTimestamp!.Value).ToArray()
            }, new UaHistoryUpdateContext(new string('a', authorLength), HistoryStoreTests.Context.ModificationTime));
        using var modified = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, count + 1, modified: true));
        var auditCount = separateCommits ? count : 1;
        Assert.That(modified.RetainedBytes - raw.RetainedBytes,
            Is.GreaterThanOrEqualTo(auditCount * (auditStorageOverhead + authorLength * sizeof(char))));
        var page = await modified.ReadAsync(count);
        Assert.That(page.DataValues, Has.Length.EqualTo(count));
        Assert.That(page.ModificationInfos!.Select(static item => item.UserName), Is.All.EqualTo(new string('a', authorLength)));
    }
}
