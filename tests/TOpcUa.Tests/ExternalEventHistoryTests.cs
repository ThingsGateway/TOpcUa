using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>外部事件流使用SDK同一过滤和选择实现，覆盖多页筛空、条件字段和资源退场。</summary>
public sealed class ExternalEventHistoryTests
{
    /// <summary>固定业务事件源不复用标准命名空间身份。</summary>
    private static readonly UaNodeId Source = new("external-history-events", 1), Condition = new("external-condition", 1);

    /// <summary>六个事件跨三页，筛空中间页和尾页仍能保持内置源相同输出及续点终止。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task MultiPageSelectionMatchesInternalHistory(bool reverse)
    {
        await using var server = Server();
        using var store = new UaMemoryHistoryStore();
        var values = new[] { Event(1, 1, 600), Event(2, 1, 700), Event(3, 2, 100), Event(4, 3, 100), Event(5, 4, 800), Event(6, 5, 100) };
        var rows = values.Select(static value => new HistoryEventFieldList { EventFields = Projection(value) }).ToArray();
        var inserted = await store.UpdateEventsAsync(new UpdateEventDetails
        {
            NodeId = Source,
            PerformInsertReplace = PerformUpdateType.Insert,
            Filter = Fields(),
            EventData = rows
        }, new("external-event-test", ExternalHistoryProcessingTests.Origin.AddDays(1)), server.AddressSpace);
        Assert.That(inserted.OperationResults, Is.All.EqualTo(UaStatusCodes.GoodEntryInserted));
        var details = Details(reverse);
        var input = reverse ? values.Reverse().ToArray() : values;
        var source = new ExternalEventSource(input);
        using var actual = UaHistoryProcessing.OpenEvents(source, details, server.AddressSpace, new UaHistoryOptions { PageSize = 2 });
        using var expected = await store.OpenEventReaderAsync(Source, Details(reverse), server.AddressSpace);
        details.Filter.SelectClauses![0].BrowsePath![0] = new(0, "Message");
        var collected = await ReadAll(actual);
        var reference = await ReadAll(expected);
        Assert.That(collected, Has.Length.EqualTo(3));
        Assert.That(source.Reads, Is.EqualTo(3));
        for (var row = 0; row < collected.Length; row++)
            for (var field = 0; field < collected[row].EventFields!.Length; field++)
                Assert.That(UaValueOperations.ContentEquals(collected[row].EventFields![field], reference[row].EventFields![field]),
                    Is.True, "Event/field " + row + "/" + field);
        actual.Dispose();
        Assert.That(source.Disposals, Is.EqualTo(1));
    }

    /// <summary>条件实例NodeId和嵌套状态字段使用SDK编译路径，未知选择在原位置保留空值。</summary>
    [Test]
    public async Task ConditionIdentityNestedStateAndUnknownFieldUseSdkSelection()
    {
        await using var server = Server();
        var condition = new UaEvent(UaNodeIds.AlarmConditionType, Source, "external", ExternalHistoryProcessingTests.Origin,
            new("condition"), 600, [new UaEventField([new(0, "ActiveState"), new(0, "Id")], UaVariant.FromBoolean(true))], Condition);
        var detail = new ReadEventDetails
        {
            StartTime = ExternalHistoryProcessingTests.Origin.AddSeconds(-1),
            EndTime = ExternalHistoryProcessingTests.Origin.AddSeconds(1),
            Filter = new EventFilter
            {
                SelectClauses = [new() { TypeDefinitionId = UaNodeIds.ConditionType, AttributeId = UaAttributeIds.NodeId },
                    new() { TypeDefinitionId = UaNodeIds.AlarmConditionType, AttributeId = UaAttributeIds.Value, BrowsePath = [new(0, "ActiveState"), new(0, "Id")] },
                    Field("Severity"), Field("UnknownField")]
            }
        };
        var source = new ExternalEventSource([condition]);
        using var reader = UaHistoryProcessing.OpenEvents(source, detail, server.AddressSpace);
        var page = await reader.ReadAsync(1);
        Assert.That(page.HasMore, Is.False);
        var fields = page.Events!.Single().EventFields!;
        Assert.That(fields[0].Value, Is.EqualTo(Condition));
        Assert.That(fields[1].GetBoolean(), Is.True);
        Assert.That(fields[2].GetUInt16(), Is.EqualTo(600));
        Assert.That(fields[3].Type, Is.EqualTo(UaBuiltInType.Null));
        Assert.That(new UaEventFilterPlan(detail.Filter, server.AddressSpace).Select(condition), Is.EqualTo(fields));
    }

    /// <summary>非法过滤器和不支持排序在读页前拒绝，并释放所有权已经转移的源。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task InvalidFilterAndUnsupportedSortCloseSource(bool sorting)
    {
        await using var server = Server();
        var source = new ExternalEventSource([Event(1, 1, 600)]);
        ReadEventDetails details = sorting ? new ReadEventDetailsSorted
        {
            StartTime = ExternalHistoryProcessingTests.Origin,
            EndTime = ExternalHistoryProcessingTests.Origin.AddSeconds(10),
            Filter = Fields(),
            SortClause = [new() { EventField = Field("Severity"), SortOrder = SortOrderType.Descending }]
        } : Details(false);
        if (!sorting) details.Filter.WhereClause = new ContentFilter
        {
            Elements = [new() { FilterOperator = FilterOperator.GreaterThan, FilterOperands = [] }]
        };
        var error = Assert.Throws<UaException>(() => UaHistoryProcessing.OpenEvents(source, details, server.AddressSpace));
        Assert.That(error!.StatusCode, Is.EqualTo(sorting ? UaStatusCodes.BadHistoryOperationUnsupported : UaStatusCodes.BadEventFilterInvalid));
        Assert.That(source.Disposals, Is.EqualTo(1));
        Assert.That(source.Reads, Is.Zero);
    }

    /// <summary>筛选全部为空仍受原始扫描预算约束，不允许无限空页消耗CPU。</summary>
    [Test]
    public async Task FilteredOutRecordsStillCountAgainstScanBudget()
    {
        await using var server = Server();
        var source = new ExternalEventSource([Event(1, 1, 100), Event(2, 2, 100), Event(3, 3, 100), Event(4, 4, 100)]);
        using var reader = UaHistoryProcessing.OpenEvents(source, Details(false), server.AddressSpace,
            new UaHistoryOptions { MaximumProcessedRawValues = 2, PageSize = 2 });
        var error = await Assert.ThrowsAsync<UaException>(async () => await reader.ReadAsync(1));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyOperations));
        Assert.That(source.Disposals, Is.EqualTo(1));
    }

    /// <summary>第二页异步取消和源异常不会交付部分筛选页，资源退场后拒绝继续使用。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CancellationAndSourceFailureCloseReader(bool cancel)
    {
        await using var server = Server();
        using var cancellation = new CancellationTokenSource();
        var source = new ExternalEventSource([Event(1, 1, 600), Event(2, 2, 100), Event(3, 3, 700)])
        {
            CancelOnSecondRead = cancel ? cancellation : null,
            Failure = cancel ? null : new InvalidOperationException("external source failure")
        };
        using var reader = UaHistoryProcessing.OpenEvents(source, Details(false), server.AddressSpace, new UaHistoryOptions { PageSize = 2 });
        if (cancel) await Assert.ThrowsAsync<OperationCanceledException>(async () => await reader.ReadAsync(2, cancellation.Token));
        else await Assert.ThrowsAsync<InvalidOperationException>(async () => await reader.ReadAsync(2));
        Assert.That(source.Disposals, Is.EqualTo(1));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await reader.ReadAsync(1));
    }

    /// <summary>保留页模式按原始扫描进度返回筛空中间页，不窥探或合并后继记录。</summary>
    [Test]
    public async Task PreservedSourcePagesKeepFilteredMiddlePageAndContinuation()
    {
        await using var server = Server();
        var source = new ExternalEventSource([Event(1, 1, 600), Event(2, 2, 100), Event(3, 3, 700)], 1);
        using var reader = UaHistoryProcessing.OpenEvents(source, Details(false), server.AddressSpace,
            new UaHistoryOptions { PageSize = 1, PreserveEventSourcePages = true });
        var first = await reader.ReadAsync(1);
        Assert.That(first.Events!.Single().EventFields![2].GetUInt16(), Is.EqualTo(600));
        Assert.That(first.HasMore, Is.True);
        Assert.That(source.Reads, Is.EqualTo(1));
        var middle = await reader.ReadAsync(1);
        Assert.That(middle.Events, Is.Empty);
        Assert.That(middle.HasMore, Is.True);
        Assert.That(source.Reads, Is.EqualTo(2));
        var last = await reader.ReadAsync(1);
        Assert.That(last.Events!.Single().EventFields![2].GetUInt16(), Is.EqualTo(700));
        Assert.That(last.HasMore, Is.False);
        Assert.That(source.Reads, Is.EqualTo(3));
    }

    /// <summary>反向外部来源可显式保留按时间升序的半开边界；两种合同都拒绝各自排除的端点。</summary>
    [TestCase(false, 0, false)]
    [TestCase(false, 3, true)]
    [TestCase(true, 0, true)]
    [TestCase(true, 3, false)]
    public async Task ChronologicalBoundsAreExplicitAndValidated(bool chronological, int second, bool allowed)
    {
        await using var server = Server();
        var source = new ExternalEventSource([Event(1, second, 600)]);
        var details = Details(true);
        details.StartTime = ExternalHistoryProcessingTests.Origin.AddSeconds(3);
        using var reader = UaHistoryProcessing.OpenEvents(source, details, server.AddressSpace,
            new UaHistoryOptions { UseChronologicalEventBounds = chronological });
        if (allowed)
        {
            var page = await reader.ReadAsync(1);
            Assert.That(page.Events, Has.Length.EqualTo(1));
            Assert.That(page.HasMore, Is.False);
        }
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await reader.ReadAsync(1));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidTimestamp));
            Assert.That(source.Disposals, Is.EqualTo(1));
        }
    }

    /// <summary>真实SDK地址空间包含来源和条件实例，过滤器可以解析标准类型及字段。</summary>
    private static UaServer Server()
    {
        var server = new UaServer();
        server.AddressSpace.AddNode(new UaNode(Source, NodeClass.Object, new(1, "ExternalEvents"), new("ExternalEvents")));
        server.AddressSpace.AddNode(new UaNode(Condition, NodeClass.Object, new(1, "Condition"), new("Condition")));
        return server;
    }
    /// <summary>固定事件标识和UTC时标用于同时间稳定顺序及完整字段比较。</summary>
    private static UaEvent Event(byte id, int second, ushort severity) => new(UaNodeIds.BaseEventType, Source, "external",
        ExternalHistoryProcessingTests.Origin.AddSeconds(second), new("event-" + id), severity, eventId: new byte[] { id });
    /// <summary>输入存储与输出查询使用相同真实声明字段，值投影由SDK完成。</summary>
    private static EventFilter Fields() => new() { SelectClauses = [Field("EventId"), Field("Time"), Field("Severity"), Field("Message"), Field("SourceNode"), Field("EventType")] };
    /// <summary>标准BaseEvent字段保持限定命名空间和Value属性。</summary>
    private static SimpleAttributeOperand Field(string name) => new()
    {
        TypeDefinitionId = UaNodeIds.BaseEventType,
        BrowsePath = [new(0, name)],
        AttributeId = UaAttributeIds.Value
    };
    /// <summary>测试写入前读取同一不可变事件，独立存储再编码捕获它的完整值。</summary>
    private static UaVariant[] Projection(UaEvent value)
    {
        return Fields().SelectClauses!.Select(clause => UaValueOperations.Clone(value.Read(UaEvent.FieldKey(clause.BrowsePath!, clause.AttributeId)))).ToArray();
    }
    /// <summary>筛选严重度至少500，反向请求只影响源顺序。</summary>
    private static ReadEventDetails Details(bool reverse)
    {
        var filter = Fields();
        filter.WhereClause = new ContentFilter
        {
            Elements = [new() { FilterOperator = FilterOperator.GreaterThanOrEqual,
            FilterOperands = [UaMessageEncoding.EncodeExtension(Field("Severity")),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(500) })] }]
        };
        return new()
        {
            StartTime = ExternalHistoryProcessingTests.Origin.AddSeconds(reverse ? 10 : 0),
            EndTime = ExternalHistoryProcessingTests.Origin.AddSeconds(reverse ? 0 : 10),
            Filter = filter
        };
    }
    /// <summary>完整事件流在有限次数内结束，每页都保留事件专用布局。</summary>
    private static async Task<HistoryEventFieldList[]> ReadAll(IUaHistoryReader reader)
    {
        var events = new List<HistoryEventFieldList>();
        for (var index = 0; index < 100; index++)
        {
            var page = await reader.ReadAsync(2);
            Assert.That(page.DataValues, Is.Empty);
            events.AddRange(page.Events!);
            if (!page.HasMore) return events.ToArray();
            Assert.That(page.Events, Is.Not.Empty);
        }
        throw new InvalidOperationException("The test event reader did not terminate.");
    }
}
