using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>编码失败后的授权清理必须形成可恢复的检查点，保留事件身份、顺序和原容量计费。</summary>
public sealed class PublishFailureCheckpointTests
{
    /// <summary>真实服务在同一稳定用户下创建和恢复，恢复后的会话身份单独改变。</summary>
    private static readonly UaNodeId Session = new("publish-checkpoint-session"), RestoredSession = new("publish-checkpoint-restored");
    /// <summary>稳定拥有者允许标准TransferSubscriptions接管持久订阅。</summary>
    private static readonly UaSubscriptionOwner Owner = new(UserTokenType.UserName, "publish-checkpoint-user", true);
    /// <summary>共同选择布局使用标准协议字段，避免恢复前后按不同字段解释结果。</summary>
    private const int EventTypeColumn = 0, EventIdColumn = 1, SourceNameColumn = 2;
    /// <summary>业务事件与故障事件按严重程度隔离，坏UTF-8只进入独立故障项。</summary>
    private const ushort MinimumBusinessSeverity = 100, PoisonSeverity = 1;
    /// <summary>该条件名只存在于拒绝事件正文，保存后的二进制不得继续包含它。</summary>
    private const string RejectedName = "restricted-checkpoint-payload";

    /// <summary>完整及部分消费的刷新在失败后不复活撤权正文，重启前后仍占用原五个刷新槽位。</summary>
    [TestCase(0)]
    [TestCase(2)]
    [TestCase(3)]
    public async Task RejectedRefreshSlotsRestoreWithoutPayloadOrEarlyBudgetRelease(int consumed)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer("urn:publish-checkpoint-refresh", clock);
        var allowed = true;
        var first = Alarm(server, "first-checkpoint-alarm").SetActive(true, severity: 200);
        var rejected = Alarm(server, RejectedName,
            new UaNodeOptions { ContextAccess = (_, _) => allowed ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied })
            .SetActive(true, severity: 300);
        var last = Alarm(server, "last-checkpoint-alarm").SetActive(true, severity: 400);
        var extra = Alarm(server, "extra-checkpoint-alarm").SetActive(true, severity: 700);
        var store = new UaMemoryDurableSubscriptionStore();
        var options = new UaSubscriptionOptions
        {
            MaximumConditionRefreshEvents = 5,
            MaximumFilteredRetainEntries = 3,
            MaximumFilteredRetainEntriesPerItem = 3
        };
        var durable = new UaDurableSubscriptionOptions { Store = store, CheckpointInterval = int.MaxValue };
        var authorization = Authorization(server.AddressSpace, clock, Session);
        uint subscription, spare;
        using (var manager = new UaSubscriptionManager(server.AddressSpace, clock, options, durableOptions: durable))
        {
            await manager.RestoreAsync();
            subscription = Subscribe(manager, authorization, consumed == 0 ? 20u : 1u);
            manager.SetDurable(Session, subscription, 1);
            var target = Monitor(manager, subscription, BusinessItem(11, 8));
            var unused = BusinessItem(12, 8, 900);
            unused.MonitoringMode = MonitoringMode.Sampling;
            spare = Monitor(manager, subscription, unused);
            var poison = Monitor(manager, subscription, PoisonItem());
            manager.ReportEvent(Event(clock, "before-refresh", 500));
            Assert.That(manager.RefreshConditions(Session, subscription, target, new[] { first.Event, rejected.Event, last.Event }), Is.True);
            manager.ReportEvent(Event(clock, "after-refresh", 600));
            for (var index = 0; index < consumed; index++)
                Assert.That(Events(await Publish(manager, clock, Session)), Has.Length.EqualTo(1));
            manager.Modify(new ModifySubscriptionRequest
            {
                RequestHeader = Header(Session),
                SubscriptionId = subscription,
                RequestedPublishingInterval = 20,
                RequestedLifetimeCount = 300,
                RequestedMaxKeepAliveCount = 1,
                MaxNotificationsPerPublish = 20
            });
            Assert.That(manager.ReportEvent(Event(clock, "\ud800", PoisonSeverity)), Is.EqualTo(1));
            allowed = false;
            await Assert.ThrowsAsync<EncoderFallbackException>(async () => await Publish(manager, clock, Session));
            Assert.That(manager.DeleteItems(new DeleteMonitoredItemsRequest
            {
                RequestHeader = Header(Session),
                SubscriptionId = subscription,
                MonitoredItemIds = new[] { poison }
            }).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            allowed = true;
            AssertRefreshBudget(manager, Session, subscription, spare);
            Assert.That(manager.ReportEvent(extra.Event), Is.EqualTo(1), "The rejected condition still consumed its filtered retain slot.");
            await manager.SaveCheckpointAsync();
        }
        var checkpoint = await store.LoadAsync(default);
        Assert.That(checkpoint.Span.IndexOf(Encoding.UTF8.GetBytes(RejectedName)), Is.LessThan(0),
            "The rejected event payload remained reachable through the durable checkpoint.");
        using var restored = new UaSubscriptionManager(server.AddressSpace, clock, options, durableOptions: durable);
        await restored.RestoreAsync();
        Transfer(restored, subscription, Authorization(server.AddressSpace, clock, RestoredSession));
        AssertRefreshBudget(restored, RestoredSession, subscription, spare);
        var values = Events(await Publish(restored, clock, RestoredSession));
        var expectedNames = consumed switch
        {
            0 => new[] { "before-refresh", "ConditionRefresh", "first-checkpoint-alarm", "last-checkpoint-alarm", "ConditionRefresh", "after-refresh", "extra-checkpoint-alarm" },
            2 => new[] { "first-checkpoint-alarm", "last-checkpoint-alarm", "ConditionRefresh", "after-refresh", "extra-checkpoint-alarm" },
            _ => new[] { "last-checkpoint-alarm", "ConditionRefresh", "after-refresh", "extra-checkpoint-alarm" }
        };
        Assert.That(values.Select(static value => (string)value.EventFields![SourceNameColumn].Value!), Is.EqualTo(expectedNames));
        Assert.That(values.Where(static value => (UaNodeId)value.EventFields![EventTypeColumn].Value! == UaNodeIds.OffNormalAlarmType)
            .Select(static value => (byte[])value.EventFields![EventIdColumn].Value!),
            Is.EqualTo((consumed < 3 ? new[] { first.EventId.ToArray(), last.EventId.ToArray(), extra.EventId.ToArray() }
                : new[] { last.EventId.ToArray(), extra.EventId.ToArray() })));
        Assert.That(restored.RefreshConditions(RestoredSession, subscription, spare, Array.Empty<UaEvent>()), Is.True,
            "Completing the retained refresh did not return its reserved slots.");
    }

    /// <summary>前置与尾随溢出保持原身份，相同边界按既有合并规则保留首个标记，恢复后不扩大队列预算。</summary>
    [TestCase("start")]
    [TestCase("end")]
    [TestCase("coincident")]
    public async Task RejectedEventsLeaveRestorableOverflowPositions(string position)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer("urn:publish-checkpoint-overflow", clock);
        var space = server.AddressSpace;
        var allowed = true;
        var restricted = new UaNode(new UaNodeId("checkpoint-restricted-source", 1), NodeClass.Object,
            new UaQualifiedName(1, "Restricted"), default, options: new UaNodeOptions
            { ContextAccess = (_, _) => allowed ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied });
        space.AddNode(restricted);
        var options = new UaSubscriptionOptions();
        var store = new UaMemoryDurableSubscriptionStore();
        var durable = new UaDurableSubscriptionOptions { Store = store, CheckpointInterval = int.MaxValue };
        var authorization = Authorization(space, clock, Session);
        uint subscription;
        byte[][] expectedMarkerIds;
        using (var manager = new UaSubscriptionManager(space, clock, options, durableOptions: durable))
        {
            await manager.RestoreAsync();
            subscription = Subscribe(manager, authorization, position == "coincident" ? 1u : 20u);
            manager.SetDurable(Session, subscription, 1);
            var request = BusinessItem(21, 2);
            request.RequestedParameters.DiscardOldest = position == "start";
            Monitor(manager, subscription, request);
            var poison = Monitor(manager, subscription, PoisonItem());
            if (position == "start") manager.ReportEvent(Event(clock, "overflowed", 200));
            manager.ReportEvent(Event(clock, "first", 300));
            manager.ReportEvent(Event(clock, RejectedName, 400, restricted.NodeId));
            if (position == "coincident")
            {
                manager.ReportEvent(Event(clock, "first-overflowed", 500));
                Assert.That(Events(await Publish(manager, clock, Session)).Single().EventFields![SourceNameColumn].Value, Is.EqualTo("first"));
                manager.ReportEvent(Event(clock, "second-rejected", 600, restricted.NodeId));
                manager.ReportEvent(Event(clock, "second-overflowed", 700));
                manager.Modify(new ModifySubscriptionRequest
                {
                    RequestHeader = Header(Session),
                    SubscriptionId = subscription,
                    RequestedPublishingInterval = 20,
                    RequestedLifetimeCount = 300,
                    RequestedMaxKeepAliveCount = 1,
                    MaxNotificationsPerPublish = 20
                });
            }
            else manager.ReportEvent(Event(clock, "last", 500));
            await manager.SaveCheckpointAsync();
            using (var control = new UaSubscriptionManager(space, clock, options, durableOptions: durable))
            {
                await control.RestoreAsync();
                Transfer(control, subscription, Authorization(space, clock, RestoredSession));
                expectedMarkerIds = Events(await Publish(control, clock, RestoredSession))
                    .Where(static value => (UaNodeId)value.EventFields![EventTypeColumn].Value! == UaNodeIds.EventQueueOverflowEventType)
                    .Select(static value => (byte[])value.EventFields![EventIdColumn].Value!).ToArray();
            }
            Assert.That(expectedMarkerIds, Has.Length.EqualTo(position == "coincident" ? 2 : 1));
            manager.ReportEvent(Event(clock, "\ud800", PoisonSeverity));
            allowed = false;
            await Assert.ThrowsAsync<EncoderFallbackException>(async () => await Publish(manager, clock, Session));
            Assert.That(manager.DeleteItems(new DeleteMonitoredItemsRequest
            {
                RequestHeader = Header(Session),
                SubscriptionId = subscription,
                MonitoredItemIds = new[] { poison }
            }).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            allowed = true;
            await manager.SaveCheckpointAsync();
        }
        var checkpoint = await store.LoadAsync(default);
        Assert.That(checkpoint.Span.IndexOf(Encoding.UTF8.GetBytes(RejectedName)), Is.LessThan(0));
        using var restored = new UaSubscriptionManager(space, clock, options, durableOptions: durable);
        await restored.RestoreAsync();
        Transfer(restored, subscription, Authorization(space, clock, RestoredSession));
        var values = Events(await Publish(restored, clock, RestoredSession));
        Assert.That(values.Where(static value => (UaNodeId)value.EventFields![EventTypeColumn].Value! == UaNodeIds.EventQueueOverflowEventType)
            .Select(static value => (byte[])value.EventFields![EventIdColumn].Value!),
            Is.EqualTo(position == "coincident" ? expectedMarkerIds.Take(1) : expectedMarkerIds));
        Assert.That(values.Select(static value => (string)value.EventFields![SourceNameColumn].Value!),
            Is.EqualTo(position switch
            {
                "start" => new[] { "EventQueue", "last" },
                "end" => new[] { "first", "EventQueue" },
                _ => new[] { "EventQueue" }
            }));
    }

    /// <summary>条件目录创建真实可跟踪实例，动态权限施加到原实例而非测试伪造的事件字段。</summary>
    private static UaCondition Alarm(UaServer server, string name, UaNodeOptions? options = null)
        => server.Conditions.Create(new UaConditionOptions
        { NodeId = new(name, 1), Name = name, SupportsFilteredRetain = true, NodeOptions = options });

    /// <summary>每次认证都绑定真实恢复会话，动态节点权限仍由生产授权上下文执行。</summary>
    private static UaAuthorizationContext Authorization(UaAddressSpace space, HandshakeClock clock, UaNodeId session)
        => new(space, null, new UaAuthenticatedUser(UserTokenType.UserName, Owner.Key!, "urn:publish-checkpoint-client", session),
            MessageSecurityMode.SignAndEncrypt, clock);

    /// <summary>新订阅使用稳定拥有者和短可控周期，持久模式仍走生产前置校验。</summary>
    private static uint Subscribe(UaSubscriptionManager manager, UaAuthorizationContext authorization, uint maximum)
        => manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = Header(Session),
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true,
            MaxNotificationsPerPublish = maximum
        }, Owner, authorization).SubscriptionId;

    /// <summary>正式创建返回的身份参与后续删除和定向刷新，禁止绕过逐项创建错误。</summary>
    private static uint Monitor(UaSubscriptionManager manager, uint subscription, MonitoredItemCreateRequest request)
    {
        var result = manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(Session),
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { request }
        }).Results!.Single();
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return result.MonitoredItemId;
    }

    /// <summary>业务项记录类型、原身份和来源名，严重程度下界隔离单独的编码故障事件。</summary>
    private static MonitoredItemCreateRequest BusinessItem(uint handle, uint queue, ushort minimum = MinimumBusinessSeverity)
        => Item(handle, queue, new EventFilter
        {
            SelectClauses = new[] { Field("EventType"), Field("EventId"), Field("SourceName") },
            WhereClause = Predicate(FilterOperator.GreaterThanOrEqual, minimum)
        });

    /// <summary>故障项只接受低严重程度事件，在完成失败验证后可以正式删除而不影响目标项。</summary>
    private static MonitoredItemCreateRequest PoisonItem() => Item(99, 1, new EventFilter
    { SelectClauses = new[] { Field("SourceName") }, WhereClause = Predicate(FilterOperator.LessThan, MinimumBusinessSeverity) });

    /// <summary>所有监控项复用真实Server事件来源，过滤负责限定各自的业务队列。</summary>
    private static MonitoredItemCreateRequest Item(uint handle, uint queue, EventFilter filter) => new()
    {
        ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
        MonitoringMode = MonitoringMode.Reporting,
        RequestedParameters = new MonitoringParameters
        { ClientHandle = handle, QueueSize = queue, DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(filter) }
    };

    /// <summary>过滤操作数使用协议严重程度字段和已编码的固定数值。</summary>
    private static ContentFilter Predicate(FilterOperator operation, ushort severity) => new()
    {
        Elements = new[] { new ContentFilterElement
        {
            FilterOperator = operation, FilterOperands = new[] { UaMessageEncoding.EncodeExtension(Field("Severity")),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(severity) }) }
        } }
    };

    /// <summary>选择字段按标准限定路径传输，不按C#成员名称推导协议字符串。</summary>
    private static SimpleAttributeOperand Field(string name) => new()
    {
        TypeDefinitionId = UaNodeIds.BaseEventType,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = new[] { new UaQualifiedName(0, name) }
    };

    /// <summary>普通业务和故障均经同一真实事件构造，事件正文由生产对象拥有。</summary>
    private static UaEvent Event(HandshakeClock clock, string name, ushort severity, UaNodeId source = default)
        => new(UaNodeIds.BaseEventType, source.IsNull ? UaNodeIds.Server : source, name, clock.GetUtcNow().UtcDateTime,
            new UaLocalizedText("Checkpoint event"), severity);

    /// <summary>最小二槽刷新在原五槽仍被保留时必须拒绝，空槽不能提前形成可用额度。</summary>
    private static void AssertRefreshBudget(UaSubscriptionManager manager, UaNodeId session, uint subscription, uint spare)
        => Assert.That(Assert.Throws<UaException>(() => manager.RefreshConditions(session, subscription, spare, Array.Empty<UaEvent>()))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadResourceUnavailable));

    /// <summary>恢复目录必须经真实拥有者校验后接管，不通过直接改变会话字段恢复通知。</summary>
    private static void Transfer(UaSubscriptionManager manager, uint subscription, UaAuthorizationContext authorization)
        => Assert.That(manager.Transfer(new TransferSubscriptionsRequest
        { RequestHeader = Header(RestoredSession), SubscriptionIds = new[] { subscription } }, Owner, authorization).Results!.Single().StatusCode,
            Is.EqualTo(UaStatusCodes.Good));

    /// <summary>每次发布推进明确周期并限制等待时间，编码异常由原返回任务或同步入口传播。</summary>
    private static async Task<PublishResponse> Publish(UaSubscriptionManager manager, HandshakeClock clock, UaNodeId session)
    {
        clock.Advance(TimeSpan.FromMilliseconds(20));
        manager.ProcessDueWork();
        return await manager.Publish(new PublishRequest { RequestHeader = Header(session) }, CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>读取真实内层事件正文，空保活不得被当成事件恢复成功。</summary>
    private static EventFieldList[] Events(PublishResponse response)
        => ((EventNotificationList)UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData!.Single())!).Events!;

    /// <summary>请求头逐次创建，避免恢复时修改其他在途请求的会话。</summary>
    private static RequestHeader Header(UaNodeId session) => new() { AuthenticationToken = session };
}
