using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>外部事件过滤保留修订布局、有限图工作区与源错误边界。</summary>
public sealed class ExternalEventBoundaryTests
{
    /// <summary>测试实例和视图保持独立业务身份。</summary>
    private static readonly UaNodeId Instance = new("external-instance", 1), View = new("external-view", 1);

    /// <summary>修改页与原事件逐项对应，调用方改输出信息不能改变后继页。</summary>
    [Test]
    public async Task ModifiedPagesKeepIndependentMetadata()
    {
        await using var server = new UaServer();
        var changes = new[] { new ModificationInfo { UserName = "one", UpdateType = HistoryUpdateType.Insert,
            ModificationTime = ExternalHistoryProcessingTests.Origin.AddDays(1) }, new ModificationInfo { UserName = "two",
            UpdateType = HistoryUpdateType.Replace, ModificationTime = ExternalHistoryProcessingTests.Origin.AddDays(2) } };
        var source = new ExternalEventSource([Event(1), Event(2)]) { Modifications = changes };
        var request = new ReadEventDetails2
        {
            ReadModified = true,
            StartTime = ExternalHistoryProcessingTests.Origin,
            EndTime = ExternalHistoryProcessingTests.Origin.AddSeconds(10),
            Filter = Filter()
        };
        using var reader = UaHistoryProcessing.OpenEvents(source, request, server.AddressSpace, new UaHistoryOptions { PageSize = 1 });
        var first = await reader.ReadAsync(100);
        Assert.That(first.Events, Has.Length.EqualTo(1));
        Assert.That(first.ModificationInfos![0].UserName, Is.EqualTo("one"));
        first.ModificationInfos[0].UserName = "changed";
        var second = await reader.ReadAsync(100);
        Assert.That(second.ModificationInfos![0].UserName, Is.EqualTo("two"));
        Assert.That(second.ModificationInfos[0].UpdateType, Is.EqualTo(HistoryUpdateType.Replace));
        Assert.That(changes[0].UserName, Is.EqualTo("one"));
        Assert.That(second.HasMore, Is.False);
    }

    /// <summary>大小、空续页、修订布局和时间范围错误都显式失败并关闭已接管源。</summary>
    [TestCase("empty")]
    [TestCase("size")]
    [TestCase("modified")]
    [TestCase("range")]
    [TestCase("type")]
    public async Task InvalidPageCannotEscapeAsAValidEventResult(string kind)
    {
        await using var server = new UaServer();
        var source = new ExternalEventSource([Event(1)])
        {
            TransformPage = page => kind switch
            {
                "empty" => page with { Events = [], HasMore = true },
                "size" => page with { Events = [Event(1), Event(2)] },
                "modified" => page with { ModificationInfos = [new()] },
                "range" => page with { Events = [Event(20)] },
                _ => page with
                {
                    Events = [new UaEvent(UaNodeIds.Int32, UaNodeIds.Server, "source",
                    ExternalHistoryProcessingTests.Origin.AddSeconds(1), new("event"), 500)]
                }
            }
        };
        using var reader = UaHistoryProcessing.OpenEvents(source, Request(), server.AddressSpace, new UaHistoryOptions { PageSize = 1 });
        var error = await Assert.ThrowsAsync<UaException>(async () => await reader.ReadAsync(1));
        Assert.That(error!.StatusCode, Is.EqualTo(kind == "range" ? UaStatusCodes.BadInvalidTimestamp
            : kind == "type" ? UaStatusCodes.BadTypeDefinitionInvalid : UaStatusCodes.BadUnexpectedError));
        Assert.That(source.Disposals, Is.EqualTo(1));
    }

    /// <summary>无匹配页持续读取后返回一个正常终页，后继调用不重复查询数据库。</summary>
    [Test]
    public async Task EmptyFilteredTailDoesNotCreateAContinuation()
    {
        await using var server = new UaServer();
        var filter = Filter();
        filter.WhereClause = new ContentFilter
        {
            Elements = [new ContentFilterElement { FilterOperator = FilterOperator.Equals,
            FilterOperands = [UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromBoolean(false) }),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromBoolean(true) })] }]
        };
        var request = Request();
        request.Filter = filter;
        var source = new ExternalEventSource([Event(1), Event(2), Event(3)], 1);
        using var reader = UaHistoryProcessing.OpenEvents(source, request, server.AddressSpace);
        var page = await reader.ReadAsync(2);
        Assert.That(page.Events, Is.Empty);
        Assert.That(page.HasMore, Is.False);
        Assert.That(source.Reads, Is.EqualTo(3));
        Assert.That((await reader.ReadAsync(2)).HasMore, Is.False);
        Assert.That(source.Reads, Is.EqualTo(3));
    }

    /// <summary>有图过滤在创建时保留增长额度，实际图容量超额时失败释放而非留下无界缓存。</summary>
    [Test]
    public async Task GraphWorkspaceIsReservedAndEnforced()
    {
        await using var server = new UaServer();
        server.AddressSpace.AddNode(new UaNode(View, NodeClass.View, new(1, "ExternalView"), new("ExternalView")));
        server.AddressSpace.AddNode(new UaNode(Instance, NodeClass.Object, new(1, "ExternalInstance"), new("ExternalInstance")));
        for (var index = 0; index < 64; index++)
        {
            var node = new UaNodeId("other-" + index, 1);
            server.AddressSpace.AddNode(new UaNode(node, NodeClass.Object, new(1, "Other" + index), new("other")));
            server.AddressSpace.AddReference(View, UaNodeIds.Organizes, node);
        }
        server.AddressSpace.AddReference(View, UaNodeIds.Organizes, Instance);
        var request = Request();
        request.Filter.WhereClause = new ContentFilter
        {
            Elements = [new() { FilterOperator = FilterOperator.InView,
            FilterOperands = [UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new(UaBuiltInType.NodeId, View) })] }]
        };
        var source = new ExternalEventSource([Event(1, Instance)]) { RetainedBytes = 256 };
        using var reader = UaHistoryProcessing.OpenEvents(source, request, server.AddressSpace,
            new UaHistoryOptions { MaximumRetainedBytesPerSession = 4096 });
        Assert.That(reader.RetainedBytes, Is.EqualTo(4096));
        var error = await Assert.ThrowsAsync<UaException>(async () => await reader.ReadAsync(1));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNoContinuationPoints));
        Assert.That(source.Disposals, Is.EqualTo(1));
        var fresh = new ExternalEventSource([Event(1, Instance)]) { RetainedBytes = 256 };
        using var next = UaHistoryProcessing.OpenEvents(fresh, request, server.AddressSpace);
        Assert.That((await next.ReadAsync(1)).Events, Has.Length.EqualTo(1));
    }

    /// <summary>请求自身页长限制仍约束直接使用组合游标的provider，时间方向跨源页保持一致。</summary>
    [Test]
    public async Task RequestedPageLimitAndCrossPageOrderAreEnforced()
    {
        await using var server = new UaServer();
        var request = Request();
        request.NumValuesPerNode = 1;
        var source = new ExternalEventSource([Event(1), Event(2), Event(3)]);
        using (var reader = UaHistoryProcessing.OpenEvents(source, request, server.AddressSpace))
        {
            var page = await reader.ReadAsync(100);
            Assert.That(page.Events, Has.Length.EqualTo(1));
            Assert.That(page.HasMore, Is.True);
        }
        var invalid = new ExternalEventSource([Event(2), Event(1)], 1);
        using var ordered = UaHistoryProcessing.OpenEvents(invalid, request, server.AddressSpace);
        var error = await Assert.ThrowsAsync<UaException>(async () => await ordered.ReadAsync(1));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidTimestamp));
        Assert.That(invalid.Disposals, Is.EqualTo(1));
    }

    /// <summary>极端源保留值不能通过加减溢出绕过游标准入，拒绝前不读取任何页。</summary>
    [TestCase(-1L)]
    [TestCase(long.MaxValue)]
    public async Task SourceByteBudgetCannotOverflow(long retained)
    {
        await using var server = new UaServer();
        var source = new ExternalEventSource([Event(1)]) { RetainedBytes = retained };
        var error = Assert.Throws<UaException>(() => UaHistoryProcessing.OpenEvents(source, Request(), server.AddressSpace));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNoContinuationPoints));
        Assert.That(source.Reads, Is.Zero);
        Assert.That(source.Disposals, Is.EqualTo(1));
    }

    /// <summary>每个固定字段都进入真实标准模型，事件自身提供不可变载荷。</summary>
    private static EventFilter Filter() => new()
    {
        SelectClauses = [new() { TypeDefinitionId = UaNodeIds.BaseEventType,
        AttributeId = UaAttributeIds.Value, BrowsePath = [new(0, "Severity")] }]
    };
    /// <summary>标准半开时间范围用于检查源页是否遵守已固定请求。</summary>
    private static ReadEventDetails Request() => new()
    {
        Filter = Filter(),
        StartTime = ExternalHistoryProcessingTests.Origin,
        EndTime = ExternalHistoryProcessingTests.Origin.AddSeconds(10)
    };
    /// <summary>事件ID和时间稳定，使图实例身份与来源节点分开验证。</summary>
    private static UaEvent Event(int seconds, UaNodeId instance = default) => new(UaNodeIds.BaseEventType, UaNodeIds.Server,
        "source", ExternalHistoryProcessingTests.Origin.AddSeconds(seconds), new("event"), 500, instanceId: instance,
        eventId: [(byte)seconds]);
}
