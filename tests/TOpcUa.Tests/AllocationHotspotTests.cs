using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>从实际类型校验、事件图和归档入口防止分配优化破坏形状、失效及独占快照。</summary>
public sealed class AllocationHotspotTests
{
    /// <summary>高扇出删除完整交付独占明细，后继小变更仍可正确通知且不能改写已交付快照。</summary>
    [Test]
    public void LargeSingleChangeKeepsSnapshotAndFollowingChangeIndependent()
    {
        const int count = 300;
        var space = new UaAddressSpace("urn:large-single-change");
        var target = AddObject(space, "target");
        var sources = new UaNodeId[count];
        for (var index = 0; index < count; index++)
        {
            sources[index] = AddObject(space, "source-" + index);
            space.AddReference(sources[index], UaNodeIds.Organizes, target);
        }
        UaModelChangeSet? previous = null;
        UaModelChangeSet? current = null;
        var notifications = 0;
        space.ModelChanged += changes =>
        {
            previous = current;
            current = changes;
            notifications++;
        };
        Assert.That(space.DeleteNode(new DeleteNodesItem { NodeId = target, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(current!.Changes.Count, Is.EqualTo(count + 1));
        var affected = new HashSet<UaNodeId>();
        foreach (var change in current.Changes)
        {
            Assert.That(affected.Add(change.Affected), Is.True);
            Assert.That(change.Verb, Is.EqualTo(change.Affected == target
                ? ModelChangeStructureVerbMask.NodeDeleted : ModelChangeStructureVerbMask.ReferenceDeleted));
        }
        foreach (var source in sources) Assert.That(affected.Contains(source), Is.True);
        Assert.That(affected.Contains(target), Is.True);
        Assert.That(space.AddReference(new AddReferencesItem
        {
            SourceNodeId = sources[0],
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(sources[1])
        }),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(notifications, Is.EqualTo(2));
        Assert.That(previous!.Changes.Count, Is.EqualTo(count + 1));
        Assert.That(current!.Version, Is.GreaterThan(previous.Version));
        Assert.That(current.Changes.Count, Is.EqualTo(2));
        foreach (var change in current.Changes) Assert.That(change.Verb, Is.EqualTo(ModelChangeStructureVerbMask.ReferenceAdded));
    }

    /// <summary>行准备回调重入编码时两份缓冲仍独占，异常归还后游标不跳过旧页且已交付正文保持稳定。</summary>
    [Test]
    public void NestedHistoryEncodingPreservesBuffersAndFailurePosition()
    {
        var timestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var first = new UaHistoryRecord(new UaDataValue(UaVariant.FromInt32(11), SourceTimestamp: timestamp));
        var second = new UaHistoryRecord(new UaDataValue(UaVariant.FromInt32(22), SourceTimestamp: timestamp));
        using var outer = new UaMemoryHistoryReader(new[] { first, second }, false);
        using var inner = new UaMemoryHistoryReader(new[] { second, first }, false);
        var outerBody = outer.ReadEncoded(2, value =>
        {
            var innerBody = inner.ReadEncoded(1, static item => item).Body;
            var nested = (HistoryData)UaMessageEncoding.DecodeExtension(innerBody)!;
            Assert.That(nested.DataValues, Has.Length.EqualTo(1));
            Assert.That(nested.DataValues![0].Value!.Value.GetInt32(), Is.EqualTo(value.Value!.Value.GetInt32() == 11 ? 22 : 11));
            return value;
        }).Body;
        using var rejected = new UaMemoryHistoryReader(new[] { first, second }, false);
        var visited = 0;
        Assert.Throws<InvalidOperationException>(() => rejected.ReadEncoded(2, value =>
            ++visited == 2 ? throw new InvalidOperationException("The row preparation failed.") : value));
        var recovered = rejected.ReadEncoded(2, static value => value).Body;
        Assert.That(recovered.Body, Is.EqualTo(outerBody.Body));
        Assert.That(((HistoryData)UaMessageEncoding.DecodeExtension(outerBody)!).DataValues,
            Is.EqualTo(new[] { first.Decode(), second.Decode() }));
    }

    /// <summary>租约归还清空整个容量，嵌套租出互不覆盖，扩容缓冲释放后不会成为常驻小缓冲。</summary>
    [Test]
    [NonParallelizable]
    public void EncodingBufferReturnClearsCapacityAndKeepsLeasesIndependent()
    {
        var first = UaMessageEncoding.RentEncodingBuffer();
        var second = UaMessageEncoding.RentEncodingBuffer();
        var next = first;
        try
        {
            Assert.That(second, Is.Not.SameAs(first));
            first.TotalMemory.Span.Fill(0x7b);
            second.TotalMemory.Span.Fill(0x5c);
            UaMessageEncoding.ReturnEncodingBuffer(first);
            next = UaMessageEncoding.RentEncodingBuffer();
            Assert.That(next, Is.SameAs(first));
            Assert.That(next.Length, Is.Zero);
            Assert.That(next.TotalMemory.Span.IndexOfAnyExcept((byte)0), Is.EqualTo(-1));
            Assert.That(second.TotalMemory.Span.IndexOfAnyExcept((byte)0x5c), Is.EqualTo(-1));
            var writer = new UaBinaryWriter(next);
            writer.WriteByteString(new byte[next.Capacity * 2]);
            Assert.That(next.Capacity, Is.GreaterThan(second.Capacity));
            UaMessageEncoding.ReturnEncodingBuffer(next);
            next = UaMessageEncoding.RentEncodingBuffer();
            Assert.That(next, Is.Not.SameAs(first));
            Assert.That(next.Capacity, Is.EqualTo(second.Capacity));
        }
        finally
        {
            UaMessageEncoding.ReturnEncodingBuffer(next);
            UaMessageEncoding.ReturnEncodingBuffer(second);
        }
    }

    /// <summary>字段路径跨越临时字符缓冲仍保留限定名、分隔符和属性身份，环境文化不能改变数字表示。</summary>
    [Test]
    public void EventFieldKeysPreserveQualifiedIdentityAcrossBufferGrowth()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            var path = new[] { new UaQualifiedName(1, "a/2:1:b"), new UaQualifiedName(ushort.MaxValue, "温度😀") };
            Assert.That(UaEvent.FieldKey(path, uint.MaxValue), Is.EqualTo("4294967295/1:7:a/2:1:b/65535:4:温度😀"));
            var longName = new string('x', 200);
            var fields = new[] { new UaEventField(new[] { new UaQualifiedName(1, longName), new UaQualifiedName(2, "y") }, UaVariant.FromInt32(42)) };
            var value = new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "server", DateTime.UnixEpoch, default, 1, fields);
            Assert.That(value.Read("13/1:200:" + longName + "/2:1:y").GetInt32(), Is.EqualTo(42));
            Assert.That(UaEvent.FieldKey(ReadOnlySpan<UaQualifiedName>.Empty, uint.MaxValue), Is.EqualTo("4294967295"));
            Assert.That(Assert.Throws<ArgumentException>(() => UaEvent.FieldKey(new[] { path[0], new UaQualifiedName(0, string.Empty) }, 13)), Is.Not.Null);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    /// <summary>无维度上限的内联标量不需要对象化，同时继续拒绝非法秩和越界矩阵。</summary>
    [Test]
    public void ScalarValidationAvoidsBoxingAndRetainsDimensionChecks()
    {
        var space = new UaAddressSpace("urn:allocation-validation");
        var value = UaVariant.FromDouble(1.25);
        for (var index = 0; index < 128; index++)
            _ = space.MatchesValue(value, UaNodeIds.Double, UaValueRanks.Scalar, null, 0);
        var start = GC.GetAllocatedBytesForCurrentThread();
        var valid = true;
        for (var index = 0; index < 1024; index++)
            valid &= space.MatchesValue(value, UaNodeIds.Double, UaValueRanks.Scalar, null, 0);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.That(valid, Is.True);
        Assert.That(allocated, Is.LessThanOrEqualTo(4096));
        Assert.That(space.MatchesValue(value, UaNodeIds.Double, UaValueRanks.OneDimension, null, 0), Is.False);
        Assert.That(space.MatchesValue(value, UaNodeIds.Double, UaValueRanks.Scalar, new uint[] { 1 }, 0), Is.False);
        var matrix = new UaVariant(UaBuiltInType.Double, new double[] { 1, 2, 3, 4 }, true, new[] { 2, 2 });
        Assert.That(space.MatchesValue(matrix, UaNodeIds.Double, 2, new uint[] { 2, 2 }, 0), Is.True);
        Assert.That(space.MatchesValue(matrix, UaNodeIds.Double, 2, new uint[] { 1, 2 }, 0), Is.False);
        Assert.That(space.MatchesValue(new UaVariant(UaBuiltInType.String, null, true), UaNodeIds.String,
            UaValueRanks.OneDimension, new uint[] { 1 }, 0), Is.True);
    }

    /// <summary>重复事件复用稳定传播图，增删边、事务提交和删除重建必须更新下一次路由且保留旧快照。</summary>
    [Test]
    public void EventRoutesInvalidateForLiveAndTransactionalChanges()
    {
        var space = new UaAddressSpace("urn:allocation-routes");
        var source = AddObject(space, "source");
        var first = AddObject(space, "first");
        var second = AddObject(space, "second");
        space.AddReference(first, UaNodeIds.HasEventSource, source);
        var original = space.EventNotifiers(source);
        Assert.That(original, Is.EquivalentTo(new[] { source, first, UaNodeIds.Server }));
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < 1024; index++)
            _ = space.EventNotifiers(source);
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - start, Is.LessThanOrEqualTo(4096));
        space.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[]
        {
            new UaModelReference(second, UaNodeIds.HasNotifier, first),
            new UaModelReference(first, UaNodeIds.HasNotifier, second)
        }));
        Assert.That(space.EventNotifiers(source), Is.EquivalentTo(new[] { source, first, second, UaNodeIds.Server }));
        Assert.That(original, Is.EquivalentTo(new[] { source, first, UaNodeIds.Server }));
        Assert.That(space.DeleteReference(new DeleteReferencesItem
        {
            SourceNodeId = first,
            TargetNodeId = new UaExpandedNodeId(source),
            ReferenceTypeId = UaNodeIds.HasEventSource,
            IsForward = true,
            DeleteBidirectional = true
        }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.EventNotifiers(source), Is.EquivalentTo(new[] { source, UaNodeIds.Server }));
        Assert.Throws<UaException>(() => space.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[]
        {
            new UaModelReference(first, UaNodeIds.HasEventSource, source),
            new UaModelReference(new UaNodeId("absent", 1), UaNodeIds.HasEventSource, source)
        })));
        Assert.That(space.EventNotifiers(source), Is.EquivalentTo(new[] { source, UaNodeIds.Server }));
        Assert.That(space.DeleteNode(new DeleteNodesItem { NodeId = source, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Assert.Throws<UaException>(() => space.EventNotifiers(source))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        AddObject(space, "source");
        Assert.That(space.EventNotifiers(source), Is.EquivalentTo(new[] { source, UaNodeIds.Server }));
    }

    /// <summary>超出路由缓存容量后仍可重新计算全部来源，驱逐不会修改已经交付的集合。</summary>
    [Test]
    public void EventRouteEvictionKeepsPreviouslyReturnedSnapshots()
    {
        var space = new UaAddressSpace("urn:allocation-route-capacity");
        var ids = new UaNodeId[140];
        for (var index = 0; index < ids.Length; index++) ids[index] = AddObject(space, "source-" + index);
        var first = space.EventNotifiers(ids[0]);
        foreach (var id in ids) Assert.That(space.EventNotifiers(id), Does.Contain(id));
        Assert.That(first, Is.EquivalentTo(new[] { ids[0], UaNodeIds.Server }));
        Assert.That(space.EventNotifiers(ids[0]), Is.EquivalentTo(first));
    }

    /// <summary>归档正文与源生成编码逐字节一致，复杂字段在原输入和解码结果被修改后仍保持独占。</summary>
    [Test]
    public void HistoricalEventEncodingMatchesGeneratedCodecAndOwnsNestedValues()
    {
        var names = new[] { "EventId", "EventType", "Time", "SourceNode", "SourceName", "ReceiveTime", "Message", "Severity", "Values" };
        var clauses = new SimpleAttributeOperand[names.Length];
        for (var index = 0; index < clauses.Length; index++)
            clauses[index] = new SimpleAttributeOperand
            {
                TypeDefinitionId = UaNodeIds.BaseEventType,
                BrowsePath = new[] { new UaQualifiedName(0, names[index]) },
                AttributeId = UaAttributeIds.Value
            };
        var schema = new UaHistoryEventSchema(new EventFilter { SelectClauses = clauses }, PerformUpdateType.Insert);
        var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var payload = new[] { 1, 2, 3, 4 };
        var dimensions = new[] { 2, 2 };
        var id = new byte[] { 1, 2 };
        var values = new[] { new UaVariant(UaBuiltInType.ByteString, id), new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseEventType),
            UaVariant.FromDateTime(time), new UaVariant(UaBuiltInType.NodeId, UaNodeIds.Server), new UaVariant(UaBuiltInType.String, "server"),
            UaVariant.FromDateTime(time), new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("event", "en")),
            UaVariant.FromUInt16(500), new UaVariant(UaBuiltInType.Int32, payload, true, dimensions) };
        var expected = UaMessageEncoding.EncodeExtension(new UpdateEventDetails
        {
            NodeId = UaNodeIds.Server,
            PerformInsertReplace = PerformUpdateType.Insert,
            Filter = new EventFilter { SelectClauses = clauses },
            EventData = new[] { new HistoryEventFieldList { EventFields = values } }
        });
        var record = new UaHistoryEventRecord(UaNodeIds.Server, schema, new HistoryEventFieldList { EventFields = values },
            id, "0102", null, new UaHistoryUpdateContext("operator", time), null);
        Assert.That(UaMessageEncoding.EncodeExtension(record.Decode()).Body, Is.EqualTo(expected.Body));
        payload[0] = 99;
        dimensions[0] = 1;
        id[0] = 99;
        var key = UaEvent.FieldKey(clauses[^1].BrowsePath!, UaAttributeIds.Value);
        var snapshot = record.ToEvent().Read(key);
        Assert.That(snapshot.Value, Is.EqualTo(new[] { 1, 2, 3, 4 }));
        Assert.That(snapshot.Dimensions, Is.EqualTo(new[] { 2, 2 }));
        var decoded = record.Decode();
        ((int[])decoded.EventData![0].EventFields![^1].Value!)[0] = 77;
        Assert.That(record.ToEvent().Read(key).Value, Is.EqualTo(new[] { 1, 2, 3, 4 }));
        Assert.That(UaMessageEncoding.EncodeExtension(record.Decode()).Body, Is.EqualTo(expected.Body));
    }

    /// <summary>宿主授权回调重入发布时，两次响应分别拥有工作区，不重复交付或清空外层已收集的通知。</summary>
    [Test]
    public void ReentrantAuthorizationKeepsPublishBatchesIndependent()
    {
        var space = new UaAddressSpace("urn:allocation-publish");
        var clock = new HandshakeClock();
        var options = new UaSubscriptionOptions();
        var state = new UaSubscriptionState(1, new UaNodeId("session"), new CreateSubscriptionRequest
        { PublishingEnabled = true, MaxNotificationsPerPublish = 2 }, options, clock.GetTimestamp());
        var role = new UaNodeId("reader", 1);
        var armed = false;
        NotificationMessage? nested = null;
        var policy = new UaAuthorizationPolicy(new UaAuthorizationOptions
        {
            ResolveRoles = _ => new[] { role }
        });
        var authorization = new UaAuthorizationContext(space, policy,
            new UaAuthenticatedUser(UserTokenType.UserName, "operator", "urn:client", state.Session),
            MessageSecurityMode.SignAndEncrypt, clock);
        var nodes = new UaNode[2];
        for (var index = 0; index < nodes.Length; index++)
        {
            var id = new UaNodeId("value-" + index, 1);
            nodes[index] = new UaNode(id, NodeClass.Variable, new UaQualifiedName(1, "value"), default, UaNodeIds.Int32,
                new UaDataValue(UaVariant.FromInt32(index)), options: new UaNodeOptions
                {
                    RolePermissions = new[] { new RolePermissionType { RoleId = role, Permissions = PermissionType.Read } },
                    ContextAccess = index == 0 ? (_, _) =>
                    {
                        if (armed)
                        {
                            armed = false;
                            nested = state.Publish(clock.GetUtcNow().UtcDateTime, options);
                        }
                        return UaStatusCodes.Good;
                    }
                    : null
                });
            space.AddNode(nodes[index]);
            var item = new UaMonitoredItemState((uint)index + 1, nodes[index], space, new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = (uint)index + 1, QueueSize = 1, SamplingInterval = 20 }
            }, TimestampsToReturn.Both, 20, options, clock, authorization: authorization);
            state.Items.Add(item.Id, item);
            item.Sample(clock, clock.GetTimestamp());
        }
        var initial = state.Publish(clock.GetUtcNow().UtcDateTime, options);
        Assert.That(((DataChangeNotification)UaMessageEncoding.DecodeExtension(initial.NotificationData![0])!).MonitoredItems, Has.Length.EqualTo(2));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        for (var index = 0; index < nodes.Length; index++)
        {
            nodes[index].UpdateValue(new UaDataValue(UaVariant.FromInt32(index + 10)));
            state.Items[(uint)index + 1].Sample(clock, clock.GetTimestamp());
        }
        armed = true;
        var outer = state.Publish(clock.GetUtcNow().UtcDateTime, options);
        Assert.That(nested, Is.Not.Null);
        var first = ((DataChangeNotification)UaMessageEncoding.DecodeExtension(outer.NotificationData![0])!).MonitoredItems!;
        var second = ((DataChangeNotification)UaMessageEncoding.DecodeExtension(nested!.NotificationData![0])!).MonitoredItems!;
        Assert.That(first, Has.Length.EqualTo(1));
        Assert.That(second, Has.Length.EqualTo(1));
        Assert.That(first[0].ClientHandle, Is.EqualTo(1));
        Assert.That(second[0].ClientHandle, Is.EqualTo(2));
        Assert.That(first[0].Value.Value!.Value.GetInt32(), Is.EqualTo(10));
        Assert.That(second[0].Value.Value!.Value.GetInt32(), Is.EqualTo(11));
        Assert.That(state.HasNotifications(), Is.False);
    }

    /// <summary>复用编码对象的批次经历缩小、增长和空队列后，旧响应及重传仍保留原值和顺序。</summary>
    [Test]
    public void PublishObjectReusePreservesVariableBatchSizesAndRetransmission()
    {
        var space = new UaAddressSpace("urn:allocation-publish-size");
        var clock = new HandshakeClock();
        var options = new UaSubscriptionOptions { MaximumQueueSize = 8 };
        var state = new UaSubscriptionState(1, new UaNodeId("session"), new CreateSubscriptionRequest
        { PublishingEnabled = true, MaxNotificationsPerPublish = 8 }, options, clock.GetTimestamp());
        var node = new UaNode(new UaNodeId("source", 1), NodeClass.Variable, new UaQualifiedName(1, "source"), default,
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(0)));
        space.AddNode(node);
        var item = new UaMonitoredItemState(1, node, space, new MonitoredItemCreateRequest
        {
            ItemToMonitor = new ReadValueId { NodeId = node.NodeId, AttributeId = UaAttributeIds.Value },
            MonitoringMode = MonitoringMode.Reporting,
            RequestedParameters = new MonitoringParameters { ClientHandle = 7, QueueSize = 8, SamplingInterval = 20 }
        }, TimestampsToReturn.Both, 20, options, clock);
        state.Items.Add(1, item);
        var messages = new List<NotificationMessage>();
        var next = 0;
        foreach (var size in new[] { 3, 1, 5, 0 })
        {
            var expected = next;
            for (var index = 0; index < size; index++)
            {
                node.UpdateValue(new UaDataValue(UaVariant.FromInt32(next++)));
                clock.Advance(TimeSpan.FromMilliseconds(20));
                item.Sample(clock, clock.GetTimestamp());
            }
            var message = state.Publish(clock.GetUtcNow().UtcDateTime, options);
            if (size == 0)
            {
                Assert.That(message.NotificationData, Is.Empty);
                continue;
            }
            messages.Add(message);
            var decoded = (DataChangeNotification)UaMessageEncoding.DecodeExtension(message.NotificationData![0])!;
            Assert.That(decoded.MonitoredItems, Has.Length.EqualTo(size));
            for (var index = 0; index < size; index++)
            {
                Assert.That(decoded.MonitoredItems![index].ClientHandle, Is.EqualTo(7));
                Assert.That(decoded.MonitoredItems[index].Value.Value!.Value.GetInt32(), Is.EqualTo(expected + index));
            }
        }
        foreach (var message in messages)
            Assert.That(state.Republish(message.SequenceNumber).NotificationData![0].Body,
                Is.EqualTo(message.NotificationData![0].Body));
        var first = (DataChangeNotification)UaMessageEncoding.DecodeExtension(messages[0].NotificationData![0])!;
        Assert.That(first.MonitoredItems![0].Value.Value!.Value.GetInt32(), Is.Zero);
        Assert.That(first.MonitoredItems[2].Value.Value!.Value.GetInt32(), Is.EqualTo(2));
        Assert.That(state.HasNotifications(), Is.False);
    }

    /// <summary>发布直接编码与源生成模型逐字节一致，数组容量边界及后续复用不能更改先前消息。</summary>
    [TestCase(false, 1)]
    [TestCase(false, 64)]
    [TestCase(false, 257)]
    [TestCase(true, 1)]
    [TestCase(true, 64)]
    [TestCase(true, 257)]
    public void PublishedBatchesMatchGeneratedEncoding(bool events, int count)
    {
        var space = new UaAddressSpace("urn:allocation-publish-encoding");
        var clock = new HandshakeClock();
        var options = new UaSubscriptionOptions { MaximumQueueSize = count };
        var state = new UaSubscriptionState(1, new UaNodeId("session"), new CreateSubscriptionRequest
        { PublishingEnabled = true, MaxNotificationsPerPublish = (uint)count }, options, clock.GetTimestamp());
        var node = new UaNode(new UaNodeId("source", 1), events ? NodeClass.Object : NodeClass.Variable,
            new UaQualifiedName(1, "source"), default, UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(0)),
            eventNotifier: events ? EventNotifierType.SubscribeToEvents : default);
        space.AddNode(node);
        var filter = events ? UaMessageEncoding.EncodeExtension(new EventFilter
        {
            SelectClauses = new[]
        {
            new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value,
                BrowsePath = new[] { new UaQualifiedName(0, "Message") } },
            new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value,
                BrowsePath = new[] { new UaQualifiedName(0, "Severity") } }
        }
        }) : default;
        var item = new UaMonitoredItemState(1, node, space, new MonitoredItemCreateRequest
        {
            ItemToMonitor = new ReadValueId
            {
                NodeId = node.NodeId,
                AttributeId = events ? UaAttributeIds.EventNotifier : UaAttributeIds.Value
            },
            MonitoringMode = MonitoringMode.Reporting,
            RequestedParameters = new MonitoringParameters
            {
                ClientHandle = 23,
                QueueSize = (uint)count,
                SamplingInterval = 20,
                Filter = filter
            }
        }, TimestampsToReturn.Both, 20, options, clock);
        state.Items.Add(item.Id, item);
        for (var index = 0; index < count; index++)
        {
            if (events)
                Assert.That(item.QueueEvent(new UaEvent(UaNodeIds.BaseEventType, node.NodeId, "source",
                    clock.GetUtcNow().UtcDateTime, new UaLocalizedText("event-" + index), (ushort)(index + UaEvent.MinimumSeverity))), Is.True);
            else
            {
                node.UpdateValue(new UaDataValue(UaVariant.FromInt32(index)));
                clock.Advance(TimeSpan.FromMilliseconds(20));
                Assert.That(item.Sample(clock, clock.GetTimestamp()), Is.True);
            }
        }
        var message = state.Publish(clock.GetUtcNow().UtcDateTime, options);
        var body = message.NotificationData![0];
        IUaEncodable expected;
        if (events)
        {
            var decoded = (EventNotificationList)UaMessageEncoding.DecodeExtension(body)!;
            Assert.That(decoded.Events, Has.Length.EqualTo(count));
            for (var index = 0; index < count; index++)
            {
                Assert.That(decoded.Events![index].ClientHandle, Is.EqualTo(23));
                Assert.That(decoded.Events[index].EventFields![0].GetLocalizedText().Text, Is.EqualTo("event-" + index));
                Assert.That(decoded.Events[index].EventFields![1].GetUInt16(), Is.EqualTo((ushort)(index + UaEvent.MinimumSeverity)));
            }
            expected = decoded;
        }
        else
        {
            var decoded = (DataChangeNotification)UaMessageEncoding.DecodeExtension(body)!;
            Assert.That(decoded.MonitoredItems, Has.Length.EqualTo(count));
            Assert.That(decoded.DiagnosticInfos, Is.Null);
            for (var index = 0; index < count; index++)
            {
                Assert.That(decoded.MonitoredItems![index].ClientHandle, Is.EqualTo(23));
                Assert.That(decoded.MonitoredItems[index].Value.Value!.Value.GetInt32(), Is.EqualTo(index));
            }
            expected = decoded;
        }
        var canonical = UaMessageEncoding.EncodeExtension(expected);
        Assert.That(body.EncodingId, Is.EqualTo(canonical.EncodingId));
        Assert.That(body.Body, Is.EqualTo(canonical.Body));
        Assert.That(state.Publish(clock.GetUtcNow().UtcDateTime, options).NotificationData, Is.Empty);
        Assert.That(state.Republish(message.SequenceNumber).NotificationData![0].Body, Is.EqualTo(canonical.Body));
        Assert.That(body.Body, Is.EqualTo(canonical.Body));
    }

    /// <summary>发布缓存不能保留已经确认的正文或旧值，大批次与缓存边界均通过同一生产路径验证。</summary>
    [TestCase(64)]
    [TestCase(256)]
    [TestCase(257)]
    [TestCase(4096)]
    public void CompletedPublishReleasesPayloadsWhileSubscriptionRemainsAlive(int count)
    {
        var (state, references) = PublishTemporaryValues(count);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        foreach (var reference in references)
            Assert.That(reference.IsAlive, Is.False, "A completed notification retained its old payload.");
        Assert.That(state.HasNotifications(), Is.True);
        GC.KeepAlive(state);
    }

    /// <summary>两个订阅在各自已取出首项后交错发布，共享工作区不能覆盖对方正文或重传快照。</summary>
    [Test]
    public async Task ConcurrentSubscriptionsOwnSeparatePublishWorkspaces()
    {
        using var barrier = new Barrier(2);
        await Task.WhenAll(Task.Run(() => PublishAtBarrier(100, barrier)), Task.Run(() => PublishAtBarrier(200, barrier)));
    }

    /// <summary>授权回调仅在第二个监控项进入时会合，强制两个发布调用同时持有各自的第一条通知。</summary>
    private static void PublishAtBarrier(int firstValue, Barrier barrier)
    {
        var space = new UaAddressSpace("urn:allocation-concurrent-" + firstValue);
        var clock = new HandshakeClock();
        var options = new UaSubscriptionOptions();
        var state = new UaSubscriptionState((uint)firstValue, new UaNodeId("session"),
            new CreateSubscriptionRequest { PublishingEnabled = true, MaxNotificationsPerPublish = 2 }, options, clock.GetTimestamp());
        var role = new UaNodeId("reader", 1);
        var armed = false;
        var calls = 0;
        var policy = new UaAuthorizationPolicy(new UaAuthorizationOptions
        {
            ResolveRoles = _ =>
            {
                if (armed && ++calls == 3)
                {
                    armed = false;
                    Assert.That(barrier.SignalAndWait(TimeSpan.FromSeconds(10)), Is.True, "Concurrent publish did not reach its rendezvous.");
                }
                return new[] { role };
            }
        });
        var authorization = new UaAuthorizationContext(space, policy,
            new UaAuthenticatedUser(UserTokenType.UserName, "operator", "urn:client", state.Session), MessageSecurityMode.SignAndEncrypt, clock);
        for (var index = 0; index < 2; index++)
        {
            var node = new UaNode(new UaNodeId("value-" + index, 1), NodeClass.Variable, new UaQualifiedName(1, "value"), default,
                UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(firstValue + index)), options: new UaNodeOptions
                { RolePermissions = new[] { new RolePermissionType { RoleId = role, Permissions = PermissionType.Read } } });
            space.AddNode(node);
            var item = new UaMonitoredItemState((uint)index + 1, node, space, new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = node.NodeId, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = (uint)firstValue + (uint)index, QueueSize = 1, SamplingInterval = 20 }
            }, TimestampsToReturn.Both, 20, options, clock, authorization: authorization);
            state.Items.Add(item.Id, item);
            Assert.That(item.Sample(clock, clock.GetTimestamp()), Is.True);
        }
        armed = true;
        var message = state.Publish(clock.GetUtcNow().UtcDateTime, options);
        var values = ((DataChangeNotification)UaMessageEncoding.DecodeExtension(message.NotificationData![0])!).MonitoredItems!;
        Assert.That(values, Has.Length.EqualTo(2));
        for (var index = 0; index < values.Length; index++)
        {
            Assert.That(values[index].ClientHandle, Is.EqualTo((uint)(firstValue + index)));
            Assert.That(values[index].Value.Value!.Value.GetInt32(), Is.EqualTo(firstValue + index));
        }
        Assert.That(state.Republish(message.SequenceNumber).NotificationData![0].Body, Is.EqualTo(message.NotificationData[0].Body));
        Assert.That(state.Acknowledge(message.SequenceNumber), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(state.HasNotifications(), Is.False);
    }

    /// <summary>独立调用栈在返回前释放全部强引用，最后只排队一个标量，保留上一满批次的空闲工作区。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (UaSubscriptionState State, WeakReference[] References) PublishTemporaryValues(int count)
    {
        var space = new UaAddressSpace("urn:allocation-release");
        var clock = new HandshakeClock();
        var options = new UaSubscriptionOptions { MaximumQueueSize = count };
        var state = new UaSubscriptionState(1, new UaNodeId("session"), new CreateSubscriptionRequest
        { PublishingEnabled = true, MaxNotificationsPerPublish = (uint)count }, options, clock.GetTimestamp());
        var node = new UaNode(new UaNodeId("value", 1), NodeClass.Variable, new UaQualifiedName(1, "value"), default,
            UaNodeIds.BaseDataType, new UaDataValue(UaVariant.FromInt32(0)));
        space.AddNode(node);
        var item = new UaMonitoredItemState(1, node, space, new MonitoredItemCreateRequest
        {
            ItemToMonitor = new ReadValueId { NodeId = node.NodeId, AttributeId = UaAttributeIds.Value },
            MonitoringMode = MonitoringMode.Reporting,
            RequestedParameters = new MonitoringParameters { ClientHandle = 1, QueueSize = (uint)count, SamplingInterval = 20 }
        }, TimestampsToReturn.Both, 20, options, clock);
        state.Items.Add(item.Id, item);
        var references = new WeakReference[count + 1];
        for (var index = 0; index < count; index++)
        {
            var payload = new string((char)('a' + index % 26), 1024);
            references[index] = new WeakReference(payload);
            node.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.String, payload)));
            clock.Advance(TimeSpan.FromMilliseconds(20));
            Assert.That(item.Sample(clock, clock.GetTimestamp()), Is.True);
        }
        var output = state.Publish(clock.GetUtcNow().UtcDateTime, options);
        references[^1] = new WeakReference(output.NotificationData![0].Body);
        Assert.That(((DataChangeNotification)UaMessageEncoding.DecodeExtension(output.NotificationData[0])!).MonitoredItems,
            Has.Length.EqualTo(count));
        Assert.That(state.Acknowledge(output.SequenceNumber), Is.EqualTo(UaStatusCodes.Good));
        node.UpdateValue(new UaDataValue(UaVariant.FromInt32(-1)));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        Assert.That(item.Sample(clock, clock.GetTimestamp()), Is.True);
        return (state, references);
    }

    /// <summary>标准定义可重复安装且读回独占，修改一个地址空间的正文和解码结果不会污染另一实例。</summary>
    [Test]
    public void StandardDefinitionsStayIndependentAcrossAddressSpaces()
    {
        var first = new UaAddressSpace("urn:allocation-first");
        var second = new UaAddressSpace("urn:allocation-second");
        Assert.That(first.TryGetNode(UaNodeIds.Argument, out var firstNode), Is.True);
        Assert.That(second.TryGetNode(UaNodeIds.Argument, out var secondNode), Is.True);
        var firstBody = (UaExtensionObject)firstNode!.Read(UaAttributeIds.DataTypeDefinition).Value!.Value.Value!;
        var secondBody = (UaExtensionObject)secondNode!.Read(UaAttributeIds.DataTypeDefinition).Value!.Value.Value!;
        var definition = (StructureDefinition)UaMessageEncoding.DecodeExtension(firstBody)!;
        definition.Fields![0].Name = "changed";
        firstBody.Body![0] ^= 1;
        var repeated = (UaExtensionObject)firstNode.Read(UaAttributeIds.DataTypeDefinition).Value!.Value.Value!;
        Assert.That(repeated.Body, Is.EqualTo(secondBody.Body));
        Assert.That(((StructureDefinition)UaMessageEncoding.DecodeExtension(repeated)!).Fields![0].Name, Is.EqualTo("Name"));
        Assert.That(secondNode, Is.Not.SameAs(firstNode));
        UaStandardDataTypes.Install(first);
        Assert.That(first.TryGetNode(UaNodeIds.Argument, out var retained), Is.True);
        Assert.That(retained, Is.SameAs(firstNode));
        Assert.That(((UaExtensionObject)retained!.Read(UaAttributeIds.DataTypeDefinition).Value!.Value.Value!).Body,
            Is.EqualTo(secondBody.Body));
    }

    /// <summary>创建独立来源节点，仅供测试真实模型增删和事务回滚。</summary>
    private static UaNodeId AddObject(UaAddressSpace space, string name)
    {
        var id = new UaNodeId(name, 1);
        space.AddNode(new UaNode(id, NodeClass.Object, new UaQualifiedName(1, name), new UaLocalizedText(name)));
        return id;
    }
}
