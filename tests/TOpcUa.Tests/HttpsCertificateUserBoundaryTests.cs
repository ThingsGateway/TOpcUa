using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>独立证书用户的拒绝、挑战快照、所有权和角色边界，失败后必须证明原业务或正常后继仍可用。</summary>
public sealed class HttpsCertificateUserBoundaryTests
{
    /// <summary>身份、签名或信任无效不访问账户、不消费原挑战，正确证明仍可在原会话继续激活。</summary>
    [TestCase("policy", UaStatusCodes.BadIdentityTokenInvalid)]
    [TestCase("type", UaStatusCodes.BadIdentityTokenInvalid)]
    [TestCase("der", UaStatusCodes.BadIdentityTokenInvalid)]
    [TestCase("missing-signature", UaStatusCodes.BadUserSignatureInvalid)]
    [TestCase("algorithm", UaStatusCodes.BadUserSignatureInvalid)]
    [TestCase("key", UaStatusCodes.BadIdentityTokenInvalid)]
    [TestCase("untrusted", UaStatusCodes.BadIdentityTokenRejected)]
    public async Task RejectedIdentityPreservesTheOriginalChallengeAndCannotReachAccounts(string invalid, uint expected)
    {
        await using var fixture = new HttpsCertificateUserFixture();
        await fixture.StartAsync();
        byte[]? clientNonce = null; byte[]? serverNonce = null;
        var probe = new HttpsSessionProbe(fixture.Server)
        {
            Rewrite = (request, response) =>
        {
            if (request is CreateSessionRequest creating) clientNonce = creating.ClientNonce!.ToArray();
            if (response is ActivateSessionResponse activated) serverNonce = activated.ServerNonce!.ToArray();
            return response;
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(HttpsCertificateUserFixture.Endpoint, http, fixture.Options());
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        var original = client.AuthenticationToken;
        var data = HttpsCertificateUserTests.Proof(fixture, clientNonce!, serverNonce!);
        using var alternate = invalid == "key" ? fixture.Pki.Certificates.CreateEllipticApplication(ECCurve.NamedCurves.nistP384, uri: null)
            : fixture.Pki.Certificates.CreateApplication(uri: null, host: null, usage: X509KeyUsageFlags.DigitalSignature,
                server: false, selfSigned: true);
        IUaEncodable identity = invalid == "type" ? new UserNameIdentityToken { PolicyId = "certificate", UserName = "operator", Password = "password"u8.ToArray() }
            : new X509IdentityToken
            {
                PolicyId = invalid == "policy" ? "other-certificate" : "certificate",
                CertificateData = invalid == "der" ? new byte[] { byte.MaxValue } : invalid is "key" or "untrusted" ? alternate.RawData : fixture.User.RawData
            };
        var signer = invalid is "key" or "untrusted" ? alternate : fixture.User;
        var signature = HttpsCertificateUserTests.Sign(signer, data, UaSecurityPolicies.Basic256Sha256);
        if (invalid == "missing-signature") signature = new();
        if (invalid == "algorithm") signature.Algorithm = "urn:unsupported:user-signature";
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.ActivateSessionAsync(new()
        {
            UserIdentityToken = UaMessageEncoding.EncodeExtension(identity),
            UserTokenSignature = signature
        }, fixture.Server.Budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(expected)); Assert.That(fixture.UserCalls, Is.EqualTo(1));
        Assert.That(client.AuthenticationToken, Is.EqualTo(original));
        await client.ActivateSessionAsync(new()
        {
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new X509IdentityToken
            { PolicyId = "certificate", CertificateData = fixture.User.RawData }),
            UserTokenSignature = HttpsCertificateUserTests.Sign(fixture.User, data, UaSecurityPolicies.Basic256Sha256)
        }, fixture.Server.Budget.Token);
        await client.ReactivateSessionAsync(fixture.Server.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.EqualTo(original)); Assert.That(fixture.UserCalls, Is.EqualTo(3));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>创建响应的服务器身份或挑战损坏，不发送用户身份且清理已知Token，单会话容量上的原客户端可恢复。</summary>
    [TestCase("certificate", UaStatusCodes.BadCertificateInvalid)]
    [TestCase("missing-certificate", UaStatusCodes.BadCertificateInvalid)]
    [TestCase("short", UaStatusCodes.BadNonceInvalid)]
    [TestCase("empty", UaStatusCodes.BadNonceInvalid)]
    [TestCase("zero", UaStatusCodes.BadNonceInvalid)]
    public async Task InvalidCreateProofClosesKnownTokenAndDoesNotSendIdentity(string invalid, uint expected)
    {
        await using var fixture = new HttpsCertificateUserFixture(UaSecurityPolicies.ECC_nistP384_AesGcm);
        await fixture.StartAsync();
        UaNodeId original = default;
        var probe = new HttpsSessionProbe(fixture.Server)
        {
            Rewrite = (_, response) =>
        {
            if (response is not CreateSessionResponse created) return response;
            original = created.AuthenticationToken;
            return new CreateSessionResponse
            {
                ResponseHeader = created.ResponseHeader,
                SessionId = created.SessionId,
                AuthenticationToken = created.AuthenticationToken,
                RevisedSessionTimeout = created.RevisedSessionTimeout,
                ServerEndpoints = created.ServerEndpoints,
                ServerSignature = created.ServerSignature,
                MaxRequestMessageSize = created.MaxRequestMessageSize,
                ServerCertificate = invalid switch { "certificate" => fixture.Pki.ClientCertificate.RawData, "missing-certificate" => null, _ => created.ServerCertificate },
                ServerNonce = invalid switch
                {
                    "short" => new byte[fixture.Policy.SessionNonceLength - 1],
                    "empty" => Array.Empty<byte>(),
                    "zero" => new byte[fixture.Policy.SessionNonceLength],
                    _ => created.ServerNonce
                }
            };
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(HttpsCertificateUserFixture.Endpoint, http, fixture.Options());
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(fixture.Server.Budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(expected)); Assert.That(client.AuthenticationToken.IsNull, Is.True);
        Assert.That(probe.Requests.OfType<ActivateSessionRequest>(), Is.Empty); Assert.That(fixture.UserCalls, Is.Zero);
        Assert.That(probe.Requests.OfType<CloseSessionRequest>().Select(item => item.RequestHeader.AuthenticationToken), Is.EqualTo(new[] { original }));
        probe.Rewrite = null;
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.Not.EqualTo(original));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>成功激活返回损坏挑战时原认证必须退休，旧捕获句柄拒绝，下一次创建先清理已经提交的原Session。</summary>
    [TestCase("short")]
    [TestCase("empty")]
    [TestCase("zero")]
    [TestCase("repeat")]
    public async Task InvalidActivationProofRetiresCapturedSessionAndCleanupAllowsRecovery(string invalid)
    {
        await using var fixture = new HttpsCertificateUserFixture(UaSecurityPolicies.RSA_DH_AesGcm);
        await fixture.StartAsync();
        var corrupt = false; byte[]? previous = null;
        var probe = new HttpsSessionProbe(fixture.Server)
        {
            Rewrite = (_, response) =>
        {
            if (response is not ActivateSessionResponse activated) return response;
            if (!corrupt) { previous = activated.ServerNonce!.ToArray(); return response; }
            return new ActivateSessionResponse
            {
                ResponseHeader = activated.ResponseHeader,
                Results = activated.Results,
                DiagnosticInfos = activated.DiagnosticInfos,
                ServerNonce = invalid switch
                {
                    "repeat" => previous,
                    "short" => new byte[fixture.Policy.SessionNonceLength - 1],
                    "empty" => Array.Empty<byte>(),
                    _ => new byte[fixture.Policy.SessionNonceLength]
                }
            };
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(HttpsCertificateUserFixture.Endpoint, http, fixture.Options());
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        var original = client.AuthenticationToken; var captured = client.CaptureSession();
        corrupt = true;
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.ReactivateSessionAsync(fixture.Server.Budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNonceInvalid)); Assert.That(client.AuthenticationToken.IsNull, Is.True);
        Assert.That(fixture.UserCalls, Is.EqualTo(2));
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSessionClosed));
        corrupt = false;
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.Not.EqualTo(original));
        Assert.That(probe.Requests.OfType<CloseSessionRequest>().Select(item => item.RequestHeader.AuthenticationToken), Is.EqualTo(new[] { original }));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>构造复制服务器链、语言及用户私钥，调用方释放或篡改不影响会话；公开响应和借用HTTP也有独立所有权。</summary>
    [Test]
    public async Task CallerDisposalAndBufferMutationCannotCorruptOwnedProofsOrBorrowedHttp()
    {
        await using var fixture = new HttpsCertificateUserFixture(UaSecurityPolicies.ECC_nistP384_AesGcm);
        await fixture.StartAsync();
        var probe = new HttpsSessionProbe(fixture.Server);
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        var serverChain = CertificateFixture.EncodeChain(fixture.Pki.ServerCertificate, fixture.Pki.Certificates.Issuer);
        var locales = new[] { "zh-CN" };
        var options = fixture.Options();
        await using var client = new UaHttpsClient(HttpsCertificateUserFixture.Endpoint, http, options with
        {
            PreferredLocales = locales,
            CertificateUserSecurity = options.CertificateUserSecurity! with { ServerCertificate = serverChain }
        });
        Array.Fill(serverChain, byte.MaxValue); locales[0] = "en-US"; fixture.User.Dispose(); fixture.Pki.ServerCertificate.Dispose();
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        var response = await client.ReactivateSessionAsync(fixture.Server.Budget.Token);
        response.ServerNonce!.AsSpan().Fill(byte.MaxValue);
        await client.ReactivateSessionAsync(fixture.Server.Budget.Token);
        Assert.That(probe.Requests.OfType<ActivateSessionRequest>().All(item => item.LocaleIds!.SequenceEqual(new[] { "zh-CN" })), Is.True);
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
        await client.DisposeAsync();
        await using var discovery = new UaHttpsTransport(HttpsCertificateUserFixture.Endpoint, http);
        Assert.That((await discovery.GetEndpointsAsync(new(), fixture.Server.Budget.Token)).Endpoints!.Single().Server.ApplicationUri,
            Is.EqualTo(SecurityHandshakeFixture.ServerUri));
    }

    /// <summary>证书用户认证不证明其自述应用URI；同一None端点上的匿名、用户名与证书用户继续可用且不能取得应用角色。</summary>
    [Test]
    public async Task IndependentUserCannotClaimApplicationRolesAndOtherIdentitiesRemainAvailable()
    {
        await using var fixture = new HttpsCertificateUserFixture();
        var server = fixture.Server.Server;
        var role = server.Roles.AddRole("HttpsCertificateApplication");
        server.Roles.Configure(role, new()
        {
            Identities = new[] { new IdentityMappingRuleType
            { CriteriaType = IdentityCriteriaType.Application, Criteria = SecurityHandshakeFixture.ClientUri } }
        });
        var protectedId = new UaNodeId("CertificateUserApplicationOnly", 1);
        server.AddressSpace.AddNode(new(protectedId, NodeClass.Variable, new(1, "Protected"), default, UaNodeIds.Int32, new(UaVariant.FromInt32(93)),
            options: new() { RolePermissions = new[] { new RolePermissionType { RoleId = role, Permissions = PermissionType.Read } } }));
        await fixture.StartAsync();
        using var http = fixture.Server.CreateClient();
        foreach (var type in new[] { UserTokenType.Certificate, UserTokenType.Anonymous, UserTokenType.UserName })
        {
            var options = type == UserTokenType.Certificate ? fixture.Options() : new UaHttpsClientOptions
            {
                ApplicationUri = SecurityHandshakeFixture.ClientUri,
                UserIdentity = type == UserTokenType.UserName ? new() { UserName = "operator", PasswordUtf8 = "password"u8.ToArray() } : null
            };
            await using var client = new UaHttpsClient(HttpsCertificateUserFixture.Endpoint, http, options);
            await client.OpenSessionAsync(fixture.Server.Budget.Token);
            var read = await client.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = protectedId, AttributeId = UaAttributeIds.Value } } }, fixture.Server.Budget.Token);
            Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied), type.ToString());
            Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
            await client.ReactivateSessionAsync(fixture.Server.Budget.Token);
            await client.CloseSessionAsync(fixture.Server.Budget.Token);
        }
        Assert.That(fixture.UserCalls, Is.EqualTo(2));
    }

    /// <summary>None会话保留创建时的服务器公共链，应用证书轮换后原用户仍签原挑战，新客户端必须固定新证书。</summary>
    [Test]
    public async Task ApplicationRotationPreservesTheOriginalCertificateUserSessionSnapshot()
    {
        await using var fixture = new HttpsCertificateUserFixture(UaSecurityPolicies.ECC_nistP384_AesGcm);
        var configuration = fixture.Server.Server.EnableServerConfiguration();
        await fixture.StartAsync();
        using var http = fixture.Server.CreateClient();
        await using var client = new UaHttpsClient(HttpsCertificateUserFixture.Endpoint, http, fixture.Options());
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        var original = client.AuthenticationToken; var captured = client.CaptureSession();
        using var next = fixture.Pki.Certificates.CreateApplication(SecurityHandshakeFixture.ServerUri);
        configuration.TrustList.Update(new()
        {
            SpecifiedLists = (uint)TrustListMasks.IssuerCertificates,
            IssuerCertificates = new[] { fixture.Pki.Certificates.Issuer.RawData }
        }, fixture.Server.Budget.Token);
        var pfx = next.Export(X509ContentType.Pkcs12);
        try
        {
            Assert.That(configuration.UpdateCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType,
            next.RawData, privateKeyFormat: "PFX", privateKey: pfx, cancellationToken: fixture.Server.Budget.Token), Is.True);
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
        configuration.ApplyChanges(fixture.Server.Budget.Token);
        await client.ReactivateSessionAsync(fixture.Server.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.EqualTo(original));
        Assert.That(HttpsClientTests.Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
        await client.CloseSessionAsync(fixture.Server.Budget.Token);
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(fixture.Server.Budget.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        var options = fixture.Options();
        await using var successor = new UaHttpsClient(HttpsCertificateUserFixture.Endpoint, http, options with
        { CertificateUserSecurity = options.CertificateUserSecurity! with { ServerCertificate = CertificateFixture.EncodeChain(next, fixture.Pki.Certificates.Issuer) } });
        await successor.OpenSessionAsync(fixture.Server.Budget.Token);
        Assert.That(HttpsClientTests.Value(await successor.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>策略、身份及应用安全配置冲突在发出HTTP前拒绝，不接管调用方HTTP，也不降级为另一身份。</summary>
    [TestCase("missing-user", UaStatusCodes.BadSecurityPolicyRejected)]
    [TestCase("missing-policy", UaStatusCodes.BadSecurityPolicyRejected)]
    [TestCase("application", UaStatusCodes.BadSecurityPolicyRejected)]
    [TestCase("none", UaStatusCodes.BadSecurityPolicyRejected)]
    [TestCase("unknown", UaStatusCodes.BadSecurityPolicyRejected)]
    [TestCase("header", UaStatusCodes.BadSecurityPolicyRejected)]
    [TestCase("public-key", UaStatusCodes.BadIdentityTokenInvalid)]
    [TestCase("key-algorithm", UaStatusCodes.BadCertificateUseNotAllowed)]
    [TestCase("server-policy", UaStatusCodes.BadSecurityPolicyRejected)]
    public async Task InvalidClientConfigurationRejectsBeforeHttpAndDoesNotOwnItsHandler(string invalid, uint expected)
    {
        await using var fixture = new HttpsCertificateUserFixture();
        await fixture.StartAsync();
        using var publicUser = X509CertificateLoader.LoadCertificate(fixture.User.RawDataMemory.Span);
        using var eccUser = fixture.Pki.Certificates.CreateEllipticApplication(ECCurve.NamedCurves.nistP384, uri: null);
        var probe = new HttpsSessionProbe(fixture.Server);
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        var options = fixture.Options();
        options = invalid switch
        {
            "missing-user" => options with { CertificateIdentity = null },
            "missing-policy" => options with { CertificateUserSecurity = null },
            "application" => options with { Security = fixture.Pki.ClientOptions(MessageSecurityMode.SignAndEncrypt) },
            "none" => options with { CertificateUserSecurity = options.CertificateUserSecurity! with { SecurityPolicyUri = UaSecurityPolicies.None } },
            "unknown" => options with { CertificateUserSecurity = options.CertificateUserSecurity! with { SecurityPolicyUri = "urn:unsupported:user-policy" } },
            "header" => options with { Transport = options.Transport with { SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256 } },
            "public-key" => options with { CertificateIdentity = new() { Certificate = publicUser } },
            "key-algorithm" => options with { CertificateIdentity = new() { Certificate = eccUser } },
            _ => options with { CertificateUserSecurity = options.CertificateUserSecurity! with { ServerSecurityPolicyUri = UaSecurityPolicies.None } }
        };
        Assert.That(Assert.Throws<UaException>(() => new UaHttpsClient(HttpsCertificateUserFixture.Endpoint, http, options))!.StatusCode, Is.EqualTo(expected));
        Assert.That(probe.Requests, Is.Empty);
        await using var discovery = new UaHttpsTransport(HttpsCertificateUserFixture.Endpoint, http);
        Assert.That((await discovery.GetEndpointsAsync(new(), fixture.Server.Budget.Token)).Endpoints, Has.Length.EqualTo(1));
    }

    /// <summary>独立策略必须显式启用且具有服务器身份和用户验证器，非法配置不消耗服务器启动机会。</summary>
    [TestCase("none")]
    [TestCase("unknown")]
    [TestCase("mutual-tls")]
    [TestCase("missing-security")]
    [TestCase("missing-authentication")]
    public async Task InvalidServerConfigurationCannotConsumeTheRuntime(string invalid)
    {
        using var pki = new SecurityHandshakeFixture();
        await using var fixture = new HttpsServerFixture(new(SecurityHandshakeFixture.ServerUri, pki.Clock)
        {
            Security = invalid == "missing-security" ? null : pki.ServerOptions(MessageSecurityMode.SignAndEncrypt),
            UserCertificateAuthentication = invalid == "missing-authentication" ? null : new() { CertificateValidator = pki.Validator, Validator = _ => true }
        });
        var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.StartAsync(new()
        {
            RequireClientCertificate = invalid == "mutual-tls",
            UserCertificateSecurityPolicyUri = invalid switch { "none" => UaSecurityPolicies.None, "unknown" => "urn:unsupported:user-policy", _ => UaSecurityPolicies.Basic256Sha256 }
        },
            HttpsCertificateUserFixture.Endpoint.AbsoluteUri));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        await fixture.StartAsync(endpointUrl: HttpsCertificateUserFixture.Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(HttpsCertificateUserFixture.Endpoint, http);
        Assert.That((await client.GetEndpointsAsync(new(), fixture.Budget.Token)).Endpoints!.Single().UserIdentityTokens!.Any(item => item.TokenType == UserTokenType.Certificate), Is.False);
        await client.OpenSessionAsync(fixture.Budget.Token);
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await client.ActivateSessionAsync(new()
        { UserIdentityToken = UaMessageEncoding.EncodeExtension(new X509IdentityToken { PolicyId = "certificate", CertificateData = pki.ClientCertificate.RawData }) }, fixture.Budget.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }
}
