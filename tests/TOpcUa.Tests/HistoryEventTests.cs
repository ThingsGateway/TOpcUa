using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 通过公开事件provider验证身份、字段合并、条件、排序、修改档案、所有权、预算与真实持久恢复。
/// </summary>
public sealed class HistoryEventTests
{
    /// <summary>
    /// 独立事件归档节点使用业务字符串身份，不占用标准NodeId。
    /// </summary>
    internal static readonly UaNodeId NotifierId = new("HistoryEvents", 1);

    /// <summary>
    /// 两个同Time事件仍由EventId区分，插入错误不妨碍同行合法事件，Replace只修改所选字段并保留其他内容。
    /// </summary>
    [Test]
    public async Task EventIdentityAndPartialReplacementPreserveFieldsAndModificationAuthors()
    {
        using var store = new UaMemoryHistoryStore();
        await using var server = Server(store);
        var original = Row(1, 5, 300, "alpha");
        var inserted = await Update(store, server, PerformUpdateType.Insert, original, Row(2, 5, 700, "beta"));
        Assert.That(inserted.OperationResults, Is.EqualTo(new[] { UaStatusCodes.GoodEntryInserted, UaStatusCodes.GoodEntryInserted }));
        var duplicate = await Update(store, server, PerformUpdateType.Insert, Row(1, 2, 999, "wrong"), Row(3, 8, 900, "gamma"));
        Assert.That(duplicate.OperationResults, Is.EqualTo(new[] { UaStatusCodes.BadEntryExists, UaStatusCodes.GoodEntryInserted }));
        var changed = await store.UpdateEventsAsync(new UpdateEventDetails
        {
            NodeId = NotifierId,
            PerformInsertReplace = PerformUpdateType.Replace,
            Filter = new EventFilter { SelectClauses = new[] { Field("EventId"), Field("Message") } },
            EventData = new[]
            {
                new HistoryEventFieldList { EventFields = new[] { Id(2), new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("corrected")) } },
                new HistoryEventFieldList { EventFields = new[] { Id(99), new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("missing")) } }
            }
        }, HistoryStoreTests.Context, server.AddressSpace);
        Assert.That(changed.OperationResults, Is.EqualTo(new[] { UaStatusCodes.GoodEntryReplaced, UaStatusCodes.BadNoEntryExists }));
        using var reader = await store.OpenEventReaderAsync(NotifierId, Details(), server.AddressSpace);
        var page = await reader.ReadAsync(10);
        Assert.That(page.DataValues, Is.Empty);
        Assert.That(page.HasMore, Is.False);
        Assert.That(page.Events!.Select(Message), Is.EqualTo(new[] { "alpha", "corrected", "gamma" }));
        Assert.That(page.Events!.Select(item => item.EventFields![2].GetUInt16()), Is.EqualTo(new ushort[] { 300, 700, 900 }));
        using var modified = await store.OpenEventReaderAsync(NotifierId, new ReadEventDetails2
        {
            StartTime = HistoryStoreTests.Origin,
            EndTime = HistoryStoreTests.Origin.AddSeconds(20),
            ReadModified = true,
            Filter = Filter()
        }, server.AddressSpace);
        var prior = await modified.ReadAsync(10);
        Assert.That(Message(prior.Events!.Single()), Is.EqualTo("beta"));
        Assert.That(prior.ModificationInfos!.Single().UserName, Is.EqualTo(HistoryStoreTests.Context.UserName));
        Assert.That(prior.ModificationInfos!.Single().ModificationTime, Is.EqualTo(HistoryStoreTests.Context.ModificationTime));
        Assert.That(prior.ModificationInfos!.Single().UpdateType, Is.EqualTo(HistoryUpdateType.Replace));
    }

    /// <summary>
    /// 过滤条件在稳定时间轴上执行，只有下一条真实匹配才保留分页，尾部未匹配事件不能产生空续页。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task FilteredPagingOwnsItsSnapshotAndDoesNotExposeAnUnmatchedTail(bool reverse)
    {
        using var store = new UaMemoryHistoryStore();
        await using var server = Server(store);
        var source = Row(1, 0, 700, "first");
        await Update(store, server, PerformUpdateType.Insert, source, Row(2, 5, 800, "second"), Row(3, 10, 100, "excluded"));
        var details = Details();
        details.Filter.WhereClause = new ContentFilter
        {
            Elements = new[] { new ContentFilterElement
        {
            FilterOperator = FilterOperator.GreaterThanOrEqual, FilterOperands = new[] { UaMessageEncoding.EncodeExtension(Field("Severity")),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(500) }) }
        } }
        };
        if (reverse) (details.StartTime, details.EndTime) = (details.EndTime, HistoryStoreTests.Origin.AddSeconds(-1));
        using var reader = await store.OpenEventReaderAsync(NotifierId, details, server.AddressSpace);
        source.EventFields![0] = Id(99);
        details.Filter.SelectClauses![3].BrowsePath![0] = new UaQualifiedName(0, "SourceName");
        await Update(store, server, PerformUpdateType.Replace, Row(2, 5, 800, "newer"));
        var first = await reader.ReadAsync(1);
        var second = await reader.ReadAsync(1);
        Assert.That(first.HasMore, Is.True);
        Assert.That(second.HasMore, Is.False);
        Assert.That(new[] { Message(first.Events!.Single()), Message(second.Events!.Single()) },
            Is.EqualTo(reverse ? new[] { "second", "first" } : new[] { "first", "second" }));
        ((byte[])first.Events![0].EventFields![0].Value!)[0] = 42;
        using var fresh = await store.OpenEventReaderAsync(NotifierId, Details(), server.AddressSpace);
        Assert.That((byte[])(await fresh.ReadAsync(1)).Events![0].EventFields![0].Value!, Is.EqualTo(new byte[] { 1 }));
    }

    /// <summary>
    /// 排序使用所选字段而非固定Time，同值保留稳定身份顺序；更新Time后新查询重新定位，旧游标保持旧时间。
    /// </summary>
    [Test]
    public async Task SortedHistoryAndTimeReplacementKeepStableIndependentOrders()
    {
        using var store = new UaMemoryHistoryStore();
        await using var server = Server(store);
        await Update(store, server, PerformUpdateType.Insert, Row(1, 1, 900, "a"), Row(2, 2, 700, "b"), Row(3, 3, 900, "c"));
        using var reader = await store.OpenEventReaderAsync(NotifierId, new ReadEventDetailsSorted
        {
            StartTime = HistoryStoreTests.Origin,
            EndTime = HistoryStoreTests.Origin.AddSeconds(10),
            Filter = Filter(),
            SortClause = new[]
            {
                new SortRuleElement { SortOrder = SortOrderType.Descending, EventField = Field("Severity") },
                new SortRuleElement { SortOrder = SortOrderType.Ascending, EventField = Field("Time") }
            }
        }, server.AddressSpace);
        Assert.That((await reader.ReadAsync(10)).Events!.Select(Message), Is.EqualTo(new[] { "a", "c", "b" }));
        await Update(store, server, PerformUpdateType.Replace, Row(1, 9, 900, "moved"));
        using var current = await store.OpenEventReaderAsync(NotifierId, Details(), server.AddressSpace);
        var values = (await current.ReadAsync(10)).Events!;
        Assert.That(values.Select(Message), Is.EqualTo(new[] { "b", "c", "moved" }));
        Assert.That(values.Select(value => value.EventFields![1].GetDateTime()), Is.EqualTo(new[] { 2, 3, 9 }.Select(second => HistoryStoreTests.Origin.AddSeconds(second))));
    }

    /// <summary>
    /// 删除按准确EventId逐项报告，原事件进入修改档案；总容量同时计入数据、事件和旧版本。
    /// </summary>
    [Test]
    public async Task DeleteArchivesTheExactEventWithoutEvictingOtherHistoryAtCapacity()
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions { MaximumValuesPerNode = 2 });
        await using var server = Server(store);
        await Update(store, server, PerformUpdateType.Insert, Row(1, 1, 100, "a"));
        await store.UpdateAsync(new UpdateDataDetails
        {
            NodeId = NotifierId,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = new[] { HistoryStoreTests.Value(0, 123) }
        }, HistoryStoreTests.Context);
        Assert.That((await Update(store, server, PerformUpdateType.Insert, Row(2, 2, 200, "b"))).OperationResults![0], Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        var deleted = await store.UpdateAsync(new DeleteEventDetails { NodeId = NotifierId, EventIds = new byte[][] { new byte[] { 1 }, new byte[] { 1 }, Array.Empty<byte>() } }, HistoryStoreTests.Context);
        Assert.That(deleted.OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadNoEntryExists, UaStatusCodes.BadInvalidArgument }));
        using var current = await store.OpenEventReaderAsync(NotifierId, Details(), server.AddressSpace);
        var empty = await current.ReadAsync(1);
        Assert.That(empty.Events, Is.Empty);
        Assert.That(empty.HasMore, Is.False);
        using var archived = await store.OpenEventReaderAsync(NotifierId, new ReadEventDetails2
        {
            StartTime = HistoryStoreTests.Origin,
            EndTime = HistoryStoreTests.Origin.AddSeconds(20),
            ReadModified = true,
            Filter = Filter()
        }, server.AddressSpace);
        var prior = await archived.ReadAsync(10);
        Assert.That(Message(prior.Events!.Single()), Is.EqualTo("a"));
        Assert.That(prior.ModificationInfos!.Single().UpdateType, Is.EqualTo(HistoryUpdateType.Delete));
        Assert.That((await Update(store, server, PerformUpdateType.Insert, Row(2, 2, 200, "b"))).OperationResults![0], Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        using var raw = await store.OpenReaderAsync(NotifierId, HistoryStoreTests.Range(0, 10));
        Assert.That((await raw.ReadAsync(1)).DataValues.Single().Value!.Value.GetInt32(), Is.EqualTo(123));
    }

    /// <summary>
    /// 坏字段行被拒绝后后继合法事件仍提交；无效批次字段合同不能改变已经归档的事件。
    /// </summary>
    [Test]
    public async Task InvalidRowsAndFiltersLeaveTheArchiveUsableWithoutPartialFieldMutation()
    {
        using var store = new UaMemoryHistoryStore();
        await using var server = Server(store);
        var wrong = Row(1, 1, 100, "bad");
        wrong.EventFields![2] = UaVariant.FromInt32(500);
        var result = await Update(store, server, PerformUpdateType.Insert, wrong, Row(2, 2, 800, "valid"));
        Assert.That(result.OperationResults, Is.EqualTo(new[] { UaStatusCodes.BadTypeMismatch, UaStatusCodes.GoodEntryInserted }));
        var invalid = await store.UpdateEventsAsync(new UpdateEventDetails
        {
            NodeId = NotifierId,
            PerformInsertReplace = PerformUpdateType.Insert,
            Filter = new EventFilter { SelectClauses = new[] { Field("EventId"), Field("Time") } },
            EventData = new[]
            { new HistoryEventFieldList { EventFields = new[] { Id(3), UaVariant.FromDateTime(HistoryStoreTests.Origin) } } }
        }, HistoryStoreTests.Context, server.AddressSpace);
        Assert.That(invalid.StatusCode, Is.EqualTo(UaStatusCodes.BadArgumentsMissing));
        using var reader = await store.OpenEventReaderAsync(NotifierId, Details(), server.AddressSpace);
        Assert.That(Message((await reader.ReadAsync(10)).Events!.Single()), Is.EqualTo("valid"));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await store.OpenEventReaderAsync(NotifierId, Details(), server.AddressSpace, cancelled.Token));
    }

    /// <summary>
    /// 文件重开消费已落盘的规范化完整事件，字段合并、生成EventId、旧版本和删除都必须跨实例恢复。
    /// </summary>
    [Test]
    public async Task JournalRestoresNormalizedMergedAndDeletedEventsWithStableGeneratedIdentities()
    {
        var root = Path.GetDirectoryName(Environment.GetEnvironmentVariable("OPCUA_ARTIFACTS")
            ?? throw new InvalidOperationException("Run history tests with eng/run_dotnet.py."))!;
        var directory = Path.Combine(root, "event-history-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "events.bin");
        var namespaces = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:events" };
        byte[] generated;
        try
        {
            using (var store = new UaFileHistoryStore(path, namespaces))
            {
                await using var server = Server(store);
                var row = Row(1, 1, 900, "generated");
                row.EventFields![0] = default;
                await Update(store, server, PerformUpdateType.Insert, row, Row(2, 2, 500, "deleted"));
                using var reader = await store.OpenEventReaderAsync(NotifierId, Details(), server.AddressSpace);
                generated = (byte[])(await reader.ReadAsync(1)).Events![0].EventFields![0].Value!;
                Assert.That(generated, Has.Length.EqualTo(16));
                await store.UpdateEventsAsync(new UpdateEventDetails
                {
                    NodeId = NotifierId,
                    PerformInsertReplace = PerformUpdateType.Replace,
                    Filter = new EventFilter { SelectClauses = new[] { Field("EventId"), Field("Severity") } },
                    EventData = new[]
                    { new HistoryEventFieldList { EventFields = new[] { new UaVariant(UaBuiltInType.ByteString, generated), UaVariant.FromUInt16(777) } } }
                },
                    HistoryStoreTests.Context, server.AddressSpace);
                await store.UpdateAsync(new DeleteEventDetails { NodeId = NotifierId, EventIds = new[] { new byte[] { 2 } } }, HistoryStoreTests.Context);
            }
            using var reopened = new UaFileHistoryStore(path, namespaces);
            await using var restoredServer = Server(reopened);
            using var restored = await reopened.OpenEventReaderAsync(NotifierId, Details(), restoredServer.AddressSpace);
            var record = (await restored.ReadAsync(10)).Events!.Single();
            Assert.That((byte[])record.EventFields![0].Value!, Is.EqualTo(generated));
            Assert.That(record.EventFields[2].GetUInt16(), Is.EqualTo(777));
            Assert.That(Message(record), Is.EqualTo("generated"));
            using var changes = await reopened.OpenEventReaderAsync(NotifierId, new ReadEventDetails2
            {
                StartTime = HistoryStoreTests.Origin,
                EndTime = HistoryStoreTests.Origin.AddSeconds(20),
                ReadModified = true,
                Filter = Filter()
            }, restoredServer.AddressSpace);
            var prior = await changes.ReadAsync(10);
            Assert.That(prior.Events!.Select(Message), Is.EqualTo(new[] { "generated", "deleted" }));
            Assert.That(prior.ModificationInfos!.Select(change => change.UpdateType), Is.EqualTo(new[] { HistoryUpdateType.Replace, HistoryUpdateType.Delete }));
        }
        finally { Directory.Delete(directory, true); }
    }

    /// <summary>
    /// 事件普通范围排除终点，单时刻和开放锚点仍包含；并列Time事件不因二分定位遗漏身份。
    /// </summary>
    [TestCase("end_excluded", 0, 10, 0)]
    [TestCase("start_count", 5, -1, 1)]
    [TestCase("end_count", -1, 5, 1)]
    [TestCase("singleton", 5, 5, 0)]
    [TestCase("empty_gap", 6, 9, 0)]
    public async Task EventBoundsAndOpenRangesKeepAllOwnedIdentities(string scenario, int start, int end, int requested)
    {
        using var store = new UaMemoryHistoryStore();
        await using var server = Server(store);
        await Update(store, server, PerformUpdateType.Insert, Row(1, 0, 100, "a"), Row(2, 5, 200, "b"), Row(3, 10, 300, "c"), Row(4, 5, 400, "d"));
        var details = Details();
        details.StartTime = start < 0 ? default : HistoryStoreTests.Origin.AddSeconds(start);
        details.EndTime = end < 0 ? default : HistoryStoreTests.Origin.AddSeconds(end);
        details.NumValuesPerNode = (uint)requested;
        using var reader = await store.OpenEventReaderAsync(NotifierId, details, server.AddressSpace);
        var page = await reader.ReadAsync(10);
        var expected = scenario switch
        {
            "end_excluded" => new[] { "a", "b", "d" },
            "start_count" => new[] { "b", "d", "c" },
            "end_count" => new[] { "d", "b", "a" },
            "singleton" => new[] { "b", "d" },
            "empty_gap" => Array.Empty<string>(),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        Assert.That(page.Events, Has.Length.EqualTo(expected.Length), scenario);
        Assert.That(page.HasMore, Is.False);
        Assert.That(page.Events!.Select(Message), Is.EqualTo(expected));
    }

    /// <summary>
    /// 自定义数组部分替换保持未选元素和交付所有权，排序精确保留UInt64相邻最高位，不经Double缩窄。
    /// </summary>
    [Test]
    public async Task QualifiedArrayReplacementAndUInt64SortingPreserveFullFieldContracts()
    {
        using var store = new UaMemoryHistoryStore();
        await using var server = Server(store);
        var type = new UaNodeId("HistoryCustomEvent", 1);
        var payloadId = new UaNodeId("HistoryCustomEvent.Payload", 1);
        var counterId = new UaNodeId("HistoryCustomEvent.Counter", 1);
        server.AddressSpace.AddNode(new UaNode(type, NodeClass.ObjectType, new UaQualifiedName(1, "HistoryCustomEvent"), new UaLocalizedText("HistoryCustomEvent")));
        server.AddressSpace.AddReference(UaNodeIds.BaseEventType, UaNodeIds.HasSubtype, type);
        server.AddressSpace.AddNode(new UaNode(payloadId, NodeClass.Variable, new UaQualifiedName(1, "Payload"), new UaLocalizedText("Payload"),
            UaNodeIds.Int32, valueRank: UaValueRanks.OneDimension, typeDefinition: UaNodeIds.PropertyType));
        server.AddressSpace.AddNode(new UaNode(counterId, NodeClass.Variable, new UaQualifiedName(1, "Counter"), new UaLocalizedText("Counter"),
            UaNodeIds.UInt64, typeDefinition: UaNodeIds.PropertyType));
        server.AddressSpace.AddReference(type, UaNodeIds.HasProperty, payloadId);
        server.AddressSpace.AddReference(type, UaNodeIds.HasProperty, counterId);
        var payload = new SimpleAttributeOperand { TypeDefinitionId = type, BrowsePath = new[] { new UaQualifiedName(1, "Payload") }, AttributeId = UaAttributeIds.Value };
        var counter = new SimpleAttributeOperand { TypeDefinitionId = type, BrowsePath = new[] { new UaQualifiedName(1, "Counter") }, AttributeId = UaAttributeIds.Value };
        var filter = Filter();
        filter.SelectClauses = filter.SelectClauses!.Concat(new[] { payload, counter }).ToArray();
        var a = Row(1, 1, 500, "a");
        var b = Row(2, 2, 500, "b");
        a.EventFields![5] = b.EventFields![5] = new UaVariant(UaBuiltInType.NodeId, type);
        a.EventFields = a.EventFields.Concat(new[] { new UaVariant(UaBuiltInType.Int32, new[] { 1, 2, 3 }, true), UaVariant.FromUInt64(ulong.MaxValue) }).ToArray();
        b.EventFields = b.EventFields!.Concat(new[] { new UaVariant(UaBuiltInType.Int32, new[] { 4, 5, 6 }, true), UaVariant.FromUInt64(ulong.MaxValue - 1) }).ToArray();
        var inserted = await store.UpdateEventsAsync(new UpdateEventDetails
        {
            NodeId = NotifierId,
            PerformInsertReplace = PerformUpdateType.Insert,
            Filter = filter,
            EventData = new[] { a, b }
        }, HistoryStoreTests.Context, server.AddressSpace);
        Assert.That(inserted.OperationResults, Is.EqualTo(new[] { UaStatusCodes.GoodEntryInserted, UaStatusCodes.GoodEntryInserted }));
        var partial = new SimpleAttributeOperand { TypeDefinitionId = type, BrowsePath = payload.BrowsePath, AttributeId = UaAttributeIds.Value, IndexRange = "1" };
        var replaced = await store.UpdateEventsAsync(new UpdateEventDetails
        {
            NodeId = NotifierId,
            PerformInsertReplace = PerformUpdateType.Replace,
            Filter = new EventFilter { SelectClauses = new[] { Field("EventId"), partial } },
            EventData = new[]
            { new HistoryEventFieldList { EventFields = new[] { Id(1), new UaVariant(UaBuiltInType.Int32, new[] { 99 }, true) } } }
        }, HistoryStoreTests.Context, server.AddressSpace);
        Assert.That(replaced.OperationResults![0], Is.EqualTo(UaStatusCodes.GoodEntryReplaced));
        using var sorted = await store.OpenEventReaderAsync(NotifierId, new ReadEventDetailsSorted
        {
            StartTime = HistoryStoreTests.Origin,
            EndTime = HistoryStoreTests.Origin.AddSeconds(10),
            Filter = filter,
            SortClause = new[] { new SortRuleElement { EventField = counter, SortOrder = SortOrderType.Ascending } }
        }, server.AddressSpace);
        var records = (await sorted.ReadAsync(10)).Events!;
        Assert.That(records.Select(Message), Is.EqualTo(new[] { "b", "a" }));
        Assert.That(records[0].EventFields![7].GetUInt64(), Is.EqualTo(ulong.MaxValue - 1));
        Assert.That(records[1].EventFields![7].GetUInt64(), Is.EqualTo(ulong.MaxValue));
        Assert.That((int[])records[1].EventFields![6].Value!, Is.EqualTo(new[] { 1, 99, 3 }));
        ((int[])records[1].EventFields![6].Value!)[0] = -1;
        ((byte[])records[1].EventFields![0].Value!)[0] = byte.MaxValue;
        using var fresh = await store.OpenEventReaderAsync(NotifierId, new ReadEventDetails
        {
            StartTime = HistoryStoreTests.Origin,
            EndTime = HistoryStoreTests.Origin.AddSeconds(10),
            Filter = filter
        }, server.AddressSpace);
        var original = (await fresh.ReadAsync(10)).Events![0];
        Assert.That((int[])original.EventFields![6].Value!, Is.EqualTo(new[] { 1, 99, 3 }));
        Assert.That((byte[])original.EventFields[0].Value!, Is.EqualTo(new byte[] { 1 }));
    }

    /// <summary>
    /// 未选择的紧凑嵌套字段仍由归档快照保留，预算必须覆盖真实 CLR 元素宽度并交付正确基础字段。
    /// </summary>
    [Test]
    public async Task RetainedBudgetIncludesUnselectedCompactArrayPayloads()
    {
        const int elementCount = 1024;
        using var store = new UaMemoryHistoryStore();
        await using var server = Server(store);
        var type = new UaNodeId("HistoryBudgetEvent", 1);
        server.AddressSpace.AddNode(new UaNode(type, NodeClass.ObjectType, new UaQualifiedName(1, "HistoryBudgetEvent"), new UaLocalizedText("HistoryBudgetEvent")));
        server.AddressSpace.AddReference(UaNodeIds.BaseEventType, UaNodeIds.HasSubtype, type);
        var filter = Filter();
        foreach (var name in new[] { "Values", "Variants" })
        {
            var id = new UaNodeId("HistoryBudgetEvent." + name, 1);
            server.AddressSpace.AddNode(new UaNode(id, NodeClass.Variable, new UaQualifiedName(1, name), new UaLocalizedText(name),
                UaNodeIds.BaseDataType, valueRank: UaValueRanks.OneDimension, typeDefinition: UaNodeIds.PropertyType));
            server.AddressSpace.AddReference(type, UaNodeIds.HasProperty, id);
            filter.SelectClauses = filter.SelectClauses!.Append(new SimpleAttributeOperand
            {
                TypeDefinitionId = type,
                BrowsePath = new[] { new UaQualifiedName(1, name) },
                AttributeId = UaAttributeIds.Value
            }).ToArray();
        }
        var row = Row(1, 1, 500, "compact");
        row.EventFields![5] = new UaVariant(UaBuiltInType.NodeId, type);
        row.EventFields = row.EventFields.Concat(new[] { new UaVariant(UaBuiltInType.DataValue, new UaDataValue[elementCount], true),
            new UaVariant(UaBuiltInType.Variant, new UaVariant[elementCount], true) }).ToArray();
        var inserted = await store.UpdateEventsAsync(new UpdateEventDetails
        {
            NodeId = NotifierId,
            PerformInsertReplace = PerformUpdateType.Insert,
            Filter = filter,
            EventData = new[] { row }
        }, HistoryStoreTests.Context, server.AddressSpace);
        Assert.That(inserted.OperationResults, Is.EqualTo(new[] { UaStatusCodes.GoodEntryInserted }));
        using var reader = await store.OpenEventReaderAsync(NotifierId, Details(), server.AddressSpace);
        Assert.That(reader.RetainedBytes, Is.GreaterThanOrEqualTo((long)elementCount *
            (System.Runtime.CompilerServices.Unsafe.SizeOf<UaDataValue>() + System.Runtime.CompilerServices.Unsafe.SizeOf<UaVariant>())));
        var page = await reader.ReadAsync(1);
        Assert.That(page.Events, Has.Length.EqualTo(1));
        Assert.That(page.Events![0].EventFields, Has.Length.EqualTo(Filter().SelectClauses!.Length));
        Assert.That(Message(page.Events[0]), Is.EqualTo("compact"));
        Assert.That(page.HasMore, Is.False);
    }

    /// <summary>
    /// 完整归档的声明和值保持同序，最大字段数和逆序输入仍与生成编码器相同，并拥有独立值快照。
    /// </summary>
    [TestCase(8, false)]
    [TestCase(8, true)]
    [TestCase(256, false)]
    [TestCase(256, true)]
    public void ArchivedFilterMatchesGeneratedEncodingAndOwnsValues(int fieldCount, bool reverse)
    {
        var names = new[] { "EventId", "EventType", "SourceNode", "SourceName", "Time", "ReceiveTime", "Message", "Severity" };
        var time = HistoryStoreTests.Origin.AddSeconds(1);
        var clauses = new SimpleAttributeOperand[fieldCount];
        var values = new UaVariant[fieldCount];
        for (var index = 0; index < names.Length; index++) clauses[index] = Field(names[index]);
        values[0] = Id(7);
        values[1] = new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseEventType);
        values[2] = new UaVariant(UaBuiltInType.NodeId, NotifierId);
        values[3] = new UaVariant(UaBuiltInType.String, "archive");
        values[4] = values[5] = UaVariant.FromDateTime(time);
        values[6] = new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("original", "zh-CN"));
        values[7] = UaVariant.FromUInt16(500);
        for (var index = names.Length; index < fieldCount; index++)
        {
            clauses[index] = new SimpleAttributeOperand
            {
                TypeDefinitionId = UaNodeIds.BaseEventType,
                BrowsePath = new[] { new UaQualifiedName(1, "field-" + index) },
                AttributeId = UaAttributeIds.Value
            };
            values[index] = new UaVariant(UaBuiltInType.Int32, new[] { index, -index }, true);
        }
        if (reverse)
        {
            Array.Reverse(clauses);
            Array.Reverse(values);
        }
        var filter = new EventFilter { SelectClauses = clauses };
        var row = new HistoryEventFieldList { EventFields = values };
        var expected = UaMessageEncoding.EncodeExtension(new UpdateEventDetails
        {
            NodeId = NotifierId,
            PerformInsertReplace = PerformUpdateType.Insert,
            Filter = filter,
            EventData = new[] { row }
        });
        var schema = new UaHistoryEventSchema(filter, PerformUpdateType.Insert);
        var record = new UaHistoryEventRecord(NotifierId, schema, row, new byte[] { 7 }, "07", null, HistoryStoreTests.Context, null);
        var decoded = record.Decode();
        Assert.That(decoded.Filter.SelectClauses!.Select(static clause => UaEvent.FieldKey(clause.BrowsePath!, clause.AttributeId)),
            Is.EqualTo(clauses.Select(static clause => UaEvent.FieldKey(clause.BrowsePath!, clause.AttributeId))));
        Assert.That(decoded.Filter.WhereClause!.Elements, Is.Null);
        Assert.That(record.EncodedBytes, Is.EqualTo(expected.Body!.LongLength + "07".Length * sizeof(char) + 64));
        Assert.That(UaMessageEncoding.EncodeExtension(decoded).Body, Is.EqualTo(expected.Body));
        foreach (var value in values)
            if (value.Value is int[] array) array[0] = int.MinValue;
        values[Array.FindIndex(clauses, static clause => clause.BrowsePath![0].Name == "Message")] = default;
        clauses[0].BrowsePath![0] = new UaQualifiedName(1, "changed");
        Assert.That(UaMessageEncoding.EncodeExtension(record.Decode()).Body, Is.EqualTo(expected.Body));
        var messageKey = UaEvent.FieldKey(new[] { new UaQualifiedName(0, "Message") }, UaAttributeIds.Value);
        Assert.That(((UaLocalizedText)record.ToEvent().Read(messageKey).Value!).Text, Is.EqualTo("original"));
    }

    /// <summary>
    /// 归档值与生成模型遵守同一深度上限，失败后仍可编码新记录且不会覆盖此前的独占正文。
    /// </summary>
    [Test]
    public void ArchivedEncodingRetainsDepthLimitAndRecoversAfterFailure()
    {
        var clauses = new[] { Field("EventType"), Field("Time"), new SimpleAttributeOperand
        {
            TypeDefinitionId = UaNodeIds.BaseEventType,
            BrowsePath = new[] { new UaQualifiedName(1, "diagnostic") }, AttributeId = UaAttributeIds.Value
        } };
        var schema = new UaHistoryEventSchema(new EventFilter { SelectClauses = clauses }, PerformUpdateType.Insert);
        var diagnostic = new UaDiagnosticInfo { AdditionalInfo = "leaf" };
        for (var depth = 1; depth < UaEncodingLimits.Default.MaxDepth - 3; depth++)
            diagnostic = new UaDiagnosticInfo { InnerDiagnosticInfo = diagnostic };
        var row = new HistoryEventFieldList
        {
            EventFields = new[]
        {
            new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseEventType), UaVariant.FromDateTime(HistoryStoreTests.Origin),
            new UaVariant(UaBuiltInType.DiagnosticInfo, diagnostic)
        }
        };
        var record = new UaHistoryEventRecord(NotifierId, schema, row, new byte[] { 1 }, "01", null, HistoryStoreTests.Context, null);
        var original = UaMessageEncoding.EncodeExtension(record.Decode());
        row.EventFields[2] = new UaVariant(UaBuiltInType.DiagnosticInfo, new UaDiagnosticInfo { InnerDiagnosticInfo = diagnostic });
        var generatedError = Assert.Throws<UaException>(() => UaMessageEncoding.EncodeExtension(new UpdateEventDetails
        {
            NodeId = NotifierId,
            PerformInsertReplace = PerformUpdateType.Insert,
            Filter = schema.Filter,
            EventData = new[] { row }
        }));
        var archivedError = Assert.Throws<UaException>(() => new UaHistoryEventRecord(NotifierId, schema, row,
            new byte[] { 1 }, "01", null, HistoryStoreTests.Context, null));
        Assert.That(generatedError!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(archivedError!.StatusCode, Is.EqualTo(generatedError.StatusCode));
        row.EventFields[2] = new UaVariant(UaBuiltInType.DiagnosticInfo, diagnostic);
        var recovered = new UaHistoryEventRecord(NotifierId, schema, row, new byte[] { 1 }, "01", null, HistoryStoreTests.Context, null);
        Assert.That(UaMessageEncoding.EncodeExtension(recovered.Decode()).Body, Is.EqualTo(original.Body));
        Assert.That(UaMessageEncoding.EncodeExtension(record.Decode()).Body, Is.EqualTo(original.Body));
    }

    /// <summary>
    /// 两种交付方式必须产生相同正文和续页边界，覆盖修改档案、排序、反向、过滤、范围字段及空尾。
    /// </summary>
    [Test, Combinatorial]
    public async Task EncodedHistoryMatchesOwnedPages(
        [Values("Current", "Modified", "Sorted")] string mode,
        [Values(false, true)] bool reverse, [Values(false, true)] bool filtered, [Values(1, 2, 10)] int pageSize)
    {
        using var store = new UaMemoryHistoryStore();
        await using var server = Server(store);
        await Update(store, server, PerformUpdateType.Insert, Row(1, 1, 500, "first"), Row(2, 2, 700, "second"),
            Row(3, 3, 600, "third"), Row(4, 4, 800, "fourth"), Row(5, 5, 100, "tail"));
        await Update(store, server, PerformUpdateType.Replace, Row(1, 1, 900, "changed"), Row(3, 3, 400, "revised"));
        ReadEventDetails details = mode switch
        {
            "Modified" => new ReadEventDetails2 { ReadModified = true },
            "Sorted" => new ReadEventDetailsSorted
            {
                SortClause = new[]
            {
                new SortRuleElement { EventField = Field("Severity"), SortOrder = SortOrderType.Descending },
                new SortRuleElement { EventField = Field("Time"), SortOrder = SortOrderType.Ascending }
            }
            },
            _ => new ReadEventDetails()
        };
        details.StartTime = HistoryStoreTests.Origin.AddSeconds(-1);
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(20);
        if (reverse) (details.StartTime, details.EndTime) = (details.EndTime, details.StartTime);
        details.Filter = Filter();
        var range = Field("EventId");
        range.IndexRange = "0:0";
        details.Filter.SelectClauses = details.Filter.SelectClauses!.Append(range).ToArray();
        if (filtered)
            details.Filter.WhereClause = new ContentFilter
            {
                Elements = new[] { new ContentFilterElement
            {
                FilterOperator = FilterOperator.GreaterThanOrEqual, FilterOperands = new[]
                {
                    UaMessageEncoding.EncodeExtension(Field("Severity")),
                    UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(500) })
                }
            } }
            };
        using var owned = await store.OpenEventReaderAsync(NotifierId, details, server.AddressSpace);
        using var streamed = (UaEventHistoryReader)await store.OpenEventReaderAsync(NotifierId, details, server.AddressSpace);
        var pageCount = 0;
        var reachedEnd = false;
        while (true)
        {
            Assert.That(++pageCount, Is.LessThanOrEqualTo(6));
            var page = await owned.ReadAsync(pageSize);
            var expected = EncodeHistoryPage(page);
            var actual = streamed.ReadEncoded(pageSize);
            Assert.That(actual.Count, Is.EqualTo(page.Events!.Length));
            Assert.That(actual.HasMore, Is.EqualTo(page.HasMore));
            Assert.That(actual.Body.EncodingId, Is.EqualTo(expected.EncodingId));
            Assert.That(actual.Body.Encoding, Is.EqualTo(expected.Encoding));
            Assert.That(actual.Body.Body, Is.EqualTo(expected.Body));
            if (reachedEnd)
            {
                Assert.That(actual.Count, Is.Zero);
                Assert.That(actual.HasMore, Is.False);
                break;
            }
            reachedEnd = !page.HasMore;
        }
    }

    /// <summary>
    /// 已取消的编码不能消费首条记录，随后可混合使用独占页和编码页继续同一游标。
    /// </summary>
    [Test]
    public async Task CancelledEncodedPageLeavesTheCursorAtItsOriginalPosition()
    {
        using var store = new UaMemoryHistoryStore();
        await using var server = Server(store);
        await Update(store, server, PerformUpdateType.Insert, Row(1, 1, 500, "first"), Row(2, 2, 700, "second"));
        using var reader = (UaEventHistoryReader)await store.OpenEventReaderAsync(NotifierId, Details(), server.AddressSpace);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => reader.ReadEncoded(1, cancelled.Token));
        var first = await reader.ReadAsync(1);
        Assert.That(Message(first.Events!.Single()), Is.EqualTo("first"));
        Assert.That(first.HasMore, Is.True);
        var second = reader.ReadEncoded(1);
        var decoded = (HistoryEvent)UaMessageEncoding.DecodeExtension(second.Body)!;
        Assert.That(Message(decoded.Events!.Single()), Is.EqualTo("second"));
        Assert.That(second.HasMore, Is.False);
    }

    /// <summary>
    /// 使用普通模型编码作为逐行编码的独立线格式参照，修改信息与事件字段的顺序由协议声明决定。
    /// </summary>
    private static UaExtensionObject EncodeHistoryPage(UaHistoryPage page)
        => UaMessageEncoding.EncodeExtension(page.ModificationInfos == null
            ? new HistoryEvent { Events = page.Events }
            : new HistoryModifiedEvent { Events = page.Events, ModificationInfos = page.ModificationInfos });

    /// <summary>
    /// 排序键乘积和编码正文分别有预算，拒绝查询或提交后仍可消费原始正确事件。
    /// </summary>
    [Test]
    public async Task SortAndEncodedBudgetsRejectBeforeReplacingCommittedEvents()
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions { MaximumEventSortValues = 1, MaximumEncodedBytes = 4096 });
        await using var server = Server(store);
        await Update(store, server, PerformUpdateType.Insert, Row(1, 1, 500, "a"), Row(2, 2, 600, "b"));
        var rejected = await Update(store, server, PerformUpdateType.Replace, Row(1, 1, 500, new string('x', 4096)));
        Assert.That(rejected.OperationResults![0], Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        var error = await Assert.ThrowsAsync<UaException>(async () => await store.OpenEventReaderAsync(NotifierId,
            new ReadEventDetailsSorted
            {
                StartTime = HistoryStoreTests.Origin,
                EndTime = HistoryStoreTests.Origin.AddSeconds(10),
                Filter = Filter(),
                SortClause = new[] { new SortRuleElement { EventField = Field("Severity"), SortOrder = SortOrderType.Ascending } }
            }, server.AddressSpace));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyOperations));
        using var reader = await store.OpenEventReaderAsync(NotifierId, Details(), server.AddressSpace);
        Assert.That((await reader.ReadAsync(10)).Events!.Select(Message), Is.EqualTo(new[] { "a", "b" }));
    }

    /// <summary>
    /// 安装真实可历史读写的通知对象，全部字段声明复用标准BaseEventType。
    /// </summary>
    internal static UaServer Server(IUaHistoryStore store, UaHistoryOptions? options = null)
    {
        var server = new UaServer { HistoryStore = store, HistoryOptions = options ?? new UaHistoryOptions { PageSize = 1 } };
        server.AddressSpace.AddNode(new UaNode(NotifierId, NodeClass.Object, new UaQualifiedName(1, "HistoryEvents"),
            new UaLocalizedText("HistoryEvents"), eventNotifier: EventNotifierType.HistoryRead | EventNotifierType.HistoryWrite));
        return server;
    }

    /// <summary>
    /// 固定六个基础字段的顺序用于独立断言，协议消息与provider使用同一生成合同。
    /// </summary>
    internal static EventFilter Filter() => new() { SelectClauses = new[] { Field("EventId"), Field("Time"), Field("Severity"), Field("Message"), Field("SourceNode"), Field("EventType") } };

    /// <summary>
    /// 标准字段以具名属性和完整限定路径选择，不能依赖字符串形式的NodeId。
    /// </summary>
    internal static SimpleAttributeOperand Field(string name) => new()
    {
        TypeDefinitionId = UaNodeIds.BaseEventType,
        BrowsePath = new[] { new UaQualifiedName(0, name) },
        AttributeId = UaAttributeIds.Value
    };

    /// <summary>
    /// 时间、身份和字段值分别指定，测试包含同时间不同身份和Time移动的实际归档行为。
    /// </summary>
    internal static HistoryEventFieldList Row(byte id, int second, ushort severity, string message) => new()
    {
        EventFields = new[]
    {
        Id(id), UaVariant.FromDateTime(HistoryStoreTests.Origin.AddSeconds(second)), UaVariant.FromUInt16(severity),
        new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText(message)), new UaVariant(UaBuiltInType.NodeId, NotifierId),
        new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseEventType)
    }
    };

    /// <summary>
    /// 测试EventId是业务字节身份，不属于标准协议数字常量。
    /// </summary>
    internal static UaVariant Id(byte id) => new(UaBuiltInType.ByteString, new byte[] { id });

    /// <summary>
    /// 每次查询捕获新的过滤DTO，活动游标不受请求对象后继修改影响。
    /// </summary>
    internal static ReadEventDetails Details() => new()
    {
        StartTime = HistoryStoreTests.Origin,
        EndTime = HistoryStoreTests.Origin.AddSeconds(20),
        Filter = Filter()
    };

    /// <summary>
    /// 更新通过有模型验证的公开入口，结果按输入行对应，不能绕过实际事件类型与字段检查。
    /// </summary>
    internal static ValueTask<HistoryUpdateResult> Update(IUaEventHistoryStore store, UaServer server, PerformUpdateType mode, params HistoryEventFieldList[] rows)
        => store.UpdateEventsAsync(new UpdateEventDetails { NodeId = NotifierId, PerformInsertReplace = mode, Filter = Filter(), EventData = rows },
            HistoryStoreTests.Context, server.AddressSpace);

    /// <summary>
    /// 输出用标准LocalizedText内容断言，数组索引对应显式Filter合同。
    /// </summary>
    internal static string? Message(HistoryEventFieldList value) => ((UaLocalizedText)value.EventFields![3].Value!).Text;
}
