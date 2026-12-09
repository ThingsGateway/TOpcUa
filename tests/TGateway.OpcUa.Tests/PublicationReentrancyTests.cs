using System;
using System.Linq;
using System.Text;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>授权同步回调中的嵌套发布必须保持单项归属、消息序号及失败回滚。</summary>
public sealed class PublicationReentrancyTests
{
    /// <summary>三个项覆盖首项、已收集一项及最后一项授权回调中的重入。</summary>
    private const int ItemCount = 3;

    /// <summary>当前授权项及先前预览项归外层，内层只交付其余队列且不重复返回。</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void DataAuthorizationPartitionsReservedItems(int callbackIndex)
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publish-reentrant-data");
        var options = new UaSubscriptionOptions();
        var state = Create(clock, options);
        var armed = false;
        NotificationMessage? nested = null;
        AddData(space, state, clock, options, index =>
        {
            if (armed && index == callbackIndex)
            {
                armed = false;
                nested = state.Publish(clock.GetUtcNow().UtcDateTime, options);
            }
        });
        armed = true;
        var outer = state.Publish(clock.GetUtcNow().UtcDateTime, options);
        Assert.That(nested, Is.Not.Null);
        Assert.That(Handles(outer), Is.EqualTo(Enumerable.Range(1, callbackIndex + 1).Select(static value => (uint)value)));
        Assert.That(Handles(nested!), Is.EqualTo(Enumerable.Range(callbackIndex + 2, ItemCount - callbackIndex - 1).Select(static value => (uint)value)));
        Assert.That(state.HasNotifications(), Is.False);
        Assert.That(state.AvailableSequences().Distinct().Count(), Is.EqualTo(callbackIndex == ItemCount - 1 ? 1 : 2));
        Assert.That(Handles(state.Republish(outer.SequenceNumber)), Is.EqualTo(Handles(outer)));
        Assert.That(state.Publish(clock.GetUtcNow().UtcDateTime, options).NotificationData, Is.Empty);
    }

    /// <summary>内层成功、外层编码失败时只保留外层通知，修复原输入后沿用未消费序号。</summary>
    [Test]
    public void OuterEncodingFailurePreservesOnlyOuterValues()
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publish-reentrant-outer-failure");
        var options = new UaSubscriptionOptions();
        var state = Create(clock, options);
        var armed = false;
        NotificationMessage? nested = null;
        var nodes = AddData(space, state, clock, options, index =>
        {
            if (armed && index == 0)
            {
                armed = false;
                nested = state.Publish(clock.GetUtcNow().UtcDateTime, options);
            }
        }, poisonIndex: 0);
        armed = true;
        Assert.Throws<EncoderFallbackException>(() => state.Publish(clock.GetUtcNow().UtcDateTime, options));
        Assert.That(Handles(nested!), Is.EqualTo(new uint[] { 2, 3 }));
        Assert.That(state.Items[1].HasNotifications, Is.True);
        Assert.That(state.Items[2].HasNotifications, Is.False);
        Assert.That(state.Items[3].HasNotifications, Is.False);
        Assert.That(state.AvailableSequences(), Is.EqualTo(new[] { nested!.SequenceNumber }));
        ReplacePoison(nodes[0], state.Items[1], clock);
        var retry = state.Publish(clock.GetUtcNow().UtcDateTime, options);
        Assert.That(Handles(retry), Is.EqualTo(new uint[] { 1 }));
        Assert.That(retry.SequenceNumber, Is.EqualTo(nested.SequenceNumber + 1));
        Assert.That(state.HasNotifications(), Is.False);
    }

    /// <summary>内层编码失败后释放全部借用，外层仍能交付未提交的合法通知。</summary>
    [Test]
    public void NestedEncodingFailureReleasesUncommittedItems()
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publish-reentrant-inner-failure");
        var options = new UaSubscriptionOptions();
        var state = Create(clock, options);
        var armed = false;
        UaNode[]? nodes = null;
        nodes = AddData(space, state, clock, options, index =>
        {
            if (!armed || index != 0) return;
            armed = false;
            Assert.Throws<EncoderFallbackException>(() => state.Publish(clock.GetUtcNow().UtcDateTime, options));
            Assert.That(state.Items[2].HasNotifications, Is.True);
            Assert.That(state.Items[3].HasNotifications, Is.True);
            ReplacePoison(nodes![2], state.Items[3], clock);
        }, poisonIndex: 2);
        armed = true;
        var outer = state.Publish(clock.GetUtcNow().UtcDateTime, options);
        Assert.That(Handles(outer), Is.EqualTo(new uint[] { 1, 2, 3 }));
        Assert.That(outer.SequenceNumber, Is.EqualTo(1));
        Assert.That(state.AvailableSequences(), Is.EqualTo(new uint[] { 1 }));
        Assert.That(state.HasNotifications(), Is.False);
    }

    /// <summary>内层触发已被外层保留的Sampling项，同轮投影或失败后的重试都不能丢失该资格。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void NestedTriggerActivatesReservedSamplingItem(bool failOuter)
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publish-reentrant-trigger");
        var options = new UaSubscriptionOptions();
        var state = Create(clock, options);
        var armed = false;
        NotificationMessage? nested = null;
        var nodes = AddData(space, state, clock, options, index =>
        {
            if (!armed || index != 0) return;
            armed = false;
            nested = state.Publish(clock.GetUtcNow().UtcDateTime, options);
        }, poisonIndex: failOuter ? 0 : -1);
        state.Items[1].SetMode(MonitoringMode.Sampling);
        state.Items[2].Links.Add(1);
        armed = true;
        NotificationMessage outer;
        if (failOuter)
        {
            Assert.Throws<EncoderFallbackException>(() => state.Publish(clock.GetUtcNow().UtcDateTime, options));
            Assert.That(state.Items[1].Triggered, Is.True);
            nodes[0].UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.String, "repaired")));
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(state.Items[1].Sample(clock, clock.GetTimestamp()), Is.True);
            outer = state.Publish(clock.GetUtcNow().UtcDateTime, options);
        }
        else outer = state.Publish(clock.GetUtcNow().UtcDateTime, options);
        Assert.That(Handles(nested!), Is.EqualTo(new uint[] { 2, 3 }));
        Assert.That(Handles(outer), Is.EqualTo(new uint[] { 1 }));
        Assert.That(state.Items[1].Triggered, Is.False);
        Assert.That(state.HasNotifications(), Is.False);
    }

    /// <summary>重入返回后的动态拒绝重建状态通知，不能继续编码外层旧正文。</summary>
    [Test]
    public void NestedAuthorizationDenialReplacesOuterPayload()
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publish-reentrant-denial");
        var options = new UaSubscriptionOptions();
        var state = Create(clock, options);
        var armed = false;
        NotificationMessage? nested = null;
        AddData(space, state, clock, options, index =>
        {
            if (!armed || index != 0) return;
            armed = false;
            nested = state.Publish(clock.GetUtcNow().UtcDateTime, options);
            throw new UaException(UaStatusCodes.BadUserAccessDenied, "The current value is no longer accessible.");
        });
        armed = true;
        var outer = state.Publish(clock.GetUtcNow().UtcDateTime, options);
        Assert.That(Handles(nested!), Is.EqualTo(new uint[] { 2, 3 }));
        var change = ((DataChangeNotification)UaMessageEncoding.DecodeExtension(outer.NotificationData![0])!).MonitoredItems!.Single();
        Assert.That(change.ClientHandle, Is.EqualTo(1));
        Assert.That(change.Value.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(change.Value.Value, Is.Null);
    }

    /// <summary>最终就绪扫描在授权期间保留正在检查的项，内层只交付尚未检查的剩余通知。</summary>
    [Test]
    public void ReadinessAuthorizationDoesNotPublishItsOwnItem()
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publish-reentrant-ready");
        var options = new UaSubscriptionOptions();
        var state = Create(clock, options);
        var armed = false;
        var checks = 0;
        NotificationMessage? nested = null;
        AddData(space, state, clock, options, index =>
        {
            if (armed && index == 0 && ++checks == 2)
            {
                armed = false;
                nested = state.Publish(clock.GetUtcNow().UtcDateTime, options);
            }
        });
        state.Revise(20, 300, 10, 1, 0, options, clock.GetTimestamp());
        armed = true;
        var outer = state.Publish(clock.GetUtcNow().UtcDateTime, options);
        Assert.That(Handles(outer), Is.EqualTo(new uint[] { 1 }));
        Assert.That(Handles(nested!), Is.EqualTo(new uint[] { 2 }));
        Assert.That(Handles(state.Publish(clock.GetUtcNow().UtcDateTime, options)), Is.EqualTo(new uint[] { 3 }));
        Assert.That(state.HasNotifications(), Is.False);
    }

    /// <summary>来源、类型和实例授权回调都不能让内层重复消费正在预览的同一事件。</summary>
    [TestCase("source")]
    [TestCase("type")]
    [TestCase("instance")]
    public void EventAuthorizationPreservesCursorOwnership(string boundary)
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publish-reentrant-event");
        var options = new UaSubscriptionOptions();
        var state = Create(clock, options);
        var armed = false;
        NotificationMessage? nested = null;
        var source = Node("source", NodeClass.Object);
        var type = Node("type", NodeClass.ObjectType);
        var instance = Node("instance", NodeClass.Object);
        space.AddNode(source);
        space.AddNode(type);
        space.AddNode(instance);
        space.AddReference(UaNodeIds.BaseEventType, UaNodeIds.HasSubtype, type.NodeId);
        var authorization = Authorization(space, clock);
        Assert.That(space.TryGetNode(UaNodeIds.Server, out var server), Is.True);
        var filter = UaMessageEncoding.EncodeExtension(new EventFilter
        {
            SelectClauses = new[] { new SimpleAttributeOperand
            {
                TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value,
                BrowsePath = new[] { new UaQualifiedName(0, "SourceName") }
            } }
        });
        var item = new UaMonitoredItemState(1, server!, space, new MonitoredItemCreateRequest
        {
            ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
            MonitoringMode = MonitoringMode.Reporting,
            RequestedParameters = new MonitoringParameters { ClientHandle = 1, QueueSize = 2, Filter = filter }
        }, TimestampsToReturn.Neither, 20, options, clock, authorization: authorization, subscription: state);
        state.Items.Add(1, item);
        for (var index = 0; index < 2; index++)
            Assert.That(item.QueueEvent(new UaEvent(type.NodeId, source.NodeId, "event-" + index,
                clock.GetUtcNow().UtcDateTime, default, UaEvent.MinimumSeverity, instanceId: instance.NodeId)), Is.True);
        armed = true;
        var outer = state.Publish(clock.GetUtcNow().UtcDateTime, options);
        Assert.That(nested, Is.Not.Null);
        Assert.That(nested!.NotificationData, Is.Empty);
        var values = ((EventNotificationList)UaMessageEncoding.DecodeExtension(outer.NotificationData![0])!).Events!;
        Assert.That(values.Select(static value => value.EventFields![0].Value), Is.EqualTo(new[] { "event-0", "event-1" }));
        Assert.That(state.HasNotifications(), Is.False);

        /// <summary>三个真实模型边界共用回调，只有指定身份在发布阶段重入。</summary>
        UaNode Node(string name, NodeClass nodeClass) => new(new UaNodeId(name, 1), nodeClass,
            new UaQualifiedName(1, name), default, options: new UaNodeOptions
            {
                ContextAccess = (_, _) =>
                {
                    if (armed && boundary == name)
                    {
                        armed = false;
                        nested = state.Publish(clock.GetUtcNow().UtcDateTime, options);
                    }
                    return UaStatusCodes.Good;
                }
            });
    }

    /// <summary>使用三个真实变量及其节点授权回调，不依赖授权实现的调用次数。</summary>
    private static UaNode[] AddData(UaAddressSpace space, UaSubscriptionState state, HandshakeClock clock,
        UaSubscriptionOptions options, Action<int> onAccess, int poisonIndex = -1)
    {
        var nodes = new UaNode[ItemCount];
        var authorization = Authorization(space, clock);
        for (var index = 0; index < nodes.Length; index++)
        {
            var itemIndex = index;
            var node = new UaNode(new UaNodeId("data-" + index, 1), NodeClass.Variable,
                new UaQualifiedName(1, "Data"), default, UaNodeIds.String,
                new UaDataValue(new UaVariant(UaBuiltInType.String, index == poisonIndex ? "\ud800" : "value-" + index)),
                options: new UaNodeOptions { ContextAccess = (_, _) => { onAccess(itemIndex); return UaStatusCodes.Good; } });
            space.AddNode(node);
            nodes[index] = node;
            var handle = (uint)index + 1;
            var item = new UaMonitoredItemState(handle, node, space, new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = node.NodeId, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = handle, QueueSize = 1 }
            }, TimestampsToReturn.Neither, 20, options, clock, authorization: authorization, subscription: state);
            state.Items.Add(handle, item);
            Assert.That(item.Sample(clock, clock.GetTimestamp()), Is.True);
        }
        return nodes;
    }

    /// <summary>修复调用方提供的非法文本，通过既有监控模式重建该项的新一代输入。</summary>
    private static void ReplacePoison(UaNode node, UaMonitoredItemState item, HandshakeClock clock)
    {
        item.SetMode(MonitoringMode.Disabled);
        node.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.String, "repaired")));
        item.SetMode(MonitoringMode.Reporting);
        Assert.That(item.Sample(clock, clock.GetTimestamp()), Is.True);
    }

    /// <summary>固定本地身份只启用真实节点授权，不依赖网络和角色目录。</summary>
    private static UaAuthorizationContext Authorization(UaAddressSpace space, HandshakeClock clock)
        => new(space, null, new UaAuthenticatedUser(UserTokenType.UserName, "reader", "urn:reader", new UaNodeId("session")),
            MessageSecurityMode.SignAndEncrypt, clock);

    /// <summary>本测试固定批次上限，便于区分内外层各自负责的队列。</summary>
    private static UaSubscriptionState Create(HandshakeClock clock, UaSubscriptionOptions options)
        => new(1, new UaNodeId("session"), new CreateSubscriptionRequest
        { PublishingEnabled = true, MaxNotificationsPerPublish = ItemCount }, options, clock.GetTimestamp());

    /// <summary>解码已交付的数据句柄，保活没有数据正文。</summary>
    private static uint[] Handles(NotificationMessage message)
        => message.NotificationData is not { Length: > 0 } ? Array.Empty<uint>()
            : ((DataChangeNotification)UaMessageEncoding.DecodeExtension(message.NotificationData[0])!).MonitoredItems!
                .Select(static value => value.ClientHandle).ToArray();
}
