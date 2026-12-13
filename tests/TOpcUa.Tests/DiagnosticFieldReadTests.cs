using System;
using System.Buffers;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过实际诊断节点检验字段读取的快照、计数和可变正文所有权。</summary>
public sealed class DiagnosticFieldReadTests
{
    /// <summary>每个服务具有不同计数，字段读取必须与同一静止会话的完整结构一致，语言列表保留空值与空数组的区别。</summary>
    [TestCase(null, TestName = "DiagnosticFields_NullLocales")]
    [TestCase("", TestName = "DiagnosticFields_EmptyLocales")]
    [TestCase("zh-CN", TestName = "DiagnosticFields_PopulatedLocales")]
    public async Task SessionFieldsKeepCountersSnapshotsAndIndependentBodies(string? locale)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var server = new UaServer();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var locales = locale == null ? null : locale.Length == 0 ? Array.Empty<string>() : new[] { locale, "en-US" };
        await client.ActivateSessionAsync(new ActivateSessionRequest
        {
            LocaleIds = locales,
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" })
        }, timeout.Token);
        var session = server.FindSession(client.AuthenticationToken).Diagnostics!;
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 100,
            RequestedMaxKeepAliveCount = 100,
            RequestedLifetimeCount = 1000
        }, timeout.Token);
        var monitor = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = UaNodeIds.NamespaceArray,
                AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Disabled,
                RequestedParameters = new() { QueueSize = 1 } } }
        }, timeout.Token);
        Assert.That(monitor.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var requests = new IUaServiceRequest[] { new ReadRequest(), new HistoryReadRequest(), new WriteRequest(), new HistoryUpdateRequest(),
            new CallRequest(), new CreateMonitoredItemsRequest(), new ModifyMonitoredItemsRequest(), new SetMonitoringModeRequest(),
            new SetTriggeringRequest(), new DeleteMonitoredItemsRequest(), new CreateSubscriptionRequest(), new ModifySubscriptionRequest(),
            new SetPublishingModeRequest(), new PublishRequest(), new RepublishRequest(), new TransferSubscriptionsRequest(),
            new DeleteSubscriptionsRequest(), new AddNodesRequest(), new AddReferencesRequest(), new DeleteNodesRequest(),
            new DeleteReferencesRequest(), new BrowseRequest(), new BrowseNextRequest(), new TranslateBrowsePathsToNodeIdsRequest(),
            new QueryFirstRequest(), new QueryNextRequest(), new RegisterNodesRequest(), new UnregisterNodesRequest() };
        var before = session.Capture();
        for (var index = 0; index < requests.Length; index++)
        {
            for (var count = 0; count <= index; count++) session.Begin(requests[index], true);
            session.Complete(requests[index], index % 2 == 0 ? UaStatusCodes.BadUserAccessDenied : UaStatusCodes.BadNothingToDo, true);
        }
        var snapshot = session.Capture();
        Assert.That(snapshot.CurrentSubscriptionsCount, Is.EqualTo(1));
        Assert.That(snapshot.CurrentMonitoredItemsCount, Is.EqualTo(1));
        Assert.That(snapshot.LocaleIds, Is.EqualTo(locales));
        Assert.That(snapshot.TotalRequestCount.TotalCount - before.TotalRequestCount.TotalCount,
            Is.EqualTo((uint)(requests.Length * (requests.Length + 1) / 2)));
        Assert.That(snapshot.TotalRequestCount.ErrorCount - before.TotalRequestCount.ErrorCount, Is.EqualTo((uint)requests.Length));
        Assert.That(snapshot.ReadCount.TotalCount, Is.EqualTo(before.ReadCount.TotalCount + 1));
        Assert.That(snapshot.UnregisterNodesCount.TotalCount, Is.EqualTo(before.UnregisterNodesCount.TotalCount + (uint)requests.Length));
        var root = Resolve(server, session.SessionId, "SessionDiagnostics");
        RequireFields(server, root.NodeId, UaNodeIds.SessionDiagnosticsVariableType, snapshot);
        RequireFields(server, UaNodeIds.ServerDiagnosticsSummary, UaNodeIds.ServerDiagnosticsSummaryType, server.Diagnostics.Summary);
        var description = (UaExtensionObject)ReadValue(Resolve(server, root.NodeId, nameof(snapshot.ClientDescription))).Value!;
        var expectedDescription = description.Body!.ToArray();
        description.Body.AsSpan().Fill(byte.MaxValue);
        var nextDescription = (UaExtensionObject)ReadValue(Resolve(server, root.NodeId, nameof(snapshot.ClientDescription))).Value!;
        Assert.That(nextDescription.Body, Is.EqualTo(expectedDescription));
        Assert.That(((ApplicationDescription)UaMessageEncoding.DecodeExtension(nextDescription)!).ApplicationUri, Is.EqualTo(client.ApplicationUri));
        if (locales is { Length: > 0 })
        {
            var languageNode = Resolve(server, root.NodeId, nameof(snapshot.LocaleIds));
            ((string?[])ReadValue(languageNode).Value!)[0] = "changed";
            Assert.That(ReadValue(languageNode).Value, Is.EqualTo(locales));
        }
        var countNode = Resolve(server, root.NodeId, nameof(snapshot.ReadCount));
        var counter = (UaExtensionObject)ReadValue(countNode).Value!;
        counter.Body!.AsSpan().Clear();
        Assert.That(((ServiceCounterDataType)UaMessageEncoding.DecodeExtension((UaExtensionObject)ReadValue(countNode).Value!)!).TotalCount,
            Is.EqualTo(snapshot.ReadCount.TotalCount));
        server.Diagnostics.Enabled = false;
        Assert.That(root.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(countNode.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        server.Diagnostics.Enabled = true;
        root = Resolve(server, session.SessionId, "SessionDiagnostics");
        RequireFields(server, root.NodeId, UaNodeIds.SessionDiagnosticsVariableType, snapshot);
        await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { subscription.SubscriptionId } }, timeout.Token);
        var afterDelete = session.Capture();
        Assert.That(afterDelete.CurrentSubscriptionsCount, Is.Zero);
        Assert.That(afterDelete.CurrentMonitoredItemsCount, Is.Zero);
        RequireFields(server, root.NodeId, UaNodeIds.SessionDiagnosticsVariableType, afterDelete);
    }

    /// <summary>加密会话的每个安全字段保持协议类型，修改返回证书、历史和结构正文不会污染后继读取。</summary>
    [Test]
    public async Task SecurityFieldsKeepCertificateHistoryAndStructuredOwnership()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var certificates = new SecurityHandshakeFixture();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, certificates.Clock)
        {
            Security = certificates.ServerOptions(MessageSecurityMode.SignAndEncrypt)
        };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = certificates.Clock,
            Security = certificates.ClientOptions(MessageSecurityMode.SignAndEncrypt)
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var session = server.FindSession(client.AuthenticationToken).Diagnostics!;
        var snapshot = session.CaptureSecurity();
        Assert.That(snapshot.SecurityMode, Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
        Assert.That(snapshot.ClientCertificate, Is.Not.Empty);
        Assert.That(snapshot.ClientUserIdHistory, Is.EqualTo(new[] { SecurityHandshakeFixture.ClientUri }));
        var root = Resolve(server, session.SessionId, "SessionSecurityDiagnostics");
        RequireFields(server, root.NodeId, UaNodeIds.SessionSecurityDiagnosticsType, snapshot);
        var certificate = Resolve(server, root.NodeId, nameof(snapshot.ClientCertificate));
        ((byte[])ReadValue(certificate).Value!).AsSpan().Clear();
        Assert.That(ReadValue(certificate).Value, Is.EqualTo(snapshot.ClientCertificate));
        var history = Resolve(server, root.NodeId, nameof(snapshot.ClientUserIdHistory));
        ((string?[])ReadValue(history).Value!)[0] = "changed";
        Assert.That(ReadValue(history).Value, Is.EqualTo(snapshot.ClientUserIdHistory));
        var structure = (UaExtensionObject)ReadValue(root).Value!;
        structure.Body!.AsSpan().Clear();
        RequireFields(server, root.NodeId, UaNodeIds.SessionSecurityDiagnosticsType, snapshot);
        var result = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = certificate.NodeId,
            AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        var value = result.Results!.Single();
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(value.Value!.Value.Value, Is.EqualTo(snapshot.ClientCertificate));
    }

    /// <summary>三种监控模式、真实重传和配置变化后，订阅字段仍逐项匹配完整结构并在删除时退役。</summary>
    [Test]
    public async Task SubscriptionFieldsFollowModesMessagesAndConfiguration()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var valueId = new UaNodeId("subscription-diagnostic-field", 1);
        server.AddressSpace.AddNode(new UaNode(valueId, NodeClass.Variable, new(1, "Value"), new("Value"),
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(37))));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { TimeProvider = clock };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var created = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 2,
            RequestedLifetimeCount = 1000,
            MaxNotificationsPerPublish = 4,
            PublishingEnabled = true,
            Priority = 3
        }, timeout.Token);
        var subscriptionId = created.SubscriptionId;
        var modes = new[] { MonitoringMode.Disabled, MonitoringMode.Sampling, MonitoringMode.Reporting };
        var requests = modes.Select(mode => new MonitoredItemCreateRequest
        {
            ItemToMonitor = new()
            {
                NodeId = valueId,
                AttributeId = UaAttributeIds.Value
            },
            MonitoringMode = mode,
            RequestedParameters = new()
            {
                ClientHandle = (uint)mode + 1,
                SamplingInterval = 20,
                QueueSize = 4,
                DiscardOldest = true
            }
        }).ToArray();
        var monitored = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscriptionId,
            ItemsToCreate = requests
        }, timeout.Token);
        var monitors = monitored.Results!;
        Assert.That(monitors.Select(result => result.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        var root = Resolve(server, UaNodeIds.SubscriptionDiagnosticsArray, "SubscriptionDiagnostics");
        var initial = RequireSubscriptionFields(server, root, 3, 1, true);
        Assert.That(initial.SubscriptionId, Is.EqualTo(subscriptionId));
        Assert.That(initial.Priority, Is.EqualTo(3));
        Assert.That(initial.NextSequenceNumber, Is.EqualTo(1));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var published = await client.PublishAsync(new PublishRequest(), timeout.Token);
        Assert.That(published.SubscriptionId, Is.EqualTo(subscriptionId));
        var message = (DataChangeNotification)UaMessageEncoding.DecodeExtension(published.NotificationMessage.NotificationData!.Single())!;
        Assert.That(message.MonitoredItems!.Single().Value.Value!.Value.GetInt32(), Is.EqualTo(37));
        var afterPublish = RequireSubscriptionFields(server, root, 3, 1, true);
        Assert.That(afterPublish.UnacknowledgedMessageCount, Is.EqualTo(1));
        Assert.That(afterPublish.NextSequenceNumber, Is.EqualTo(published.NotificationMessage.SequenceNumber + 1));
        var replay = await client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscriptionId,
            RetransmitSequenceNumber = published.NotificationMessage.SequenceNumber
        }, timeout.Token);
        Assert.That(replay.NotificationMessage.SequenceNumber, Is.EqualTo(published.NotificationMessage.SequenceNumber));
        var afterReplay = RequireSubscriptionFields(server, root, 3, 1, true);
        Assert.That(afterReplay.RepublishRequestCount, Is.EqualTo(1));
        Assert.That(afterReplay.RepublishMessageCount, Is.EqualTo(1));
        var changed = await client.SetMonitoringModeAsync(new SetMonitoringModeRequest
        {
            SubscriptionId = subscriptionId,
            MonitoringMode = MonitoringMode.Disabled,
            MonitoredItemIds = new[] { monitors[1].MonitoredItemId }
        }, timeout.Token);
        Assert.That(changed.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        RequireSubscriptionFields(server, root, 3, 2, true);
        var deletedItem = await client.DeleteMonitoredItemsAsync(new DeleteMonitoredItemsRequest
        {
            SubscriptionId = subscriptionId,
            MonitoredItemIds = new[] { monitors[0].MonitoredItemId }
        }, timeout.Token);
        Assert.That(deletedItem.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        RequireSubscriptionFields(server, root, 2, 1, true);
        var modified = await client.ModifySubscriptionAsync(new ModifySubscriptionRequest
        {
            SubscriptionId = subscriptionId,
            RequestedPublishingInterval = 40,
            RequestedMaxKeepAliveCount = 4,
            RequestedLifetimeCount = 1000,
            MaxNotificationsPerPublish = 3,
            Priority = 9
        }, timeout.Token);
        var disabled = await client.SetPublishingModeAsync(new SetPublishingModeRequest
        {
            PublishingEnabled = false,
            SubscriptionIds = new[] { subscriptionId }
        }, timeout.Token);
        Assert.That(disabled.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var afterModify = RequireSubscriptionFields(server, root, 2, 1, false);
        Assert.That(afterModify.PublishingInterval, Is.EqualTo(modified.RevisedPublishingInterval));
        Assert.That(afterModify.MaxKeepAliveCount, Is.EqualTo(modified.RevisedMaxKeepAliveCount));
        Assert.That(afterModify.MaxLifetimeCount, Is.EqualTo(modified.RevisedLifetimeCount));
        Assert.That(afterModify.Priority, Is.EqualTo(9));
        Assert.That(afterModify.MaxNotificationsPerPublish, Is.EqualTo(3));
        Assert.That(afterModify.ModifyCount, Is.EqualTo(1));
        Assert.That(afterModify.DisableCount, Is.EqualTo(1));
        var enabled = await client.SetPublishingModeAsync(new SetPublishingModeRequest
        {
            PublishingEnabled = true,
            SubscriptionIds = new[] { subscriptionId }
        }, timeout.Token);
        Assert.That(enabled.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(RequireSubscriptionFields(server, root, 2, 1, true).EnableCount, Is.EqualTo(1));
        var countNode = Resolve(server, root.NodeId, nameof(SubscriptionDiagnosticsDataType.MonitoredItemCount));
        var deleted = await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { subscriptionId } }, timeout.Token);
        Assert.That(deleted.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(root.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(countNode.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
    }

    /// <summary>从独占结构取得同一时刻的预期值，再逐字段核对所有计数与协议字节。</summary>
    private static SubscriptionDiagnosticsDataType RequireSubscriptionFields(UaServer server, UaNode root, uint items, uint disabled, bool enabled)
    {
        var snapshot = (SubscriptionDiagnosticsDataType)UaMessageEncoding.DecodeExtension((UaExtensionObject)ReadValue(root).Value!)!;
        Assert.That(snapshot.MonitoredItemCount, Is.EqualTo(items));
        Assert.That(snapshot.DisabledMonitoredItemCount, Is.EqualTo(disabled));
        Assert.That(snapshot.PublishingEnabled, Is.EqualTo(enabled));
        RequireFields(server, root.NodeId, UaNodeIds.SubscriptionDiagnosticsType, snapshot);
        return snapshot;
    }

    /// <summary>按模型声明核对全部字段的完整二进制，读取路径与完整快照独立进入运行时实现。</summary>
    private static void RequireFields(UaServer server, UaNodeId parent, UaNodeId owner, IUaEncodable snapshot)
    {
        var fields = UaConditionDeclarations.Fields.Where(field => field.Owner == owner).ToArray();
        Assert.That(fields, Is.Not.Empty);
        foreach (var field in fields)
        {
            var actual = ReadValue(Resolve(server, parent, field.Name));
            var expected = UaDiagnosticProjection.Read(snapshot, field.Name);
            Assert.That(actual.Type, Is.EqualTo(expected.Type), field.Name);
            Assert.That(actual.IsArray, Is.EqualTo(expected.IsArray), field.Name);
            Assert.That(Encode(actual), Is.EqualTo(Encode(expected)), field.Name);
        }
    }

    /// <summary>沿真实组件引用定位字段，避免将私有编号格式作为测试契约。</summary>
    private static UaNode Resolve(UaServer server, UaNodeId parent, string name)
    {
        var references = server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = parent,
            BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = UaNodeIds.HasComponent,
            IncludeSubtypes = true,
            ResultMask = UaBrowseResultMasks.All
        });
        var id = references.Single(reference => reference.BrowseName == new UaQualifiedName(0, name)).NodeId.NodeId;
        Assert.That(server.AddressSpace.TryGetNode(id, out var node), Is.True);
        return node!;
    }

    /// <summary>本地读取不增加服务计数，使逐字段比较基于同一个不变状态。</summary>
    private static UaVariant ReadValue(UaNode node)
    {
        var result = node.Read(UaAttributeIds.Value);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good), node.BrowseName.Name);
        Assert.That(result.Value, Is.Not.Null);
        return result.Value!.Value;
    }

    /// <summary>比较协议输出的全部字节，数组形状、空值和嵌套结构都进入断言。</summary>
    private static byte[] Encode(UaVariant value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteVariant(value);
        return buffer.WrittenSpan.ToArray();
    }
}
