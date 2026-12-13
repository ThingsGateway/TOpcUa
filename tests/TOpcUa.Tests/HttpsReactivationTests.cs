using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>原HTTPS会话连续重新激活、改密、独立应用证明及损坏响应退休，不以新建会话掩盖挑战状态丢失。</summary>
public sealed class HttpsReactivationTests
{
    /// <summary>模拟HTTP地址匹配真实证书SAN，网络证书来源继续由TouchSocket用例独立验证。</summary>
    private static readonly Uri Endpoint = new UriBuilder(HttpsServerFixture.EndpointUrl) { Host = CertificateFixture.HostName }.Uri;

    /// <summary>五条RSA和四条经典ECC分别交叉三种身份，参数名保留策略和身份的唯一语义。</summary>
    public static IEnumerable<TestCaseData> ClassicIdentities
    {
        get
        {
            foreach (var policy in new[] { UaSecurityPolicies.Basic256Sha256, UaSecurityPolicies.Aes128_Sha256_RsaOaep,
                UaSecurityPolicies.Aes256_Sha256_RsaPss, UaSecurityPolicies.Basic128Rsa15, UaSecurityPolicies.Basic256,
                UaSecurityPolicies.ECC_nistP256, UaSecurityPolicies.ECC_nistP384, UaSecurityPolicies.ECC_brainpoolP256r1, UaSecurityPolicies.ECC_brainpoolP384r1 })
                foreach (var type in new[] { UserTokenType.Anonymous, UserTokenType.UserName, UserTokenType.Certificate })
                    yield return new TestCaseData(policy, type).SetName("HttpsReactivation_" + policy[(policy.LastIndexOf('#') + 1)..] + "_" + type);
        }
    }

    /// <summary>连续两次再激活消费最近成功挑战，三个身份都保持原Session/Token、捕获句柄和实际读写。</summary>
    [TestCaseSource(nameof(ClassicIdentities))]
    public async Task ClassicPoliciesAndThreeIdentitiesReuseTheOriginalSession(string policy, UserTokenType type)
    {
        using var pki = new SecurityHandshakeFixture();
        var curve = Curve(policy);
        using var application = curve.HasValue ? pki.Certificates.CreateEllipticApplication(curve.Value, SecurityHandshakeFixture.ClientUri) : new X509Certificate2(pki.ClientCertificate);
        using var remote = curve.HasValue ? pki.Certificates.CreateEllipticApplication(curve.Value, SecurityHandshakeFixture.ServerUri) : new X509Certificate2(pki.ServerCertificate);
        using var user = curve.HasValue ? pki.Certificates.CreateEllipticApplication(curve.Value, uri: null)
            : pki.Certificates.CreateApplication(uri: null, host: null, usage: X509KeyUsageFlags.DigitalSignature, server: false);
        var userCalls = 0;
        var server = Server(pki, policy, remote, userValidator: certificate => { userCalls++; return certificate.RawDataMemory.Span.SequenceEqual(user.RawDataMemory.Span); });
        await using var fixture = new HttpsServerFixture(server) { TlsClientCertificate = application };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        var challenges = new List<byte[]>();
        var probe = new HttpsSessionProbe(fixture)
        {
            Rewrite = (_, response) =>
        {
            if (response is ActivateSessionResponse activated) challenges.Add(activated.ServerNonce!.ToArray());
            return response;
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http, Options(pki, type, policy, application, remote, user));
        await client.OpenSessionAsync(fixture.Budget.Token);
        var token = client.AuthenticationToken; var sessionId = client.SessionId; var captured = client.CaptureSession();
        await Task.WhenAll(client.ReactivateSessionAsync(fixture.Budget.Token).AsTask(), client.ReactivateSessionAsync(fixture.Budget.Token).AsTask());
        Assert.That(client.AuthenticationToken, Is.EqualTo(token)); Assert.That(client.SessionId, Is.EqualTo(sessionId));
        Assert.That(client.SessionActivationStatus, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(challenges, Has.Count.EqualTo(3));
        Assert.That(challenges[1], Is.Not.EqualTo(challenges[0])); Assert.That(challenges[2], Is.Not.EqualTo(challenges[1]));
        Assert.That(probe.Requests.OfType<CreateSessionRequest>().Count(), Is.EqualTo(1));
        Assert.That(probe.Requests.OfType<ActivateSessionRequest>().Count(), Is.EqualTo(3));
        Assert.That(userCalls, Is.EqualTo(type == UserTokenType.Certificate ? 3 : 0));
        Assert.That(HttpsClientTests.Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        var written = await client.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue { NodeId = HttpsServerFixture.ValueId,
            AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(29)) } }
        }, fixture.Budget.Token);
        Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(HttpsClientTests.Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(29));
    }

    /// <summary>错误密码不消费原挑战，正确新密码可继续激活；调用方缓冲和构造时原密码配置分别保持所有权。</summary>
    [Test]
    public async Task PasswordRejectionPreservesTheChallengeAndExplicitReplacementDoesNotRewriteInitialOptions()
    {
        using var pki = new SecurityHandshakeFixture();
        var accepted = "password"; var calls = 0;
        await using var fixture = new HttpsServerFixture(Server(pki, userName: (_, secret) => { calls++; return secret.SequenceEqual(Encoding.UTF8.GetBytes(accepted)); }))
        { TlsClientCertificate = pki.ClientCertificate };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(Endpoint, http, Options(pki, UserTokenType.UserName));
        await client.OpenSessionAsync(fixture.Budget.Token);
        var token = client.AuthenticationToken; var captured = client.CaptureSession();
        accepted = "next-password";
        var invalid = await Assert.ThrowsAsync<UaException>(async () => await client.ReactivateSessionAsync(new() { UserName = "operator", PasswordUtf8 = "wrong"u8.ToArray() }, fixture.Budget.Token));
        Assert.That(invalid!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(HttpsClientTests.Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        var password = Encoding.UTF8.GetBytes(accepted);
        await client.ReactivateSessionAsync(new() { UserName = "operator", PasswordUtf8 = password }, fixture.Budget.Token);
        Assert.That(password, Is.EqualTo("next-password"u8.ToArray()));
        Assert.That(client.AuthenticationToken, Is.EqualTo(token));
        var old = await Assert.ThrowsAsync<UaException>(async () => await client.ReactivateSessionAsync(fixture.Budget.Token));
        Assert.That(old!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied)); Assert.That(calls, Is.EqualTo(4));
        Assert.That(HttpsClientTests.Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>标准目录的首次改密提示经真实ChangePassword和便利再激活消除，原认证及方法客户端保持同一会话。</summary>
    [TestCase(false, TestName = "HttpsReactivation_NonePasswordChange")]
    [TestCase(true, TestName = "HttpsReactivation_MutualPasswordChange")]
    public async Task ManagedPasswordChangeUpdatesStatusWithoutCreatingAnotherSession(bool mutualTls)
    {
        using var pki = new SecurityHandshakeFixture();
        var server = new UaServer(SecurityHandshakeFixture.ServerUri, pki.Clock)
        {
            MaximumSessions = 1,
            Security = mutualTls ? pki.ServerOptions(MessageSecurityMode.SignAndEncrypt) : null
        };
        server.EnableUserManagement(UserManagementTests.Options()).AddUser("operator", UserManagementTests.InitialPassword, UserConfigurationMask.MustChangePassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("operator"));
        await using var fixture = new HttpsServerFixture(server) { TlsClientCertificate = pki.ClientCertificate };
        await fixture.StartAsync(new() { RequireClientCertificate = mutualTls, AllowAnonymous = false }, Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        var options = mutualTls ? Options(pki, UserTokenType.UserName) : new UaHttpsClientOptions
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            Transport = new() { TimeProvider = pki.Clock }
        };
        options = options with { UserIdentity = new() { UserName = "operator", PasswordUtf8 = Encoding.UTF8.GetBytes(UserManagementTests.InitialPassword) } };
        await using var client = new UaHttpsClient(Endpoint, http, options);
        await client.OpenSessionAsync(fixture.Budget.Token);
        var token = client.AuthenticationToken; var captured = client.CaptureSession();
        Assert.That(client.SessionActivationStatus, Is.EqualTo(UaStatusCodes.GoodPasswordChangeRequired));
        var users = new UaUserManagementClient(client);
        await users.ChangePasswordAsync(UserManagementTests.InitialPassword, UserManagementTests.NextPassword, fixture.Budget.Token);
        await client.ReactivateSessionAsync(new() { UserName = "operator", PasswordUtf8 = Encoding.UTF8.GetBytes(UserManagementTests.NextPassword) }, fixture.Budget.Token);
        Assert.That(client.SessionActivationStatus, Is.EqualTo(UaStatusCodes.Good)); Assert.That(client.AuthenticationToken, Is.EqualTo(token));
        Assert.That((await users.ReadAsync(fixture.Budget.Token)).Users.Single().UserConfiguration, Is.EqualTo(default(UserConfigurationMask)));
        Assert.That(HttpsClientTests.Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>成功响应携带短、重复、空Nonce或损坏ECC公钥时不得继续使用已变更身份；后继Open先关闭原Token并恢复单会话容量。</summary>
    [TestCase("short", UaStatusCodes.BadNonceInvalid, TestName = "HttpsReactivation_ShortNonceRetires")]
    [TestCase("empty", UaStatusCodes.BadNonceInvalid, TestName = "HttpsReactivation_EmptyNonceRetires")]
    [TestCase("repeat", UaStatusCodes.BadNonceInvalid, TestName = "HttpsReactivation_RepeatedNonceRetires")]
    [TestCase("key", UaStatusCodes.BadSecurityChecksFailed, TestName = "HttpsReactivation_InvalidEphemeralSignatureRetires")]
    public async Task InvalidSuccessfulProofRetiresAuthenticationAndCleanupAllowsRecovery(string invalid, uint expected)
    {
        using var pki = new SecurityHandshakeFixture();
        var policy = invalid == "key" ? UaSecurityPolicies.ECC_nistP256 : UaSecurityPolicies.Basic256Sha256;
        using var application = invalid == "key" ? pki.Certificates.CreateEllipticApplication(ECCurve.NamedCurves.nistP256, SecurityHandshakeFixture.ClientUri) : new X509Certificate2(pki.ClientCertificate);
        using var remote = invalid == "key" ? pki.Certificates.CreateEllipticApplication(ECCurve.NamedCurves.nistP256, SecurityHandshakeFixture.ServerUri) : new X509Certificate2(pki.ServerCertificate);
        await using var fixture = new HttpsServerFixture(Server(pki, policy, remote)) { TlsClientCertificate = application };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        var corrupt = false; byte[]? previous = null;
        var probe = new HttpsSessionProbe(fixture)
        {
            Rewrite = (_, response) =>
        {
            if (response is not ActivateSessionResponse active) return response;
            if (!corrupt) { previous = active.ServerNonce!.ToArray(); return response; }
            var additional = active.ResponseHeader.AdditionalHeader;
            if (invalid == "key")
            {
                var parameters = (AdditionalParametersType)UaMessageEncoding.DecodeExtension(additional)!;
                var key = (EphemeralKeyType)UaMessageEncoding.DecodeExtension((UaExtensionObject)parameters.Parameters!.Single().Value.Value!)!;
                key.Signature![0] ^= 1;
                parameters.Parameters!.Single().Value = new(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(key));
                additional = UaMessageEncoding.EncodeExtension(parameters);
            }
            var nonce = invalid switch
            {
                "repeat" => previous,
                "short" => new byte[UaBasic256Sha256Parameters.SessionNonceLength - 1],
                "empty" => Array.Empty<byte>(),
                _ => active.ServerNonce
            };
            return ActivationResponse(active, nonce, additional);
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http, Options(pki, UserTokenType.UserName, policy, application, remote));
        await client.OpenSessionAsync(fixture.Budget.Token);
        var token = client.AuthenticationToken; var captured = client.CaptureSession();
        corrupt = true;
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.ReactivateSessionAsync(fixture.Budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(expected)); Assert.That(client.AuthenticationToken.IsNull, Is.True);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        corrupt = false;
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.Not.EqualTo(token));
        Assert.That(probe.Requests.OfType<CloseSessionRequest>().Select(request => request.RequestHeader.AuthenticationToken), Is.EqualTo(new[] { token }));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>调用方独立签署的泛型激活同样更新挑战并验证响应，不能绕过托管安全状态；后继便利激活使用其新Nonce。</summary>
    [Test]
    public async Task GenericActivationUpdatesTheChallengeAndCannotBypassResponseValidation()
    {
        using var pki = new SecurityHandshakeFixture();
        await using var fixture = new HttpsServerFixture(Server(pki)) { TlsClientCertificate = pki.ClientCertificate };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        var corrupt = false; byte[]? previous = null;
        var probe = new HttpsSessionProbe(fixture)
        {
            Rewrite = (_, response) => response is ActivateSessionResponse active && corrupt
            ? ActivationResponse(active, previous, active.ResponseHeader.AdditionalHeader) : response
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http, Options(pki));
        await client.OpenSessionAsync(fixture.Budget.Token);
        var first = await client.ReactivateSessionAsync(fixture.Budget.Token);
        var generic = await client.ActivateSessionAsync(SignAnonymous(pki, first.ServerNonce!), fixture.Budget.Token);
        Assert.That(generic.ServerNonce, Is.Not.EqualTo(first.ServerNonce));
        var latest = await client.ReactivateSessionAsync(fixture.Budget.Token);
        previous = latest.ServerNonce; corrupt = true;
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.ActivateSessionAsync(SignAnonymous(pki, previous!), fixture.Budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNonceInvalid)); Assert.That(client.AuthenticationToken.IsNull, Is.True);
        corrupt = false;
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>公开激活响应归调用方，篡改其Nonce和ECC公钥扩展不能改变客户端已验证的独占后继证明。</summary>
    [Test]
    public async Task ReturnedProofBuffersCannotCorruptTheNextActivationSnapshot()
    {
        using var pki = new SecurityHandshakeFixture();
        using var application = pki.Certificates.CreateEllipticApplication(ECCurve.NamedCurves.nistP256, SecurityHandshakeFixture.ClientUri);
        using var remote = pki.Certificates.CreateEllipticApplication(ECCurve.NamedCurves.nistP256, SecurityHandshakeFixture.ServerUri);
        await using var fixture = new HttpsServerFixture(Server(pki, UaSecurityPolicies.ECC_nistP256, remote)) { TlsClientCertificate = application };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(Endpoint, http, Options(pki, UserTokenType.UserName, UaSecurityPolicies.ECC_nistP256, application, remote));
        await client.OpenSessionAsync(fixture.Budget.Token);
        var original = client.AuthenticationToken;
        var response = await client.ReactivateSessionAsync(fixture.Budget.Token);
        Assert.That(response.ServerNonce, Has.Length.EqualTo(UaBasic256Sha256Parameters.SessionNonceLength));
        Assert.That(response.ResponseHeader.AdditionalHeader.Body, Is.Not.Null.And.Not.Empty);
        response.ServerNonce!.AsSpan().Fill(byte.MaxValue);
        response.ResponseHeader.AdditionalHeader.Body!.AsSpan().Fill(byte.MaxValue);
        await client.ReactivateSessionAsync(fixture.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.EqualTo(original));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        Assert.That(response.ServerNonce, Is.All.EqualTo(byte.MaxValue));
        Assert.That(response.ResponseHeader.AdditionalHeader.Body, Is.All.EqualTo(byte.MaxValue));
    }

    /// <summary>单会话容量使清理错误可从正常后继创建观察，用户信任独立于应用信任并精确固定账户验证。</summary>
    private static UaServer Server(SecurityHandshakeFixture pki, string policy = UaSecurityPolicies.Basic256Sha256,
        X509Certificate2? remote = null, UaUserNameValidator? userName = null, UaUserCertificateValidator? userValidator = null) => new(SecurityHandshakeFixture.ServerUri, pki.Clock)
        {
            MaximumSessions = 1,
            Security = new()
            {
                ApplicationCertificate = remote ?? pki.ServerCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(remote ?? pki.ServerCertificate, pki.Certificates.Issuer),
                SecurityPolicyUri = policy,
                CertificateValidator = pki.Validator
            },
            UserNameValidator = userName ?? ((name, secret) => name == "operator" && secret.SequenceEqual("password"u8)),
            UserCertificateAuthentication = new()
            {
                CertificateValidator = new(new()
                {
                    TrustedCertificates = new[] { pki.Certificates.Root },
                    IssuerCertificates = new[] { pki.Certificates.Issuer },
                    CheckRevocation = false,
                    TimeProvider = pki.Clock
                }),
                Validator = userValidator ?? (_ => true)
            }
        };

    /// <summary>应用和独立用户证书分别选择，构造固定精确服务器链与URI，不把发现广告变成信任来源。</summary>
    private static UaHttpsClientOptions Options(SecurityHandshakeFixture pki, UserTokenType type = UserTokenType.Anonymous,
        string policy = UaSecurityPolicies.Basic256Sha256, X509Certificate2? application = null, X509Certificate2? remote = null, X509Certificate2? user = null) => new()
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            Transport = new() { TimeProvider = pki.Clock },
            Security = new()
            {
                ApplicationCertificate = application ?? pki.ClientCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(application ?? pki.ClientCertificate, pki.Certificates.Issuer),
                ServerCertificate = CertificateFixture.EncodeChain(remote ?? pki.ServerCertificate, pki.Certificates.Issuer),
                SecurityPolicyUri = policy,
                ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
                CertificateValidator = pki.Validator
            },
            UserIdentity = type == UserTokenType.UserName ? new() { UserName = "operator", PasswordUtf8 = "password"u8.ToArray() } : null,
            CertificateIdentity = type == UserTokenType.Certificate ? new() { Certificate = user! } : null
        };

    /// <summary>测试证书曲线显式对应经典策略，RSA使用现有独立RSA应用叶。</summary>
    private static ECCurve? Curve(string policy) => policy switch
    {
        UaSecurityPolicies.ECC_nistP256 => ECCurve.NamedCurves.nistP256,
        UaSecurityPolicies.ECC_nistP384 => ECCurve.NamedCurves.nistP384,
        UaSecurityPolicies.ECC_brainpoolP256r1 => ECCurve.NamedCurves.brainpoolP256r1,
        UaSecurityPolicies.ECC_brainpoolP384r1 => ECCurve.NamedCurves.brainpoolP384r1,
        _ => null
    };

    /// <summary>只损坏指定证明，保留正式成功包络和原关联，不以错误服务或错误句柄掩盖Nonce/密钥校验。</summary>
    private static ActivateSessionResponse ActivationResponse(ActivateSessionResponse source, byte[]? nonce, UaExtensionObject additional) => new()
    {
        ResponseHeader = new()
        {
            Timestamp = source.ResponseHeader.Timestamp,
            RequestHandle = source.ResponseHeader.RequestHandle,
            ServiceResult = source.ResponseHeader.ServiceResult,
            AdditionalHeader = additional
        },
        ServerNonce = nonce,
        Results = source.Results,
        DiagnosticInfos = source.DiagnosticInfos
    };

    /// <summary>BCL独立签署标准服务器完整链与最新Nonce，泛型入口不能借产品签名辅助逻辑制造预期。</summary>
    private static ActivateSessionRequest SignAnonymous(SecurityHandshakeFixture pki, byte[] nonce)
    {
        var server = CertificateFixture.EncodeChain(pki.ServerCertificate, pki.Certificates.Issuer);
        var input = new byte[server.Length + nonce.Length]; server.CopyTo(input, 0); nonce.CopyTo(input, server.Length);
        using var key = pki.ClientCertificate.GetRSAPrivateKey()!;
        return new()
        {
            ClientSignature = new()
            {
                Algorithm = UaBasic256Sha256Parameters.AsymmetricSignatureUri,
                Signature = key.SignData(input, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            },
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" })
        };
    }
}
