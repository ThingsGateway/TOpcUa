using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>验证所有者原位修改事件能力时的原子性、真实历史许可和已有事件监控项身份。</summary>
public sealed class EventNotifierMetadataTests
{
    /// <summary>测试模型使用业务字符串身份，实时通知单独保留客户端句柄。</summary>
    private static readonly UaNodeId Source = new("metadata-event-source", 1);

    /// <summary>识别更新前后同一个事件监控项返回的通知。</summary>
    private const uint EventHandle = 19;

    /// <summary>合法能力变化沿原实例发布，省略和重复请求不改变模型版本或摘要。</summary>
    [TestCase(NodeClass.Object)]
    [TestCase(NodeClass.View)]
    public void SupportedCapabilitiesPreserveIdentityAndAdvanceOnlyOnChange(NodeClass nodeClass)
    {
        var space = new UaAddressSpace("urn:tests:event-metadata");
        var node = new UaNode(Source, nodeClass, new(1, "Events"), new("Events"),
            eventNotifier: EventNotifierType.SubscribeToEvents);
        space.AddNode(node);
        var changes = new List<UaModelChangeSet>();
        space.ModelChanged += changes.Add;
        foreach (var flags in new[] { EventNotifierType.SubscribeToEvents | EventNotifierType.HistoryRead,
            EventNotifierType.HistoryWrite, default, EventNotifierType.SubscribeToEvents })
        {
            var version = space.ModelVersion;
            var stamp = space.ModelMutationStamp;
            var signature = space.DurableModelSignature(UaEncodingLimits.Default);
            Assert.That(space.UpdateMetadata(node, new() { EventNotifier = flags }), Is.EqualTo(UaStatusCodes.Good));
            Assert.That(space.TryGetNode(Source, out var current), Is.True);
            Assert.That(current, Is.SameAs(node));
            Assert.That(node.EventNotifier, Is.EqualTo(flags));
            Assert.That(node.Read(UaAttributeIds.EventNotifier).Value!.Value.GetByte(), Is.EqualTo((byte)flags));
            Assert.That(space.ModelVersion, Is.EqualTo(version + 1));
            Assert.That(space.ModelMutationStamp, Is.EqualTo(stamp + 1));
            Assert.That(space.DurableModelSignature(UaEncodingLimits.Default), Is.Not.EqualTo(signature));
            Assert.That(changes[^1].Changes, Is.Empty);
            Assert.That(space.UpdateMetadata(node, new() { EventNotifier = flags }), Is.EqualTo(UaStatusCodes.Good));
            Assert.That(space.UpdateMetadata(node, new()), Is.EqualTo(UaStatusCodes.Good));
            Assert.That(space.ModelVersion, Is.EqualTo(version + 1));
            Assert.That(space.ModelMutationStamp, Is.EqualTo(stamp + 1));
            Assert.That(node.Read(UaAttributeIds.WriteMask).Value!.Value.GetUInt32(), Is.Zero);
        }
        Assert.That(changes, Has.Count.EqualTo(4));
    }

    /// <summary>所有保留位均拒绝，且同一请求中原本合法的名称不能先行提交。</summary>
    [TestCase(NodeClass.Object)]
    [TestCase(NodeClass.View)]
    public void ReservedBitsDoNotCommitOtherMetadata(NodeClass nodeClass)
    {
        var space = new UaAddressSpace("urn:tests:event-metadata-invalid");
        var node = new UaNode(Source, nodeClass, new(1, "Events"), new("Original"),
            eventNotifier: EventNotifierType.SubscribeToEvents);
        space.AddNode(node);
        var allowed = EventNotifierType.SubscribeToEvents | EventNotifierType.HistoryRead | EventNotifierType.HistoryWrite;
        var version = space.ModelVersion;
        var stamp = space.ModelMutationStamp;
        var signature = space.DurableModelSignature(UaEncodingLimits.Default);
        for (var bit = 1; bit <= byte.MaxValue; bit <<= 1)
        {
            if (((EventNotifierType)bit & allowed) != 0) continue;
            Assert.That(space.UpdateMetadata(node, new()
            {
                DisplayName = new("Rejected"),
                EventNotifier = allowed | (EventNotifierType)bit
            }), Is.EqualTo(UaStatusCodes.BadOutOfRange));
            Assert.That(node.DisplayName, Is.EqualTo(new UaLocalizedText("Original")));
            Assert.That(node.EventNotifier, Is.EqualTo(EventNotifierType.SubscribeToEvents));
            Assert.That(space.ModelVersion, Is.EqualTo(version));
            Assert.That(space.ModelMutationStamp, Is.EqualTo(stamp));
            Assert.That(space.DurableModelSignature(UaEncodingLimits.Default), Is.EqualTo(signature));
        }
    }

    /// <summary>事件能力仅属于对象和视图，其他类别即使显式清零也不能接受该属性。</summary>
    [TestCase(NodeClass.Variable)]
    [TestCase(NodeClass.VariableType)]
    [TestCase(NodeClass.ObjectType)]
    [TestCase(NodeClass.ReferenceType)]
    [TestCase(NodeClass.Method)]
    [TestCase(NodeClass.DataType)]
    public void OtherNodeClassesRejectEventMetadataAtomically(NodeClass nodeClass)
    {
        var space = new UaAddressSpace("urn:tests:event-metadata-class");
        var node = new UaNode(Source, nodeClass, new(1, "Original"), new("Original"));
        space.AddNode(node);
        var version = space.ModelVersion;
        Assert.That(space.UpdateMetadata(node, new() { DisplayName = new("Rejected"), EventNotifier = default(EventNotifierType) }),
            Is.EqualTo(UaStatusCodes.BadAttributeIdInvalid));
        Assert.That(node.DisplayName, Is.EqualTo(new UaLocalizedText("Original")));
        Assert.That(space.ModelVersion, Is.EqualTo(version));
    }

    /// <summary>取消和同编号替换后保留旧句柄隔离，不能把新实例的能力或名称改掉。</summary>
    [Test]
    public void CanceledAndStaleOwnersCannotChangeCapabilities()
    {
        var space = new UaAddressSpace("urn:tests:event-metadata-owner");
        var original = new UaNode(Source, NodeClass.Object, new(1, "Events"), new("Original"));
        space.AddNode(original);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => space.UpdateMetadata(original,
            new() { EventNotifier = EventNotifierType.HistoryRead, DisplayName = new("Canceled") }, cancellationToken: cancellation.Token));
        Assert.That(original.EventNotifier, Is.EqualTo(default(EventNotifierType)));
        Assert.That(original.DisplayName, Is.EqualTo(new UaLocalizedText("Original")));
        var replacement = new UaNode(Source, NodeClass.Object, new(1, "Events"), new("Replacement"));
        space.ApplyUpdate(new(removedNodes: new[] { Source }, addedNodes: new[] { replacement }));
        Assert.That(space.UpdateMetadata(original, new() { EventNotifier = EventNotifierType.HistoryRead }),
            Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(replacement.EventNotifier, Is.EqualTo(default(EventNotifierType)));
        Assert.That(replacement.DisplayName, Is.EqualTo(new UaLocalizedText("Replacement")));
        Assert.That(space.UpdateMetadata(replacement, new() { EventNotifier = EventNotifierType.HistoryRead }), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>标准Server原位开启和撤回事件历史，原实时监控项继续通知，旧续点按现有许可边界释放。</summary>
    [Test]
    public async Task StandardServerKeepsLiveSubscriptionAndEnforcesHistoryCapability()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var clock = new HandshakeClock();
        using var store = new UaMemoryHistoryStore();
        var probe = new HistoryProviderProbe(store);
        await using var server = new UaServer(timeProvider: clock)
        {
            HistoryStore = probe,
            HistoryOptions = new UaHistoryOptions { PageSize = 1 }
        };
        Assert.That(server.AddressSpace.TryGetNode(UaNodeIds.Server, out var node), Is.True);
        Assert.That(node!.EventNotifier, Is.EqualTo(EventNotifierType.SubscribeToEvents));
        var rows = new[] { HistoryEventTests.Row(1, 1, 100, "first"), HistoryEventTests.Row(2, 2, 200, "second") };
        foreach (var row in rows) row.EventFields![4] = new(UaBuiltInType.NodeId, UaNodeIds.Server);
        Assert.That((await store.UpdateEventsAsync(new()
        {
            NodeId = UaNodeIds.Server,
            PerformInsertReplace = PerformUpdateType.Insert,
            Filter = HistoryEventTests.Filter(),
            EventData = rows
        }, HistoryStoreTests.Context, server.AddressSpace, timeout.Token)).OperationResults,
            Is.All.EqualTo(UaStatusCodes.GoodEntryInserted));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var subscription = (await client.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 100,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }, timeout.Token)).SubscriptionId;
        var filter = new EventFilter
        {
            SelectClauses = new[] { HistoryEventTests.Field("Message") },
            WhereClause = new()
            {
                Elements = new[] { new ContentFilterElement { FilterOperator = FilterOperator.Equals,
                FilterOperands = new[] { UaMessageEncoding.EncodeExtension(HistoryEventTests.Field("EventType")),
                    UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new(UaBuiltInType.NodeId, UaNodeIds.BaseEventType) }) } } }
            }
        };
        var created = await client.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest {
                ItemToMonitor = new() { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { ClientHandle = EventHandle,
                    QueueSize = 4, DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(filter) } } }
        }, timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        await PublishEvent(server, client, clock, "before", timeout.Token);
        Assert.That((await ReadHistory(client, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadHistoryOperationUnsupported));
        Assert.That(probe.Opened, Is.Zero);
        var supported = EventNotifierType.SubscribeToEvents | EventNotifierType.HistoryRead;
        Assert.That(server.AddressSpace.UpdateMetadata(node, new() { EventNotifier = supported }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(server.AddressSpace.TryGetNode(UaNodeIds.Server, out var current), Is.True);
        Assert.That(current, Is.SameAs(node));
        var read = await client.ReadAsync(new()
        {
            NodesToRead = new[] { new ReadValueId {
            NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier } }
        }, timeout.Token);
        Assert.That(read.Results!.Single().Value!.Value.GetByte(), Is.EqualTo((byte)supported));
        var attempted = await client.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue {
            NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier, Value = new(UaVariant.FromByte(0)) } }
        }, timeout.Token);
        Assert.That(attempted.Results, Is.EqualTo(new[] { UaStatusCodes.BadNotWritable }));
        Assert.That(node.EventNotifier, Is.EqualTo(supported));
        var first = await ReadHistory(client, timeout.Token);
        Assert.That(first.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(HistoryEventTests.Message(((HistoryEvent)UaMessageEncoding.DecodeExtension(first.HistoryData)!).Events!.Single()), Is.EqualTo("first"));
        Assert.That(first.ContinuationPoint, Is.Not.Null.And.Not.Empty);
        Assert.That(probe.Released, Is.Zero);
        Assert.That(server.AddressSpace.UpdateMetadata(node, new() { EventNotifier = EventNotifierType.SubscribeToEvents }), Is.EqualTo(UaStatusCodes.Good));
        var denied = await ReadHistory(client, timeout.Token, first.ContinuationPoint);
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadHistoryOperationUnsupported));
        Assert.That(denied.ContinuationPoint, Is.Null.Or.Empty);
        Assert.That(probe.Released, Is.EqualTo(1));
        Assert.That(server.AddressSpace.UpdateMetadata(node, new() { EventNotifier = supported }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await ReadHistory(client, timeout.Token, first.ContinuationPoint)).StatusCode,
            Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        var next = await ReadHistory(client, timeout.Token);
        var last = await ReadHistory(client, timeout.Token, next.ContinuationPoint);
        Assert.That(HistoryEventTests.Message(((HistoryEvent)UaMessageEncoding.DecodeExtension(last.HistoryData)!).Events!.Single()), Is.EqualTo("second"));
        Assert.That(last.ContinuationPoint, Is.Null.Or.Empty);
        Assert.That(probe.Released, Is.EqualTo(2));
        await PublishEvent(server, client, clock, "after", timeout.Token);
        var mode = await client.SetMonitoringModeAsync(new()
        {
            SubscriptionId = subscription,
            MonitoringMode = MonitoringMode.Reporting,
            MonitoredItemIds = new[] { created.Results!.Single().MonitoredItemId }
        }, timeout.Token);
        Assert.That(mode.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
    }

    /// <summary>使用真实Publish验证变更前后的同一事件句柄，手动时钟只控制合法发布期限。</summary>
    private static async Task PublishEvent(UaServer server, UaClient client, HandshakeClock clock, string message,
        CancellationToken cancellationToken)
    {
        Assert.That(server.ReportEvent(new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "Server",
            clock.GetUtcNow().UtcDateTime, new(message), 100)), Is.EqualTo(1));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var published = await client.PublishAsync(new(), cancellationToken);
        var events = ((EventNotificationList)UaMessageEncoding.DecodeExtension(published.NotificationMessage.NotificationData!.Single())!).Events!;
        Assert.That(events.Single().ClientHandle, Is.EqualTo(EventHandle));
        Assert.That(events.Single().EventFields!.Single().GetLocalizedText().Text, Is.EqualTo(message));
    }

    /// <summary>初次读取与继续读取均通过标准历史服务，便于验证运行时能力变化对既有Token生效。</summary>
    private static async Task<HistoryReadResult> ReadHistory(UaClient client, CancellationToken cancellationToken, byte[]? continuation = null)
        => (await client.HistoryReadAsync(new()
        {
            HistoryReadDetails = UaMessageEncoding.EncodeExtension(HistoryEventTests.Details()),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new HistoryReadValueId {
                NodeId = UaNodeIds.Server, ContinuationPoint = continuation } }
        }, cancellationToken)).Results!.Single();
}
