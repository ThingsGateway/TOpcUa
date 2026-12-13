using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 在可推进时钟上验证事件来源、队列、过滤修改及生命周期，实际生成通知正文再检查业务字段。
/// </summary>
public sealed class EventSubscriptionTests
{
    /// <summary>
    /// 每个用例的会话身份和事件源均与标准节点编号分开。
    /// </summary>
    private static readonly UaNodeId Session = new("event-session"), Origin = new("event-origin", 1);
    /// <summary>
    /// 本用例独占的地址空间与来源引用。
    /// </summary>
    private UaAddressSpace _space = null!;
    /// <summary>
    /// 所有采样、发布和事件时间使用同一可控时钟。
    /// </summary>
    private HandshakeClock _clock = null!;
    /// <summary>
    /// 管理器拥有唯一调度器，结束时必须释放。
    /// </summary>
    private UaSubscriptionManager _manager = null!;
    /// <summary>
    /// 测试只操作当前会话下的这一订阅。
    /// </summary>
    private uint _subscription;

    /// <summary>
    /// 事件来源可以不开放订阅，由上级 notifier 或 Server 汇聚订阅。
    /// </summary>
    [SetUp]
    public void CreateState()
    {
        _space = new UaAddressSpace("urn:event-subscription-tests");
        _space.AddNode(new UaNode(Origin, NodeClass.Object, new UaQualifiedName(1, "Origin"), new UaLocalizedText("Origin")));
        _clock = new HandshakeClock();
        _manager = new UaSubscriptionManager(_space, _clock, new UaSubscriptionOptions());
        _subscription = _manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = Header(),
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }).SubscriptionId;
    }

    /// <summary>
    /// 停止本测试的采样器和在途发布，不能留下跨用例事件引用。
    /// </summary>
    [TearDown]
    public void ReleaseState() => _manager.Dispose();

    /// <summary>模型事件在真实监听存在时只创建一次，删掉最后一个监听后停止构造，发布内容仍走原队列。</summary>
    [Test]
    public async Task DeferredEventCreationTracksLiveListenersAndPreservesPublishedFields()
    {
        var created = 0;
        Func<UaEvent> create = () => { created++; return Event(700); };
        Assert.That(_manager.ReportEvent(create, static factory => factory()), Is.Zero);
        Assert.That(created, Is.Zero);
        var listener = Create(UaNodeIds.Server, 17);
        Assert.That(_manager.ReportEvent(create, static factory => factory()), Is.EqualTo(1));
        Assert.That(created, Is.EqualTo(1));
        var published = Events(await Publish()).Single();
        Assert.That(published.ClientHandle, Is.EqualTo(17));
        Assert.That(published.EventFields![1].GetUInt16(), Is.EqualTo(700));
        var removed = _manager.DeleteItems(new DeleteMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            MonitoredItemIds = new[] { listener.MonitoredItemId }
        });
        Assert.That(removed.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(_manager.ReportEvent(create, static factory => factory()), Is.Zero);
        Assert.That(created, Is.EqualTo(1));
    }

    /// <summary>
    /// 菱形和循环引用不会重复投递，隔离来源不接收事件，删项与删订阅立即归还来源索引。
    /// </summary>
    [Test]
    public async Task EventRoutesAreDeduplicatedAndRemovedWithItems()
    {
        var a = Notifier("a");
        var b = Notifier("b");
        var isolated = Notifier("isolated");
        _space.AddReference(a, UaNodeIds.HasEventSource, Origin);
        _space.AddReference(b, UaNodeIds.HasEventSource, Origin);
        _space.AddReference(a, UaNodeIds.HasNotifier, b);
        _space.AddReference(b, UaNodeIds.HasNotifier, a);
        var first = Create(a, 11);
        Create(b, 12);
        var server = Create(UaNodeIds.Server, 13);
        Create(isolated, 14);
        Assert.That(_manager.ReportEvent(Event(700)), Is.EqualTo(3));
        var events = Events(await Publish());
        Assert.That(events.Select(item => item.ClientHandle), Is.EquivalentTo(new uint[] { 11, 12, 13 }));
        Assert.That(events.Select(item => item.EventFields![1].GetUInt16()), Is.EqualTo(new ushort[] { 700, 700, 700 }));
        var deleted = _manager.DeleteItems(new DeleteMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            MonitoredItemIds = new[] { first.MonitoredItemId, server.MonitoredItemId }
        });
        Assert.That(deleted.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good }));
        Assert.That(_manager.ReportEvent(Event(800)), Is.EqualTo(1));
        Assert.That(Events(await Publish()).Single().ClientHandle, Is.EqualTo(12));
        _manager.Delete(new DeleteSubscriptionsRequest { RequestHeader = Header(), SubscriptionIds = new[] { _subscription } });
        Assert.That(_manager.ReportEvent(Event(900)), Is.Zero);
    }

    /// <summary>
    /// 两种满载方向保留不同的真实事件，溢出事件绕过业务 where 条件并位于丢失端，不伪装品质位。
    /// </summary>
    [TestCase(true, TestName = "EventOverflow_DiscardOldest")]
    [TestCase(false, TestName = "EventOverflow_DiscardNewest")]
    public async Task OverflowRetainsTheConfiguredEndAndReportsAStandardEvent(bool discardOldest)
    {
        Create(UaNodeIds.Server, 1, 2, discardOldest, Filter(minimum: 100));
        Assert.That(_manager.ReportEvent(Event(100)), Is.EqualTo(1));
        Assert.That(_manager.ReportEvent(Event(200)), Is.EqualTo(1));
        Assert.That(_manager.ReportEvent(Event(300)), Is.EqualTo(discardOldest ? 1 : 0));
        var response = await Publish();
        var values = Events(response);
        Assert.That(values, Has.Length.EqualTo(3));
        Assert.That(values.Select(item => item.EventFields![1].GetUInt16()),
            Is.EqualTo(discardOldest ? new ushort[] { 1, 200, 300 } : new ushort[] { 100, 200, 1 }));
        var overflow = values[discardOldest ? 0 : 2];
        Assert.That(overflow.EventFields![0].Value, Is.EqualTo(UaNodeIds.EventQueueOverflowEventType));
        Assert.That(values.Count(item => Equals(item.EventFields![0].Value, UaNodeIds.EventQueueOverflowEventType)), Is.EqualTo(1));
        var repeated = _manager.Republish(new RepublishRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            RetransmitSequenceNumber = response.NotificationMessage.SequenceNumber
        });
        Assert.That(repeated.NotificationMessage.NotificationData![0].Body, Is.EqualTo(response.NotificationMessage.NotificationData![0].Body));
        response.NotificationMessage.NotificationData![0].Body![0] ^= byte.MaxValue;
        Assert.That(_manager.Republish(new RepublishRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            RetransmitSequenceNumber = repeated.NotificationMessage.SequenceNumber
        }).NotificationMessage.NotificationData![0].Body, Is.EqualTo(repeated.NotificationMessage.NotificationData[0].Body));
    }

    /// <summary>
    /// 部分选择错误保留字段位置，整体失败返回过滤诊断，坏修改不会丢弃原有事件或修改旧字段合同。
    /// </summary>
    [Test]
    public async Task PartialDiagnosticsAndRejectedChangesPreserveTheExistingQueue()
    {
        var filter = Filter();
        filter.SelectClauses = new[] { Field("Severity"), Field("Missing") };
        var item = Create(UaNodeIds.Server, 9, filter: filter);
        Assert.That(item.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(item.RevisedSamplingInterval, Is.Zero);
        var diagnostic = (EventFilterResult)UaMessageEncoding.DecodeExtension(item.FilterResult)!;
        Assert.That(diagnostic.SelectClauseResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadNodeIdUnknown }));
        _manager.ReportEvent(Event(400));
        var badFilter = new EventFilter { SelectClauses = new[] { Field("Missing") } };
        var changed = _manager.ModifyItems(new ModifyMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            ItemsToModify = new[]
            {
                new MonitoredItemModifyRequest { MonitoredItemId = item.MonitoredItemId, RequestedParameters = Parameters(99, 1, true, badFilter) }
            }
        });
        Assert.That(changed.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadEventFilterInvalid));
        Assert.That(UaMessageEncoding.DecodeExtension(changed.Results[0].FilterResult), Is.TypeOf<EventFilterResult>());
        var published = Events(await Publish()).Single();
        Assert.That(published.ClientHandle, Is.EqualTo(9));
        Assert.That(published.EventFields, Has.Length.EqualTo(2));
        Assert.That(published.EventFields![0].GetUInt16(), Is.EqualTo(400));
        Assert.That(published.EventFields[1].Type, Is.EqualTo(UaBuiltInType.Null));
        var failed = Create(UaNodeIds.Server, 10, filter: badFilter);
        Assert.That(failed.StatusCode, Is.EqualTo(UaStatusCodes.BadEventFilterInvalid));
        Assert.That(failed.MonitoredItemId, Is.Zero);
    }

    /// <summary>
    /// Sampling 事件保留到触发，禁用会清空旧事件和溢出，重新启用只报告之后新产生的事件。
    /// </summary>
    [Test]
    public async Task MonitoringModesAndTriggeringPreserveEventSemantics()
    {
        var trigger = Create(UaNodeIds.Server, 1, filter: Filter(minimum: 500));
        var sampled = Create(UaNodeIds.Server, 2, 2, mode: MonitoringMode.Sampling);
        var links = _manager.SetTriggering(new SetTriggeringRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            TriggeringItemId = trigger.MonitoredItemId,
            LinksToAdd = new[] { sampled.MonitoredItemId }
        });
        Assert.That(links.AddResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        _manager.ReportEvent(Event(100));
        _manager.ReportEvent(Event(200));
        var keepalive = await Publish();
        Assert.That(keepalive.NotificationMessage.NotificationData, Is.Empty);
        _manager.ReportEvent(Event(600));
        var triggered = Events(await Publish());
        Assert.That(triggered.Count(item => item.ClientHandle == 1), Is.EqualTo(1));
        Assert.That(triggered.Count(item => item.ClientHandle == 2), Is.EqualTo(3));
        _manager.SetMonitoring(new SetMonitoringModeRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            MonitoringMode = MonitoringMode.Disabled,
            MonitoredItemIds = new[] { trigger.MonitoredItemId, sampled.MonitoredItemId }
        });
        Assert.That(_manager.ReportEvent(Event(700)), Is.Zero);
        _manager.SetMonitoring(new SetMonitoringModeRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            MonitoringMode = MonitoringMode.Reporting,
            MonitoredItemIds = new[] { sampled.MonitoredItemId }
        });
        Assert.That(_manager.ReportEvent(Event(800)), Is.EqualTo(1));
        var resumed = Events(await Publish());
        Assert.That(resumed, Has.Length.EqualTo(1));
        Assert.That(resumed[0].EventFields![1].GetUInt16(), Is.EqualTo(800));
    }

    /// <summary>
    /// 最大通知数同时约束事件及溢出，MoreNotifications 与重传序号保留实际拆分边界。
    /// </summary>
    [Test]
    public async Task EventBatchesRespectTheSharedPublishLimit()
    {
        _manager.Modify(new ModifySubscriptionRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 300,
            MaxNotificationsPerPublish = 2
        });
        Create(UaNodeIds.Server, 1, 2);
        _manager.ReportEvent(Event(100));
        _manager.ReportEvent(Event(200));
        _manager.ReportEvent(Event(300));
        var first = await Publish();
        Assert.That(Events(first), Has.Length.EqualTo(2));
        Assert.That(first.MoreNotifications, Is.True);
        var next = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, CancellationToken.None);
        Assert.That(Events(next), Has.Length.EqualTo(1));
        Assert.That(next.MoreNotifications, Is.False);
        Assert.That(next.NotificationMessage.SequenceNumber, Is.EqualTo(first.NotificationMessage.SequenceNumber + 1));
    }

    /// <summary>
    /// 队列局部排空后接纳的新事件必须在旧溢出标记之后，下一段丢失生成不同边界，不能合并到队尾。
    /// </summary>
    [Test]
    public async Task InterleavedLossMarkersStayBetweenTheOriginalEventSegments()
    {
        _manager.Modify(new ModifySubscriptionRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 300,
            MaxNotificationsPerPublish = 1
        });
        Create(UaNodeIds.Server, 1, 3, false);
        _manager.ReportEvent(Event(100));
        _manager.ReportEvent(Event(200));
        _manager.ReportEvent(Event(300));
        _manager.ReportEvent(Event(400));
        Assert.That(Events(await Publish()).Single().EventFields![1].GetUInt16(), Is.EqualTo(100));
        _manager.ReportEvent(Event(500));
        _manager.ReportEvent(Event(600));
        var remaining = new ushort[5];
        var identities = new byte[2][];
        for (var index = 0; index < remaining.Length; index++)
        {
            var response = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, CancellationToken.None);
            var item = Events(response).Single();
            remaining[index] = item.EventFields![1].GetUInt16();
            if (index is 2 or 4)
            {
                Assert.That(item.EventFields[0].Value, Is.EqualTo(UaNodeIds.EventQueueOverflowEventType));
                identities[index == 2 ? 0 : 1] = (byte[])item.EventFields[2].Value!;
            }
            Assert.That(response.MoreNotifications, Is.EqualTo(index != remaining.Length - 1));
        }
        Assert.That(remaining, Is.EqualTo(new ushort[] { 200, 300, 1, 500, 1 }));
        Assert.That(identities[0], Is.Not.EqualTo(identities[1]));
    }

    /// <summary>
    /// 参数缩容同样代表真实事件丢失，按新方向保留数据并输出标准溢出事件。
    /// </summary>
    [TestCase(true, TestName = "EventResize_RetainNewest")]
    [TestCase(false, TestName = "EventResize_RetainOldest")]
    public async Task QueueShrinkReportsLossAndRetainsTheConfiguredSide(bool discardOldest)
    {
        var monitored = Create(UaNodeIds.Server, 1, 3, !discardOldest);
        _manager.ReportEvent(Event(100));
        _manager.ReportEvent(Event(200));
        _manager.ReportEvent(Event(300));
        var changed = _manager.ModifyItems(new ModifyMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            ItemsToModify = new[]
            {
                new MonitoredItemModifyRequest
                {
                    MonitoredItemId = monitored.MonitoredItemId, RequestedParameters = Parameters(2, 1, discardOldest, Filter())
                }
            }
        });
        Assert.That(changed.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(changed.Results!.Single().RevisedQueueSize, Is.EqualTo(1));
        var events = Events(await Publish());
        Assert.That(events.Select(item => item.EventFields![1].GetUInt16()),
            Is.EqualTo(discardOldest ? new ushort[] { 1, 300 } : new ushort[] { 100, 1 }));
        Assert.That(events.Select(item => item.ClientHandle), Is.All.EqualTo(2));
    }

    /// <summary>
    /// 事件的业务槽位与最坏溢出元数据共同占用总预算，失败修改保持旧预留，删除后可重新取得容量。
    /// </summary>
    [Test]
    public void EventOverflowMetadataIsIncludedInTheTotalQueueBudget()
    {
        _manager.Dispose();
        _manager = new UaSubscriptionManager(_space, _clock, new UaSubscriptionOptions { MaximumQueuedValues = 5 });
        _subscription = _manager.Create(new CreateSubscriptionRequest { RequestHeader = Header(), PublishingEnabled = true }).SubscriptionId;
        var item = Create(UaNodeIds.Server, 1, 2);
        Assert.That(item.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Create(UaNodeIds.Server, 2, 1).StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfMemory));
        var changed = _manager.ModifyItems(new ModifyMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            ItemsToModify = new[]
            {
                new MonitoredItemModifyRequest { MonitoredItemId = item.MonitoredItemId, RequestedParameters = Parameters(1, 3, true, Filter()) }
            }
        });
        Assert.That(changed.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfMemory));
        _manager.DeleteItems(new DeleteMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            MonitoredItemIds = new[] { item.MonitoredItemId }
        });
        Assert.That(Create(UaNodeIds.Server, 3, 2).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 不开放事件订阅的节点、Value 上的事件过滤器及非事件类型均被精确拒绝，不污染后继合法项。
    /// </summary>
    [Test]
    public void InvalidSourcesAndFiltersDoNotCreateListeners()
    {
        Assert.That(Create(Origin, 1).StatusCode, Is.EqualTo(UaStatusCodes.BadNotSupported));
        Assert.That(Create(UaNodeIds.Server, 2, filter: new EventFilter()).StatusCode, Is.EqualTo(UaStatusCodes.BadEventFilterInvalid));
        var rejected = Assert.Throws<UaException>(() => _manager.ReportEvent(new UaEvent(UaNodeIds.ServerType, Origin, "Origin",
            _clock.GetUtcNow().UtcDateTime, new UaLocalizedText("invalid"), 1)));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        Assert.That(Create(UaNodeIds.Server, 3).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_manager.ReportEvent(Event(500)), Is.EqualTo(1));
    }

    /// <summary>
    /// 创建真实订阅项并返回逐项结果，失败项同样可供诊断断言。
    /// </summary>
    private MonitoredItemCreateResult Create(UaNodeId source, uint handle, uint queue = 8, bool discardOldest = true,
        EventFilter? filter = null, MonitoringMode mode = MonitoringMode.Reporting)
    {
        return _manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[]
            {
                new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = source, AttributeId = UaAttributeIds.EventNotifier },
                    MonitoringMode = mode, RequestedParameters = Parameters(handle, queue, discardOldest, filter ?? Filter())
                }
            }
        }).Results!.Single();
    }

    /// <summary>
    /// 完整事件参数不依赖客户端的采样间隔，服务器应将事件采样修订为零。
    /// </summary>
    private static MonitoringParameters Parameters(uint handle, uint queue, bool discardOldest, EventFilter filter)
    {
        return new MonitoringParameters
        {
            ClientHandle = handle,
            QueueSize = queue,
            DiscardOldest = discardOldest,
            SamplingInterval = 1000,
            Filter = UaMessageEncoding.EncodeExtension(filter)
        };
    }

    /// <summary>
    /// 标准字段选择保证溢出类型、顺序、事件身份和业务来源都能独立核对。
    /// </summary>
    private static EventFilter Filter(ushort? minimum = null)
    {
        return new EventFilter
        {
            SelectClauses = new[] { Field("EventType"), Field("Severity"), Field("EventId"), Field("SourceName") },
            WhereClause = new ContentFilter
            {
                Elements = minimum == null ? Array.Empty<ContentFilterElement>() : new[]
                {
                    new ContentFilterElement
                    {
                        FilterOperator = FilterOperator.GreaterThanOrEqual,
                        FilterOperands = new[]
                        {
                            UaMessageEncoding.EncodeExtension(Field("Severity")),
                            UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(minimum.Value) })
                        }
                    }
                }
            }
        };
    }

    /// <summary>
    /// 选择子句以完整标准限定名读取 Value，不使用显示名或裸节点编号。
    /// </summary>
    private static SimpleAttributeOperand Field(string name) => new()
    {
        TypeDefinitionId = UaNodeIds.BaseEventType,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = new[] { new UaQualifiedName(0, name) }
    };

    /// <summary>
    /// 安装开放事件订阅的真实对象节点。
    /// </summary>
    private UaNodeId Notifier(string name)
    {
        var id = new UaNodeId(name, 1);
        _space.AddNode(new UaNode(id, NodeClass.Object, new UaQualifiedName(1, name), new UaLocalizedText(name),
            eventNotifier: EventNotifierType.SubscribeToEvents));
        return id;
    }

    /// <summary>
    /// 固定来源与可推进事件时间，每次事件都取得不同的实际身份。
    /// </summary>
    private UaEvent Event(ushort severity) => new(UaNodeIds.BaseEventType, Origin, "Origin", _clock.GetUtcNow().UtcDateTime,
        new UaLocalizedText("Event sample"), severity);

    /// <summary>
    /// 到达一个发布周期后执行真实调度，同一时间提供的事件不会因墙钟调度抖动消失。
    /// </summary>
    private async Task<PublishResponse> Publish()
    {
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        _manager.ProcessDueWork();
        return await _manager.Publish(new PublishRequest { RequestHeader = Header() }, CancellationToken.None);
    }

    /// <summary>
    /// 从源生成扩展正文恢复事件列表，空保活不能计作事件测试成功。
    /// </summary>
    private static EventFieldList[] Events(PublishResponse response)
    {
        Assert.That(response.NotificationMessage.NotificationData, Has.Length.EqualTo(1));
        var notification = UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData![0]);
        Assert.That(notification, Is.TypeOf<EventNotificationList>());
        return ((EventNotificationList)notification!).Events!;
    }

    /// <summary>
    /// 服务只使用当前测试独占的会话身份。
    /// </summary>
    private static RequestHeader Header() => new() { AuthenticationToken = Session };
}
