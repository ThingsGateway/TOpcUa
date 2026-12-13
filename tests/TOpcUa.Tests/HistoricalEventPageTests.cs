using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>显式原始页模式保留源页边界，并沿用严格输入预算、修改对齐及独占输出合同。</summary>
public sealed class HistoricalEventPageTests
{
    /// <summary>范围测试使用固定UTC端点，不依赖执行时钟。</summary>
    private static readonly DateTime Origin = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>筛空页仍推进一次真实原始页，修改记录只对应留下的事件且输出可独立保留。</summary>
    [Test]
    public async Task PreservedPagesAlignModifiedRecordsAndRespectSmallerRequests()
    {
        await using var server = new UaServer();
        var input = new[] { Event(1, 600), Event(2, 100), Event(3, 700) };
        var changes = Enumerable.Range(1, 3).Select(index => new ModificationInfo
        { UserName = "author-" + index, ModificationTime = Origin.AddDays(index), UpdateType = HistoryUpdateType.Replace }).ToArray();
        var source = new ExternalEventSource(input, 3) { Modifications = changes };
        var request = new ReadEventDetails2 { StartTime = Origin, EndTime = Origin.AddSeconds(4), ReadModified = true, Filter = Filter(true) };
        using var reader = UaHistoryProcessing.OpenEvents(source, request, server.AddressSpace,
            new() { PageSize = 3, PreserveEventSourcePages = true });
        var first = await reader.ReadAsync(1);
        Assert.That(first.Events, Has.Length.EqualTo(1));
        Assert.That(first.ModificationInfos!.Single().UserName, Is.EqualTo("author-1"));
        Assert.That(source.Reads, Is.EqualTo(1));
        ((byte[])first.Events![0].EventFields![0].Value!)[0] = 42;
        first.ModificationInfos![0].UserName = "mutated-output";
        var middle = await reader.ReadAsync(1);
        Assert.That(middle.Events, Is.Empty);
        Assert.That(middle.ModificationInfos, Is.Empty);
        Assert.That(middle.HasMore, Is.True);
        Assert.That(source.Reads, Is.EqualTo(2));
        var last = await reader.ReadAsync(3);
        Assert.That(last.Events, Has.Length.EqualTo(1));
        Assert.That(last.ModificationInfos!.Single().UserName, Is.EqualTo("author-3"));
        Assert.That(last.HasMore, Is.False);
        Assert.That(changes[0].UserName, Is.EqualTo("author-1"));
        Assert.That((byte[])input[0].Read(UaEvent.FieldKey([new(0, "EventId")], UaAttributeIds.Value)).Value!, Is.EqualTo(new byte[] { 1 }));
        Assert.That((await reader.ReadAsync(1)).Events, Is.Empty);
        Assert.That(source.Reads, Is.EqualTo(3));
        reader.Dispose();
        Assert.That(source.Disposals, Is.EqualTo(1));
    }

    /// <summary>原始源页的空非末页、越界长度和修改数量错误不能被显式筛空能力掩盖。</summary>
    [TestCase("empty")]
    [TestCase("size")]
    [TestCase("modified")]
    public async Task PreservedModeRejectsInvalidRawPages(string kind)
    {
        await using var server = new UaServer();
        var source = new ExternalEventSource([Event(1, 100)])
        {
            TransformPage = page => kind switch
            {
                "empty" => page with { Events = [], HasMore = true },
                "size" => page with { Events = [Event(1, 100), Event(2, 100)] },
                _ => page with { ModificationInfos = [new()] }
            }
        };
        using var reader = UaHistoryProcessing.OpenEvents(source, Request(), server.AddressSpace,
            new() { PageSize = 1, PreserveEventSourcePages = true });
        var error = await Assert.ThrowsAsync<UaException>(async () => await reader.ReadAsync(1));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadUnexpectedError));
        Assert.That(source.Disposals, Is.EqualTo(1));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await reader.ReadAsync(1));
    }

    /// <summary>跨调用的累计原始扫描预算不因每次筛空成功返回而重置。</summary>
    [Test]
    public async Task PreservedFilteredPagesCannotResetScanBudget()
    {
        await using var server = new UaServer();
        var source = new ExternalEventSource([Event(1, 100), Event(2, 100), Event(3, 100)], 1);
        using var reader = UaHistoryProcessing.OpenEvents(source, Request(), server.AddressSpace,
            new() { PageSize = 1, PreserveEventSourcePages = true, MaximumProcessedRawValues = 2 });
        for (var index = 0; index < 2; index++)
        {
            var page = await reader.ReadAsync(1);
            Assert.That(page.Events, Is.Empty);
            Assert.That(page.HasMore, Is.True);
        }
        var error = await Assert.ThrowsAsync<UaException>(async () => await reader.ReadAsync(1));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyOperations));
        Assert.That(source.Disposals, Is.EqualTo(1));
    }

    /// <summary>正向两种设置共享左闭右开端点；缺省和等值端点保持原合同，不因开关扩大区间。</summary>
    [TestCase(false, "forward-start", true)]
    [TestCase(false, "forward-end", false)]
    [TestCase(true, "forward-start", true)]
    [TestCase(true, "forward-end", false)]
    [TestCase(false, "equal", true)]
    [TestCase(true, "equal", true)]
    [TestCase(false, "no-start", true)]
    [TestCase(true, "no-start", true)]
    [TestCase(false, "no-end", true)]
    [TestCase(true, "no-end", true)]
    public async Task ChronologicalModeKeepsOtherEndpointContracts(bool chronological, string kind, bool allowed)
    {
        await using var server = new UaServer();
        var request = new ReadEventDetails
        {
            StartTime = Origin.AddSeconds(1),
            EndTime = Origin.AddSeconds(3),
            NumValuesPerNode = 1,
            Filter = Filter(false)
        };
        var second = kind == "forward-start" ? 1 : 3;
        if (kind == "equal") request.StartTime = request.EndTime;
        if (kind == "no-start") request.StartTime = default;
        if (kind == "no-end") request.EndTime = default;
        var source = new ExternalEventSource([Event(second, 600)]);
        using var reader = UaHistoryProcessing.OpenEvents(source, request, server.AddressSpace,
            new() { PreserveEventSourcePages = true, UseChronologicalEventBounds = chronological });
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

    /// <summary>所有选中字段都有标准类型，筛选严重度不依赖自定义事件实现。</summary>
    private static EventFilter Filter(bool where) => new()
    {
        SelectClauses = [new() { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value, BrowsePath = [new(0, "EventId")] }],
        WhereClause = where ? new()
        {
            Elements = [new() { FilterOperator = FilterOperator.GreaterThan,
            FilterOperands = [UaMessageEncoding.EncodeExtension(new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType,
                AttributeId = UaAttributeIds.Value, BrowsePath = [new(0, "Severity")] }),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(500) })] }]
        } : new()
    };

    /// <summary>多页筛选测试固定一个合法有界时间请求。</summary>
    private static ReadEventDetails Request() => new() { StartTime = Origin, EndTime = Origin.AddSeconds(4), Filter = Filter(true) };

    /// <summary>标准事件让最终独占字段与输入所有权可以逐字节核对。</summary>
    private static UaEvent Event(int second, ushort severity) => new(UaNodeIds.BaseEventType, UaNodeIds.Server, "source",
        Origin.AddSeconds(second), new("event"), severity, eventId: [(byte)second]);
}
