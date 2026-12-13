using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>HTTPS应用证明、真实TLS叶绑定及用户身份，经过正式ASP.NET和源生成Binary服务而不伪造UASC。</summary>
public sealed class HttpsApplicationTests
{
    /// <summary>一次签发的不可变双应用身份，只由每个独立服务器借用。</summary>
    private SecurityHandshakeFixture _pki = null!;

    /// <summary>与应用证书独立的用户签名叶，没有应用URI或密钥封装用途。</summary>
    private X509Certificate2 _user = null!;

    /// <summary>正式HTTP适配固定的完整路径与查询，不允许发现结果改变请求目的地。</summary>
    private static readonly Uri Endpoint = new UriBuilder(HttpsServerFixture.EndpointUrl) { Host = CertificateFixture.HostName }.Uri;

    /// <summary>签发真实证书并固定离线信任时钟，不修改机器证书存储或系统时间。</summary>
    [OneTimeSetUp]
    public void CreateCertificates()
    {
        _pki = new();
        _user = _pki.Certificates.CreateApplication(uri: null, host: null, usage: X509KeyUsageFlags.DigitalSignature, server: false);
    }

    /// <summary>所有独立服务器排空后才释放共享签发材料。</summary>
    [OneTimeTearDown]
    public void ReleaseCertificates() { _user.Dispose(); _pki.Dispose(); }

    /// <summary>三种用户身份都必须先证明客户端应用，五条RSA策略保持精确应用及用户签名合同。</summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256, UserTokenType.Anonymous, TestName = "HttpsApplication_Basic_Anonymous")]
    [TestCase(UaSecurityPolicies.Basic256Sha256, UserTokenType.UserName, TestName = "HttpsApplication_Basic_Username")]
    [TestCase(UaSecurityPolicies.Basic256Sha256, UserTokenType.Certificate, TestName = "HttpsApplication_Basic_Certificate")]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, UserTokenType.UserName, TestName = "HttpsApplication_Aes128_Username")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, UserTokenType.Certificate, TestName = "HttpsApplication_Pss_Certificate")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, UserTokenType.UserName, TestName = "HttpsApplication_Rsa15_Username")]
    [TestCase(UaSecurityPolicies.Basic256, UserTokenType.Certificate, TestName = "HttpsApplication_Basic256_Certificate")]
    public async Task ManagedIdentitiesReadWriteAndCloseUsingTheSelectedApplicationPolicy(string policy, UserTokenType type)
    {
        var userCalls = 0;
        var server = CreateServer(policy, user => { userCalls++; return user.RawDataMemory.Span.SequenceEqual(_user.RawDataMemory.Span); });
        await using var fixture = new HttpsServerFixture(server) { TlsClientCertificate = _pki.ClientCertificate };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        await using var discovery = new UaHttpsTransport(Endpoint, http);
        var advertised = (await discovery.GetEndpointsAsync(new(), fixture.Budget.Token)).Endpoints!.Single();
        Assert.That(advertised.SecurityPolicyUri, Is.EqualTo(policy));
        Assert.That(advertised.SecurityMode, Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
        Assert.That(advertised.UserIdentityTokens!.Select(item => item.TokenType), Is.EquivalentTo(new[] { UserTokenType.Anonymous, UserTokenType.UserName, UserTokenType.Certificate }));
        await using var client = new UaHttpsClient(Endpoint, http, Options(type, policy));
        await client.OpenSessionAsync(fixture.Budget.Token);
        var captured = client.CaptureSession();
        Assert.That(Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        var written = await client.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue { NodeId = HttpsServerFixture.ValueId,
            AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(37)) } }
        }, fixture.Budget.Token);
        Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(37));
        Assert.That(userCalls, Is.EqualTo(type == UserTokenType.Certificate ? 1 : 0));
        await client.CloseSessionAsync(fixture.Budget.Token);
        var retired = await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token));
        Assert.That(retired!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
    }

    /// <summary>四条经典ECC策略复用真实应用证明及用户名临时密钥，独立ECC用户证书也使用相同会话挑战。</summary>
    [TestCase(UaSecurityPolicies.ECC_nistP256, false, TestName = "HttpsApplication_Nist256_Username")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, false, TestName = "HttpsApplication_Nist384_Username")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, false, TestName = "HttpsApplication_Brainpool256_Username")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, false, TestName = "HttpsApplication_Brainpool384_Username")]
    [TestCase(UaSecurityPolicies.ECC_nistP256, true, TestName = "HttpsApplication_Nist256_Certificate")]
    public async Task EllipticApplicationAndUserProofsUseTheSelectedCurve(string policy, bool certificateUser)
    {
        var curve = policy switch
        {
            UaSecurityPolicies.ECC_nistP256 => ECCurve.NamedCurves.nistP256,
            UaSecurityPolicies.ECC_nistP384 => ECCurve.NamedCurves.nistP384,
            UaSecurityPolicies.ECC_brainpoolP256r1 => ECCurve.NamedCurves.brainpoolP256r1,
            _ => ECCurve.NamedCurves.brainpoolP384r1
        };
        using var application = _pki.Certificates.CreateEllipticApplication(curve, SecurityHandshakeFixture.ClientUri);
        using var remote = _pki.Certificates.CreateEllipticApplication(curve, SecurityHandshakeFixture.ServerUri);
        using var user = _pki.Certificates.CreateEllipticApplication(curve, uri: null);
        var validator = new UaCertificateValidator(new()
        {
            TrustedCertificates = new[] { _pki.Certificates.Root },
            IssuerCertificates = new[] { _pki.Certificates.Issuer },
            CheckRevocation = false,
            TimeProvider = _pki.Clock
        });
        var userCalls = 0;
        var server = new UaServer(SecurityHandshakeFixture.ServerUri, _pki.Clock)
        {
            Security = new()
            {
                SecurityPolicyUri = policy,
                ApplicationCertificate = remote,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(remote, _pki.Certificates.Issuer),
                CertificateValidator = _pki.Validator
            },
            UserNameValidator = (name, password) => name == "ecc-user" && password.SequenceEqual("curve-password"u8),
            UserCertificateAuthentication = new()
            {
                CertificateValidator = validator,
                Validator = supplied =>
                { userCalls++; return supplied.RawDataMemory.Span.SequenceEqual(user.RawDataMemory.Span); }
            }
        };
        await using var fixture = new HttpsServerFixture(server) { TlsClientCertificate = application };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(Endpoint, http, new()
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            Transport = new() { TimeProvider = _pki.Clock },
            Security = new()
            {
                SecurityPolicyUri = policy,
                ApplicationCertificate = application,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(application, _pki.Certificates.Issuer),
                ServerCertificate = CertificateFixture.EncodeChain(remote, _pki.Certificates.Issuer),
                ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
                CertificateValidator = _pki.Validator
            },
            UserIdentity = certificateUser ? null : new() { UserName = "ecc-user", PasswordUtf8 = "curve-password"u8.ToArray() },
            CertificateIdentity = certificateUser ? new() { Certificate = user } : null
        });
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        Assert.That(userCalls, Is.EqualTo(certificateUser ? 1 : 0));
        await client.CloseSessionAsync(fixture.Budget.Token);
    }

    /// <summary>创建时TLS叶、应用叶与应用URI三者一致，拒绝不能消耗单Session容量，合法后继仍可读值。</summary>
    [TestCase("missing", UaStatusCodes.BadCertificateInvalid, TestName = "HttpsApplication_CreateMissingTlsLeaf")]
    [TestCase("other", UaStatusCodes.BadCertificateInvalid, TestName = "HttpsApplication_CreateOtherTlsLeaf")]
    [TestCase("uri", UaStatusCodes.BadCertificateUriInvalid, TestName = "HttpsApplication_CreateWrongApplicationUri")]
    public async Task InvalidCreatingApplicationCannotConsumeTheSessionSlot(string invalid, uint status)
    {
        using var other = _pki.Certificates.CreateApplication(SecurityHandshakeFixture.ClientUri);
        await using var fixture = new HttpsServerFixture(CreateServer()) { TlsClientCertificate = invalid == "missing" ? null : invalid == "other" ? other : _pki.ClientCertificate };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        await using var raw = Raw(http);
        var request = CreateRequest();
        if (invalid == "uri") request.ClientDescription.ApplicationUri = "urn:unproven:https:client";
        var error = await Assert.ThrowsAsync<UaException>(async () => await raw.CreateSessionAsync(request, fixture.Budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(status));
        fixture.TlsClientCertificate = _pki.ClientCertificate;
        await using var valid = new UaHttpsClient(Endpoint, http, Options());
        await valid.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(Value(await valid.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>独立BCL验证服务端应用签名，并构造失败/正确客户端证明，失败不消费挑战且正确后继激活可读值。</summary>
    [Test]
    public async Task IndependentApplicationProofRejectsTamperingAndPreservesTheOriginalChallenge()
    {
        await using var fixture = new HttpsServerFixture(CreateServer()) { TlsClientCertificate = _pki.ClientCertificate };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        await using var raw = Raw(http);
        var request = CreateRequest();
        var created = await raw.CreateSessionAsync(request, fixture.Budget.Token);
        using var serverKey = _pki.ServerCertificate.GetRSAPublicKey()!;
        Assert.That(serverKey.VerifyData(Join(request.ClientCertificate!, request.ClientNonce!), created.ServerSignature.Signature!,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Is.True);
        var activation = Activate(created);
        activation.ClientSignature.Signature![0] ^= 1;
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await raw.ActivateSessionAsync(activation, fixture.Budget.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
        var valid = await raw.ActivateSessionAsync(Activate(created), fixture.Budget.Token);
        Assert.That(valid.ServerNonce, Has.Length.EqualTo(UaBasic256Sha256Parameters.SessionNonceLength));
        Assert.That(valid.ServerNonce, Is.Not.EqualTo(created.ServerNonce));
        var read = HttpsServerFixture.ReadValue(); read.RequestHeader.AuthenticationToken = created.AuthenticationToken;
        Assert.That(Value(await raw.ReadAsync(read, fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>持有Token但TLS叶缺失或替换不能读、写、关闭或重新激活，拒绝后原会话与真实业务值保留。</summary>
    [TestCase(false, "read", TestName = "HttpsApplication_OtherLeafReadRejected")]
    [TestCase(true, "read", TestName = "HttpsApplication_MissingLeafReadRejected")]
    [TestCase(false, "write", TestName = "HttpsApplication_OtherLeafWriteRejected")]
    [TestCase(false, "close", TestName = "HttpsApplication_OtherLeafCloseRejected")]
    [TestCase(false, "activate", TestName = "HttpsApplication_OtherLeafActivateRejected")]
    public async Task SessionTokenCannotReplaceTheCreatingTlsLeaf(bool missing, string operation)
    {
        using var other = _pki.Certificates.CreateApplication(SecurityHandshakeFixture.ClientUri);
        await using var fixture = new HttpsServerFixture(CreateServer()) { TlsClientCertificate = _pki.ClientCertificate };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(Endpoint, http, Options());
        await client.OpenSessionAsync(fixture.Budget.Token);
        var token = client.AuthenticationToken;
        await using var stolen = Raw(http, token);
        fixture.TlsClientCertificate = missing ? null : other;
        var error = await Assert.ThrowsAsync<UaException>(async () =>
        {
            if (operation == "read") await stolen.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token);
            else if (operation == "write") await stolen.WriteAsync(new()
            {
                NodesToWrite = new[] { new WriteValue {
                NodeId = HttpsServerFixture.ValueId, AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(-1)) } }
            }, fixture.Budget.Token);
            else if (operation == "close") await stolen.CloseSessionAsync(new(), fixture.Budget.Token);
            else await stolen.ActivateSessionAsync(new() { UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" }) }, fixture.Budget.Token);
        });
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateInvalid));
        fixture.TlsClientCertificate = _pki.ClientCertificate;
        Assert.That(Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        Assert.That(client.AuthenticationToken, Is.EqualTo(token));
        await client.CloseSessionAsync(fixture.Budget.Token);
    }

    /// <summary>安全内容头必须精确匹配已选策略，发现可用None，但不能以其承载原受保护Session的业务。</summary>
    [TestCase(UaSecurityPolicies.None, TestName = "HttpsApplication_NoPolicyCannotDowngrade")]
    [TestCase(UaSecurityPolicies.Basic256, TestName = "HttpsApplication_OtherPolicyCannotDowngrade")]
    public async Task DiscoveryDoesNotPermitBusinessPolicyDowngrade(string policy)
    {
        await using var fixture = new HttpsServerFixture(CreateServer()) { TlsClientCertificate = _pki.ClientCertificate };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(Endpoint, http, Options());
        await client.OpenSessionAsync(fixture.Budget.Token);
        await using var wrong = new UaHttpsTransport(Endpoint, http, new() { SecurityPolicyUri = policy, AuthenticationToken = client.AuthenticationToken });
        var error = await Assert.ThrowsAsync<UaException>(async () => await wrong.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        Assert.That((await wrong.GetEndpointsAsync(new(), fixture.Budget.Token)).Endpoints!.Single().SecurityPolicyUri, Is.EqualTo(UaSecurityPolicies.Basic256Sha256));
        Assert.That(Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>应用已受信不授予用户证书权限，用户签名或账户拒绝不替换会话挑战，正确后继仍可激活。</summary>
    [TestCase(false, TestName = "HttpsApplication_InvalidUserSignature")]
    [TestCase(true, TestName = "HttpsApplication_RejectedUserAccount")]
    public async Task UserCertificateProofAndAccountAuthorizationAreIndependent(bool rejectAccount)
    {
        var calls = 0; var allow = !rejectAccount;
        await using var fixture = new HttpsServerFixture(CreateServer(UaSecurityPolicies.Basic256Sha256, user => { calls++; return allow; })) { TlsClientCertificate = _pki.ClientCertificate };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        await using var raw = Raw(http);
        var created = await raw.CreateSessionAsync(CreateRequest(), fixture.Budget.Token);
        var request = Activate(created);
        request.UserIdentityToken = UaMessageEncoding.EncodeExtension(new X509IdentityToken { PolicyId = "certificate", CertificateData = _user.RawData });
        request.UserTokenSignature = Sign(_user, created.ServerCertificate!, created.ServerNonce!);
        if (!rejectAccount) request.UserTokenSignature.Signature![0] ^= 1;
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await raw.ActivateSessionAsync(request, fixture.Budget.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(rejectAccount ? UaStatusCodes.BadUserAccessDenied : UaStatusCodes.BadUserSignatureInvalid));
        Assert.That(calls, Is.EqualTo(rejectAccount ? 1 : 0));
        allow = true;
        request.UserTokenSignature = Sign(_user, created.ServerCertificate!, created.ServerNonce!);
        await raw.ActivateSessionAsync(request, fixture.Budget.Token);
        Assert.That(calls, Is.EqualTo(rejectAccount ? 2 : 1));
        var read = HttpsServerFixture.ReadValue(); read.RequestHeader.AuthenticationToken = created.AuthenticationToken;
        Assert.That(Value(await raw.ReadAsync(read, fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>服务端签名、创建Nonce或激活Nonce损坏必须拒绝发布并清理已知Session，恢复后同一客户端能重新创建。</summary>
    [TestCase("signature", UaStatusCodes.BadApplicationSignatureInvalid, TestName = "HttpsApplication_BadServerSignature")]
    [TestCase("createNonce", UaStatusCodes.BadNonceInvalid, TestName = "HttpsApplication_BadCreateNonce")]
    [TestCase("activateNonce", UaStatusCodes.BadNonceInvalid, TestName = "HttpsApplication_ReusedActivationNonce")]
    public async Task InvalidServerProofCannotPublishAManagedSession(string invalid, uint status)
    {
        await using var fixture = new HttpsServerFixture(CreateServer()) { TlsClientCertificate = _pki.ClientCertificate };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        byte[]? originalNonce = null;
        var probe = new HttpsSessionProbe(fixture)
        {
            Rewrite = (_, response) =>
        {
            if (response is CreateSessionResponse created)
            {
                originalNonce = created.ServerNonce!.ToArray();
                if (invalid == "signature") created.ServerSignature.Signature![0] ^= 1;
                if (invalid == "createNonce") created.ServerNonce = Array.Empty<byte>();
                return new CreateSessionResponse
                {
                    ResponseHeader = created.ResponseHeader,
                    SessionId = created.SessionId,
                    AuthenticationToken = created.AuthenticationToken,
                    RevisedSessionTimeout = created.RevisedSessionTimeout,
                    ServerEndpoints = created.ServerEndpoints,
                    ServerCertificate = created.ServerCertificate,
                    ServerSignature = created.ServerSignature,
                    ServerNonce = created.ServerNonce,
                    MaxRequestMessageSize = created.MaxRequestMessageSize
                };
            }
            if (invalid == "activateNonce" && response is ActivateSessionResponse activated)
                return new ActivateSessionResponse { ResponseHeader = activated.ResponseHeader, ServerNonce = originalNonce };
            return response;
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http, Options());
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(fixture.Budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(status));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        Assert.That(probe.Requests.OfType<CloseSessionRequest>().Count(), Is.EqualTo(1));
        probe.Rewrite = null;
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>创建独立服务器并限制一个会话，让失败清理是否释放容量成为外部可观察结果。</summary>
    private UaServer CreateServer(string policy = UaSecurityPolicies.Basic256Sha256, UaUserCertificateValidator? user = null) => new(SecurityHandshakeFixture.ServerUri, _pki.Clock)
    {
        MaximumSessions = 1,
        Security = _pki.ServerOptions(MessageSecurityMode.SignAndEncrypt, policyUri: policy),
        UserNameValidator = (name, password) => name == "operator" && password.SequenceEqual("test-password"u8),
        UserCertificateAuthentication = new()
        {
            CertificateValidator = new(new()
            {
                TrustedCertificates = new[] { _pki.Certificates.Root },
                IssuerCertificates = new[] { _pki.Certificates.Issuer },
                CheckRevocation = false,
                TimeProvider = _pki.Clock
            }),
            Validator = user ?? (_ => true)
        }
    };

    /// <summary>固定客户端应用及独立用户身份，传输使用夹具时钟以校验真实证书和Nonce。</summary>
    private UaHttpsClientOptions Options(UserTokenType type = UserTokenType.Anonymous, string policy = UaSecurityPolicies.Basic256Sha256) => new()
    {
        ApplicationUri = SecurityHandshakeFixture.ClientUri,
        Security = _pki.ClientOptions(MessageSecurityMode.SignAndEncrypt, policy),
        UserIdentity = type == UserTokenType.UserName ? new() { UserName = "operator", PasswordUtf8 = Encoding.UTF8.GetBytes("test-password") } : null,
        CertificateIdentity = type == UserTokenType.Certificate ? new() { Certificate = _user } : null,
        Transport = new() { TimeProvider = _pki.Clock }
    };

    /// <summary>低层入口用于发送独立签名和明确异常请求，业务仍经过正式传输合同。</summary>
    private UaHttpsTransport Raw(HttpsTestClient http, UaNodeId token = default) => new(Endpoint, http,
        new() { SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256, AuthenticationToken = token, TimeProvider = _pki.Clock });

    /// <summary>独立创建模型提供完整客户端链及随机挑战，不借用产品客户端的签名逻辑。</summary>
    private CreateSessionRequest CreateRequest() => new()
    {
        ClientDescription = new() { ApplicationUri = SecurityHandshakeFixture.ClientUri, ApplicationType = ApplicationType.Client },
        EndpointUrl = Endpoint.AbsoluteUri,
        ClientCertificate = CertificateFixture.EncodeChain(_pki.ClientCertificate, _pki.Certificates.Issuer),
        ClientNonce = RandomNumberGenerator.GetBytes(UaBasic256Sha256Parameters.SessionNonceLength),
        RequestedSessionTimeout = 60000
    };

    /// <summary>用原创建挑战独立签署应用证明，认证Token与SessionId严格区分。</summary>
    private ActivateSessionRequest Activate(CreateSessionResponse created) => new()
    {
        RequestHeader = new() { AuthenticationToken = created.AuthenticationToken },
        ClientSignature = Sign(_pki.ClientCertificate, created.ServerCertificate!, created.ServerNonce!),
        UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" })
    };

    /// <summary>直接调用BCL构造Part4经典应用或用户签名，预期不依赖产品密码计划。</summary>
    private static SignatureData Sign(X509Certificate2 certificate, byte[] server, byte[] nonce)
    {
        using var key = certificate.GetRSAPrivateKey()!;
        return new()
        {
            Algorithm = UaBasic256Sha256Parameters.AsymmetricSignatureUri,
            Signature = key.SignData(Join(server, nonce), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
        };
    }

    /// <summary>独立生成标准签名输入的精确证书字节与挑战，不重编码证书。</summary>
    private static byte[] Join(byte[] prefix, byte[] nonce)
    {
        var result = new byte[prefix.Length + nonce.Length]; prefix.CopyTo(result, 0); nonce.CopyTo(result, prefix.Length); return result;
    }

    /// <summary>核对精确状态及Int32业务值，不能仅以成功Session或非空响应证明可用。</summary>
    private static int Value(ReadResponse response)
    {
        Assert.That(response.Results, Has.Length.EqualTo(1));
        Assert.That(response.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return response.Results[0].Value!.Value.GetInt32();
    }
}
