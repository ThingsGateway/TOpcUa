using System;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>验证发布临时选择目录不会让普通数据项承担完整事件游标的分配成本。</summary>
public sealed class PublicationSelectionAllocationTests
{
    /// <summary>固定选择目录规模，覆盖连续存储的多个扩容边界。</summary>
    private const int ItemCount = 256;

    /// <summary>重复窗口摊薄首次运行工作，完整输出在计量后验证。</summary>
    private const int Iterations = 32;

    /// <summary>密集普通数据通知只使用紧凑选择状态，仍返回完整顺序及独占正文。</summary>
    [Test]
    public void DenseDataSelectionDoesNotAllocateEventStateForEveryItem()
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publication-dense-data");
        var options = new UaSubscriptionOptions();
        var state = new UaSubscriptionState(1, default, new CreateSubscriptionRequest
        {
            PublishingEnabled = true, MaxNotificationsPerPublish = ItemCount
        }, options, clock.GetTimestamp());
        var nodes = new UaNode[ItemCount];
        var items = new UaMonitoredItemState[ItemCount];
        for (var index = 0; index < ItemCount; index++)
        {
            var id = new UaNodeId("value-" + index, 1);
            nodes[index] = new UaNode(id, NodeClass.Variable, new UaQualifiedName(1, "Value"), default,
                UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(0)));
            space.AddNode(nodes[index]);
            var handle = (uint)index + 1;
            items[index] = new UaMonitoredItemState(handle, nodes[index], space, new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = handle, QueueSize = 1 }
            }, TimestampsToReturn.Neither, options.MinimumInterval, options, clock, subscription: state);
            state.Items.Add(handle, items[index]);
        }
        NotificationMessage? message = null;
        long allocated = 0;
        for (var iteration = 0; iteration < Iterations * 2; iteration++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            for (var index = 0; index < ItemCount; index++)
            {
                nodes[index].UpdateValue(new UaDataValue(UaVariant.FromInt32(iteration)));
                Assert.That(items[index].Sample(clock, clock.GetTimestamp()), Is.True);
            }
            var before = GC.GetAllocatedBytesForCurrentThread();
            message = state.Publish(clock.GetUtcNow().UtcDateTime, options);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            if (iteration >= Iterations) allocated += bytes;
            Assert.That(state.Acknowledge(message.SequenceNumber), Is.EqualTo(UaStatusCodes.Good));
        }
        Assert.That(allocated, Is.LessThan(Iterations * 30000L), "Ordinary data publication allocated an oversized selection directory.");
        var result = (DataChangeNotification)UaMessageEncoding.DecodeExtension(message!.NotificationData![0])!;
        Assert.That(result.MonitoredItems, Has.Length.EqualTo(ItemCount));
        for (var index = 0; index < ItemCount; index++)
        {
            Assert.That(result.MonitoredItems![index].ClientHandle, Is.EqualTo((uint)index + 1));
            Assert.That(result.MonitoredItems[index].Value.Value!.Value.GetInt32(), Is.EqualTo(Iterations * 2 - 1));
        }
    }

    /// <summary>无通知事件项参与保活扫描时不创建短命游标，保活序号保持未消费。</summary>
    [Test]
    public void EmptyEventItemsDoNotAllocatePublicationCursors()
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publication-empty-events");
        var options = new UaSubscriptionOptions();
        var state = new UaSubscriptionState(1, default, new CreateSubscriptionRequest
        {
            PublishingEnabled = true
        }, options, clock.GetTimestamp());
        Assert.That(space.TryGetNode(UaNodeIds.Server, out var source), Is.True);
        var filter = UaMessageEncoding.EncodeExtension(new EventFilter
        {
            SelectClauses = new[] { new SimpleAttributeOperand
            {
                TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value,
                BrowsePath = new[] { new UaQualifiedName(0, "SourceName") }
            } }
        });
        for (var index = 0; index < ItemCount; index++)
        {
            var handle = (uint)index + 1;
            state.Items.Add(handle, new UaMonitoredItemState(handle, source!, space, new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = handle, QueueSize = 1, Filter = filter }
            }, TimestampsToReturn.Neither, options.MinimumInterval, options, clock, subscription: state));
        }
        for (var iteration = 0; iteration < Iterations; iteration++) state.Publish(clock.GetUtcNow().UtcDateTime, options);
        var before = GC.GetAllocatedBytesForCurrentThread();
        NotificationMessage? message = null;
        for (var iteration = 0; iteration < Iterations; iteration++) message = state.Publish(clock.GetUtcNow().UtcDateTime, options);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.LessThan(Iterations * 128L), "Empty event items created per-item publication state.");
        Assert.That(message!.NotificationData, Is.Empty);
        Assert.That(message.SequenceNumber, Is.EqualTo(1));
    }

    /// <summary>前轮未选择的早期项被动态撤权后，后继轮次按原顺序插入拒绝状态且不重复消费其它项。</summary>
    [Test]
    public void LateAuthorizationChangePreservesSparseSelectionOrder()
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:publication-sparse-authorization");
        var options = new UaSubscriptionOptions();
        var state = new UaSubscriptionState(1, default, new CreateSubscriptionRequest
        {
            PublishingEnabled = true
        }, options, clock.GetTimestamp());
        var granted = true;
        var publishing = false;
        var nodes = new[]
        {
            new UaNode(new UaNodeId("first", 1), NodeClass.Variable, new UaQualifiedName(1, "First"), default,
                UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(10)), options: new UaNodeOptions
                { ContextAccess = (_, _) => granted ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied }),
            new UaNode(new UaNodeId("second", 1), NodeClass.Variable, new UaQualifiedName(1, "Second"), default,
                UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(20))),
            new UaNode(new UaNodeId("third", 1), NodeClass.Variable, new UaQualifiedName(1, "Third"), default,
                UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(30)), options: new UaNodeOptions
                {
                    ContextAccess = (_, _) =>
                    {
                        if (publishing) granted = false;
                        return UaStatusCodes.Good;
                    }
                })
        };
        var authorization = new UaAuthorizationContext(space, null,
            new UaAuthenticatedUser(UserTokenType.UserName, "receiver", "urn:publication-client", new UaNodeId("session")),
            MessageSecurityMode.SignAndEncrypt, clock);
        for (var index = 0; index < nodes.Length; index++)
        {
            space.AddNode(nodes[index]);
            var handle = (uint)index + 1;
            var item = new UaMonitoredItemState(handle, nodes[index], space, new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = nodes[index].NodeId, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = handle, QueueSize = 4 }
            }, TimestampsToReturn.Neither, options.MinimumInterval, options, clock, authorization: authorization, subscription: state);
            state.Items.Add(handle, item);
            Assert.That(item.Sample(clock, clock.GetTimestamp()), Is.True);
        }
        var initial = state.Publish(clock.GetUtcNow().UtcDateTime, options);
        Assert.That(state.Acknowledge(initial.SequenceNumber), Is.EqualTo(UaStatusCodes.Good));
        for (var sample = 1; sample <= 2; sample++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            for (var index = 1; index < nodes.Length; index++)
            {
                nodes[index].UpdateValue(new UaDataValue(UaVariant.FromInt32((index + 1) * 10 + sample)));
                Assert.That(state.Items[(uint)index + 1].Sample(clock, clock.GetTimestamp()), Is.True);
            }
        }
        publishing = true;
        var message = state.Publish(clock.GetUtcNow().UtcDateTime, options);
        var changes = ((DataChangeNotification)UaMessageEncoding.DecodeExtension(message.NotificationData![0])!).MonitoredItems!;
        Assert.That(changes, Has.Length.EqualTo(5));
        Assert.That(changes[0].ClientHandle, Is.EqualTo(2));
        Assert.That(changes[0].Value.Value!.Value.GetInt32(), Is.EqualTo(21));
        Assert.That(changes[1].ClientHandle, Is.EqualTo(3));
        Assert.That(changes[1].Value.Value!.Value.GetInt32(), Is.EqualTo(31));
        Assert.That(changes[2].ClientHandle, Is.EqualTo(1));
        Assert.That(changes[2].Value.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(changes[2].Value.Value, Is.Null);
        Assert.That(changes[3].ClientHandle, Is.EqualTo(2));
        Assert.That(changes[3].Value.Value!.Value.GetInt32(), Is.EqualTo(22));
        Assert.That(changes[4].ClientHandle, Is.EqualTo(3));
        Assert.That(changes[4].Value.Value!.Value.GetInt32(), Is.EqualTo(32));
        Assert.That(state.HasNotifications(), Is.False);
    }
}
