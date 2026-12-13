using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 实际 Foundation TCP 上验证事件与数据共享服务、通知、确认和重传，不能用同库内存往返代替线协议结果。
/// </summary>
public sealed class EventTransportTests
{
    /// <summary>
    /// 两种通知必须独立回送业务句柄，避免只看正文类型而忽略实际订阅关联。
    /// </summary>
    private const uint EventHandle = 17, DataHandle = 18;

    /// <summary>
    /// 从真实创建响应到混合 Publish、逐项失败、重传、确认和后继正常事件，完整核对扩展正文。
    /// </summary>
    [Test]
    public async Task EventsAndDataSharePublishAcrossFoundationTcp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var sourceId = new UaNodeId("event-transport-source", 1);
        var source = new UaNode(sourceId, NodeClass.Variable, new UaQualifiedName(1, "Source"), new UaLocalizedText("Source"),
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(10)), writable: true);
        server.AddressSpace.AddNode(source);
        var endpoint = Endpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var subscription = (await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 100,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }, timeout.Token)).SubscriptionId;
        var filter = new EventFilter
        {
            SelectClauses = new[] { Field("EventId"), Field("SourceNode"), Field("Severity") },
            WhereClause = new ContentFilter()
        };
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[]
            {
                new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = EventHandle, QueueSize = 8, DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(filter)
                    }
                },
                new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = sourceId, AttributeId = UaAttributeIds.Value },
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters { ClientHandle = DataHandle, QueueSize = 8, SamplingInterval = 10 }
                }
            }
        }, timeout.Token);
        Assert.That(created.Results!.Select(item => item.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good }));
        Assert.That(created.Results![0].RevisedSamplingInterval, Is.Zero);
        Assert.That(UaMessageEncoding.DecodeExtension(created.Results![0].FilterResult), Is.TypeOf<EventFilterResult>());
        Assert.That(server.ReportEvent(new UaEvent(UaNodeIds.BaseEventType, sourceId, "Source", clock.GetUtcNow().UtcDateTime,
            new UaLocalizedText("first event"), 700)), Is.EqualTo(1));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var first = await client.PublishAsync(new PublishRequest(), timeout.Token);
        Assert.That(first.NotificationMessage.NotificationData, Has.Length.EqualTo(2));
        var bodies = first.NotificationMessage.NotificationData!.Select(item => UaMessageEncoding.DecodeExtension(item)).ToArray();
        var data = bodies.OfType<DataChangeNotification>().Single().MonitoredItems!.Single();
        Assert.That(data.ClientHandle, Is.EqualTo(DataHandle));
        Assert.That(data.Value.Value!.Value.GetInt32(), Is.EqualTo(10));
        var fields = bodies.OfType<EventNotificationList>().Single().Events!.Single();
        Assert.That(fields.ClientHandle, Is.EqualTo(EventHandle));
        Assert.That(fields.EventFields![0].Value, Has.Length.EqualTo(16));
        Assert.That(fields.EventFields[1].Value, Is.EqualTo(sourceId));
        Assert.That(fields.EventFields[2].GetUInt16(), Is.EqualTo(700));
        var replay = await client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription,
            RetransmitSequenceNumber = first.NotificationMessage.SequenceNumber
        }, timeout.Token);
        Assert.That(replay.NotificationMessage.NotificationData!.Select(item => item.Body),
            Is.EqualTo(first.NotificationMessage.NotificationData!.Select(item => item.Body)));
        var rejected = await client.ModifyMonitoredItemsAsync(new ModifyMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            ItemsToModify = new[]
            {
                new MonitoredItemModifyRequest
                {
                    MonitoredItemId = created.Results[0].MonitoredItemId,
                    RequestedParameters = new MonitoringParameters { Filter = UaMessageEncoding.EncodeExtension(new EventFilter()) }
                }
            }
        }, timeout.Token);
        Assert.That(rejected.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadEventFilterInvalid));
        Assert.That(UaMessageEncoding.DecodeExtension(rejected.Results[0].FilterResult), Is.TypeOf<EventFilterResult>());
        server.ReportEvent(new UaEvent(UaNodeIds.BaseEventType, sourceId, "Source", clock.GetUtcNow().UtcDateTime,
            new UaLocalizedText("second event"), 800));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var second = await client.PublishAsync(new PublishRequest
        {
            SubscriptionAcknowledgements = new[] { new SubscriptionAcknowledgement { SubscriptionId = subscription, SequenceNumber = first.NotificationMessage.SequenceNumber } }
        }, timeout.Token);
        Assert.That(second.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(second.AvailableSequenceNumbers, Is.EqualTo(new[] { second.NotificationMessage.SequenceNumber }));
        var next = (EventNotificationList)UaMessageEncoding.DecodeExtension(second.NotificationMessage.NotificationData!.Single())!;
        Assert.That(next.Events!.Single().EventFields![2].GetUInt16(), Is.EqualTo(800));
        Assert.That(next.Events!.Single().ClientHandle, Is.EqualTo(EventHandle));
        var deleted = await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { subscription } }, timeout.Token);
        Assert.That(deleted.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(server.ReportEvent(new UaEvent(UaNodeIds.BaseEventType, sourceId, "Source", clock.GetUtcNow().UtcDateTime,
            new UaLocalizedText("after deletion"), 900)), Is.Zero);
    }

    /// <summary>
    /// 真实 TCP 配置同时使用视图、关系、相对属性与 XML 词法转换，模型写入改变筛选结果，发布保留准确事件身份。
    /// </summary>
    [Test]
    public async Task AdvancedEventFiltersRunAcrossFoundationTcp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var instance = new UaNodeId("graph-instance", 1);
        var outside = new UaNodeId("graph-outside", 1);
        var child = new UaNodeId("graph-child", 1);
        var view = new UaNodeId("graph-view", 1);
        var counter = new UaNodeId("graph-counter", 1);
        foreach (var node in new[] { instance, outside, child })
            server.AddressSpace.AddNode(new UaNode(node, NodeClass.Object, new UaQualifiedName(1, node.StringIdentifier),
                new UaLocalizedText(node.StringIdentifier), typeDefinition: UaNodeIds.BaseEventType));
        server.AddressSpace.AddNode(new UaNode(view, NodeClass.View, new UaQualifiedName(1, "GraphView"), new UaLocalizedText("GraphView")));
        server.AddressSpace.AddNode(new UaNode(counter, NodeClass.Variable, new UaQualifiedName(1, "Counter"), new UaLocalizedText("Counter"),
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(20)), writable: true));
        server.AddressSpace.AddReference(view, UaNodeIds.Organizes, instance);
        server.AddressSpace.AddReference(instance, UaNodeIds.HasComponent, child);
        server.AddressSpace.AddReference(instance, UaNodeIds.HasProperty, counter);
        var filter = new EventFilter
        {
            SelectClauses = new[] { Field("EventId"), Field("Severity") },
            WhereClause = new ContentFilter
            {
                Elements = new[]
            {
                FilterElement(FilterOperator.And, FilterReference(1), FilterReference(2)),
                FilterElement(FilterOperator.And, FilterReference(3), FilterReference(4)),
                FilterElement(FilterOperator.Equals, UaMessageEncoding.EncodeExtension(new AttributeOperand
                {
                    NodeId = instance, AttributeId = UaAttributeIds.Value, BrowsePath = new RelativePath { Elements = new[]
                    {
                        new RelativePathElement { ReferenceTypeId = UaNodeIds.HasProperty, TargetName = new UaQualifiedName(1, "Counter") }
                    } }
                }), FilterLiteral(UaVariant.FromInt32(20))),
                FilterElement(FilterOperator.InView, FilterLiteral(new UaVariant(UaBuiltInType.NodeId, view))),
                FilterElement(FilterOperator.And, FilterReference(5), FilterReference(6)),
                FilterElement(FilterOperator.Cast, FilterLiteral(new UaVariant(UaBuiltInType.String, "1")),
                    FilterLiteral(new UaVariant(UaBuiltInType.NodeId, UaNodeIds.Boolean))),
                FilterElement(FilterOperator.RelatedTo, FilterLiteral(new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseEventType)),
                    FilterLiteral(new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseEventType)),
                    FilterLiteral(new UaVariant(UaBuiltInType.NodeId, UaNodeIds.HasComponent)), FilterLiteral(UaVariant.FromInt32(1)),
                    FilterLiteral(default), FilterLiteral(default))
            }
            }
        };
        var endpoint = Endpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var subscription = (await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }, timeout.Token)).SubscriptionId;
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = EventHandle, QueueSize = 8, DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(filter)
                }
            } }
        }, timeout.Token);
        Assert.That(created.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var before = Guid.NewGuid().ToByteArray();
        var after = Guid.NewGuid().ToByteArray();
        Assert.That(server.ReportEvent(GraphEvent(instance, before, clock)), Is.EqualTo(1));
        Assert.That(server.ReportEvent(GraphEvent(outside, before, clock)), Is.Zero);
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
        {
            new WriteValue { NodeId = counter, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromInt32(21)) }
        }
        }, timeout.Token);
        Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(server.ReportEvent(GraphEvent(instance, after, clock)), Is.Zero);
        written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
        {
            new WriteValue { NodeId = counter, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromInt32(20)) }
        }
        }, timeout.Token);
        Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(server.ReportEvent(GraphEvent(instance, after, clock)), Is.EqualTo(1));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var published = await client.PublishAsync(new PublishRequest(), timeout.Token);
        var events = ((EventNotificationList)UaMessageEncoding.DecodeExtension(published.NotificationMessage.NotificationData!.Single())!).Events!;
        Assert.That(events, Has.Length.EqualTo(2));
        Assert.That(events.Select(item => item.ClientHandle), Is.EqualTo(new[] { EventHandle, EventHandle }));
        Assert.That(events[0].EventFields![0].Value, Is.EqualTo(before));
        Assert.That(events[1].EventFields![0].Value, Is.EqualTo(after));
        Assert.That(events.Select(item => item.EventFields![1].GetUInt16()), Is.EqualTo(new ushort[] { 500, 500 }));
        Assert.That((await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { subscription } }, timeout.Token)).Results,
            Is.EqualTo(new[] { UaStatusCodes.Good }));
    }

    /// <summary>
    /// 停止先结束已接纳的在途发布，再拒绝首次和后继订阅访问；空闲实例也不能在释放后懒创建调度器。
    /// </summary>
    [Test]
    public async Task StoppedServersRejectLateSubscriptionAndEventWork()
    {
        var clock = new HandshakeClock();
        var server = new UaServer(timeProvider: clock);
        var manager = server.Subscriptions;
        var session = new UaNodeId("stopping-event-session");
        manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = new RequestHeader { AuthenticationToken = session },
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        });
        var request = new PublishRequest { RequestHeader = new RequestHeader { AuthenticationToken = session } };
        var initial = manager.Publish(request, CancellationToken.None).AsTask();
        clock.Advance(TimeSpan.FromMilliseconds(20));
        manager.ProcessDueWork();
        Assert.That((await initial).NotificationMessage.NotificationData, Is.Empty);
        var waiting = manager.Publish(request, CancellationToken.None).AsTask();
        Assert.That(waiting.IsCompleted, Is.False);
        await server.DisposeAsync();
        var ended = await Assert.ThrowsAsync<UaException>(async () => await waiting);
        Assert.That(ended!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(Assert.Throws<UaException>(() => _ = server.Subscriptions)!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(Assert.Throws<UaException>(() => server.ReportEvent(new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server,
            "Server", clock.GetUtcNow().UtcDateTime, new UaLocalizedText("late"), 1)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        var idle = new UaServer();
        await idle.DisposeAsync();
        Assert.That(Assert.Throws<UaException>(() => _ = idle.Subscriptions)!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await idle.StartAsync("opc.tcp://127.0.0.1:48599/disposed"));
    }

    /// <summary>
    /// 只使用实际空闲回环端口，不占用其他任务的 OPC UA 服务。
    /// </summary>
    private static string Endpoint()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return $"opc.tcp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/events";
    }

    /// <summary>
    /// 标准选择字段经源生成协议模型在线发送。
    /// </summary>
    private static SimpleAttributeOperand Field(string name) => new()
    {
        TypeDefinitionId = UaNodeIds.BaseEventType,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = new[] { new UaQualifiedName(0, name) }
    };

    /// <summary>
    /// 事件正文身份由测试调用方明确给出，实际 Publish 必须按顺序回送相同身份。
    /// </summary>
    private static UaEvent GraphEvent(UaNodeId instance, byte[] identity, HandshakeClock clock) => new(UaNodeIds.BaseEventType, UaNodeIds.Server,
        "Server", clock.GetUtcNow().UtcDateTime, new UaLocalizedText("graph"), 500, instanceId: instance, eventId: identity);

    /// <summary>
    /// 高级过滤元素仍使用标准 DTO，并经真实 CreateMonitoredItems 请求编码。
    /// </summary>
    private static ContentFilterElement FilterElement(FilterOperator operation, params UaExtensionObject[] operands)
        => new() { FilterOperator = operation, FilterOperands = operands };
    /// <summary>
    /// 固定元素引用只指向后继元素，运行时由计划检查并复用求值结果。
    /// </summary>
    private static UaExtensionObject FilterReference(uint index) => UaMessageEncoding.EncodeExtension(new ElementOperand { Index = index });
    /// <summary>
    /// 将给定的 Variant 编码为事件过滤器使用的 LiteralOperand。
    /// </summary>
    private static UaExtensionObject FilterLiteral(UaVariant value) => UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = value });
}
