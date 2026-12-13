using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 按Part 11时间域规则验证相邻查询、单时刻特例、开放端点和删除日志重放，防止边界值重复或丢失。
/// </summary>
public sealed class HistoryTimeDomainTests
{
    /// <summary>
    /// 正反向连续窗口各自包含读取起点并排除结束点，修改档案采用相同时间域且不产生空续页。
    /// </summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task AdjacentDataRangesExcludeEndWithoutDuplicatingSamples(bool modified, bool reverse)
    {
        using var store = new UaMemoryHistoryStore();
        await SeedData(store, modified);
        using var first = await store.OpenReaderAsync(HistoryStoreTests.NodeId,
            HistoryStoreTests.Range(reverse ? 20 : 0, 10, modified: modified));
        using var second = await store.OpenReaderAsync(HistoryStoreTests.NodeId,
            HistoryStoreTests.Range(10, reverse ? 0 : 20, modified: modified));
        var a = await first.ReadAsync(2);
        var b = await second.ReadAsync(2);
        Assert.That(Values(a), Is.EqualTo(reverse ? new[] { 20, 15 } : new[] { 0, 5 }));
        Assert.That(Values(b), Is.EqualTo(reverse ? new[] { 10, 5 } : new[] { 10, 15 }));
        Assert.That(a.HasMore, Is.False);
        Assert.That(b.HasMore, Is.False);
        Assert.That((await first.ReadAsync(2)).DataValues, Is.Empty);
        Assert.That((await second.ReadAsync(2)).DataValues, Is.Empty);
        Assert.That(a.DataValues.Concat(b.DataValues).Select(value => value.SourceTimestamp).Distinct().Count(), Is.EqualTo(4));
        if (modified)
            Assert.That(a.ModificationInfos!.Concat(b.ModificationInfos!).Select(info => info.UpdateType), Is.All.EqualTo(HistoryUpdateType.Replace));
    }

    /// <summary>
    /// 注释的来源时间控制范围，创建时间只区分同来源时刻的身份，结束点的全部注释必须一起排除。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task AdjacentAnnotationRangesKeepEveryIdentityExactlyOnce(bool reverse)
    {
        using var store = new UaMemoryHistoryStore();
        await SeedAnnotations(store);
        using var first = await store.OpenAnnotationReaderAsync(HistoryStoreTests.NodeId,
            HistoryStoreTests.Range(reverse ? 10 : 0, 5));
        using var second = await store.OpenAnnotationReaderAsync(HistoryStoreTests.NodeId,
            HistoryStoreTests.Range(5, reverse ? -1 : 11));
        var a = await first.ReadAsync(1);
        var b = await second.ReadAsync(3);
        Assert.That(a.DataValues.Select(value => HistoryAnnotationTests.Decode(value).Message), Is.EqualTo(reverse ? new[] { "d" } : new[] { "a" }));
        Assert.That(b.DataValues.Select(value => HistoryAnnotationTests.Decode(value).Message), Is.EqualTo(reverse ? new[] { "c", "b", "a" } : new[] { "b", "c", "d" }));
        Assert.That(a.HasMore, Is.False);
        Assert.That(b.HasMore, Is.False);
    }

    /// <summary>
    /// 事件及修改事件的并列Time必须按整个时间组排除，EventId不能使同一结束时间部分进入相邻窗口。
    /// </summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task AdjacentEventRangesExcludeAllEndTimeIdentities(bool modified, bool reverse)
    {
        using var store = new UaMemoryHistoryStore();
        await using var server = HistoryEventTests.Server(store);
        await SeedEvents(store, server, modified);
        using var first = await store.OpenEventReaderAsync(HistoryEventTests.NotifierId,
            EventRange(reverse ? 10 : 0, 5, modified), server.AddressSpace);
        using var second = await store.OpenEventReaderAsync(HistoryEventTests.NotifierId,
            EventRange(5, reverse ? -1 : 11, modified), server.AddressSpace);
        var a = await first.ReadAsync(1);
        var b = await second.ReadAsync(3);
        Assert.That(a.Events!.Select(HistoryEventTests.Message), Is.EqualTo(reverse ? new[] { "d" } : new[] { "a" }));
        Assert.That(b.Events!.Select(HistoryEventTests.Message), Is.EqualTo(reverse ? new[] { "c", "b", "a" } : new[] { "b", "c", "d" }));
        Assert.That(a.HasMore, Is.False);
        Assert.That(b.HasMore, Is.False);
        if (modified)
            Assert.That(a.ModificationInfos!.Concat(b.ModificationInfos!).Select(info => info.UpdateType), Is.All.EqualTo(HistoryUpdateType.Replace));
    }

    /// <summary>
    /// 相等端点和单端点的精确锚点不能被普通结束点排除规则误删，原始与修改读取均保留完整时间组。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task DataPointAndOpenRangesRetainTheirExactAnchor(bool modified)
    {
        using var store = new UaMemoryHistoryStore();
        await SeedData(store, modified);
        using var point = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(5, 5, modified: modified));
        Assert.That(Values(await point.ReadAsync(10)), Is.EqualTo(new[] { 5 }));
        using var forward = await store.OpenReaderAsync(HistoryStoreTests.NodeId, new ReadRawModifiedDetails
        { StartTime = HistoryStoreTests.Origin.AddSeconds(15), NumValuesPerNode = 2, IsReadModified = modified });
        Assert.That(Values(await forward.ReadAsync(10)), Is.EqualTo(new[] { 15, 20 }));
        using var reverse = await store.OpenReaderAsync(HistoryStoreTests.NodeId, new ReadRawModifiedDetails
        { EndTime = HistoryStoreTests.Origin.AddSeconds(5), NumValuesPerNode = 2, IsReadModified = modified });
        Assert.That(Values(await reverse.ReadAsync(10)), Is.EqualTo(new[] { 5, 0 }));
        using var missing = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(6, 6, modified: modified));
        var empty = await missing.ReadAsync(1);
        Assert.That(empty.DataValues, Is.Empty);
        Assert.That(empty.HasMore, Is.False);
    }

    /// <summary>
    /// 显式请求边界时原始读取仍返回两端真实值，结束点只出现一次且不产生虚假续页。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task RawReturnBoundsIncludesTheExactEndOnce(bool reverse)
    {
        using var store = new UaMemoryHistoryStore();
        await SeedData(store, false);
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(reverse ? 10 : 0, reverse ? 0 : 10, bounds: true));
        var page = await reader.ReadAsync(3);
        Assert.That(Values(page), Is.EqualTo(reverse ? new[] { 10, 5, 0 } : new[] { 0, 5, 10 }));
        Assert.That(page.HasMore, Is.False);
        Assert.That(page.DataValues.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 修改历史不能请求BoundingValues，provider应按Part 11返回准确参数错误而非静默忽略。
    /// </summary>
    [Test]
    public async Task ModifiedReadRejectsReturnBounds()
    {
        using var store = new UaMemoryHistoryStore();
        await SeedData(store, true);
        var error = await Assert.ThrowsAsync<UaException>(async () =>
            await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 10, bounds: true, modified: true)));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        using var valid = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(5, 5, modified: true));
        Assert.That(Values(await valid.ReadAsync(1)), Is.EqualTo(new[] { 5 }));
    }

    /// <summary>
    /// 同来源时刻的替换与删除按实际修改时间排序，调用提交次序不代替修改时间，单条分页不得打乱平行元数据。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ModifiedVersionsOrderByModificationTimeAcrossPages(bool reverse)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(5, 10));
        var late = new UaHistoryUpdateContext("late", HistoryStoreTests.Context.ModificationTime.AddSeconds(30));
        var early = new UaHistoryUpdateContext("early", HistoryStoreTests.Context.ModificationTime.AddSeconds(10));
        var middle = new UaHistoryUpdateContext("middle", HistoryStoreTests.Context.ModificationTime.AddSeconds(20));
        var first = await store.UpdateAsync(new UpdateDataDetails
        {
            NodeId = HistoryStoreTests.NodeId,
            PerformInsertReplace = PerformUpdateType.Replace,
            UpdateValues = new[] { HistoryStoreTests.Value(5, 11) }
        }, late);
        var second = await store.UpdateAsync(new UpdateDataDetails
        {
            NodeId = HistoryStoreTests.NodeId,
            PerformInsertReplace = PerformUpdateType.Replace,
            UpdateValues = new[] { HistoryStoreTests.Value(5, 12) }
        }, early);
        var deleted = await store.UpdateAsync(new DeleteAtTimeDetails
        {
            NodeId = HistoryStoreTests.NodeId,
            ReqTimes = new[] { HistoryStoreTests.Origin.AddSeconds(5) }
        }, middle);
        Assert.That(first.OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(second.OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(deleted.OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(reverse ? 10 : 0, reverse ? 0 : 10, modified: true));
        var a = await reader.ReadAsync(1);
        var b = await reader.ReadAsync(1);
        var c = await reader.ReadAsync(1);
        Assert.That(Values(a).Concat(Values(b)).Concat(Values(c)), Is.EqualTo(reverse ? new[] { 11, 12, 10 } : new[] { 10, 12, 11 }));
        var changes = a.ModificationInfos!.Concat(b.ModificationInfos!).Concat(c.ModificationInfos!).ToArray();
        Assert.That(changes.Select(change => change.ModificationTime), Is.EqualTo(reverse
            ? new[] { early.ModificationTime, middle.ModificationTime, late.ModificationTime }
            : new[] { late.ModificationTime, middle.ModificationTime, early.ModificationTime }));
        Assert.That(changes.Select(change => change.UserName), Is.EqualTo(reverse ? new[] { "early", "middle", "late" } : new[] { "late", "middle", "early" }));
        Assert.That(changes.Select(change => change.UpdateType), Is.EqualTo(new[] { HistoryUpdateType.Replace, HistoryUpdateType.Delete, HistoryUpdateType.Replace }));
        Assert.That(a.HasMore, Is.True);
        Assert.That(b.HasMore, Is.True);
        Assert.That(c.HasMore, Is.False);
        using var current = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 10));
        Assert.That((await current.ReadAsync(1)).DataValues, Is.Empty);
    }

    /// <summary>
    /// 注释单时刻和开放查询保留同点多创建身份，来源时刻与注释正文时间不可互换。
    /// </summary>
    [Test]
    public async Task AnnotationPointAndOpenRangesRetainAllAnchorIdentities()
    {
        using var store = new UaMemoryHistoryStore();
        await SeedAnnotations(store);
        using var point = await store.OpenAnnotationReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(5, 5));
        Assert.That((await point.ReadAsync(10)).DataValues.Select(value => HistoryAnnotationTests.Decode(value).Message), Is.EqualTo(new[] { "b", "c" }));
        using var forward = await store.OpenAnnotationReaderAsync(HistoryStoreTests.NodeId,
            new ReadRawModifiedDetails { StartTime = HistoryStoreTests.Origin.AddSeconds(5), NumValuesPerNode = 3 });
        Assert.That((await forward.ReadAsync(10)).DataValues.Select(value => HistoryAnnotationTests.Decode(value).Message), Is.EqualTo(new[] { "b", "c", "d" }));
        using var reverse = await store.OpenAnnotationReaderAsync(HistoryStoreTests.NodeId,
            new ReadRawModifiedDetails { EndTime = HistoryStoreTests.Origin.AddSeconds(5), NumValuesPerNode = 3 });
        Assert.That((await reverse.ReadAsync(10)).DataValues.Select(value => HistoryAnnotationTests.Decode(value).Message), Is.EqualTo(new[] { "c", "b", "a" }));
    }

    /// <summary>
    /// 事件和修改事件的单时刻及开放范围保留锚点的全部EventId，反向顺序仍可确定。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task EventPointAndOpenRangesRetainAllAnchorIdentities(bool modified)
    {
        using var store = new UaMemoryHistoryStore();
        await using var server = HistoryEventTests.Server(store);
        await SeedEvents(store, server, modified);
        using var point = await store.OpenEventReaderAsync(HistoryEventTests.NotifierId, EventRange(5, 5, modified), server.AddressSpace);
        Assert.That((await point.ReadAsync(10)).Events!.Select(HistoryEventTests.Message), Is.EqualTo(new[] { "b", "c" }));
        var details = EventRange(5, 10, modified);
        details.EndTime = default;
        details.NumValuesPerNode = 3;
        using var forward = await store.OpenEventReaderAsync(HistoryEventTests.NotifierId, details, server.AddressSpace);
        Assert.That((await forward.ReadAsync(10)).Events!.Select(HistoryEventTests.Message), Is.EqualTo(new[] { "b", "c", "d" }));
        details.StartTime = default;
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(5);
        using var reverse = await store.OpenEventReaderAsync(HistoryEventTests.NotifierId, details, server.AddressSpace);
        Assert.That((await reverse.ReadAsync(10)).Events!.Select(HistoryEventTests.Message), Is.EqualTo(new[] { "c", "b", "a" }));
    }

    /// <summary>
    /// 区间删除不移除结束点，相等端点则只删除该时刻；无匹配和缺失节点必须准确返回BadNoData。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task RangeDeleteExcludesEndAndPreservesPointDeletion(bool modified)
    {
        using var store = new UaMemoryHistoryStore();
        await SeedData(store, modified);
        Assert.That((await Delete(store, 0, 10, modified)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        using (var remaining = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(-1, 21, modified: modified)))
            Assert.That(Values(await remaining.ReadAsync(10)), Is.EqualTo(new[] { 10, 15, 20 }));
        Assert.That((await Delete(store, 10, 10, modified)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Delete(store, 10, 10, modified)).StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
        Assert.That((await Delete(store, 11, 14, modified)).StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
        Assert.That((await store.UpdateAsync(new DeleteRawModifiedDetails
        {
            NodeId = new UaNodeId("MissingHistory", 1),
            StartTime = HistoryStoreTests.Origin,
            EndTime = HistoryStoreTests.Origin.AddSeconds(10),
            IsDeleteModified = modified
        }, HistoryStoreTests.Context)).StatusCode,
            Is.EqualTo(UaStatusCodes.BadNoData));
        using var final = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(-1, 21, modified: modified));
        Assert.That(Values(await final.ReadAsync(10)), Is.EqualTo(new[] { 15, 20 }));
        using var other = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(-1, 21, modified: !modified));
        Assert.That(Values(await other.ReadAsync(10)), Is.EqualTo(modified ? new[] { 100, 105, 110, 115, 120 } : new[] { 0, 5, 10 }));
    }

    /// <summary>
    /// 删除日志重放采用同一半开时间域，重开后结束点及另一历史流保持不变，失败的空删除不追加日志。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task JournalReplayKeepsRangeDeletionEndAndOtherStream(bool modified)
    {
        var root = Path.GetDirectoryName(Environment.GetEnvironmentVariable("OPCUA_ARTIFACTS")
            ?? throw new InvalidOperationException("Run history tests with eng/run_dotnet.py."))!;
        var directory = Path.Combine(root, "history-domain-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "history.bin");
        var namespaces = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:history" };
        try
        {
            using (var store = new UaFileHistoryStore(path, namespaces))
            {
                await SeedData(store, true);
                Assert.That((await Delete(store, 0, 10, modified)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
                var length = new FileInfo(path).Length;
                Assert.That((await Delete(store, 1, 4, modified)).StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
                Assert.That(new FileInfo(path).Length, Is.EqualTo(length));
            }
            using var restored = new UaFileHistoryStore(path, namespaces);
            using var target = await restored.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(-1, 21, modified: modified));
            Assert.That(Values(await target.ReadAsync(10)), Is.EqualTo(modified ? new[] { 10, 15, 20 } : new[] { 110, 115, 120 }));
            using var other = await restored.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(-1, 21, modified: !modified));
            Assert.That(Values(await other.ReadAsync(10)), Is.EqualTo(modified ? new[] { 100, 105, 110, 115, 120 } : new[] { 0, 100, 5, 105, 10, 15, 20 }));
        }
        finally { Directory.Delete(directory, true); }
    }

    /// <summary>
    /// 固定五个来源时刻；修改模式先生成旧版本，新当前值加一百便于发现读取流混淆。
    /// </summary>
    private static async Task SeedData(IUaHistoryStore store, bool modified)
    {
        var inserted = await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 0), HistoryStoreTests.Value(5, 5),
            HistoryStoreTests.Value(10, 10), HistoryStoreTests.Value(15, 15), HistoryStoreTests.Value(20, 20));
        Assert.That(inserted.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        if (!modified) return;
        var replaced = await HistoryStoreTests.Update(store, PerformUpdateType.Replace, HistoryStoreTests.Value(0, 100), HistoryStoreTests.Value(5, 105),
            HistoryStoreTests.Value(10, 110), HistoryStoreTests.Value(15, 115), HistoryStoreTests.Value(20, 120));
        Assert.That(replaced.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 四条注释包含同来源时间的两个独立创建身份，正文时间故意远离查询时间域。
    /// </summary>
    private static async Task SeedAnnotations(IUaAnnotationHistoryStore store)
    {
        var result = await HistoryAnnotationTests.Update(store, PerformUpdateType.Insert, HistoryAnnotationTests.AnnotationValue(0, 100, "a"),
            HistoryAnnotationTests.AnnotationValue(5, 200, "b"), HistoryAnnotationTests.AnnotationValue(5, 300, "c"), HistoryAnnotationTests.AnnotationValue(10, 400, "d"));
        Assert.That(result.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 同Time的两个EventId分别归档，修改模式只改变Message以保留独立可核对的旧事件集合。
    /// </summary>
    private static async Task SeedEvents(IUaEventHistoryStore store, UaServer server, bool modified)
    {
        var inserted = await HistoryEventTests.Update(store, server, PerformUpdateType.Insert, HistoryEventTests.Row(1, 0, 100, "a"),
            HistoryEventTests.Row(2, 5, 200, "b"), HistoryEventTests.Row(3, 5, 300, "c"), HistoryEventTests.Row(4, 10, 400, "d"));
        Assert.That(inserted.OperationResults, Is.All.EqualTo(UaStatusCodes.GoodEntryInserted));
        if (!modified) return;
        var replaced = await HistoryEventTests.Update(store, server, PerformUpdateType.Replace, HistoryEventTests.Row(1, 0, 100, "new-a"),
            HistoryEventTests.Row(2, 5, 200, "new-b"), HistoryEventTests.Row(3, 5, 300, "new-c"), HistoryEventTests.Row(4, 10, 400, "new-d"));
        Assert.That(replaced.OperationResults, Is.All.EqualTo(UaStatusCodes.GoodEntryReplaced));
    }

    /// <summary>
    /// 事件读取的原始和修改合同只切换标准ReadModified位，保持同一明确字段顺序。
    /// </summary>
    private static ReadEventDetails EventRange(int start, int end, bool modified) => new ReadEventDetails2
    { StartTime = HistoryStoreTests.Origin.AddSeconds(start), EndTime = HistoryStoreTests.Origin.AddSeconds(end), ReadModified = modified, Filter = HistoryEventTests.Filter() };

    /// <summary>
    /// 从公开返回值提取数值，不接触存储索引或借助生产查询重算期望。
    /// </summary>
    private static int[] Values(UaHistoryPage page) => page.DataValues.Select(value => value.Value!.Value.GetInt32()).ToArray();

    /// <summary>
    /// 经正式历史更新入口提交范围删除，同时适用于内存与文件存储。
    /// </summary>
    private static ValueTask<HistoryUpdateResult> Delete(IUaHistoryStore store, int start, int end, bool modified) => store.UpdateAsync(
        new DeleteRawModifiedDetails
        {
            NodeId = HistoryStoreTests.NodeId,
            StartTime = HistoryStoreTests.Origin.AddSeconds(start),
            EndTime = HistoryStoreTests.Origin.AddSeconds(end),
            IsDeleteModified = modified
        }, HistoryStoreTests.Context);
}
