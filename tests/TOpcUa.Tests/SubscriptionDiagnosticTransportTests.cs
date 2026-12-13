using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过真实签名加密TCP验证订阅诊断正文、所属会话数组、转移、重传和关闭的完整可见行为。
/// </summary>
public sealed class SubscriptionDiagnosticTransportTests
{
    /// <summary>
    /// 真实证书和私钥由本类独占，所有用例连接只在自己的生命周期借用。
    /// </summary>
    private SecurityHandshakeFixture _fixture = null!;

    /// <summary>
    /// 证书生成不与业务边界计时混合，仍完整执行线上应用签名与信任链校验。
    /// </summary>
    [OneTimeSetUp]
    public void CreateCertificates() => _fixture = new SecurityHandshakeFixture();

    /// <summary>
    /// 所有服务器与通道退出后释放共享只读证书材料。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseCertificates() => _fixture.Dispose();

    /// <summary>
    /// 同一订阅动态身份在转移后保持稳定，公开SessionId与父数组更新，旧会话不能继续读取原节点或重传。
    /// </summary>
    [TestCase(false, TestName = "SubscriptionDiagnostics_TcpLiveTransfer")]
    [TestCase(true, TestName = "SubscriptionDiagnostics_TcpOrphanTransfer")]
    public async Task TransferMovesOwnershipAndSessionReferencesWithoutReplacingTheDiagnosticNode(bool closeOriginal)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); var clock = new HandshakeClock();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock) { Security = _fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt) };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var first = await Client(endpoint, timeout.Token); await using var second = await Client(endpoint, timeout.Token);
        var originalToken = first.AuthenticationToken; var originalId = server.FindSession(originalToken).SessionId;
        var targetId = server.FindSession(second.AuthenticationToken).SessionId;
        var subscription = await first.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 2,
            RequestedLifetimeCount = 1000,
            PublishingEnabled = true
        }, timeout.Token);
        var id = subscription.SubscriptionId;
        var created = await first.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = id,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = UaNodeIds.NamespaceArray, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { SamplingInterval = 20, QueueSize = 2 } } }
        }, timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var root = await Resolve(first, UaNodeIds.SubscriptionDiagnosticsArray, "SubscriptionDiagnostics", timeout.Token);
        var sourceArray = await Resolve(first, originalId, "SubscriptionDiagnosticsArray", timeout.Token);
        var targetArray = await Resolve(second, targetId, "SubscriptionDiagnosticsArray", timeout.Token);
        var countNode = await Resolve(first, root, "PublishRequestCount", timeout.Token);
        Assert.That(server.AddressSpace.TryGetNode(root, out var originalNode), Is.True);
        var before = Decode(await Read(first, root, timeout.Token));
        Assert.That(before.SessionId, Is.EqualTo(originalId)); Assert.That(before.SessionId, Is.Not.EqualTo(originalToken));
        Assert.That(before.MonitoredItemCount, Is.EqualTo(1)); Assert.That(before.PublishRequestCount, Is.Zero);
        Assert.That(DecodeArray(await Read(first, sourceArray, timeout.Token)).Single().SubscriptionId, Is.EqualTo(id));
        Assert.That(DecodeArray(await Read(second, targetArray, timeout.Token)), Is.Empty);
        Assert.That((await Read(second, root, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        clock.Advance(TimeSpan.FromMilliseconds(20)); server.Subscriptions.ProcessDueWork();
        var firstMessage = await first.PublishAsync(new PublishRequest(), timeout.Token);
        Assert.That(firstMessage.NotificationMessage.NotificationData, Is.Not.Empty);
        Assert.That((await Read(first, countNode, timeout.Token)).Value!.Value.GetUInt32(), Is.EqualTo(1));
        if (closeOriginal)
        {
            await first.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = false }, timeout.Token);
            Assert.That(DecodeArray(await Read(second, UaNodeIds.SubscriptionDiagnosticsArray, timeout.Token)), Is.Empty);
            Assert.That(((SubscriptionDiagnosticsDataType)UaMessageEncoding.DecodeExtension(server.Subscriptions.CaptureDiagnosticArray(null).Single())!).SessionId.IsNull, Is.True);
            Assert.That(originalNode!.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        }
        var transfer = await second.TransferSubscriptionsAsync(new TransferSubscriptionsRequest { SubscriptionIds = new[] { id } }, timeout.Token);
        Assert.That(transfer.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(transfer.Results!.Single().AvailableSequenceNumbers, Is.EqualTo(new[] { firstMessage.NotificationMessage.SequenceNumber }));
        var after = Decode(await Read(second, root, timeout.Token));
        Assert.That(after.SessionId, Is.EqualTo(targetId)); Assert.That(after.SessionId, Is.Not.EqualTo(second.AuthenticationToken));
        Assert.That(after.SubscriptionId, Is.EqualTo(id)); Assert.That(after.TransferRequestCount, Is.EqualTo(1));
        Assert.That(after.TransferredToSameClientCount, Is.EqualTo(1)); Assert.That(after.TransferredToAltClientCount, Is.Zero);
        Assert.That(after.PublishRequestCount, Is.EqualTo(1)); Assert.That(after.UnacknowledgedMessageCount, Is.EqualTo(1));
        Assert.That(server.AddressSpace.TryGetNode(root, out var transferredNode), Is.True); Assert.That(transferredNode, Is.SameAs(originalNode));
        Assert.That(DecodeArray(await Read(second, targetArray, timeout.Token)).Single().SubscriptionId, Is.EqualTo(id));
        var references = await second.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[] { new BrowseDescription {
            NodeId = targetArray, BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = UaNodeIds.HasComponent, ResultMask = UaBrowseResultMasks.All } }
        }, timeout.Token);
        Assert.That(references.Results!.Single().References!.Select(value => value.NodeId.NodeId), Is.EqualTo(new[] { root }));
        if (!closeOriginal)
        {
            Assert.That(DecodeArray(await Read(first, sourceArray, timeout.Token)), Is.Empty);
            Assert.That((await Read(first, root, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
            Assert.That((await Read(first, countNode, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
            Assert.That(await Assert.ThrowsAsync<UaException>(async () => await first.RepublishAsync(new RepublishRequest
            {
                SubscriptionId = id,
                RetransmitSequenceNumber = firstMessage.NotificationMessage.SequenceNumber
            }, timeout.Token)),
                Has.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadSubscriptionIdInvalid));
        }
        var replay = await second.RepublishAsync(new RepublishRequest { SubscriptionId = id, RetransmitSequenceNumber = firstMessage.NotificationMessage.SequenceNumber }, timeout.Token);
        Assert.That(replay.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(firstMessage.NotificationMessage.NotificationData!.Single().Body));
        Assert.That(Decode(await Read(second, root, timeout.Token)).RepublishMessageCount, Is.EqualTo(1));
        var deleted = await second.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { id } }, timeout.Token);
        Assert.That(deleted.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That((await Read(second, root, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That((await Read(second, countNode, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(DecodeArray(await Read(second, targetArray, timeout.Token)), Is.Empty);
        Assert.That(originalNode!.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That((await Read(second, UaNodeIds.NamespaceArray, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 诊断对象被监控时并发停采和恢复不能形成锁环，旧监控绑定退休后只报告失效品质，不跟随同编号新节点。
    /// </summary>
    [Test]
    public async Task MonitoredDiagnosticReadsContinueAcrossCollectionTransitionsWithoutRebindingOldItems()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); var clock = new HandshakeClock();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock) { Security = _fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt) };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = await Client(endpoint, timeout.Token);
        var subscription = (await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 1000,
            RequestedMaxKeepAliveCount = 10,
            PublishingEnabled = true
        }, timeout.Token)).SubscriptionId;
        var root = await Resolve(client, UaNodeIds.SubscriptionDiagnosticsArray, "SubscriptionDiagnostics", timeout.Token);
        var count = await Resolve(client, root, "PublishRequestCount", timeout.Token);
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = count, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { SamplingInterval = 20, QueueSize = 8, DiscardOldest = true } } }
        }, timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromMilliseconds(20)); server.Subscriptions.ProcessDueWork();
        var initial = await client.PublishAsync(new PublishRequest(), timeout.Token);
        Assert.That(((DataChangeNotification)UaMessageEncoding.DecodeExtension(initial.NotificationMessage.NotificationData!.Single())!).MonitoredItems!.Single().Value.StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        var sampling = Task.Run(() =>
        {
            for (var index = 0; index < 40; index++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(20)); server.Subscriptions.ProcessDueWork();
            }
        }, timeout.Token);
        var transitions = Task.Run(() => { for (var index = 0; index < 8; index++) { server.Diagnostics.Enabled = false; server.Diagnostics.Enabled = true; } }, timeout.Token);
        var reads = Task.Run(async () =>
        {
            for (var index = 0; index < 16; index++)
                Assert.That((await Read(client, UaNodeIds.NamespaceArray, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        }, timeout.Token);
        await Task.WhenAll(sampling, transitions, reads).WaitAsync(timeout.Token);
        Assert.That((await Read(client, count, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromMilliseconds(20)); server.Subscriptions.ProcessDueWork();
        var retired = await client.PublishAsync(new PublishRequest(), timeout.Token);
        var changes = (DataChangeNotification)UaMessageEncoding.DecodeExtension(retired.NotificationMessage.NotificationData!.Single())!;
        Assert.That(changes.MonitoredItems!.Last().Value.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(changes.MonitoredItems!.Last().Value.Value, Is.Null);
        Assert.That(Decode(await Read(client, root, timeout.Token)).MonitoredItemCount, Is.EqualTo(1));
    }

    /// <summary>
    /// 每条连接使用真实应用证书，证书身份与会话应用URI一致，失败时释放已取得资源。
    /// </summary>
    private async Task<UaClient> Client(string endpoint, CancellationToken cancellation)
    {
        var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = _fixture.Clock,
            Security = _fixture.ClientOptions(MessageSecurityMode.SignAndEncrypt)
        };
        try { await client.ConnectAsync(endpoint, cancellation); await client.OpenSessionAsync(cancellation); return client; }
        catch { await client.DisposeAsync(); throw; }
    }

    /// <summary>
    /// 标准Browse服务按实际限定名寻找唯一子节点，拒绝缺项、重复项或服务级失败。
    /// </summary>
    private static async Task<UaNodeId> Resolve(UaClient client, UaNodeId parent, string name, CancellationToken cancellation)
    {
        var result = await client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[] { new BrowseDescription {
            NodeId = parent, BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = UaNodeIds.HasComponent, ResultMask = UaBrowseResultMasks.All } }
        }, cancellation);
        Assert.That(result.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good)); Assert.That(result.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return result.Results!.Single().References!.Single(value => value.BrowseName == new UaQualifiedName(0, name)).NodeId.NodeId;
    }

    /// <summary>
    /// 线上每次读取检查服务头和结果数量，错误品质由调用者验证，不能被本地快照替代。
    /// </summary>
    private static async Task<UaDataValue> Read(UaClient client, UaNodeId id, CancellationToken cancellation)
    {
        var result = await client.ReadAsync(new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value } } }, cancellation);
        Assert.That(result.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good)); Assert.That(result.Results, Has.Length.EqualTo(1)); return result.Results![0];
    }

    /// <summary>
    /// 标量诊断必须是标准源生成结构，错误品质和不透明正文不能冒充成功。
    /// </summary>
    private static SubscriptionDiagnosticsDataType Decode(UaDataValue value)
    {
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return (SubscriptionDiagnosticsDataType)UaMessageEncoding.DecodeExtension((UaExtensionObject)value.Value!.Value.Value!)!;
    }

    /// <summary>
    /// 数组独立解码每个可见元素，空目录仍需实际Good品质和正确的数组标记。
    /// </summary>
    private static SubscriptionDiagnosticsDataType[] DecodeArray(UaDataValue value)
    {
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(value.Value!.Value.IsArray, Is.True);
        return ((UaExtensionObject[])value.Value.Value.Value!).Select(encoded => (SubscriptionDiagnosticsDataType)UaMessageEncoding.DecodeExtension(encoded)!).ToArray();
    }
}
