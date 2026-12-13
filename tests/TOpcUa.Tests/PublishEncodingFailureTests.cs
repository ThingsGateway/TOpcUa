using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>从真实订阅和 TCP 入口验证编码失败不得静默消费未交付通知。</summary>
public sealed class PublishEncodingFailureTests
{
    /// <summary>五份各十三兆字节的通知超过默认六十四兆字节内层消息上限。</summary>
    private const int LargeBodyLength = 13 * 1024 * 1024;

    /// <summary>内层数据消息失败后仍保留全部值，减小每批项数即可按原序号继续发布。</summary>
    [Test]
    public void InnerDataEncodingFailurePreservesQueuedValues()
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publish-failure");
        var options = new UaSubscriptionOptions();
        var subscription = new UaSubscriptionState(1, default, Request(), options, clock.GetTimestamp());
        var payload = new byte[LargeBodyLength];
        for (var index = 0; index < 5; index++)
        {
            var id = new UaNodeId("body-" + index, 1);
            var node = new UaNode(id, NodeClass.Variable, new UaQualifiedName(1, "Body"), new UaLocalizedText("Body"),
                UaNodeIds.ByteString, value: new UaDataValue(new UaVariant(UaBuiltInType.ByteString, payload)));
            space.AddNode(node);
            var item = new UaMonitoredItemState((uint)index + 1, node, space, DataItem(id, (uint)index + 1),
                TimestampsToReturn.Neither, subscription.PublishingInterval, options, clock, subscription: subscription);
            item.Sample(clock, clock.GetTimestamp());
            subscription.Items.Add(item.Id, item);
        }
        var exception = Assert.Throws<UaException>(() => subscription.Publish(clock.GetUtcNow().UtcDateTime, options));
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(subscription.AvailableSequences(), Is.Empty);
        Assert.That(subscription.HasNotifications(), Is.True, "Encoding failure consumed uncommitted data values.");
        subscription.Revise(20, 300, 10, 1, 0, options, clock.GetTimestamp());
        for (uint expected = 1; expected <= 5; expected++)
        {
            var message = subscription.Publish(clock.GetUtcNow().UtcDateTime, options);
            Assert.That(message.SequenceNumber, Is.EqualTo(expected));
            var notification = (DataChangeNotification)UaMessageEncoding.DecodeExtension(message.NotificationData![0])!;
            Assert.That(notification.MonitoredItems!.Single().ClientHandle, Is.EqualTo(expected));
            Assert.That(((byte[])notification.MonitoredItems![0].Value.Value!.Value.Value!).Length, Is.EqualTo(LargeBodyLength));
        }
        Assert.That(subscription.HasNotifications(), Is.False);
    }

    /// <summary>内层事件批次超额仍保留每个原事件，减小批次后不跳序号或漏字段。</summary>
    [Test]
    public void InnerEventEncodingFailurePreservesQueuedValues()
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publish-failure");
        var options = new UaSubscriptionOptions();
        var subscription = new UaSubscriptionState(1, default, Request(), options, clock.GetTimestamp());
        Assert.That(space.TryGetNode(UaNodeIds.Server, out var source), Is.True);
        var request = EventItem(1, 5);
        var item = new UaMonitoredItemState(1, source!, space, request, TimestampsToReturn.Neither,
            subscription.PublishingInterval, options, clock, subscription: subscription);
        subscription.Items.Add(item.Id, item);
        var value = new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, new string('x', LargeBodyLength),
            clock.GetUtcNow().UtcDateTime, new UaLocalizedText("message"), UaEvent.MinimumSeverity);
        for (var index = 0; index < 5; index++) Assert.That(item.QueueEvent(value), Is.True);
        var exception = Assert.Throws<UaException>(() => subscription.Publish(clock.GetUtcNow().UtcDateTime, options));
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(subscription.AvailableSequences(), Is.Empty);
        Assert.That(subscription.HasNotifications(), Is.True, "Encoding failure consumed uncommitted events.");
        subscription.Revise(20, 300, 10, 1, 0, options, clock.GetTimestamp());
        for (uint expected = 1; expected <= 5; expected++)
        {
            var message = subscription.Publish(clock.GetUtcNow().UtcDateTime, options);
            Assert.That(message.SequenceNumber, Is.EqualTo(expected));
            var notification = (EventNotificationList)UaMessageEncoding.DecodeExtension(message.NotificationData![0])!;
            Assert.That(((string)notification.Events!.Single().EventFields!.Single().Value!).Length, Is.EqualTo(LargeBodyLength));
        }
        Assert.That(subscription.HasNotifications(), Is.False);
    }

    /// <summary>挂起请求的编码失败必须完成原请求，不能卡住同会话与其他会话的后继发布。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task PendingInnerEncodingFailureCompletesRequest(bool events)
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publish-failure");
        using var manager = new UaSubscriptionManager(space, clock, new UaSubscriptionOptions());
        var session = new UaNodeId("session");
        var request = Request();
        request.RequestHeader = new RequestHeader { AuthenticationToken = session };
        var subscription = manager.Create(request).SubscriptionId;
        if (events)
        {
            var created = manager.CreateItems(new CreateMonitoredItemsRequest
            {
                RequestHeader = new RequestHeader { AuthenticationToken = session },
                SubscriptionId = subscription,
                ItemsToCreate = new[] { EventItem(1, 5) },
                TimestampsToReturn = TimestampsToReturn.Neither
            });
            Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
            var value = new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, new string('x', LargeBodyLength),
                clock.GetUtcNow().UtcDateTime, new UaLocalizedText("message"), UaEvent.MinimumSeverity);
            for (var index = 0; index < 5; index++) Assert.That(manager.ReportEvent(value), Is.EqualTo(1));
        }
        else
        {
            var payload = new byte[LargeBodyLength];
            for (var index = 0; index < 5; index++)
            {
                var id = new UaNodeId("body-" + index, 1);
                var node = new UaNode(id, NodeClass.Variable, new UaQualifiedName(1, "Body"), new UaLocalizedText("Body"),
                    UaNodeIds.ByteString, value: new UaDataValue(new UaVariant(UaBuiltInType.ByteString, payload)));
                space.AddNode(node);
                Assert.That(manager.CreateItems(new CreateMonitoredItemsRequest
                {
                    RequestHeader = new RequestHeader { AuthenticationToken = session },
                    SubscriptionId = subscription,
                    ItemsToCreate = new[] { DataItem(id, (uint)index + 1) },
                    TimestampsToReturn = TimestampsToReturn.Neither
                }).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
            }
        }
        var pending = manager.Publish(new PublishRequest
        {
            RequestHeader = new RequestHeader { AuthenticationToken = session }
        }, CancellationToken.None).AsTask();
        Assert.That(pending.IsCompleted, Is.False);
        clock.Advance(TimeSpan.FromMilliseconds(20));
        Assert.DoesNotThrow(manager.ProcessDueWork, "An item encoding failure must not escape the scheduler.");
        var exception = await Assert.ThrowsAsync<UaException>(async () => await pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        manager.Modify(new ModifySubscriptionRequest
        {
            RequestHeader = new RequestHeader { AuthenticationToken = session },
            SubscriptionId = subscription,
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 10,
            MaxNotificationsPerPublish = 1
        });
        var successor = await manager.Publish(new PublishRequest
        {
            RequestHeader = new RequestHeader { AuthenticationToken = session }
        }, CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.That(successor.NotificationMessage.SequenceNumber, Is.EqualTo(1));
        Assert.That(successor.NotificationMessage.NotificationData, Has.Length.EqualTo(1));
    }

    /// <summary>单个不可编码事件连续失败仍保留原事件，修改投影后只交付一次。</summary>
    [Test]
    public void SingleOversizedEventIsRetainedUntilItsProjectionFits()
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publish-failure");
        var options = new UaSubscriptionOptions();
        var subscription = new UaSubscriptionState(1, default, Request(), options, clock.GetTimestamp());
        Assert.That(space.TryGetNode(UaNodeIds.Server, out var source), Is.True);
        var request = EventItem(1, 1);
        var filter = (EventFilter)UaMessageEncoding.DecodeExtension(request.RequestedParameters.Filter)!;
        filter.SelectClauses = Enumerable.Repeat(filter.SelectClauses![0], UaEvent.MaximumFields).ToArray();
        request.RequestedParameters.Filter = UaMessageEncoding.EncodeExtension(filter);
        var item = new UaMonitoredItemState(1, source!, space, request, TimestampsToReturn.Neither,
            subscription.PublishingInterval, options, clock, subscription: subscription);
        subscription.Items.Add(item.Id, item);
        var name = new string('x', 256 * 1024 + 1);
        Assert.That(item.QueueEvent(new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, name,
            clock.GetUtcNow().UtcDateTime, new UaLocalizedText("message"), UaEvent.MinimumSeverity)), Is.True);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var exception = Assert.Throws<UaException>(() => subscription.Publish(clock.GetUtcNow().UtcDateTime, options));
            Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
            Assert.That(subscription.HasNotifications(), Is.True);
            Assert.That(subscription.AvailableSequences(), Is.Empty);
        }
        item.Configure(EventItem(1, 1).RequestedParameters, TimestampsToReturn.Neither,
            subscription.PublishingInterval, options);
        var message = subscription.Publish(clock.GetUtcNow().UtcDateTime, options);
        Assert.That(message.SequenceNumber, Is.EqualTo(1));
        var notification = (EventNotificationList)UaMessageEncoding.DecodeExtension(message.NotificationData![0])!;
        Assert.That(notification.Events!.Single().EventFields!.Single().Value, Is.EqualTo(name));
        Assert.That(subscription.HasNotifications(), Is.False);
    }

    /// <summary>事件编码失败不能提前清除数据、重发请求或触发关联的资格。</summary>
    [Test]
    public void MixedFailurePreservesDataResendAndTriggerState()
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publish-failure");
        var options = new UaSubscriptionOptions();
        var subscription = new UaSubscriptionState(1, default, Request(), options, clock.GetTimestamp());
        var nodes = new UaNode[2];
        for (var index = 0; index < nodes.Length; index++)
        {
            nodes[index] = new UaNode(new UaNodeId("number-" + index, 1), NodeClass.Variable,
                new UaQualifiedName(1, "Number"), new UaLocalizedText("Number"), UaNodeIds.Int32,
                value: new UaDataValue(UaVariant.FromInt32(index)));
            space.AddNode(nodes[index]);
            var request = DataItem(nodes[index].NodeId, (uint)index + 1);
            if (index != 0) request.MonitoringMode = MonitoringMode.Sampling;
            var item = new UaMonitoredItemState((uint)index + 1, nodes[index], space, request,
                TimestampsToReturn.Neither, subscription.PublishingInterval, options, clock, subscription: subscription);
            item.Sample(clock, clock.GetTimestamp());
            subscription.Items.Add(item.Id, item);
        }
        subscription.Publish(clock.GetUtcNow().UtcDateTime, options);
        subscription.Items[1].ResendData();
        subscription.Items[1].Links.Add(2);
        Assert.That(space.TryGetNode(UaNodeIds.Server, out var source), Is.True);
        var eventItem = new UaMonitoredItemState(3, source!, space, EventItem(3, 1), TimestampsToReturn.Neither,
            subscription.PublishingInterval, options, clock, subscription: subscription);
        subscription.Items.Add(eventItem.Id, eventItem);
        Assert.That(eventItem.QueueEvent(new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "\ud800",
            clock.GetUtcNow().UtcDateTime, new UaLocalizedText("message"), UaEvent.MinimumSeverity)), Is.True);
        Assert.Throws<EncoderFallbackException>(() => subscription.Publish(clock.GetUtcNow().UtcDateTime, options));
        Assert.That(subscription.Items[1].HasNotifications, Is.True);
        Assert.That(subscription.Items[2].Triggered, Is.False);
        Assert.That(subscription.Items[2].HasNotifications, Is.False);
        Assert.That(subscription.AvailableSequences(), Is.EqualTo(new uint[] { 1 }));
        eventItem.SetMode(MonitoringMode.Disabled);
        var message = subscription.Publish(clock.GetUtcNow().UtcDateTime, options);
        Assert.That(message.SequenceNumber, Is.EqualTo(2));
        var data = (DataChangeNotification)UaMessageEncoding.DecodeExtension(message.NotificationData![0])!;
        Assert.That(data.MonitoredItems!.Select(static value => value.ClientHandle), Is.EqualTo(new uint[] { 1, 2 }));
        Assert.That(subscription.Items[1].HasNotifications, Is.False);
        Assert.That(subscription.Items[2].Triggered, Is.False);
    }

    /// <summary>失败批次预览过溢出及刷新后，改正投影仍按原顺序交付全部标记。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task EventFailurePreservesOverflowAndRefreshOrder(bool discardOldest)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer("urn:publish-failure", clock);
        var space = server.AddressSpace;
        var options = new UaSubscriptionOptions();
        var subscription = new UaSubscriptionState(1, default, Request(), options, clock.GetTimestamp());
        Assert.That(space.TryGetNode(UaNodeIds.Server, out var source), Is.True);
        var request = EventItem(1, 2);
        request.RequestedParameters.DiscardOldest = discardOldest;
        var item = new UaMonitoredItemState(1, source!, space, request, TimestampsToReturn.Neither,
            subscription.PublishingInterval, options, clock, subscription: subscription);
        subscription.Items.Add(item.Id, item);
        for (ushort severity = 10; severity <= 30; severity += 10)
            item.QueueEvent(new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "valid", clock.GetUtcNow().UtcDateTime,
                new UaLocalizedText("message"), severity));
        var invalid = new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "\ud800", clock.GetUtcNow().UtcDateTime,
            new UaLocalizedText("message"), 40);
        item.BeginConditionRefresh(item.PrepareConditionRefresh(new[] { invalid }, 3));
        Assert.Throws<EncoderFallbackException>(() => subscription.Publish(clock.GetUtcNow().UtcDateTime, options));
        Assert.That(item.RefreshSlots, Is.EqualTo(3));
        Assert.That(subscription.AvailableSequences(), Is.Empty);
        var next = EventItem(1, 2).RequestedParameters;
        next.DiscardOldest = discardOldest;
        next.Filter = UaMessageEncoding.EncodeExtension(new EventFilter
        {
            SelectClauses = new[]
            {
                new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value,
                    BrowsePath = new[] { new UaQualifiedName(0, "EventType") } },
                new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value,
                    BrowsePath = new[] { new UaQualifiedName(0, "Severity") } }
            }
        });
        item.Configure(next, TimestampsToReturn.Neither, subscription.PublishingInterval, options);
        var message = subscription.Publish(clock.GetUtcNow().UtcDateTime, options);
        Assert.That(message.SequenceNumber, Is.EqualTo(1));
        var events = ((EventNotificationList)UaMessageEncoding.DecodeExtension(message.NotificationData![0])!).Events!;
        Assert.That(events.Select(static value => value.EventFields![0].Value), Is.EqualTo(discardOldest
            ? new object[] { UaNodeIds.EventQueueOverflowEventType, UaNodeIds.BaseEventType, UaNodeIds.BaseEventType,
                UaNodeIds.RefreshStartEventType, UaNodeIds.BaseEventType, UaNodeIds.RefreshEndEventType }
            : new object[] { UaNodeIds.BaseEventType, UaNodeIds.BaseEventType, UaNodeIds.RefreshStartEventType,
                UaNodeIds.BaseEventType, UaNodeIds.RefreshEndEventType, UaNodeIds.EventQueueOverflowEventType }));
        Assert.That(events.Select(static value => value.EventFields![1].GetUInt16()), Is.EqualTo(discardOldest
            ? new ushort[] { 1, 20, 30, 1, 40, 1 } : new ushort[] { 10, 20, 1, 40, 1, 1 }));
        Assert.That(item.RefreshSlots, Is.Zero);
        Assert.That(subscription.HasNotifications(), Is.False);
    }

    /// <summary>同一队列首个事件仍获授权时，后续来源的撤权也必须逐项复核，不随游标预览泄漏。</summary>
    [Test]
    public void PublicationChecksEveryQueuedEventSource()
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publish-permission");
        var options = new UaSubscriptionOptions();
        var subscription = new UaSubscriptionState(1, default, Request(), options, clock.GetTimestamp());
        var role = new UaNodeId("receiver", 1);
        var granted = true;
        var sources = new UaNode[2];
        for (var index = 0; index < sources.Length; index++)
        {
            var conditional = index != 0;
            sources[index] = new UaNode(new UaNodeId("source-" + index, 1), NodeClass.Object,
                new UaQualifiedName(1, "Source"), default, default, options: new UaNodeOptions
                {
                    RolePermissions = new[] { new RolePermissionType { RoleId = role, Permissions = PermissionType.ReceiveEvents } },
                    ContextAccess = (_, _) => !conditional || granted ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied
                });
            space.AddNode(sources[index]);
        }
        var authorization = new UaAuthorizationContext(space,
            new UaAuthorizationPolicy(new UaAuthorizationOptions { ResolveRoles = _ => new[] { role } }),
            new UaAuthenticatedUser(UserTokenType.UserName, "receiver", "urn:publish-client", new UaNodeId("session")),
            MessageSecurityMode.SignAndEncrypt, clock);
        Assert.That(space.TryGetNode(UaNodeIds.Server, out var server), Is.True);
        var item = new UaMonitoredItemState(1, server!, space, EventItem(1, 4), TimestampsToReturn.Neither,
            subscription.PublishingInterval, options, clock, authorization: authorization, subscription: subscription);
        subscription.Items.Add(item.Id, item);
        foreach (var source in sources)
            Assert.That(item.QueueEvent(new UaEvent(UaNodeIds.BaseEventType, source.NodeId, source.NodeId.ToString(),
                clock.GetUtcNow().UtcDateTime, new UaLocalizedText("message"), UaEvent.MinimumSeverity)), Is.True);
        granted = false;
        var message = subscription.Publish(clock.GetUtcNow().UtcDateTime, options);
        var events = ((EventNotificationList)UaMessageEncoding.DecodeExtension(message.NotificationData!.Single())!).Events!;
        Assert.That(events.Select(static value => value.EventFields!.Single().Value),
            Is.EqualTo(new[] { sources[0].NodeId.ToString() }));
        Assert.That(item.HasNotifications, Is.False);
        granted = true;
        Assert.That(item.HasNotifications, Is.False, "A rejected event must not be resurrected after access recovery.");
    }

    /// <summary>另一监控项的授权回调在同批撤权后，后继轮次只能交付拒绝状态，不能读取旧游标正文。</summary>
    [Test]
    public void PublicationRechecksDataAccessBetweenRounds()
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publish-permission");
        var options = new UaSubscriptionOptions();
        var subscription = new UaSubscriptionState(1, default, Request(), options, clock.GetTimestamp());
        var allowed = true;
        var publishing = false;
        var first = new UaNode(new UaNodeId("first", 1), NodeClass.Variable, new UaQualifiedName(1, "First"), default,
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(10)), options: new UaNodeOptions
            { ContextAccess = (_, _) => allowed ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied });
        var second = new UaNode(new UaNodeId("second", 1), NodeClass.Variable, new UaQualifiedName(1, "Second"), default,
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(20)), options: new UaNodeOptions
            {
                ContextAccess = (_, _) =>
                {
                    if (publishing) allowed = false;
                    return UaStatusCodes.Good;
                }
            });
        var authorization = new UaAuthorizationContext(space, null,
            new UaAuthenticatedUser(UserTokenType.UserName, "receiver", "urn:publish-client", new UaNodeId("session")),
            MessageSecurityMode.SignAndEncrypt, clock);
        foreach (var node in new[] { first, second }) space.AddNode(node);
        for (var index = 0; index < 2; index++)
        {
            var node = index == 0 ? first : second;
            var request = DataItem(node.NodeId, (uint)index + 1);
            request.RequestedParameters.QueueSize = 4;
            var item = new UaMonitoredItemState((uint)index + 1, node, space, request, TimestampsToReturn.Neither,
                subscription.PublishingInterval, options, clock, authorization: authorization, subscription: subscription);
            subscription.Items.Add(item.Id, item);
            item.Sample(clock, clock.GetTimestamp());
        }
        first.UpdateValue(new UaDataValue(UaVariant.FromInt32(11)));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        subscription.Items[1].Sample(clock, clock.GetTimestamp());
        publishing = true;
        var message = subscription.Publish(clock.GetUtcNow().UtcDateTime, options);
        var changes = ((DataChangeNotification)UaMessageEncoding.DecodeExtension(message.NotificationData!.Single())!).MonitoredItems!;
        Assert.That(changes.Select(static change => change.ClientHandle), Is.EqualTo(new uint[] { 1, 2, 1 }));
        Assert.That(changes[0].Value.Value!.Value.GetInt32(), Is.EqualTo(10));
        Assert.That(changes[1].Value.Value!.Value.GetInt32(), Is.EqualTo(20));
        Assert.That(changes[2].Value.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(changes[2].Value.Value, Is.Null);
    }

    /// <summary>编码失败也不能复活本轮已拒绝的中间事件，恢复权限后仅保留未提交的合法前后项。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task FailedPublicationPermanentlyDiscardsRejectedEvents(bool refresh)
    {
        var clock = new HandshakeClock();
        await using var owner = new UaServer("urn:publish-rejected-event", clock);
        var space = owner.AddressSpace;
        var options = new UaSubscriptionOptions();
        var subscription = new UaSubscriptionState(1, default, Request(), options, clock.GetTimestamp());
        var granted = true;
        var restricted = new UaNode(new UaNodeId("restricted", 1), NodeClass.Object, new UaQualifiedName(1, "Restricted"),
            default, options: new UaNodeOptions
            { ContextAccess = (_, _) => granted ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied });
        space.AddNode(restricted);
        var authorization = new UaAuthorizationContext(space, null,
            new UaAuthenticatedUser(UserTokenType.UserName, "receiver", "urn:publish-client", new UaNodeId("session")),
            MessageSecurityMode.SignAndEncrypt, clock);
        Assert.That(space.TryGetNode(UaNodeIds.Server, out var server), Is.True);
        var item = new UaMonitoredItemState(1, server!, space, EventItem(1, 5), TimestampsToReturn.Neither,
            subscription.PublishingInterval, options, clock, authorization: authorization, subscription: subscription);
        subscription.Items.Add(item.Id, item);
        var values = new[]
        {
            new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "first", clock.GetUtcNow().UtcDateTime, default, 10),
            new UaEvent(UaNodeIds.BaseEventType, restricted.NodeId, "denied", clock.GetUtcNow().UtcDateTime, default, 20),
            new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "\ud800", clock.GetUtcNow().UtcDateTime, default, 30)
        };
        if (refresh)
        {
            var prefix = new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "before-refresh",
                clock.GetUtcNow().UtcDateTime, default, 40);
            item.QueueEvent(prefix);
            item.BeginConditionRefresh(item.PrepareConditionRefresh(values, 5));
        }
        else foreach (var value in values) Assert.That(item.QueueEvent(value), Is.True);
        granted = false;
        Assert.Throws<EncoderFallbackException>(() => subscription.Publish(clock.GetUtcNow().UtcDateTime, options));
        Assert.That(subscription.AvailableSequences(), Is.Empty);
        granted = true;
        var revised = EventItem(1, 5).RequestedParameters;
        revised.Filter = UaMessageEncoding.EncodeExtension(new EventFilter
        {
            SelectClauses = new[] { new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType,
                AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, "Severity") } } }
        });
        item.Configure(revised, TimestampsToReturn.Neither, subscription.PublishingInterval, options);
        var message = subscription.Publish(clock.GetUtcNow().UtcDateTime, options);
        var events = ((EventNotificationList)UaMessageEncoding.DecodeExtension(message.NotificationData!.Single())!).Events!;
        Assert.That(events.Select(static value => value.EventFields!.Single().GetUInt16()),
            Is.EqualTo(refresh ? new ushort[] { 40, 1, 10, 30, 1 } : new ushort[] { 10, 30 }));
        Assert.That(item.HasNotifications, Is.False);
        Assert.That(item.RefreshSlots, Is.Zero);
    }

    /// <summary>异常清理压缩普通环后，前置及尾随溢出标记仍停留在原来的相对边界。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void FailedPublicationPreservesOverflowAroundRejectedEvent(bool discardOldest)
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publish-rejected-overflow");
        var options = new UaSubscriptionOptions();
        var subscription = new UaSubscriptionState(1, default, Request(), options, clock.GetTimestamp());
        var granted = true;
        var restricted = new UaNode(new UaNodeId("restricted", 1), NodeClass.Object, new UaQualifiedName(1, "Restricted"),
            default, options: new UaNodeOptions
            { ContextAccess = (_, _) => granted ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied });
        space.AddNode(restricted);
        var authorization = new UaAuthorizationContext(space, null,
            new UaAuthenticatedUser(UserTokenType.UserName, "receiver", "urn:publish-client", new UaNodeId("session")),
            MessageSecurityMode.SignAndEncrypt, clock);
        Assert.That(space.TryGetNode(UaNodeIds.Server, out var server), Is.True);
        var request = EventItem(1, 3);
        request.RequestedParameters.DiscardOldest = discardOldest;
        var item = new UaMonitoredItemState(1, server!, space, request, TimestampsToReturn.Neither,
            subscription.PublishingInterval, options, clock, authorization: authorization, subscription: subscription);
        subscription.Items.Add(item.Id, item);
        var discarded = new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "overflowed",
            clock.GetUtcNow().UtcDateTime, default, 40);
        if (discardOldest) item.QueueEvent(discarded);
        item.QueueEvent(new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "first", clock.GetUtcNow().UtcDateTime, default, 10));
        item.QueueEvent(new UaEvent(UaNodeIds.BaseEventType, restricted.NodeId, "denied", clock.GetUtcNow().UtcDateTime, default, 20));
        item.QueueEvent(new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "\ud800", clock.GetUtcNow().UtcDateTime, default, 30));
        if (!discardOldest) item.QueueEvent(discarded);
        granted = false;
        Assert.Throws<EncoderFallbackException>(() => subscription.Publish(clock.GetUtcNow().UtcDateTime, options));
        granted = true;
        var revised = request.RequestedParameters;
        revised.Filter = UaMessageEncoding.EncodeExtension(new EventFilter
        {
            SelectClauses = new[] { new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType,
                AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, "Severity") } } }
        });
        item.Configure(revised, TimestampsToReturn.Neither, subscription.PublishingInterval, options);
        var message = subscription.Publish(clock.GetUtcNow().UtcDateTime, options);
        var events = ((EventNotificationList)UaMessageEncoding.DecodeExtension(message.NotificationData!.Single())!).Events!;
        Assert.That(events.Select(static value => value.EventFields!.Single().GetUInt16()),
            Is.EqualTo(discardOldest ? new ushort[] { 1, 10, 30 } : new ushort[] { 10, 30, 1 }));
        Assert.That(item.HasNotifications, Is.False);
    }

    /// <summary>外层失败发生在重传提交之后，保活继续公布未知序号，减小未来批次不会重写原缓存。</summary>
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task OuterResponseFailureRetainsCommittedRetransmission(bool events, bool messageLimit)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock)
        {
            Limits = new UaEncodingLimits(maxMessageLength: 64 * 1024, maxByteStringLength: messageLimit ? 64 * 1024 : 4096)
        };
        var id = new UaNodeId("body", 1);
        var node = new UaNode(id, NodeClass.Variable, new UaQualifiedName(1, "Body"), new UaLocalizedText("Body"),
            UaNodeIds.ByteString, value: new UaDataValue(new UaVariant(UaBuiltInType.ByteString, new byte[3000])));
        server.AddressSpace.AddNode(node);
        var endpoint = Endpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient
        {
            Limits = messageLimit ? new UaEncodingLimits(maxMessageLength: 4096, maxByteStringLength: 4096) : UaEncodingLimits.Default
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var subscription = (await client.CreateSubscriptionAsync(Request(), timeout.Token)).SubscriptionId;
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = events ? new[] { EventItem(1, 2) } : new[] { DataItem(id, 1), DataItem(id, 2) }
        }, timeout.Token);
        Assert.That(created.Results!.All(static result => result.StatusCode == UaStatusCodes.Good), Is.True);
        if (events)
        {
            var value = new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, new string('x', 3000),
                clock.GetUtcNow().UtcDateTime, new UaLocalizedText("message"), UaEvent.MinimumSeverity);
            Assert.That(server.ReportEvent(value), Is.EqualTo(1));
            Assert.That(server.ReportEvent(value), Is.EqualTo(1));
        }
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var exception = await Assert.ThrowsAsync<UaException>(async () => await client.PublishAsync(new PublishRequest(), timeout.Token));
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadResponseTooLarge));
        var repeated = await Assert.ThrowsAsync<UaException>(async () => await client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription,
            RetransmitSequenceNumber = 1
        }, timeout.Token));
        Assert.That(repeated!.StatusCode, Is.EqualTo(UaStatusCodes.BadResponseTooLarge));
        await client.ModifySubscriptionAsync(new ModifySubscriptionRequest
        {
            SubscriptionId = subscription,
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 10,
            MaxNotificationsPerPublish = 1
        }, timeout.Token);
        clock.Advance(TimeSpan.FromMilliseconds(200));
        server.Subscriptions.ProcessDueWork();
        var first = await client.PublishAsync(new PublishRequest(), timeout.Token);
        Assert.That(first.NotificationMessage.NotificationData, Is.Empty);
        Assert.That(first.NotificationMessage.SequenceNumber, Is.EqualTo(2));
        Assert.That(first.AvailableSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
        Assert.That(first.MoreNotifications, Is.False);
        clock.Advance(TimeSpan.FromMilliseconds(200));
        server.Subscriptions.ProcessDueWork();
        var acknowledged = await client.PublishAsync(new PublishRequest
        {
            SubscriptionAcknowledgements = new[] { new SubscriptionAcknowledgement { SubscriptionId = subscription, SequenceNumber = 1 } }
        }, timeout.Token);
        Assert.That(acknowledged.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(acknowledged.AvailableSequenceNumbers, Is.Empty);
    }

    /// <summary>固定周期与足够生存期，使编码边界不被保活或过期掩盖。</summary>
    private static CreateSubscriptionRequest Request() => new()
    {
        RequestedPublishingInterval = 20,
        RequestedLifetimeCount = 300,
        RequestedMaxKeepAliveCount = 10,
        PublishingEnabled = true,
        MaxNotificationsPerPublish = 10
    };

    /// <summary>每个独立数据项保留一个初始通知，句柄可验证原发布次序。</summary>
    private static MonitoredItemCreateRequest DataItem(UaNodeId id, uint handle) => new()
    {
        ItemToMonitor = new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value },
        MonitoringMode = MonitoringMode.Reporting,
        RequestedParameters = new MonitoringParameters { ClientHandle = handle, QueueSize = 1, SamplingInterval = 20 }
    };

    /// <summary>事件只投影原来源名，避免额外字段影响所测字节边界。</summary>
    private static MonitoredItemCreateRequest EventItem(uint handle, uint queue) => new()
    {
        ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
        MonitoringMode = MonitoringMode.Reporting,
        RequestedParameters = new MonitoringParameters
        {
            ClientHandle = handle,
            QueueSize = queue,
            DiscardOldest = true,
            Filter = UaMessageEncoding.EncodeExtension(new EventFilter
            {
                SelectClauses = new[] { new SimpleAttributeOperand
                {
                    TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value,
                    BrowsePath = new[] { new UaQualifiedName(0, "SourceName") }
                } }
            })
        }
    };

    /// <summary>监听器仅用于取得本用例的空闲端口，不共享固定服务地址。</summary>
    private static string Endpoint()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return "opc.tcp://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
