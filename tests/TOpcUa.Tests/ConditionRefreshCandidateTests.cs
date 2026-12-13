using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>刷新只为选中来源暂存候选，保留每个目标的事件顺序、标记、过滤与失败边界。</summary>
[NonParallelizable]
public sealed class ConditionRefreshCandidateTests
{
    /// <summary>本夹具的独立逻辑会话用于通过真实订阅与发布入口消费事件。</summary>
    private static readonly UaNodeId Session = new("refresh-candidate-session");

    /// <summary>同来源多个目标分别过滤，菱形和环不重复同一事件，未选中来源不影响返回顺序。</summary>
    [Test]
    public async Task SparseTargetsPreserveIndependentFiltersAndEventOrder()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer("urn:refresh-candidate-tests", clock);
        var leaf = AddSource(server.AddressSpace, "leaf");
        var selected = AddSource(server.AddressSpace, "selected");
        var branch = AddSource(server.AddressSpace, "branch");
        server.AddressSpace.AddReference(selected, UaNodeIds.HasEventSource, leaf);
        server.AddressSpace.AddReference(selected, UaNodeIds.HasEventSource, branch);
        server.AddressSpace.AddReference(branch, UaNodeIds.HasEventSource, leaf);
        server.AddressSpace.AddReference(leaf, UaNodeIds.HasEventSource, selected);
        for (var index = 0; index < 32; index++)
            server.AddressSpace.AddReference(AddSource(server.AddressSpace, "other" + index), UaNodeIds.HasEventSource, leaf);
        var low = server.Conditions.Create(new UaConditionOptions { NodeId = new("low", 1), Name = "low", SourceNode = leaf })
            .SetActive(true, severity: 100);
        var high = server.Conditions.Create(new UaConditionOptions { NodeId = new("high", 1), Name = "high", SourceNode = leaf })
            .SetActive(true, severity: 700);
        var manager = server.Subscriptions;
        var subscription = Subscribe(manager);
        AddItems(manager, subscription, selected, Filter(1), Filter(500));
        Assert.That(manager.RefreshConditions(Session, subscription, null, new[] { high.Event, low.Event }), Is.True);
        var fields = await Publish(manager, clock);
        var first = fields.Where(static item => item.ClientHandle == 1).ToArray();
        var second = fields.Where(static item => item.ClientHandle == 2).ToArray();
        AssertSequence(first, high.EventId, low.EventId);
        AssertSequence(second, high.EventId);
    }

    /// <summary>没有已启用目标仍验证保留事件来源，不能用空目标快路径吞掉旧错误。</summary>
    [Test]
    public async Task EmptyTargetsStillValidateRetainedSources()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer("urn:refresh-empty-tests", clock);
        var manager = server.Subscriptions;
        var subscription = Subscribe(manager);
        var invalid = new UaEvent(UaNodeIds.BaseEventType, new UaNodeId("missing", 1), "Missing",
            clock.GetUtcNow().UtcDateTime, default, 100);
        var error = Assert.Throws<UaException>(() => manager.RefreshConditions(Session, subscription, null, new[] { invalid }));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(manager.RefreshConditions(Session, subscription, null, Array.Empty<UaEvent>()), Is.True);
    }

    /// <summary>取消或过期捕获不能占用刷新槽位；后继合法刷新仍完整交付并可再次运行。</summary>
    [Test]
    public async Task CancelledAndStalePreparationLeaveTargetsReusable()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer("urn:refresh-cancel-tests", clock);
        var source = AddSource(server.AddressSpace, "cancel-source");
        var state = server.Conditions.Create(new UaConditionOptions
        { NodeId = new("cancel-condition", 1), Name = "cancel-condition", SourceNode = source }).SetActive(true);
        var manager = server.Subscriptions;
        var subscription = Subscribe(manager);
        AddItems(manager, subscription, source, Filter(1));
        var retained = new[] { state.Event };
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => manager.RefreshConditions(Session, subscription, null, retained,
            cancellationToken: cancellation.Token));
        Assert.That(manager.RefreshConditions(Session, subscription, null, retained, server.Conditions,
            server.Conditions.RetainedRevision - 1), Is.False);
        Assert.That(manager.RefreshConditions(Session, subscription, null, retained), Is.True);
        AssertSequence(await Publish(manager, clock), state.EventId);
        Assert.That(manager.RefreshConditions(Session, subscription, null, retained), Is.True);
        AssertSequence(await Publish(manager, clock), state.EventId);
    }

    /// <summary>固定单目标时大量旁支来源不能复制全部候选引用，预算只覆盖刷新准备而不混入发布编码。</summary>
    [Test]
    public async Task SparseRefreshAvoidsMaterializingUnselectedSources()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer("urn:refresh-budget-tests", clock);
        var leaf = AddSource(server.AddressSpace, "leaf");
        var selected = AddSource(server.AddressSpace, "selected");
        server.AddressSpace.AddReference(selected, UaNodeIds.HasEventSource, leaf);
        for (var index = 0; index < 63; index++)
            server.AddressSpace.AddReference(AddSource(server.AddressSpace, "other" + index), UaNodeIds.HasEventSource, leaf);
        var retained = new UaEvent[256];
        for (var index = 0; index < retained.Length; index++)
            retained[index] = new UaEvent(UaNodeIds.OffNormalAlarmType, leaf, "Budget", clock.GetUtcNow().UtcDateTime, default, 500);
        var manager = server.Subscriptions;
        var subscription = Subscribe(manager);
        AddItems(manager, subscription, selected, Filter(1));
        for (var index = 0; index < 4; index++)
        {
            Assert.That(manager.RefreshConditions(Session, subscription, null, retained), Is.True);
            Assert.That(await Publish(manager, clock), Has.Length.EqualTo(retained.Length + 2));
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        var committed = manager.RefreshConditions(Session, subscription, null, retained);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(committed, Is.True);
        Assert.That(allocated, Is.LessThanOrEqualTo(128 * 1024));
        Assert.That(await Publish(manager, clock), Has.Length.EqualTo(retained.Length + 2));
    }

    /// <summary>实际业务来源可作为事件通知对象，附属拓扑由地址空间统一维护。</summary>
    private static UaNodeId AddSource(UaAddressSpace space, string name)
    {
        var id = new UaNodeId(name, 1);
        space.AddNode(new UaNode(id, NodeClass.Object, new UaQualifiedName(1, name), default,
            eventNotifier: EventNotifierType.SubscribeToEvents));
        return id;
    }

    /// <summary>订阅使用可控20毫秒周期，关闭真实时间等待对结果的影响。</summary>
    private static uint Subscribe(UaSubscriptionManager manager) => manager.Create(new CreateSubscriptionRequest
    {
        RequestHeader = new RequestHeader { AuthenticationToken = Session },
        RequestedPublishingInterval = 20,
        RequestedLifetimeCount = 300,
        RequestedMaxKeepAliveCount = 10,
        PublishingEnabled = true
    }).SubscriptionId;

    /// <summary>同一来源的目标保持请求顺序，句柄区分每个独立过滤计划。</summary>
    private static void AddItems(UaSubscriptionManager manager, uint subscription, UaNodeId source, params EventFilter[] filters)
    {
        var requests = new MonitoredItemCreateRequest[filters.Length];
        for (var index = 0; index < requests.Length; index++)
            requests[index] = new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = source, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = (uint)index + 1,
                    QueueSize = 1,
                    Filter = UaMessageEncoding.EncodeExtension(filters[index])
                }
            };
        var results = manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = new RequestHeader { AuthenticationToken = Session },
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = requests
        }).Results!;
        Assert.That(results.Select(static result => result.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>阈值过滤作用于保留事件，刷新标记仍通过原有特殊分支交付。</summary>
    private static EventFilter Filter(ushort minimum) => new()
    {
        SelectClauses = new[] { Field("EventType"), Field("EventId") },
        WhereClause = new ContentFilter
        {
            Elements = new[] { new ContentFilterElement
        {
            FilterOperator = FilterOperator.GreaterThanOrEqual,
            FilterOperands = new[] { UaMessageEncoding.EncodeExtension(Field("Severity")),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(minimum) }) }
        } }
        }
    };

    /// <summary>标准协议字段使用规范名称，不按业务成员名推导外部路径。</summary>
    private static SimpleAttributeOperand Field(string name) => new()
    {
        TypeDefinitionId = UaNodeIds.BaseEventType,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = new[] { new UaQualifiedName(0, name) }
    };

    /// <summary>通过正常发布入口取得完整刷新正文，保持定向断言可观察最终消费结果。</summary>
    private static async Task<EventFieldList[]> Publish(UaSubscriptionManager manager, HandshakeClock clock)
    {
        clock.Advance(TimeSpan.FromMilliseconds(20));
        var response = await manager.Publish(new PublishRequest
        { RequestHeader = new RequestHeader { AuthenticationToken = Session } }, CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        return ((EventNotificationList)UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData!.Single())!).Events!;
    }

    /// <summary>首尾标记、事件身份及顺序都按目标分别断言，避免仅总数正确掩盖路由错误。</summary>
    private static void AssertSequence(EventFieldList[] values, params ReadOnlyMemory<byte>[] expected)
    {
        Assert.That(values, Has.Length.EqualTo(expected.Length + 2));
        Assert.That(values[0].EventFields![0].Value, Is.EqualTo(UaNodeIds.RefreshStartEventType));
        Assert.That(values[^1].EventFields![0].Value, Is.EqualTo(UaNodeIds.RefreshEndEventType));
        for (var index = 0; index < expected.Length; index++)
            Assert.That(values[index + 1].EventFields![1].Value, Is.EqualTo(expected[index].ToArray()));
    }
}
