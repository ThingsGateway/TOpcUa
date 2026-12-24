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

/// <summary>通过真实 TCP 验证同一服务器多地址共享运行时及整个监听批次的资源退场。</summary>
public sealed class MultiEndpointServerTests
{
    /// <summary>跨端口读写及订阅共用的业务节点。</summary>
    private static readonly UaNodeId ValueId = new("multi-listener-value", 1);

    /// <summary>两个物理端口和同端口的多个路径完整发现，跨端口写入触发另一端口的原订阅。</summary>
    [Test]
    public async Task MultiplePortsAndPathsShareValuesSubscriptionsAndDiscovery()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var clock = new HandshakeClock();
        var first = SecurityHandshakeFixture.AllocateEndpoint();
        var second = DistinctEndpoint(first);
        var alias = new UriBuilder(first) { Path = "/alias" }.Uri.AbsoluteUri;
        var input = new[] { first, second, alias, first };
        var expected = new[] { first, second, alias };
        var server = new UaServer(timeProvider: clock);
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "SharedValue"),
            new UaLocalizedText("SharedValue"), UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(10)), writable: true));
        try
        {
            await server.StartAsync(input, timeout.Token);
            input[0] = "opc.tcp://127.0.0.1:1/mutated";
            await using var writer = new UaClient();
            await using var subscriber = new UaClient();
            await using var aliasClient = new UaClient();
            await Open(writer, first, timeout.Token);
            await Open(subscriber, second, timeout.Token);
            await Open(aliasClient, alias, timeout.Token);
            foreach (var client in new[] { writer, subscriber, aliasClient })
            {
                var discovery = await client.GetEndpointsAsync(new(), timeout.Token);
                Assert.That(discovery.Endpoints!.Select(static item => item.EndpointUrl), Is.EqualTo(expected));
                foreach (var endpoint in discovery.Endpoints!)
                    Assert.That(endpoint.Server.DiscoveryUrls, Is.EqualTo(expected));
                var servers = await client.FindServersAsync(new(), timeout.Token);
                Assert.That(servers.Servers!.Single().DiscoveryUrls, Is.EqualTo(expected));
            }
            await using var sessionProbe = new UaClient(); await sessionProbe.ConnectAsync(second, timeout.Token);
            var createdSession = await sessionProbe.CreateSessionAsync(new()
            {
                RequestedSessionTimeout = 60000,
                ClientDescription = new() { ApplicationUri = "urn:multi-listener:probe", ApplicationType = ApplicationType.Client }
            }, timeout.Token);
            Assert.That(createdSession.ServerEndpoints!.Select(static item => item.EndpointUrl), Is.EqualTo(expected));
            var subscription = await subscriber.CreateSubscriptionAsync(new()
            {
                RequestedPublishingInterval = 20,
                RequestedMaxKeepAliveCount = 100,
                RequestedLifetimeCount = 300,
                PublishingEnabled = true
            }, timeout.Token);
            var monitored = await subscriber.CreateMonitoredItemsAsync(new()
            {
                SubscriptionId = subscription.SubscriptionId,
                TimestampsToReturn = TimestampsToReturn.Neither,
                ItemsToCreate = new[] { new MonitoredItemCreateRequest {
                    ItemToMonitor = new() { NodeId = ValueId, AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new() { ClientHandle = 1, SamplingInterval = 10, QueueSize = 2, DiscardOldest = true } } }
            }, timeout.Token);
            Assert.That(monitored.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
            clock.Advance(TimeSpan.FromMilliseconds(20)); server.Subscriptions.ProcessDueWork();
            var initial = await subscriber.PublishAsync(new(), timeout.Token);
            Assert.That(ChangedValue(initial), Is.EqualTo(10));
            var write = await writer.WriteAsync(new()
            {
                NodesToWrite = new[] { new WriteValue {
                NodeId = ValueId, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromInt32(42)) } }
            }, timeout.Token);
            Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            Assert.That(await Read(subscriber, timeout.Token), Is.EqualTo(42));
            Assert.That(await Read(aliasClient, timeout.Token), Is.EqualTo(42));
            clock.Advance(TimeSpan.FromMilliseconds(20)); server.Subscriptions.ProcessDueWork();
            var changed = await subscriber.PublishAsync(new(), timeout.Token);
            Assert.That(ChangedValue(changed), Is.EqualTo(42));
            var duplicate = await Assert.ThrowsAsync<InvalidOperationException>(async () => await server.StartAsync(new[] { first, second }, timeout.Token));
            Assert.That(duplicate, Is.Not.Null);
        }
        finally { await server.DisposeAsync(); }
        AssertReleased(first); AssertReleased(second);
    }

    /// <summary>优先本次连接时，发现与建会话按同一顺序返回完整目录，未注册路径仍使用主端点。</summary>
    [Test]
    public async Task RequestEndpointLeadsDiscoveryAndSessionWithoutChangingOtherConnections()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var first = SecurityHandshakeFixture.AllocateEndpoint();
        var second = DistinctEndpoint(first);
        var alias = new UriBuilder(first) { Path = "/alias" }.Uri.AbsoluteUri;
        var unknown = new UriBuilder(first) { Path = "/unknown" }.Uri.AbsoluteUri;
        var configured = new[] { first, second, alias };
        await using var server = new UaServer
        {
            Discovery = new() { ApplicationName = new("Discovery"), UseRequestEndpoint = true }
        };
        await server.StartAsync(configured, timeout.Token);
        foreach (var address in new[] { alias, second, first, unknown })
        {
            await using var client = new UaClient();
            await client.ConnectAsync(address, timeout.Token);
            var preferred = address == unknown ? first : address;
            var expected = configured.Where(url => url != preferred).Prepend(preferred).ToArray();
            var servers = await client.FindServersAsync(new(), timeout.Token);
            Assert.That(servers.Servers!.Single().DiscoveryUrls, Is.EqualTo(expected));
            var discovery = await client.GetEndpointsAsync(new(), timeout.Token);
            Assert.That(discovery.Endpoints!.Select(static item => item.EndpointUrl), Is.EqualTo(expected));
            foreach (var endpoint in discovery.Endpoints!)
                Assert.That(endpoint.Server.DiscoveryUrls, Is.EqualTo(new[] { preferred }));
            var session = await client.CreateSessionAsync(new()
            {
                RequestedSessionTimeout = 60000,
                ClientDescription = new() { ApplicationUri = "urn:discovery:probe", ApplicationType = ApplicationType.Client }
            }, timeout.Token);
            Assert.That(session.ServerEndpoints!.Select(static item => item.EndpointUrl), Is.EqualTo(expected));
        }
    }

    /// <summary>各物理端口均按服务器能力协商分块，超过 64 KiB 的业务值可写入并完整读回。</summary>
    [TestCase(16 * 1024)]
    [TestCase(128 * 1024)]
    public async Task LargeWritesUseServerChunkLengthOnEveryListener(int maximumChunkLength)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var first = SecurityHandshakeFixture.AllocateEndpoint();
        var endpoints = new[] { first, DistinctEndpoint(first) };
        await using var server = new UaServer { MaximumChunkLength = maximumChunkLength };
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), default,
            UaNodeIds.ByteString, new UaDataValue(new UaVariant(UaBuiltInType.ByteString, Array.Empty<byte>())), writable: true));
        await server.StartAsync(endpoints, timeout.Token);
        for (var index = 0; index < endpoints.Length; index++)
        {
            var expected = Enumerable.Repeat((byte)(index + 1), 100000).ToArray();
            await using var client = new UaClient { MaximumChunkLength = 128 * 1024 };
            await Open(client, endpoints[index], timeout.Token);
            var write = await client.WriteAsync(new WriteRequest
            {
                NodesToWrite = new[] { new WriteValue
            {
                NodeId = ValueId, AttributeId = UaAttributeIds.Value,
                Value = new UaDataValue(new UaVariant(UaBuiltInType.ByteString, expected))
            } }
            }, timeout.Token);
            Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            var read = await client.ReadAsync(new ReadRequest
            {
                NodesToRead = new[] { new ReadValueId
                { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
            }, timeout.Token);
            var actual = read.Results!.Single();
            Assert.That(actual.StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(actual.Value!.Value.Value, Is.EqualTo(expected));
        }
    }

    /// <summary>后续端口失败时撤销首监听及完整发现快照，解除占用后同一实例可重试。</summary>
    [Test]
    public async Task LaterPortFailureRollsBackEveryListenerAndCanRetry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var blocker = new TcpListener(IPAddress.Loopback, 0); blocker.Start();
        var second = $"opc.tcp://127.0.0.1:{((IPEndPoint)blocker.LocalEndpoint).Port}/occupied";
        var first = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = new UaServer();
        var failure = await Capture(server.StartAsync(new[] { first, second }, timeout.Token).AsTask());
        Assert.That(failure, Is.Not.Null);
        Assert.That(server.Endpoint, Is.Null);
        Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Shutdown));
        Assert.That(server.DescribeEndpoints(), Is.Empty);
        AssertReleased(first);
        blocker.Stop();
        await server.StartAsync(new[] { first, second }, timeout.Token);
        await using var client = new UaClient(); await Open(client, second, timeout.Token);
        var discovery = await client.GetEndpointsAsync(new(), timeout.Token);
        Assert.That(discovery.Endpoints!.Select(static item => item.EndpointUrl), Is.EqualTo(new[] { first, second }));
    }

    /// <summary>完整地址校验在建立任何监听前完成，末项无效不会留下首端口或身份。</summary>
    [TestCase("")]
    [TestCase("http://127.0.0.1:80/invalid")]
    public async Task InvalidLaterAddressNeverPublishesTheFirstListener(string invalid)
    {
        var first = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = new UaServer();
        Assert.That(await Capture(server.StartAsync(new[] { first, invalid }).AsTask()), Is.InstanceOf<ArgumentException>().Or.InstanceOf<UriFormatException>());
        Assert.That(server.Endpoint, Is.Null);
        AssertReleased(first);
    }

    /// <summary>启动取消或服务器释放均等待同一批次退场，后续端口不会越过停止边界。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task BatchCancellationAndDisposalDrainTheAdmittedStartup(bool dispose, bool secure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var fixture = new SecurityHandshakeFixture(); using var clock = new BlockingStartupClock();
        var first = SecurityHandshakeFixture.AllocateEndpoint(); var second = DistinctEndpoint(first);
        var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock) { Security = secure ? fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt) : null };
        Task? stopping = null;
        var starting = Task.Run(async () => await server.StartAsync(new[] { first, second }, cancellation.Token), timeout.Token);
        try
        {
            await clock.Entered.Task.WaitAsync(timeout.Token);
            if (!secure)
            {
                Assert.Throws<SocketException>(() => AssertReleased(first));
                Assert.Throws<SocketException>(() => AssertReleased(second));
            }
            if (dispose) stopping = server.DisposeAsync().AsTask(); else cancellation.Cancel();
            clock.Resume();
            Assert.That(await Capture(starting), Is.InstanceOf<OperationCanceledException>());
            if (stopping != null) await stopping.WaitAsync(timeout.Token);
            Assert.That(server.Endpoint, Is.Null); Assert.That(server.Identity, Is.Null);
            AssertReleased(first); AssertReleased(second);
            if (!dispose)
            {
                await server.StartAsync(new[] { first, second }, timeout.Token);
                Assert.That(server.DescribeEndpoints(), Has.Length.EqualTo(2));
            }
        }
        finally
        {
            clock.Resume(); await Capture(starting); await server.DisposeAsync();
        }
    }

    /// <summary>按端点限制的角色使用当前连接的真实逻辑地址，不能全部落在首个发布地址。</summary>
    [Test]
    public async Task EndpointRoleRulesDistinguishTheSelectedLogicalAddress()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var first = SecurityHandshakeFixture.AllocateEndpoint();
        var second = DistinctEndpoint(first);
        var alias = new UriBuilder(first) { Path = "/restricted" }.Uri.AbsoluteUri;
        await using var server = new UaServer();
        var role = server.Roles.AddRole("EndpointReader");
        server.Roles.Configure(role, new()
        {
            Identities = new[] { new IdentityMappingRuleType {
            CriteriaType = IdentityCriteriaType.Anonymous } },
            EndpointsExclude = false,
            Endpoints = new[] { new EndpointType { EndpointUrl = second } }
        });
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new(1, "Restricted"), new("Restricted"),
            UaNodeIds.Int32, new(UaVariant.FromInt32(42)), options: new()
            {
                RolePermissions = new[] {
                new RolePermissionType { RoleId = role, Permissions = PermissionType.Read } }
            }));
        await server.StartAsync(new[] { first, second, alias }, timeout.Token);
        foreach (var endpoint in new[] { first, second, alias })
        {
            await using var client = new UaClient();
            await Open(client, endpoint, timeout.Token);
            var read = await client.ReadAsync(new()
            {
                NodesToRead = new[] { new ReadValueId {
                NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
            }, timeout.Token);
            var value = read.Results!.Single();
            Assert.That(value.StatusCode, Is.EqualTo(endpoint == second ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied));
            if (endpoint == second) Assert.That(value.Value!.Value.GetInt32(), Is.EqualTo(42));
        }
    }

    /// <summary>使用已成功发送的业务服务建立会话，不以端口可连接替代协议成功。</summary>
    private static async Task Open(UaClient client, string endpoint, CancellationToken token)
    { await client.ConnectAsync(endpoint, token); await client.OpenSessionAsync(token); }

    /// <summary>独立读请求核对另一端口所见业务值。</summary>
    private static async Task<int> Read(UaClient client, CancellationToken token)
    {
        var result = await client.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } } }, token);
        Assert.That(result.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return result.Results!.Single().Value!.Value.GetInt32();
    }

    /// <summary>实际解码订阅正文，空保活不算数据更新。</summary>
    private static int ChangedValue(PublishResponse response)
        => ((DataChangeNotification)UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData!.Single())!).MonitoredItems!.Single().Value.Value!.Value.GetInt32();

    /// <summary>为第二个端口保留与首端口不同的操作系统选择结果。</summary>
    private static string DistinctEndpoint(string first)
    {
        using var reservation = new TcpListener(IPAddress.Loopback, new Uri(first).Port); reservation.Start();
        return SecurityHandshakeFixture.AllocateEndpoint();
    }

    /// <summary>重新绑定原端口验证服务器已释放物理监听。</summary>
    private static void AssertReleased(string endpoint)
    { using var listener = new TcpListener(IPAddress.Loopback, new Uri(endpoint).Port); listener.Start(); }

    /// <summary>保留失败类型供断言，成功必须显式返回空结果。</summary>
    private static async Task<Exception?> Capture(Task task)
    { try { await task; return null; } catch (Exception error) { return error; } }
}
