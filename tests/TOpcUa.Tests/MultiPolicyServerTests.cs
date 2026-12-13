using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>同一监听的多策略发现、握手、续期及证书代次必须共同遵守一个服务器身份。</summary>
public sealed class MultiPolicyServerTests
{
    /// <summary>三个已实现的现代 RSA 策略，顺序同时作为发现顺序的预期。</summary>
    private static readonly string[] Policies = { UaSecurityPolicies.Basic256Sha256,
        UaSecurityPolicies.Aes128_Sha256_RsaOaep, UaSecurityPolicies.Aes256_Sha256_RsaPss };

    /// <summary>并行策略连接读写和订阅的同一业务值。</summary>
    private static readonly UaNodeId ValueId = new("multi-policy-value", 1);

    /// <summary>一次签发本类只读证书；每个用例仍持有独立服务器、连接和配置。</summary>
    private SecurityHandshakeFixture _fixture = null!;

    /// <summary>创建真实 CA、CRL 及客户端和服务端证书。</summary>
    [OneTimeSetUp]
    public void CreateCertificates() => _fixture = new();

    /// <summary>所有连接排空后释放本类原始证书。</summary>
    [OneTimeTearDown]
    public void DisposeCertificates() => _fixture.Dispose();

    /// <summary>发现按地址与去重策略排列，实际并发会话、用户名和续期均固定各自策略。</summary>
    [Test]
    public async Task AllPoliciesShareEndpointsButKeepSeparateChannelAlgorithms()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var additional = new[] { Policies[1], Policies[2], Policies[0], Policies[2] };
        var clock = new HandshakeClock();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock)
        {
            Security = Security(additional),
            UserNameValidator = static (user, password) => user == "operator" && password.SequenceEqual("password"u8)
        };
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "PolicyValue"),
            new UaLocalizedText("PolicyValue"), UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(10)), writable: true));
        var first = SecurityHandshakeFixture.AllocateEndpoint();
        var alias = new UriBuilder(first) { Path = "/second" }.Uri.AbsoluteUri;
        await server.StartAsync(new[] { first, alias }, timeout.Token);
        additional[0] = UaSecurityPolicies.None;
        await using var discovery = new UaClient(); await discovery.ConnectAsync(first, timeout.Token);
        var endpoints = (await discovery.GetEndpointsAsync(new(), timeout.Token)).Endpoints!;
        Assert.That(endpoints.Select(static item => item.EndpointUrl), Is.EqualTo(new[] { first, first, first, alias, alias, alias }));
        Assert.That(endpoints.Select(static item => item.SecurityPolicyUri), Is.EqualTo(Policies.Concat(Policies)));
        foreach (var endpoint in endpoints)
        {
            Assert.That(endpoint.SecurityMode, Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
            Assert.That(endpoint.Server.DiscoveryUrls, Is.EqualTo(new[] { first, alias }));
            Assert.That(endpoint.UserIdentityTokens!.Single(static token => token.TokenType == UserTokenType.UserName).SecurityPolicyUri,
                Is.EqualTo(endpoint.SecurityPolicyUri));
        }
        var clients = Policies.Select(policy => Client(policy, userName: true)).ToArray();
        try
        {
            await Task.WhenAll(clients.Select(async client => { await client.ConnectAsync(alias, timeout.Token); await client.OpenSessionAsync(timeout.Token); }));
            foreach (var client in clients)
            {
                await client.RenewSecureChannelAsync(timeout.Token);
                var subscription = await client.CreateSubscriptionAsync(new()
                {
                    RequestedPublishingInterval = 20,
                    RequestedMaxKeepAliveCount = 100,
                    RequestedLifetimeCount = 300,
                    PublishingEnabled = true
                }, timeout.Token);
                var item = await client.CreateMonitoredItemsAsync(new()
                {
                    SubscriptionId = subscription.SubscriptionId,
                    ItemsToCreate = new[] { new MonitoredItemCreateRequest {
                        ItemToMonitor = new() { NodeId = ValueId, AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                        RequestedParameters = new() { ClientHandle = 1, SamplingInterval = 10, QueueSize = 2, DiscardOldest = true } } }
                }, timeout.Token);
                Assert.That(item.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
            }
            var changed = await clients[0].WriteAsync(new()
            {
                NodesToWrite = new[] { new WriteValue { NodeId = ValueId,
                AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(27)) } }
            }, timeout.Token);
            Assert.That(changed.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            clock.Advance(TimeSpan.FromMilliseconds(20)); server.Subscriptions.ProcessDueWork();
            foreach (var client in clients)
            {
                var published = await client.PublishAsync(new(), timeout.Token);
                var data = (DataChangeNotification)UaMessageEncoding.DecodeExtension(published.NotificationMessage.NotificationData!.Single())!;
                Assert.That(data.MonitoredItems!.Last().Value.Value!.Value.GetInt32(), Is.EqualTo(27));
                Assert.That((await client.ReadAsync(ReadValue(), timeout.Token)).Results!.Single().Value!.Value.GetInt32(), Is.EqualTo(27));
            }
            using var primary = server.CopyIdentity(Policies[0]); using var aes = server.CopyIdentity(Policies[1]); using var pss = server.CopyIdentity(Policies[2]);
            Assert.That(aes.Epoch, Is.SameAs(primary.Epoch)); Assert.That(pss.Epoch, Is.SameAs(primary.Epoch));
            Assert.That(aes.Certificate, Is.Not.SameAs(primary.Certificate)); Assert.That(pss.Certificate, Is.Not.SameAs(primary.Certificate));
        }
        finally { foreach (var client in clients) await client.DisposeAsync(); }
    }

    /// <summary>未公布策略和错误模式都在握手拒绝，随后合法策略仍能建立会话。</summary>
    [TestCase(UaSecurityPolicies.Basic256, MessageSecurityMode.SignAndEncrypt)]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, MessageSecurityMode.Sign)]
    public async Task UnconfiguredPolicyAndWrongModeAreRejectedWithoutPoisoningListener(string policy, MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock) { Security = Security(Policies[1..]) };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var rejected = Client(policy, mode: mode);
        var failure = await Assert.ThrowsAsync<UaException>(async () => await rejected.ConnectAsync(endpoint, timeout.Token));
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
        await using var valid = Client(Policies[2]); await valid.ConnectAsync(endpoint, timeout.Token); await valid.OpenSessionAsync(timeout.Token);
        Assert.That(valid.AuthenticationToken.IsNull, Is.False);
    }

    /// <summary>两个端口共用会话配额，订阅转移后保留原重传消息和业务值。</summary>
    [Test]
    public async Task SessionQuotaAndSubscriptionTransferSpanPhysicalListeners()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock) { Security = Security(Policies[1..]), MaximumSessions = 2 };
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "PolicyValue"),
            new UaLocalizedText("PolicyValue"), UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(10)), writable: true));
        var first = SecurityHandshakeFixture.AllocateEndpoint();
        string second;
        using (var reserved = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, new Uri(first).Port))
        { reserved.Start(); second = SecurityHandshakeFixture.AllocateEndpoint(); }
        await server.StartAsync(new[] { first, second }, timeout.Token);
        await using var original = Client(Policies[1]); await original.ConnectAsync(first, timeout.Token); await original.OpenSessionAsync(timeout.Token);
        var subscription = await original.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 10,
            RequestedLifetimeCount = 1000,
            RequestedMaxKeepAliveCount = 10,
            PublishingEnabled = true
        }, timeout.Token);
        var monitored = await original.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = ValueId, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { ClientHandle = 7, SamplingInterval = 0, QueueSize = 4, DiscardOldest = true } } }
        }, timeout.Token);
        Assert.That(monitored.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var published = await original.PublishAsync(new(), timeout.Token);
        var token = original.AuthenticationToken;
        await using var successor = Client(Policies[1]); await successor.ConnectAsync(second, timeout.Token);
        await successor.OpenSessionAsync(timeout.Token);
        Assert.That(successor.AuthenticationToken, Is.Not.EqualTo(token));
        await using var rejected = Client(Policies[0]); await rejected.ConnectAsync(second, timeout.Token);
        var limit = await Assert.ThrowsAsync<UaException>(async () => await rejected.OpenSessionAsync(timeout.Token));
        Assert.That(limit!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManySessions));
        await original.CloseSessionAsync(new() { DeleteSubscriptions = false }, timeout.Token);
        var transfer = await successor.TransferSubscriptionsAsync(new() { SubscriptionIds = new[] { subscription.SubscriptionId } }, timeout.Token);
        Assert.That(transfer.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(transfer.Results!.Single().AvailableSequenceNumbers, Is.EqualTo(new[] { published.NotificationMessage.SequenceNumber }));
        var replay = await successor.RepublishAsync(new()
        {
            SubscriptionId = subscription.SubscriptionId,
            RetransmitSequenceNumber = published.NotificationMessage.SequenceNumber
        }, timeout.Token);
        Assert.That(replay.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(published.NotificationMessage.NotificationData!.Single().Body));
        Assert.That((await successor.ReadAsync(ReadValue(), timeout.Token)).Results!.Single().Value!.Value.GetInt32(), Is.EqualTo(10));
        await using var admitted = Client(Policies[0]);
        await admitted.ConnectAsync(second, timeout.Token);
        await admitted.OpenSessionAsync(timeout.Token);
        Assert.That(admitted.AuthenticationToken.IsNull, Is.False);
    }

    /// <summary>附加策略无效或证书算法不匹配时，整个启动失败且不留下主监听。</summary>
    [TestCase(UaSecurityPolicies.None)]
    [TestCase(UaSecurityPolicies.ECC_nistP256)]
    public async Task InvalidAdditionalPolicyRejectsTheWholeStartup(string policy)
    {
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock) { Security = Security(new[] { policy }) };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        var failure = await Assert.ThrowsAsync<UaException>(async () => await server.StartAsync(endpoint));
        Assert.That(failure, Is.Not.Null); Assert.That(server.Endpoint, Is.Null); Assert.That(server.Identity, Is.Null);
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, new Uri(endpoint).Port); listener.Start();
    }

    /// <summary>主策略支持的证书不一定满足附加策略，提交前须验证全部私钥和密钥尺寸。</summary>
    [Test]
    public async Task RotationRejectsAnIdentityIncompatibleWithAnAdditionalPolicy()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var weakPolicy = UaSecurityPolicies.Basic128Rsa15;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock)
        {
            Security = new()
            {
                SecurityPolicyUri = weakPolicy,
                AdditionalSecurityPolicyUris = new[] { Policies[0] },
                ApplicationCertificate = _fixture.ServerCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(_fixture.ServerCertificate, _fixture.Certificates.Issuer),
                CertificateValidator = _fixture.Validator
            }
        };
        var configuration = server.EnableServerConfiguration();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        using var original = server.CopyIdentity();
        using var shorter = _fixture.Certificates.CreateApplication(SecurityHandshakeFixture.ServerUri, keySize: 1024);
        var pfx = shorter.Export(X509ContentType.Pkcs12);
        try
        {
            Assert.That(configuration.UpdateCertificate(default, UaServerConfigurationIds.RsaMinApplicationCertificateType,
                shorter.RawData, privateKeyFormat: "PFX", privateKey: pfx), Is.True);
            var failure = Assert.Throws<UaException>(() => configuration.ApplyChanges(timeout.Token));
            Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateUseNotAllowed));
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
        using var current = server.CopyIdentity(Policies[0]); Assert.That(current.Epoch, Is.SameAs(original.Epoch));
        await using var client = Client(Policies[0]); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        Assert.That(client.AuthenticationToken.IsNull, Is.False);
    }

    /// <summary>在线轮换原子替换三个策略身份；旧通道按原宽限退出，新通道不被错误当成旧证书代次。</summary>
    [Test]
    public async Task RotationPublishesEveryPolicyInOneEpochAndRetiresOnlyOldChannels()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock) { Security = Security(Policies[1..]) };
        var configuration = server.EnableServerConfiguration();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        var previous = Policies.Select(policy => Client(policy)).ToArray();
        var successors = Array.Empty<UaClient>();
        try
        {
            foreach (var client in previous) { await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token); }
            using var identity = server.CopyIdentity();
            using var next = _fixture.Certificates.CreateApplication(SecurityHandshakeFixture.ServerUri);
            var pfx = next.Export(X509ContentType.Pkcs12);
            try
            {
                Assert.That(configuration.UpdateCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType,
                    next.RawData, privateKeyFormat: "PFX", privateKey: pfx), Is.True);
                configuration.ApplyChanges(timeout.Token);
            }
            finally { CryptographicOperations.ZeroMemory(pfx); }
            using var replacement = server.CopyIdentity();
            Assert.That(replacement.Epoch, Is.Not.SameAs(identity.Epoch));
            foreach (var policy in Policies)
            {
                using var selected = server.CopyIdentity(policy);
                Assert.That(selected.Epoch, Is.SameAs(replacement.Epoch));
                Assert.That(selected.Certificate.RawData, Is.EqualTo(next.RawData));
            }
            successors = Policies.Select(policy => Client(policy, certificate: next)).ToArray();
            foreach (var client in successors) { await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token); }
            foreach (var client in previous)
            {
                var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = client.Channel!.ClosedToken.Register(() => retired.TrySetResult());
                await retired.Task.WaitAsync(timeout.Token);
            }
            foreach (var client in successors)
            {
                await client.RenewSecureChannelAsync(timeout.Token);
                var status = await client.ReadAsync(new()
                {
                    NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerStatusState,
                    AttributeId = UaAttributeIds.Value } }
                }, timeout.Token);
                Assert.That(status.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
                Assert.That(client.Channel!.ClosedToken.IsCancellationRequested, Is.False);
            }
        }
        finally
        {
            foreach (var client in previous) await client.DisposeAsync();
            foreach (var client in successors) await client.DisposeAsync();
        }
    }

    /// <summary>后续地址的主机验证失败使证书提交整体回滚，原身份和全部策略继续服务。</summary>
    [Test]
    public async Task RotationRejectsCertificateMissingASecondaryHostAndKeepsAllPolicies()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var original = _fixture.Certificates.CreateApplication(SecurityHandshakeFixture.ServerUri, host: "localhost");
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock) { Security = Security(Policies[1..], original) };
        var configuration = server.EnableServerConfiguration();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        var alias = new UriBuilder(endpoint) { Host = "localhost", Path = "/dns" }.Uri.AbsoluteUri;
        await server.StartAsync(new[] { endpoint, alias }, timeout.Token);
        using var identity = server.CopyIdentity();
        using var invalid = _fixture.Certificates.CreateApplication(SecurityHandshakeFixture.ServerUri);
        var pfx = invalid.Export(X509ContentType.Pkcs12);
        try
        {
            Assert.That(configuration.UpdateCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType,
                invalid.RawData, privateKeyFormat: "PFX", privateKey: pfx), Is.True);
            var failure = Assert.Throws<UaException>(() => configuration.ApplyChanges(timeout.Token));
            Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateHostNameInvalid));
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
        using var current = server.CopyIdentity(); Assert.That(current.Epoch, Is.SameAs(identity.Epoch));
        foreach (var policy in Policies)
        {
            using var selected = server.CopyIdentity(policy); Assert.That(selected.Epoch, Is.SameAs(identity.Epoch));
            await using var client = Client(policy, certificate: original);
            await client.ConnectAsync(alias, timeout.Token); await client.OpenSessionAsync(timeout.Token);
            Assert.That(client.AuthenticationToken.IsNull, Is.False);
        }
    }

    /// <summary>保留显式三策略配置，调用方数组在启动后不再参与运行状态。</summary>
    private UaServerSecurityOptions Security(string[] additional, X509Certificate2? certificate = null)
        => new()
        {
            ApplicationCertificate = certificate ?? _fixture.ServerCertificate,
            ApplicationCertificateChain = CertificateFixture.EncodeChain(certificate ?? _fixture.ServerCertificate, _fixture.Certificates.Issuer),
            CertificateValidator = _fixture.Validator,
            AdditionalSecurityPolicyUris = additional
        };

    /// <summary>每个客户端固定自身算法与完整双向信任链，不借用服务器选中的活动算法。</summary>
    private UaClient Client(string policy, bool userName = false, MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt,
        X509Certificate2? certificate = null)
        => new()
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = _fixture.Clock,
            UserIdentity = userName ? new() { UserName = "operator", PasswordUtf8 = "password"u8.ToArray() } : null,
            Security = certificate == null ? _fixture.ClientOptions(mode, policy) : new()
            {
                SecurityPolicyUri = policy,
                SecurityMode = mode,
                ApplicationCertificate = _fixture.ClientCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(_fixture.ClientCertificate, _fixture.Certificates.Issuer),
                ServerCertificate = CertificateFixture.EncodeChain(certificate, _fixture.Certificates.Issuer),
                ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
                CertificateValidator = _fixture.Validator
            }
        };

    /// <summary>固定读取业务值，确保协议结果对应各自连接的相同节点。</summary>
    private static ReadRequest ReadValue() => new() { NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } } };
}
