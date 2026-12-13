using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>验证 mTLS 会话的信任变更、应用证书轮换、来源绑定和私钥所有权。</summary>
public sealed class HttpsApplicationLifecycleTests
{
    /// <summary>测试HTTP适配地址匹配应用SAN，真实网络来源由独立TouchSocket测试验证。</summary>
    private static readonly Uri Endpoint = new UriBuilder(HttpsServerFixture.EndpointUrl) { Host = CertificateFixture.HostName }.Uri;

    /// <summary>信任提交后下一业务必须重新核对原完整链；拒绝不写入目标，恢复信任后原Token可继续使用。</summary>
    [Test]
    public async Task TrustRevocationRevalidatesTheOriginalChainAndRestorationKeepsTheSession()
    {
        using var pki = new SecurityHandshakeFixture();
        var server = ServerConfigurationTests.Server(pki);
        var configuration = server.EnableServerConfiguration();
        await using var fixture = new HttpsServerFixture(server) { TlsClientCertificate = pki.ClientCertificate };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(Endpoint, http, Options(pki));
        await client.OpenSessionAsync(fixture.Budget.Token);
        var original = client.AuthenticationToken;
        configuration.TrustList.Update(new()
        {
            SpecifiedLists = (uint)(TrustListMasks.TrustedCertificates | TrustListMasks.IssuerCertificates),
            TrustedCertificates = Array.Empty<byte[]>(),
            IssuerCertificates = new[] { pki.Certificates.Root.RawData, pki.Certificates.Issuer.RawData }
        }, fixture.Budget.Token);
        configuration.ApplyChanges(fixture.Budget.Token);
        var denied = await Assert.ThrowsAsync<UaException>(async () => await client.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue {
            NodeId = HttpsServerFixture.ValueId, AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(-9)) } }
        }, fixture.Budget.Token));
        Assert.That(denied!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateUntrusted));
        Assert.That(configuration.GetRejectedList().Single(), Is.EqualTo(pki.ClientCertificate.RawData));
        configuration.TrustList.Update(new()
        {
            SpecifiedLists = (uint)(TrustListMasks.TrustedCertificates | TrustListMasks.IssuerCertificates),
            TrustedCertificates = new[] { pki.Certificates.Root.RawData },
            IssuerCertificates = new[] { pki.Certificates.Issuer.RawData }
        }, fixture.Budget.Token);
        configuration.ApplyChanges(fixture.Budget.Token);
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        Assert.That(client.AuthenticationToken, Is.EqualTo(original));
    }

    /// <summary>应用轮换只退休旧证明会话；旧客户端不能沿用原服务器叶，新固定身份客户端可重新打开并读写。</summary>
    [Test]
    public async Task ApplicationRotationRetiresOldSessionsAndAllowsTheNewPinnedIdentity()
    {
        using var pki = new SecurityHandshakeFixture();
        using var next = pki.Certificates.CreateApplication(SecurityHandshakeFixture.ServerUri);
        var server = ServerConfigurationTests.Server(pki);
        var configuration = server.EnableServerConfiguration();
        await using var fixture = new HttpsServerFixture(server) { TlsClientCertificate = pki.ClientCertificate };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        await using var old = new UaHttpsClient(Endpoint, http, Options(pki));
        await old.OpenSessionAsync(fixture.Budget.Token);
        var captured = old.CaptureSession();
        configuration.TrustList.Update(new()
        {
            SpecifiedLists = (uint)TrustListMasks.IssuerCertificates,
            IssuerCertificates = new[] { pki.Certificates.Issuer.RawData }
        }, fixture.Budget.Token);
        var pfx = next.Export(X509ContentType.Pkcs12);
        try
        {
            Assert.That(configuration.UpdateCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, next.RawData,
            privateKeyFormat: "PFX", privateKey: pfx, cancellationToken: fixture.Budget.Token), Is.True);
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
        configuration.ApplyChanges(fixture.Budget.Token);
        var retired = await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token));
        Assert.That(retired!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(old.AuthenticationToken.IsNull, Is.True);
        var pinned = await Assert.ThrowsAsync<UaException>(async () => await old.OpenSessionAsync(fixture.Budget.Token));
        Assert.That(pinned!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        await using var successor = new UaHttpsClient(Endpoint, http, Options(pki, next));
        await successor.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(HttpsClientTests.Value(await successor.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>应用和独立用户证书在构造后释放不影响自有私钥快照，释放客户端后宿主HTTP仍能发现服务器。</summary>
    [Test]
    public async Task OwnedKeysSurviveCallerDisposalAndBorrowedHttpSurvivesClientDisposal()
    {
        using var pki = new SecurityHandshakeFixture();
        using var user = pki.Certificates.CreateApplication(uri: null, host: null, usage: X509KeyUsageFlags.DigitalSignature, server: false);
        using var tlsLeaf = X509CertificateLoader.LoadCertificate(pki.ClientCertificate.RawDataMemory.Span);
        var server = new UaServer(SecurityHandshakeFixture.ServerUri, pki.Clock)
        {
            Security = pki.ServerOptions(MessageSecurityMode.SignAndEncrypt),
            UserCertificateAuthentication = new()
            {
                CertificateValidator = new(new()
                {
                    TrustedCertificates = new[] { pki.Certificates.Root },
                    IssuerCertificates = new[] { pki.Certificates.Issuer },
                    CheckRevocation = false,
                    TimeProvider = pki.Clock
                }),
                Validator = _ => true
            }
        };
        await using var fixture = new HttpsServerFixture(server) { TlsClientCertificate = tlsLeaf };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        var options = Options(pki) with { CertificateIdentity = new() { Certificate = user } };
        await using var client = new UaHttpsClient(Endpoint, http, options);
        pki.ClientCertificate.Dispose(); pki.ServerCertificate.Dispose(); user.Dispose();
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        await client.DisposeAsync();
        await using var discovery = new UaHttpsTransport(Endpoint, http);
        Assert.That((await discovery.GetEndpointsAsync(new(), fixture.Budget.Token)).Endpoints!.Single().Server.ApplicationUri,
            Is.EqualTo(SecurityHandshakeFixture.ServerUri));
    }

    /// <summary>未知应用链不会进入用户账户验证；安装显式信任后同一客户端可再次创建，失败身份清理不占容量。</summary>
    [Test]
    public async Task UntrustedApplicationNeverReachesUserValidationAndCanRecoverAfterTrustIsInstalled()
    {
        using var pki = new SecurityHandshakeFixture();
        var calls = 0;
        var untrustedDirectory = pki.Validator.ExportTrustList();
        untrustedDirectory.TrustedCertificates = Array.Empty<byte[]>();
        untrustedDirectory.IssuerCertificates = new[] { pki.Certificates.Root.RawData, pki.Certificates.Issuer.RawData };
        var trust = pki.Validator.WithTrustList(untrustedDirectory);
        var server = new UaServer(SecurityHandshakeFixture.ServerUri, pki.Clock)
        {
            Security = new()
            {
                ApplicationCertificate = pki.ServerCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(pki.ServerCertificate, pki.Certificates.Issuer),
                CertificateValidator = trust
            },
            MaximumSessions = 1,
            UserNameValidator = (_, _) => { calls++; return true; }
        };
        var configuration = server.EnableServerConfiguration();
        await using var fixture = new HttpsServerFixture(server) { TlsClientCertificate = pki.ClientCertificate };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(Endpoint, http, Options(pki) with { UserIdentity = new() { UserName = "operator", PasswordUtf8 = "secret"u8.ToArray() } });
        var denied = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(fixture.Budget.Token));
        Assert.That(denied!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateUntrusted)); Assert.That(calls, Is.Zero);
        configuration.TrustList.Update(new()
        {
            SpecifiedLists = (uint)TrustListMasks.TrustedCertificates,
            TrustedCertificates = new[] { pki.Certificates.Root.RawData }
        }, fixture.Budget.Token);
        configuration.ApplyChanges(fixture.Budget.Token);
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>发现提供错误应用、证书、模式或策略时，客户端在创建和发送用户身份之前准确拒绝。</summary>
    [TestCase("uri", TestName = "HttpsApplication_DiscoveryWrongApplication")]
    [TestCase("certificate", TestName = "HttpsApplication_DiscoveryWrongCertificate")]
    [TestCase("mode", TestName = "HttpsApplication_DiscoveryWrongMode")]
    [TestCase("policy", TestName = "HttpsApplication_DiscoveryWrongPolicy")]
    public async Task MismatchedDiscoveryCannotSendSessionCredentials(string invalid)
    {
        using var pki = new SecurityHandshakeFixture();
        await using var fixture = new HttpsServerFixture(ServerConfigurationTests.Server(pki)) { TlsClientCertificate = pki.ClientCertificate };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        var probe = new HttpsSessionProbe(fixture)
        {
            Rewrite = (_, response) =>
        {
            if (response is not GetEndpointsResponse discovery) return response;
            var endpoint = discovery.Endpoints!.Single();
            if (invalid == "uri") endpoint.Server.ApplicationUri = SecurityHandshakeFixture.ClientUri;
            if (invalid == "certificate") endpoint.ServerCertificate = CertificateFixture.EncodeChain(pki.ClientCertificate, pki.Certificates.Issuer);
            if (invalid == "mode") endpoint.SecurityMode = MessageSecurityMode.None;
            if (invalid == "policy") endpoint.SecurityPolicyUri = UaSecurityPolicies.None;
            return new GetEndpointsResponse { ResponseHeader = discovery.ResponseHeader, Endpoints = discovery.Endpoints };
        }
        };
        using var handler = new HttpsBinaryHandler(probe.SendAsync);
        using var http = new HttpsTestClient(handler);
        await using var client = new UaHttpsClient(Endpoint, http, Options(pki));
        var denied = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(fixture.Budget.Token));
        Assert.That(denied!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        Assert.That(probe.Requests.OfType<CreateSessionRequest>(), Is.Empty);
        Assert.That(probe.Requests.OfType<ActivateSessionRequest>(), Is.Empty);
        Assert.That(handler.Calls, Is.EqualTo(1));
        probe.Rewrite = null;
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>应用角色要求实际应用证明及HTTPS端点，None会话的相同自述URI不能满足，规则撤销与恢复立即影响原会话。</summary>
    [TestCase(false, TestName = "HttpsApplication_SelfReportedUriDoesNotGrantRole")]
    [TestCase(true, TestName = "HttpsApplication_MutualTlsGrantsExactEndpointRole")]
    public async Task ApplicationRolesRequireProofAndTheActualHttpsEndpoint(bool mutualTls)
    {
        using var pki = new SecurityHandshakeFixture();
        var server = ServerConfigurationTests.Server(pki);
        var role = server.Roles.AddRole("ProvenHttpsApplication");
        var rule = new IdentityMappingRuleType { CriteriaType = IdentityCriteriaType.Application, Criteria = SecurityHandshakeFixture.ClientUri };
        server.Roles.Configure(role, new() { Identities = new[] { rule }, EndpointsExclude = false });
        var endpointRule = new EndpointType
        {
            EndpointUrl = Endpoint.AbsoluteUri,
            SecurityMode = mutualTls ? MessageSecurityMode.SignAndEncrypt : MessageSecurityMode.None,
            SecurityPolicyUri = mutualTls ? UaSecurityPolicies.Basic256Sha256 : UaSecurityPolicies.None,
            TransportProfileUri = UaHttpsServerTransport.TransportProfileUri
        };
        var protectedId = new UaNodeId("ProtectedHttpsApplication", 1);
        server.AddressSpace.AddNode(new(protectedId, NodeClass.Variable, new(1, "Protected"), default, UaNodeIds.Int32, new(UaVariant.FromInt32(79)),
            options: new() { RolePermissions = new[] { new RolePermissionType { RoleId = role, Permissions = PermissionType.Read } } }));
        await using var fixture = new HttpsServerFixture(server) { TlsClientCertificate = pki.ClientCertificate };
        await fixture.StartAsync(new() { RequireClientCertificate = mutualTls }, Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(Endpoint, http, mutualTls ? Options(pki) : new() { ApplicationUri = SecurityHandshakeFixture.ClientUri });
        await client.OpenSessionAsync(fixture.Budget.Token);
        var read = new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = protectedId, AttributeId = UaAttributeIds.Value } } };
        var result = (await client.ReadAsync(read, fixture.Budget.Token)).Results!.Single();
        Assert.That(result.StatusCode, Is.EqualTo(mutualTls ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied));
        if (mutualTls)
        {
            Assert.That(result.Value!.Value.GetInt32(), Is.EqualTo(79));
            foreach (var field in new[] { "url", "mode", "policy", "profile" })
            {
                var exactField = field switch
                {
                    "url" => new EndpointType { EndpointUrl = endpointRule.EndpointUrl },
                    "mode" => new() { SecurityMode = endpointRule.SecurityMode },
                    "policy" => new() { SecurityPolicyUri = endpointRule.SecurityPolicyUri },
                    _ => new() { TransportProfileUri = endpointRule.TransportProfileUri }
                };
                server.Roles.AddEndpoint(role, exactField);
                Assert.That((await client.ReadAsync(read, fixture.Budget.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good), field);
                server.Roles.RemoveEndpoint(role, exactField);
            }
            server.Roles.AddEndpoint(role, endpointRule);
            Assert.That((await client.ReadAsync(read, fixture.Budget.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good), "The actual HTTPS endpoint must match.");
            server.Roles.RemoveEndpoint(role, endpointRule);
            var otherEndpoint = new EndpointType { EndpointUrl = "opc.tcp://localhost:4840/other" };
            server.Roles.AddEndpoint(role, otherEndpoint);
            Assert.That((await client.ReadAsync(read, fixture.Budget.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
            server.Roles.RemoveEndpoint(role, otherEndpoint);
            server.Roles.AddEndpoint(role, endpointRule);
            server.Roles.RemoveIdentity(role, rule);
            Assert.That((await client.ReadAsync(read, fixture.Budget.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
            server.Roles.AddIdentity(role, rule);
            Assert.That(HttpsClientTests.Value(await client.ReadAsync(read, fixture.Budget.Token)), Is.EqualTo(79));
        }
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>缺失增强绑定、None应用模式和冲突内容头在发出任何HTTP之前拒绝，不把显式配置降为None。</summary>
    [TestCase("none", TestName = "HttpsApplication_RejectNoneApplicationMode")]
    [TestCase("enhanced", TestName = "HttpsApplication_RejectMissingEnhancedBinding")]
    [TestCase("header", TestName = "HttpsApplication_RejectConflictingPolicyHeader")]
    public void UnsupportedApplicationPolicyFailsBeforeHttp(string invalid)
    {
        using var pki = new SecurityHandshakeFixture();
        using var handler = new HttpsBinaryHandler((_, _) => throw new InvalidOperationException("No HTTP request is expected."));
        using var http = new HttpsTestClient(handler);
        var security = pki.ClientOptions(invalid == "none" ? MessageSecurityMode.None : MessageSecurityMode.SignAndEncrypt,
            invalid == "enhanced" ? UaSecurityPolicies.RSA_DH_AesGcm : UaSecurityPolicies.Basic256Sha256);
        var rejected = Assert.Throws<UaException>(() => new UaHttpsClient(Endpoint, http, new()
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            Security = security,
            Transport = new() { TimeProvider = pki.Clock, SecurityPolicyUri = invalid == "header" ? UaSecurityPolicies.Basic256 : UaSecurityPolicies.None }
        }));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        Assert.That(handler.Calls, Is.Zero);
    }

    /// <summary>固定新服务器证书时仍保持客户端应用、URI和离线信任，不能用发现结果更新信任。</summary>
    private static UaHttpsClientOptions Options(SecurityHandshakeFixture pki, X509Certificate2? server = null) => new()
    {
        ApplicationUri = SecurityHandshakeFixture.ClientUri,
        Transport = new() { TimeProvider = pki.Clock },
        Security = new()
        {
            ApplicationCertificate = pki.ClientCertificate,
            ApplicationCertificateChain = CertificateFixture.EncodeChain(pki.ClientCertificate, pki.Certificates.Issuer),
            ServerCertificate = CertificateFixture.EncodeChain(server ?? pki.ServerCertificate, pki.Certificates.Issuer),
            ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
            CertificateValidator = pki.Validator
        }
    };
}
