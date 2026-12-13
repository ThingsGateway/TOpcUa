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
/// 真实 Foundation TCP 上验证订阅服务分派、异步发布与会话退场，所有业务期限使用独占单调时钟。
/// </summary>
public sealed class SubscriptionTransportTests
{
    /// <summary>
    /// 字符串业务身份不会与标准命名空间的协议编号混淆。
    /// </summary>
    private static readonly UaNodeId SourceId = new("subscription-source", 1);

    /// <summary>
    /// 混合监控项结果、精确变化、时标、确认与重传都经过真实线编码，挂起发布不能阻塞同连接读请求。
    /// </summary>
    [Test]
    public async Task ServicesPublishAndRepublishAcrossFoundationTcp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var source = InstallSource(server, clock);
        var endpoint = Endpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var subscription = await Subscribe(client, timeout.Token);
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[]
            {
                Item(SourceId), Item(new UaNodeId("missing", 1)),
                new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = SourceId, AttributeId = UaAttributeIds.Executable },
                    MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters()
                }
            }
        }, timeout.Token);
        Assert.That(created.Results!.Select(item => item.StatusCode), Is.EqualTo(new[]
        {
            UaStatusCodes.Good, UaStatusCodes.BadNodeIdUnknown, UaStatusCodes.BadAttributeIdInvalid
        }));
        var waiting = client.PublishAsync(new PublishRequest(), timeout.Token).AsTask();
        Assert.That(await ReadSource(client, timeout.Token), Is.EqualTo(10));
        Assert.That(waiting.IsCompleted, Is.False);
        Advance(server, clock, 20);
        var initial = await waiting;
        Assert.That(initial.SubscriptionId, Is.EqualTo(subscription));
        Assert.That(initial.NotificationMessage.SequenceNumber, Is.EqualTo(1));
        var changed = Change(initial);
        Assert.That(changed.ClientHandle, Is.EqualTo(11));
        Assert.That(changed.Value.Value!.Value.GetInt32(), Is.EqualTo(10));
        Assert.That(changed.Value.SourceTimestamp, Is.EqualTo(clock.GetUtcNow().UtcDateTime.AddMilliseconds(-20)));
        Assert.That(changed.Value.ServerTimestamp, Is.Not.Null);
        var replay = await client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription,
            RetransmitSequenceNumber = initial.NotificationMessage.SequenceNumber
        }, timeout.Token);
        Assert.That(replay.NotificationMessage.NotificationData![0].Body, Is.EqualTo(initial.NotificationMessage.NotificationData![0].Body));
        source.UpdateValue(new UaDataValue(UaVariant.FromInt32(21), SourceTimestamp: clock.GetUtcNow().UtcDateTime));
        Advance(server, clock, 20);
        var second = await client.PublishAsync(new PublishRequest
        {
            SubscriptionAcknowledgements = new[] { new SubscriptionAcknowledgement { SubscriptionId = subscription, SequenceNumber = 1 } }
        }, timeout.Token);
        Assert.That(second.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(second.AvailableSequenceNumbers, Is.EqualTo(new uint[] { 2 }));
        Assert.That(Change(second).Value.Value!.Value.GetInt32(), Is.EqualTo(21));
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription,
            RetransmitSequenceNumber = 1
        }, timeout.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadMessageNotAvailable));
        Assert.That(await ReadSource(client, timeout.Token), Is.EqualTo(21));
    }

    /// <summary>
    /// 超时、标准 Cancel 与 CloseSession 分别结束真实在途发布，失败后同连接可以重新建立会话和订阅。
    /// </summary>
    [Test]
    public async Task TimeoutCancellationAndSessionCloseEndPendingPublishes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        InstallSource(server, clock);
        var endpoint = Endpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        await Subscribe(client, timeout.Token);
        var expiring = client.PublishAsync(new PublishRequest { RequestHeader = new RequestHeader { TimeoutHint = 19 } }, timeout.Token).AsTask();
        Assert.That(await ReadSource(client, timeout.Token), Is.EqualTo(10));
        Advance(server, clock, 18);
        Assert.That(expiring.IsCompleted, Is.False);
        Advance(server, clock, 1);
        var expired = await Assert.ThrowsAsync<UaException>(async () => await expiring);
        Assert.That(expired!.StatusCode, Is.EqualTo(UaStatusCodes.BadTimeout));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var cancelled = client.PublishAsync(new PublishRequest(), cancel.Token).AsTask();
        Assert.That(await ReadSource(client, timeout.Token), Is.EqualTo(10));
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await cancelled);
        Assert.That(await ReadSource(client, timeout.Token), Is.EqualTo(10));
        var closing = client.PublishAsync(new PublishRequest(), timeout.Token).AsTask();
        Assert.That(await ReadSource(client, timeout.Token), Is.EqualTo(10));
        await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, timeout.Token);
        var closed = await Assert.ThrowsAsync<UaException>(async () => await closing);
        Assert.That(closed!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        await client.OpenSessionAsync(timeout.Token);
        var subscription = await Subscribe(client, timeout.Token);
        var items = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { Item(SourceId) }
        }, timeout.Token);
        Assert.That(items.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var recovered = client.PublishAsync(new PublishRequest(), timeout.Token).AsTask();
        Assert.That(await ReadSource(client, timeout.Token), Is.EqualTo(10));
        Advance(server, clock, 20);
        var value = Change(await recovered).Value;
        Assert.That(value.Value!.Value.GetInt32(), Is.EqualTo(10));
        Assert.That(value.SourceTimestamp, Is.Null);
        Assert.That(value.ServerTimestamp, Is.Null);
    }

    /// <summary>
    /// 真实安全会话关闭保留订阅后，同一应用在新通道接管原监控项、未确认消息和客户端句柄。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Basic256Sha256, TestName = "SubscriptionTransfer_BasicSign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Basic256Sha256, TestName = "SubscriptionTransfer_BasicEncrypt")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Aes128_Sha256_RsaOaep, TestName = "SubscriptionTransfer_Aes128Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Aes128_Sha256_RsaOaep, TestName = "SubscriptionTransfer_Aes128Encrypt")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Aes256_Sha256_RsaPss, TestName = "SubscriptionTransfer_PssSign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Aes256_Sha256_RsaPss, TestName = "SubscriptionTransfer_PssEncrypt")]
    public async Task SecureTransferRecoversRetainedSubscription(MessageSecurityMode mode, string policy)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var certificates = new SecurityHandshakeFixture();
        var clock = new HandshakeClock();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock) { Security = certificates.ServerOptions(mode, policyUri: policy) };
        var source = InstallSource(server, clock);
        var endpoint = Endpoint();
        await server.StartAsync(endpoint, timeout.Token);
        uint subscription;
        NotificationMessage original;
        await using (var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = clock,
            Security = certificates.ClientOptions(mode, policy)
        })
        {
            await client.ConnectAsync(endpoint, timeout.Token);
            await client.OpenSessionAsync(timeout.Token);
            subscription = await Subscribe(client, timeout.Token);
            var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
            {
                SubscriptionId = subscription,
                TimestampsToReturn = TimestampsToReturn.Both,
                ItemsToCreate = new[] { Item(SourceId) }
            }, timeout.Token);
            Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Advance(server, clock, 20);
            original = (await client.PublishAsync(new PublishRequest(), timeout.Token)).NotificationMessage;
            Assert.That(original.SequenceNumber, Is.EqualTo(1));
            await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = false }, timeout.Token);
        }
        source.UpdateValue(new UaDataValue(UaVariant.FromInt32(77)));
        Advance(server, clock, 20);
        await using var recovered = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = clock,
            Security = certificates.ClientOptions(mode, policy)
        };
        await recovered.ConnectAsync(endpoint, timeout.Token);
        await recovered.OpenSessionAsync(timeout.Token);
        var transferred = await recovered.TransferSubscriptionsAsync(new TransferSubscriptionsRequest
        {
            SubscriptionIds = new[] { subscription },
            SendInitialValues = true
        }, timeout.Token);
        Assert.That(transferred.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(transferred.Results!.Single().AvailableSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
        var replay = await recovered.RepublishAsync(new RepublishRequest { SubscriptionId = subscription, RetransmitSequenceNumber = 1 }, timeout.Token);
        Assert.That(replay.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(original.NotificationData!.Single().Body));
        var notification = await recovered.PublishAsync(new PublishRequest(), timeout.Token);
        Assert.That(notification.SubscriptionId, Is.EqualTo(subscription));
        Assert.That(Change(notification).ClientHandle, Is.EqualTo(11));
        Assert.That(Change(notification).Value.Value!.Value.GetInt32(), Is.EqualTo(77));
    }

    /// <summary>
    /// 未签名的匿名通道即使应用 URI 相同也不能取得另一会话的订阅，拒绝后原所有者仍可正常读取和发布。
    /// </summary>
    [Test]
    public async Task AnonymousNoneCannotTransferAnotherSessionsSubscription()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        InstallSource(server, clock);
        var endpoint = Endpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var owner = new UaClient();
        await owner.ConnectAsync(endpoint, timeout.Token);
        await owner.OpenSessionAsync(timeout.Token);
        var subscription = await Subscribe(owner, timeout.Token);
        await using var other = new UaClient();
        await other.ConnectAsync(endpoint, timeout.Token);
        await other.OpenSessionAsync(timeout.Token);
        var denied = await other.TransferSubscriptionsAsync(new TransferSubscriptionsRequest { SubscriptionIds = new[] { subscription } }, timeout.Token);
        Assert.That(denied.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var pending = owner.PublishAsync(new PublishRequest(), timeout.Token).AsTask();
        Assert.That(await ReadSource(owner, timeout.Token), Is.EqualTo(10));
        Advance(server, clock, 20);
        Assert.That((await pending).SubscriptionId, Is.EqualTo(subscription));
        Assert.That(await ReadSource(other, timeout.Token), Is.EqualTo(10));
    }

    /// <summary>
    /// 未签名匿名会话转移自己的订阅属于无操作；不得误套跨会话安全限制或改变未确认消息和后继发布。
    /// </summary>
    [Test]
    public async Task SameSessionAnonymousNoneTransferPreservesReplayAndFutureChanges()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var source = InstallSource(server, clock);
        var endpoint = Endpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var owner = new UaClient();
        await owner.ConnectAsync(endpoint, timeout.Token);
        await owner.OpenSessionAsync(timeout.Token);
        var subscription = await Subscribe(owner, timeout.Token);
        var created = await owner.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { Item(SourceId) }
        }, timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Advance(server, clock, 20);
        var first = await owner.PublishAsync(new PublishRequest(), timeout.Token);
        Assert.That(Change(first).Value.Value!.Value.GetInt32(), Is.EqualTo(10));
        var original = first.NotificationMessage;
        var unchanged = await owner.TransferSubscriptionsAsync(new TransferSubscriptionsRequest
        {
            SubscriptionIds = new[] { subscription },
            SendInitialValues = true
        }, timeout.Token);
        Assert.That(unchanged.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(unchanged.Results!.Select(item => item.StatusCode), Is.EqualTo(new[] { UaStatusCodes.BadNothingToDo }));
        var replay = await owner.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription,
            RetransmitSequenceNumber = original.SequenceNumber
        }, timeout.Token);
        Assert.That(replay.NotificationMessage.SequenceNumber, Is.EqualTo(original.SequenceNumber));
        Assert.That(replay.NotificationMessage.PublishTime, Is.EqualTo(original.PublishTime));
        Assert.That(replay.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(original.NotificationData!.Single().Body));
        source.UpdateValue(new UaDataValue(UaVariant.FromInt32(21)));
        Advance(server, clock, 20);
        var changed = await owner.PublishAsync(new PublishRequest(), timeout.Token);
        Assert.That(changed.SubscriptionId, Is.EqualTo(subscription));
        Assert.That(changed.NotificationMessage.SequenceNumber, Is.EqualTo(original.SequenceNumber + 1));
        Assert.That(Change(changed).ClientHandle, Is.EqualTo(11));
        Assert.That(Change(changed).Value.Value!.Value.GetInt32(), Is.EqualTo(21));
        Assert.That(await ReadSource(owner, timeout.Token), Is.EqualTo(21));
    }

    /// <summary>
    /// 每次监听只选择当前空闲端口，测试实例不共享固定服务地址。
    /// </summary>
    private static string Endpoint()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return $"opc.tcp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/subscriptions";
    }

    /// <summary>
    /// 通过业务节点入口提供实际可读写的 Int32 数据源。
    /// </summary>
    private static UaNode InstallSource(UaServer server, HandshakeClock clock)
    {
        var node = new UaNode(SourceId, NodeClass.Variable, new UaQualifiedName(1, "Source"), new UaLocalizedText("Source"), UaNodeIds.Int32,
            new UaDataValue(UaVariant.FromInt32(10), SourceTimestamp: clock.GetUtcNow().UtcDateTime), writable: true);
        server.AddressSpace.AddNode(node);
        return node;
    }

    /// <summary>
    /// 长保活让测试只在明确推进的发布周期交付数据，避免取消与保活相互覆盖。
    /// </summary>
    private static async Task<uint> Subscribe(UaClient client, CancellationToken token)
    {
        return (await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 100,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }, token)).SubscriptionId;
    }

    /// <summary>
    /// 使用明确业务句柄与最短采样周期建立一个报告项。
    /// </summary>
    private static MonitoredItemCreateRequest Item(UaNodeId node)
    {
        return new MonitoredItemCreateRequest
        {
            ItemToMonitor = new ReadValueId { NodeId = node, AttributeId = UaAttributeIds.Value },
            MonitoringMode = MonitoringMode.Reporting,
            RequestedParameters = new MonitoringParameters { ClientHandle = 11, SamplingInterval = 10, QueueSize = 2, DiscardOldest = true }
        };
    }

    /// <summary>
    /// 读取响应同时作为同连接已处理前序服务的屏障，不依赖日志或全局收发计数。
    /// </summary>
    private static async Task<int> ReadSource(UaClient client, CancellationToken token)
    {
        var result = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = SourceId, AttributeId = UaAttributeIds.Value } }
        }, token);
        Assert.That(result.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return result.Results!.Single().Value!.Value.GetInt32();
    }

    /// <summary>
    /// 只推进本测试的单调时间，并调用同一生产调度入口处理到期工作。
    /// </summary>
    private static void Advance(UaServer server, HandshakeClock clock, int milliseconds)
    {
        clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
        server.Subscriptions.ProcessDueWork();
    }

    /// <summary>
    /// 解码扩展正文后核对唯一监控项，空保活或错误通知类型均不能伪装为数据成功。
    /// </summary>
    private static MonitoredItemNotification Change(PublishResponse response)
    {
        Assert.That(response.NotificationMessage.NotificationData, Has.Length.EqualTo(1));
        var change = UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData![0]);
        Assert.That(change, Is.TypeOf<DataChangeNotification>());
        return ((DataChangeNotification)change!).MonitoredItems!.Single();
    }
}
