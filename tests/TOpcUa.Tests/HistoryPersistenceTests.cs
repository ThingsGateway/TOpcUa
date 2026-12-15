using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 派生存储的持久化扩展点必须收到独占完整事件，并在持久化成功后才改变当前及修改历史。
/// </summary>
public sealed class HistoryPersistenceTests
{
    /// <summary>按时刻删除在每次持久提交前保留旧值，失败只影响当前项，各次详情保持独占。</summary>
    [Test]
    public async Task TimestampDeletionPreservesIndependentCommitsAndSnapshots()
    {
        using var store = new HistoryPersistenceProbe();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            HistoryStoreTests.Value(1, 10), HistoryStoreTests.Value(2, 20));
        var captured = new List<DeleteAtTimeDetails>();
        var input = new[] { HistoryStoreTests.Origin.AddSeconds(1), HistoryStoreTests.Origin.AddSeconds(1), HistoryStoreTests.Origin.AddSeconds(2) };
        store.OnPersist = (details, context) =>
        {
            var deleted = (DeleteAtTimeDetails)details;
            captured.Add(deleted);
            Assert.That(context, Is.EqualTo(HistoryStoreTests.Context));
            var opening = store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 3));
            Assert.That(opening.IsCompletedSuccessfully, Is.True);
            using var reader = opening.Result;
            var reading = reader.ReadAsync(10);
            Assert.That(reading.IsCompletedSuccessfully, Is.True);
            var values = reading.Result.DataValues;
            Assert.That(values.Select(static value => value.Value!.Value.GetInt32()),
                Is.EqualTo(captured.Count <= 2 ? new[] { 10, 20 } : new[] { 20 }));
            if (captured.Count == 1)
                throw new UaException(UaStatusCodes.BadResourceUnavailable, "The first deletion was not committed.");
        };
        var result = await store.UpdateAsync(new DeleteAtTimeDetails { NodeId = HistoryStoreTests.NodeId, ReqTimes = input }, HistoryStoreTests.Context);
        Assert.That(result.OperationResults, Is.EqualTo(new[] { UaStatusCodes.BadResourceUnavailable, UaStatusCodes.Good, UaStatusCodes.Good }));
        Assert.That(captured, Has.Count.EqualTo(3));
        for (var index = 0; index < captured.Count; index++)
        {
            Assert.That(captured[index].NodeId, Is.EqualTo(HistoryStoreTests.NodeId));
            Assert.That(captured[index].ReqTimes, Is.EqualTo(new[] { input[index] }));
            Assert.That(captured[index].ReqTimes, Is.Not.SameAs(input));
            if (index > 0)
            {
                Assert.That(captured[index], Is.Not.SameAs(captured[index - 1]));
                Assert.That(captured[index].ReqTimes, Is.Not.SameAs(captured[index - 1].ReqTimes));
            }
        }
        captured[0].ReqTimes![0] = HistoryStoreTests.Origin.AddDays(10);
        input[1] = HistoryStoreTests.Origin.AddDays(11);
        Assert.That(captured[1].ReqTimes, Is.EqualTo(new[] { HistoryStoreTests.Origin.AddSeconds(1) }));
        using var history = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 3, modified: true));
        var page = await history.ReadAsync(10);
        Assert.That(page.DataValues.Select(static value => value.Value!.Value.GetInt32()), Is.EqualTo(new[] { 10, 20 }));
        Assert.That(page.ModificationInfos!.Select(static value => value.UpdateType), Is.All.EqualTo(HistoryUpdateType.Delete));
    }

    /// <summary>持久化首项后取消只阻止后续删除，已提交的修改历史和未删除值仍可读取。</summary>
    [Test]
    public async Task TimestampDeletionCancellationKeepsCompletedCommit()
    {
        using var store = new HistoryPersistenceProbe();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            HistoryStoreTests.Value(1, 10), HistoryStoreTests.Value(2, 20));
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        store.OnPersist = (_, _) => { calls++; cancellation.Cancel(); };
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await store.UpdateAsync(new DeleteAtTimeDetails
        {
            NodeId = HistoryStoreTests.NodeId,
            ReqTimes = new[] { HistoryStoreTests.Origin.AddSeconds(1), HistoryStoreTests.Origin.AddSeconds(2) }
        }, HistoryStoreTests.Context, cancellation.Token));
        Assert.That(calls, Is.EqualTo(1));
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 3));
        Assert.That((await reader.ReadAsync(10)).DataValues.Select(static value => value.Value!.Value.GetInt32()), Is.EqualTo(new[] { 20 }));
        using var history = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 3, modified: true));
        Assert.That((await history.ReadAsync(10)).DataValues.Select(static value => value.Value!.Value.GetInt32()), Is.EqualTo(new[] { 10 }));
    }

    /// <summary>插入和部分替换均在提交前交付完整规范行，保留调用方指定的操作模式和作者。</summary>
    [TestCase(PerformUpdateType.Insert, false)]
    [TestCase(PerformUpdateType.Replace, true)]
    [TestCase(PerformUpdateType.Update, false)]
    [TestCase(PerformUpdateType.Update, true)]
    public async Task EventPersistenceReceivesCompleteSnapshotBeforeCommit(PerformUpdateType mode, bool exists)
    {
        using var store = new HistoryPersistenceProbe();
        await using var server = HistoryEventTests.Server(store);
        if (exists) await HistoryEventTests.Update(store, server, PerformUpdateType.Insert, HistoryEventTests.Row(1, 2, 450, "original"));
        UpdateEventDetails? captured = null;
        var calls = 0;
        store.OnPersist = (details, context) =>
        {
            calls++;
            captured = (UpdateEventDetails)details;
            Assert.That(context, Is.EqualTo(HistoryStoreTests.Context));
            var opening = store.OpenEventReaderAsync(HistoryEventTests.NotifierId, HistoryEventTests.Details(), server.AddressSpace);
            Assert.That(opening.IsCompletedSuccessfully, Is.True);
            using var reader = opening.Result;
            var reading = reader.ReadAsync(10);
            Assert.That(reading.IsCompletedSuccessfully, Is.True);
            var page = reading.Result;
            Assert.That(page.Events!.Select(HistoryEventTests.Message), Is.EqualTo(exists ? new[] { "original" } : Array.Empty<string>()));
        };
        var update = Update(mode, exists);
        var result = await store.UpdateEventsAsync(update, HistoryStoreTests.Context, server.AddressSpace);
        Assert.That(result.OperationResults, Is.EqualTo(new[] { exists ? UaStatusCodes.GoodEntryReplaced : UaStatusCodes.GoodEntryInserted }));
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(captured, Is.Not.Null);
        Assert.That(captured!.PerformInsertReplace, Is.EqualTo(mode));
        Assert.That(captured.NodeId, Is.EqualTo(HistoryEventTests.NotifierId));
        Assert.That(captured.Filter.SelectClauses, Has.Length.EqualTo(8));
        var values = captured.EventData!.Single().EventFields!;
        var clauses = captured.Filter.SelectClauses!;
        var messageIndex = Array.FindIndex(clauses, static clause => clause.BrowsePath![0].Name == "Message");
        var timeIndex = Array.FindIndex(clauses, static clause => clause.BrowsePath![0].Name == "Time");
        var severityIndex = Array.FindIndex(clauses, static clause => clause.BrowsePath![0].Name == "Severity");
        Assert.That(values[messageIndex].GetLocalizedText().Text, Is.EqualTo("updated"));
        Assert.That(values[timeIndex].GetDateTime(), Is.EqualTo(HistoryStoreTests.Origin.AddSeconds(2)));
        Assert.That(values[severityIndex].GetUInt16(), Is.EqualTo(450));
        using var current = await store.OpenEventReaderAsync(HistoryEventTests.NotifierId, HistoryEventTests.Details(), server.AddressSpace);
        Assert.That((await current.ReadAsync(10)).Events!.Select(HistoryEventTests.Message), Is.EqualTo(new[] { "updated" }));
    }

    /// <summary>持久化拒绝不会提交新事件或旧版本，恢复后同一操作仍能成功且不会重复记录旧版本。</summary>
    [TestCase(PerformUpdateType.Insert, false)]
    [TestCase(PerformUpdateType.Replace, true)]
    [TestCase(PerformUpdateType.Update, false)]
    [TestCase(PerformUpdateType.Update, true)]
    public async Task FailedEventPersistenceLeavesBothHistoriesUnchanged(PerformUpdateType mode, bool exists)
    {
        using var store = new HistoryPersistenceProbe();
        await using var server = HistoryEventTests.Server(store);
        if (exists) await HistoryEventTests.Update(store, server, PerformUpdateType.Insert, HistoryEventTests.Row(1, 2, 450, "original"));
        var calls = 0;
        store.OnPersist = (details, context) =>
        {
            calls++;
            throw new UaException(UaStatusCodes.BadResourceUnavailable, "The test persistence operation was rejected.");
        };
        var update = Update(mode, exists);
        var result = await store.UpdateEventsAsync(update, HistoryStoreTests.Context, server.AddressSpace);
        Assert.That(result.OperationResults, Is.EqualTo(new[] { UaStatusCodes.BadResourceUnavailable }));
        Assert.That(calls, Is.EqualTo(1));
        using (var current = await store.OpenEventReaderAsync(HistoryEventTests.NotifierId, HistoryEventTests.Details(), server.AddressSpace))
            Assert.That((await current.ReadAsync(10)).Events!.Select(HistoryEventTests.Message), Is.EqualTo(exists ? new[] { "original" } : Array.Empty<string>()));
        var modified = new ReadEventDetails2
        {
            StartTime = HistoryStoreTests.Origin,
            EndTime = HistoryStoreTests.Origin.AddSeconds(20),
            ReadModified = true,
            Filter = HistoryEventTests.Filter()
        };
        using (var history = await store.OpenEventReaderAsync(HistoryEventTests.NotifierId, modified, server.AddressSpace))
            Assert.That((await history.ReadAsync(10)).Events, Is.Empty);
        store.OnPersist = null;
        Assert.That((await store.UpdateEventsAsync(update, HistoryStoreTests.Context, server.AddressSpace)).OperationResults,
            Is.EqualTo(new[] { exists ? UaStatusCodes.GoodEntryReplaced : UaStatusCodes.GoodEntryInserted }));
        using var retriedHistory = await store.OpenEventReaderAsync(HistoryEventTests.NotifierId, modified, server.AddressSpace);
        Assert.That((await retriedHistory.ReadAsync(10)).Events!.Select(HistoryEventTests.Message), Is.EqualTo(exists ? new[] { "original" } : Array.Empty<string>()));
    }

    /// <summary>派生回调可持有和修改所收快照，不能污染调用方数组、归档正文或后续查询。</summary>
    [Test]
    public async Task PersistenceSnapshotOwnsItsDataAndCannotMutateTheArchive()
    {
        using var store = new HistoryPersistenceProbe();
        await using var server = HistoryEventTests.Server(store);
        UpdateEventDetails? captured = null;
        store.OnPersist = (details, context) => captured = (UpdateEventDetails)details;
        var row = HistoryEventTests.Row(1, 2, 450, "original");
        await HistoryEventTests.Update(store, server, PerformUpdateType.Insert, row);
        var clauses = captured!.Filter.SelectClauses!;
        var values = captured.EventData!.Single().EventFields!;
        var idIndex = Array.FindIndex(clauses, static clause => clause.BrowsePath![0].Name == "EventId");
        var messageIndex = Array.FindIndex(clauses, static clause => clause.BrowsePath![0].Name == "Message");
        ((byte[])row.EventFields![0].Value!)[0] = 9;
        row.EventFields[3] = new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("input changed"));
        Assert.That((byte[])values[idIndex].Value!, Is.EqualTo(new byte[] { 1 }));
        Assert.That(values[messageIndex].GetLocalizedText().Text, Is.EqualTo("original"));
        ((byte[])values[idIndex].Value!)[0] = 8;
        values[messageIndex] = new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("hook changed"));
        clauses[messageIndex].BrowsePath![0] = new UaQualifiedName(0, "SourceName");
        using var reader = await store.OpenEventReaderAsync(HistoryEventTests.NotifierId, HistoryEventTests.Details(), server.AddressSpace);
        var archived = (await reader.ReadAsync(10)).Events!.Single();
        Assert.That((byte[])archived.EventFields![0].Value!, Is.EqualTo(new byte[] { 1 }));
        Assert.That(HistoryEventTests.Message(archived), Is.EqualTo("original"));
    }

    /// <summary>筛选器头和事件值共同扣除原累计解码配额，纯内存与派生持久化入口都拒绝边界超额且可恢复。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CompleteArchiveKeepsTheCombinedDecodingBudget(bool derived)
    {
        using UaMemoryHistoryStore store = derived ? new HistoryPersistenceProbe() : new UaMemoryHistoryStore();
        var text = new string('a', (UaEncodingLimits.Default.MaxMessageLength - 128) / 4);
        var names = new[] { "EventId", "EventType", "SourceNode", "SourceName", "Time", "ReceiveTime", "Message", "Severity" };
        var update = new UpdateEventDetails
        {
            NodeId = UaNodeIds.Server,
            PerformInsertReplace = PerformUpdateType.Insert,
            Filter = new EventFilter { SelectClauses = names.Select(HistoryEventTests.Field).ToArray() },
            EventData = new[] { new HistoryEventFieldList { EventFields = new[]
            {
                HistoryEventTests.Id(1), new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseEventType),
                new UaVariant(UaBuiltInType.NodeId, UaNodeIds.Server), new UaVariant(UaBuiltInType.String, text),
                UaVariant.FromDateTime(HistoryStoreTests.Origin), UaVariant.FromDateTime(HistoryStoreTests.Origin),
                new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText(text)), UaVariant.FromUInt16(450)
            } } }
        };
        var rejected = await store.UpdateAsync(update, HistoryStoreTests.Context);
        Assert.That(rejected.OperationResults, Is.EqualTo(new[] { UaStatusCodes.BadEncodingLimitsExceeded }));
        update.EventData[0].EventFields![3] = new UaVariant(UaBuiltInType.String, "source");
        update.EventData[0].EventFields![6] = new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("recovered"));
        Assert.That((await store.UpdateAsync(update, HistoryStoreTests.Context)).OperationResults,
            Is.EqualTo(new[] { UaStatusCodes.GoodEntryInserted }));
    }

    /// <summary>已有事件只提交两个变更字段，使持久化测试实际覆盖旧值合并和默认字段补全。</summary>
    private static UpdateEventDetails Update(PerformUpdateType mode, bool exists) => new()
    {
        NodeId = HistoryEventTests.NotifierId,
        PerformInsertReplace = mode,
        Filter = exists && mode == PerformUpdateType.Replace ? new EventFilter { SelectClauses = new[] { HistoryEventTests.Field("EventId"), HistoryEventTests.Field("Message") } } : HistoryEventTests.Filter(),
        EventData = new[] { exists && mode == PerformUpdateType.Replace ? new HistoryEventFieldList { EventFields = new[]
        {
            HistoryEventTests.Id(1), new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("updated"))
        } } : HistoryEventTests.Row(1, 2, 450, "updated") }
    };
}
