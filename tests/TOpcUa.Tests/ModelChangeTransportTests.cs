using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过真实 Foundation TCP 验证模型事件的完整事务边界和客户端类型重新发现。
/// </summary>
public sealed class ModelChangeTransportTests
{
    /// <summary>
    /// 同身份模型替换时保留业务标识，以便发现旧实例或旧布局被继续使用的错误。
    /// </summary>
    private static readonly UaNodeId ValueId = new("ModelValue", 1), TypeId = new("ChangingType", 1),
        EncodingId = new("ChangingType.Binary", 1);

    /// <summary>
    /// 此句柄只用于本用例的模型监控项，不与协议节点编号混用。
    /// </summary>
    private const uint ModelHandle = 23;

    /// <summary>
    /// 两次合法替换之间的失败批次不能排队事件；通知正文、重传和后继读回都必须与完整提交一致。
    /// </summary>
    [Test]
    public async Task CommittedBatchesPublishExactModelChangesAndFailuresStaySilent()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        server.AddressSpace.AddNode(Variable(7));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, ValueId);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var subscription = await MonitorAsync(client, timeout.Token);
        var baselineVersion = server.AddressSpace.ModelVersion;
        ReplaceValue(server, 8);
        var failed = Assert.Throws<UaException>(() => server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(
            removedNodes: new[] { ValueId }, addedReferences: new[]
            {
                new UaModelReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, new UaNodeId("Missing", 1))
            })));
        Assert.That(failed!.StatusCode, Is.EqualTo(UaStatusCodes.BadTargetNodeIdInvalid));
        Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(baselineVersion + 1));
        ReplaceValue(server, 9);
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var published = await client.PublishAsync(new PublishRequest(), timeout.Token);
        Assert.That(published.SubscriptionId, Is.EqualTo(subscription));
        var events = ((EventNotificationList)UaMessageEncoding.DecodeExtension(published.NotificationMessage.NotificationData!.Single())!).Events!;
        Assert.That(events, Has.Length.EqualTo(2));
        foreach (var value in events)
        {
            Assert.That(value.ClientHandle, Is.EqualTo(ModelHandle));
            Assert.That(value.EventFields![0].Value, Is.EqualTo(UaNodeIds.GeneralModelChangeEventType));
            var changes = ((UaExtensionObject[])value.EventFields[1].Value!).Select(item =>
                (ModelChangeStructureDataType)UaMessageEncoding.DecodeExtension(item)!).ToArray();
            Assert.That(changes.Select(item => item.Affected), Is.EqualTo(new[] { ValueId, ValueId }));
            Assert.That(changes.Select(item => item.AffectedType), Is.EqualTo(new[]
                { UaNodeIds.BaseDataVariableType, UaNodeIds.BaseDataVariableType }));
            Assert.That(changes.Select(item => (ModelChangeStructureVerbMask)item.Verb), Is.EqualTo(new[]
                { ModelChangeStructureVerbMask.NodeDeleted, ModelChangeStructureVerbMask.NodeAdded }));
        }
        var replay = await client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription,
            RetransmitSequenceNumber = published.NotificationMessage.SequenceNumber
        }, timeout.Token);
        Assert.That(replay.NotificationMessage.NotificationData!.Single().Body,
            Is.EqualTo(published.NotificationMessage.NotificationData!.Single().Body));
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[]
            { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results!.Single().Value!.Value.GetInt32(), Is.EqualTo(9));
        Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(baselineVersion + 2));
    }

    /// <summary>
    /// 超过事件明细预算时发送基础模型事件，不能只发送被截断而看似完整的结构数组。
    /// </summary>
    [TestCase(4096, TestName = "ModelDetails_ExactCountKeepsEveryChange")]
    [TestCase(4097, TestName = "ModelDetails_ExcessCountRequestsFullRefresh")]
    [TestCase(2, TestName = "ModelDetails_LongIdentifiersRequestFullRefresh")]
    public async Task DetailBudgetsKeepEveryChangeOrRequestACompleteRefresh(int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        await MonitorAsync(client, timeout.Token);
        var prefix = count == 2 ? new string('x', 200_000) : "Bulk";
        var nodes = Enumerable.Range(0, count).Select(index => new UaNode(new UaNodeId(prefix + index, 1),
            NodeClass.DataType, new UaQualifiedName(1, "Bulk" + index), default)).ToArray();
        var result = server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes));
        Assert.That(result.Changes, Has.Count.EqualTo(nodes.Length));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var published = await client.PublishAsync(new PublishRequest(), timeout.Token);
        var value = ((EventNotificationList)UaMessageEncoding.DecodeExtension(published.NotificationMessage.NotificationData!.Single())!).Events!.Single();
        var detailed = count == 4096;
        Assert.That(value.EventFields![0].Value, Is.EqualTo(detailed ? UaNodeIds.GeneralModelChangeEventType : UaNodeIds.BaseModelChangeEventType));
        if (detailed)
        {
            var changes = (UaExtensionObject[])value.EventFields[1].Value!;
            Assert.That(changes, Has.Length.EqualTo(count));
            var decoded = changes.Select(item => (ModelChangeStructureDataType)UaMessageEncoding.DecodeExtension(item)!).ToArray();
            Assert.That(decoded.Select(item => item.Affected), Is.EquivalentTo(nodes.Select(item => item.NodeId)));
            Assert.That(decoded.Select(item => item.Verb), Is.All.EqualTo((byte)ModelChangeStructureVerbMask.NodeAdded));
            Assert.That(decoded.Select(item => item.AffectedType), Is.All.EqualTo(default(UaNodeId)));
        }
        else Assert.That(value.EventFields[1].Type, Is.EqualTo(UaBuiltInType.Null));
        Assert.That(server.AddressSpace.TryGetNode(nodes[^1].NodeId, out var last), Is.True);
        Assert.That(last, Is.SameAs(nodes[^1]));
    }

    /// <summary>
    /// 通知模型被宿主临时拆除时，已经提交的事务仍明确成功并记录投递失败；恢复声明后能继续发送完整事件。
    /// </summary>
    [Test]
    public async Task NotificationFailuresCannotTurnCommittedModelsIntoReportedRollbacks()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        server.AddressSpace.AddNode(Variable(7));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, ValueId);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        await MonitorAsync(client, timeout.Token);
        var baselineVersion = server.AddressSpace.ModelVersion;
        var result = server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences: new[]
            { new UaModelReference(UaNodeIds.BaseEventType, UaNodeIds.HasSubtype, UaNodeIds.BaseModelChangeEventType) }));
        Assert.That(result.Version, Is.EqualTo(baselineVersion + 1));
        Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(baselineVersion + 1));
        Assert.That(server.ModelChangeNotificationFailures, Is.EqualTo(1));
        server.AddressSpace.AddReference(UaNodeIds.BaseEventType, UaNodeIds.HasSubtype, UaNodeIds.BaseModelChangeEventType);
        ReplaceValue(server, 9);
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var published = await client.PublishAsync(new PublishRequest(), timeout.Token);
        var events = ((EventNotificationList)UaMessageEncoding.DecodeExtension(published.NotificationMessage.NotificationData!.Single())!).Events!;
        Assert.That(events, Has.Length.EqualTo(1));
        Assert.That(events[0].EventFields![0].Value, Is.EqualTo(UaNodeIds.GeneralModelChangeEventType));
        Assert.That(server.ModelChangeNotificationFailures, Is.EqualTo(1));
        Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(baselineVersion + 2));
    }

    /// <summary>
    /// 同一真实会话在模型布局替换后通过通知流退役旧描述器，再按网络中的新定义装载。
    /// </summary>
    [Test]
    public async Task ModelNotificationsReloadChangedTypesInTheSameSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        server.AddressSpace.AddNode(Model(UaNodeIds.Int32));
        server.AddressSpace.AddNode(new UaNode(EncodingId, NodeClass.Object, new UaQualifiedName(0, UaXmlNames.DefaultBinary), default));
        server.AddressSpace.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, TypeId);
        server.AddressSpace.AddReference(TypeId, UaNodeIds.HasEncoding, EncodingId);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var token = client.AuthenticationToken;
        using var loader = new UaComplexTypeLoader(client);
        var before = await loader.LoadAsync(TypeId, timeout.Token);
        var oldValue = new UaStructureValue(before) { ["Number"] = int.MaxValue };
        var subscription = await MonitorAsync(client, timeout.Token);
        var stream = new UaPublishStream(client);
        stream.WatchModelChanges(subscription, ModelHandle, loader);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { Model(UaNodeIds.Int64) }, new[] { TypeId }, new[]
        {
            new UaModelReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, TypeId),
            new UaModelReference(TypeId, UaNodeIds.HasEncoding, EncodingId)
        }));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        await using var reader = stream.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
        Assert.That(await reader.MoveNextAsync(), Is.True);
        Assert.That(reader.Current.SubscriptionId, Is.EqualTo(subscription));
        Assert.That(loader.Registry.GetDescriptors(), Is.Empty);
        Assert.That(client.AuthenticationToken, Is.EqualTo(token));
        var after = await loader.LoadAsync(TypeId, timeout.Token);
        Assert.That(after, Is.Not.SameAs(before));
        Assert.That(after.Fields.Single().DataTypeId, Is.EqualTo(UaNodeIds.Int64));
        Assert.That(Assert.Throws<UaException>(() => loader.Registry.Encode(oldValue))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var encoded = loader.Registry.Encode(new UaStructureValue(after) { ["Number"] = long.MaxValue });
        Assert.That(encoded.Body, Is.EqualTo(new byte[] { 255, 255, 255, 255, 255, 255, 255, 127 }));
        await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var reopened = await loader.LoadAsync(TypeId, timeout.Token);
        var retired = await Assert.ThrowsAsync<UaException>(async () => await reader.MoveNextAsync());
        Assert.That(retired!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        Assert.That(await loader.LoadAsync(TypeId, timeout.Token), Is.SameAs(reopened));
        Assert.That(stream.GetNextSequence(subscription), Is.EqualTo(1));
    }

    /// <summary>使用替代流的会话传输登记模型监听，验证重激活和新会话下的真实模型事件都能使类型目录失效。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ReconnectedModelWatchInvalidatesTheReplacementLoader(bool closeSession)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var identity = new SecurityHandshakeFixture();
        var clock = new HandshakeClock();
        const MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock) { Security = identity.ServerOptions(mode) };
        server.AddressSpace.AddNode(Variable(7));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, ValueId);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, budget.Token);
        await using var original = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = clock,
            Security = identity.ClientOptions(mode)
        };
        await original.ConnectAsync(endpoint, budget.Token);
        await original.OpenSessionAsync(budget.Token);
        var firstStream = new UaPublishStream(original.CaptureSession());
        var group = await firstStream.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 100,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        },
            [ModelEventItem()], cancellationToken: budget.Token);
        using var firstLoader = new UaComplexTypeLoader(firstStream.Transport);
        firstStream.WatchModelChanges(group.SubscriptionId, ModelHandle, firstLoader);
        if (closeSession) await original.CloseSessionAsync(new() { DeleteSubscriptions = true }, budget.Token);

        var recovered = await original.ReconnectSubscriptionsAsync(firstStream, budget.Token);
        await using var client = recovered.Client;
        var active = recovered.Subscriptions[group.SubscriptionId];
        Assert.That(recovered.Reactivated, Is.EqualTo(!closeSession));
        Assert.That(active.Items.Span[0].Status, Is.EqualTo(UaStatusCodes.Good));
        using var loader = new UaComplexTypeLoader(recovered.Stream.Transport);
        loader.Registry.Register([new UaTypeDescriptor(TypeId, default, "ChangingType", UaTypeKind.Enumeration)]);
        Assert.Throws<ArgumentException>(() => recovered.Stream.WatchModelChanges(active.SubscriptionId, ModelHandle, firstLoader));
        recovered.Stream.WatchModelChanges(active.SubscriptionId, ModelHandle, loader);
        Assert.That(loader.Registry.TryGet(TypeId, out _), Is.True);
        ReplaceValue(server, 8);
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        await using (var reader = recovered.Stream.ReadAllAsync(budget.Token).GetAsyncEnumerator())
        {
            Assert.That(await reader.MoveNextAsync(), Is.True);
            Assert.That(reader.Current.SubscriptionId, Is.EqualTo(active.SubscriptionId));
            Assert.That(loader.Registry.TryGet(TypeId, out _), Is.False);
        }
        await recovered.Stream.RemoveSubscriptionAsync(active.SubscriptionId, budget.Token);
    }

    /// <summary>向服务器事件源申请带模型明细的通知，首个选取字段为 EventType。</summary>
    private static MonitoredItemCreateRequest ModelEventItem() => new()
    {
        ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
        MonitoringMode = MonitoringMode.Reporting,
        RequestedParameters = new MonitoringParameters
        {
            ClientHandle = ModelHandle,
            QueueSize = 8,
            DiscardOldest = true,
            Filter = UaMessageEncoding.EncodeExtension(UaPublishStream.CreateModelChangeFilter(includeChanges: true))
        }
    };

    /// <summary>
    /// 真实创建响应同时检查服务端接纳了模型过滤器和选取字段。
    /// </summary>
    private static async Task<uint> MonitorAsync(UaClient client, CancellationToken cancellationToken)
    {
        var subscription = (await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 100,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }, cancellationToken)).SubscriptionId;
        var response = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            ItemsToCreate = [ModelEventItem()]
        }, cancellationToken);
        Assert.That(response.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var filter = (EventFilterResult)UaMessageEncoding.DecodeExtension(response.Results!.Single().FilterResult)!;
        Assert.That(filter.SelectClauseResults, Is.Empty);
        Assert.That(filter.WhereClauseResult.ElementResults, Is.Empty);
        return subscription;
    }

    /// <summary>
    /// 替换后重建相同引用，净图变化只包含旧实例删除和新实例加入。
    /// </summary>
    private static void ReplaceValue(UaServer server, int value)
    {
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { Variable(value) }, new[] { ValueId }, new[]
            { new UaModelReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, ValueId) }));
    }

    /// <summary>
    /// 变量使用明确声明类型和可观察的业务值，避免仅用节点数量证明提交。
    /// </summary>
    private static UaNode Variable(int value) => new(ValueId, NodeClass.Variable, new UaQualifiedName(1, "ModelValue"),
        default, UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(value)), typeDefinition: UaNodeIds.BaseDataVariableType);

    /// <summary>
    /// 同身份的数据类型在两代中只改变字段线宽，网络装载必须重新发现布局。
    /// </summary>
    private static UaNode Model(UaNodeId fieldType) => new(TypeId, NodeClass.DataType, new UaQualifiedName(1, "ChangingType"),
        default, dataTypeDefinition: new StructureDefinition
        {
            BaseDataType = UaNodeIds.Structure,
            DefaultEncodingId = EncodingId,
            Fields = new[] { new StructureField { Name = "Number", DataType = fieldType, ValueRank = UaValueRanks.Scalar } }
        });
}
