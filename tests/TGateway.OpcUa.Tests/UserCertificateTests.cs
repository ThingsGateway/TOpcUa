using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 独立签名证明及真实 TCP 验证证书用户身份，不以应用身份、成功建连或同库往返代替认证结果。
/// </summary>
public sealed class UserCertificateTests
{
    /// <summary>
    /// 读取极值可以证明激活后的真实业务可达，同时验证数值类型没有变化。
    /// </summary>
    private static readonly UaNodeId ValueId = new("CertificateUserValue", 1);

    /// <summary>
    /// 本类拥有的应用信任链与独立用户身份在全部连接结束后释放。
    /// </summary>
    private SecurityHandshakeFixture _fixture = null!;

    /// <summary>
    /// 用户只具有签名用途，没有应用 URI、DNS 或密钥封装要求。
    /// </summary>
    private X509Certificate2 _user = null!;

    /// <summary>
    /// 每类只签发一次应用和用户身份，具体连接与挑战不共享。
    /// </summary>
    [OneTimeSetUp]
    public void CreateCertificates()
    {
        _fixture = new SecurityHandshakeFixture();
        _user = _fixture.Certificates.CreateApplication(uri: null, host: null,
            usage: X509KeyUsageFlags.DigitalSignature, server: false);
    }

    /// <summary>
    /// 先释放独立用户私钥，再释放应用与签发链。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseCertificates()
    {
        _user.Dispose();
        _fixture.Dispose();
    }

    /// <summary>
    /// 五种策略接受由BCL独立签署的服务器完整链和挑战，账户回调得到精确用户叶。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256, TestName = "UserCertificate_Independent_Basic")]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, TestName = "UserCertificate_Independent_Aes128")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, TestName = "UserCertificate_Independent_Pss")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, TestName = "UserCertificate_Independent_Rsa15")]
    [TestCase(UaSecurityPolicies.Basic256, TestName = "UserCertificate_Independent_Basic256")]
    public void IndependentProofAuthenticatesExactUser(string uri)
    {
        var calls = 0;
        var certificate = CertificateFixture.EncodeChain(_fixture.ServerCertificate, _fixture.Certificates.Issuer);
        var nonce = RandomNumberGenerator.GetBytes(32);
        var token = new X509IdentityToken { PolicyId = "certificate", CertificateData = _user.RawData };
        var original = token.CertificateData.AsSpan().ToArray();
        var authentication = Authentication(leaf =>
        {
            calls++;
            Assert.That(leaf.HasPrivateKey, Is.False);
            return leaf.RawDataMemory.Span.SequenceEqual(_user.RawDataMemory.Span);
        });
        UaUserCertificateToken.Validate(token, Sign(_user, certificate, nonce, uri), UaRsaSecurityPolicy.Resolve(uri),
            certificate, nonce, authentication);
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(token.CertificateData, Is.EqualTo(original));
    }

    /// <summary>
    /// 缺失、畸形、尾随 DER 及错误证明均不能到达账户验证，后继精确证明仍可认证。
    /// </summary>
    [TestCase("empty", TestName = "UserCertificate_RejectEmptyDer")]
    [TestCase("malformed", TestName = "UserCertificate_RejectMalformedDer")]
    [TestCase("trailing", TestName = "UserCertificate_RejectTrailingDer")]
    [TestCase("chain", TestName = "UserCertificate_RejectConcatenatedDer")]
    [TestCase("oversized", TestName = "UserCertificate_RejectOversizedDer")]
    [TestCase("null-signature", TestName = "UserCertificate_RejectMissingSignature")]
    [TestCase("algorithm", TestName = "UserCertificate_RejectAlgorithm")]
    [TestCase("signature", TestName = "UserCertificate_RejectSignature")]
    [TestCase("key", TestName = "UserCertificate_RejectWrongPrivateKey")]
    [TestCase("nonce", TestName = "UserCertificate_RejectWrongChallenge")]
    [TestCase("server", TestName = "UserCertificate_RejectWrongServer")]
    public void InvalidProofDoesNotReachAccounts(string scenario)
    {
        var server = _fixture.ServerCertificate.RawData;
        var nonce = RandomNumberGenerator.GetBytes(32);
        var encoded = scenario == "empty" ? Array.Empty<byte>() : scenario == "malformed" ? new byte[] { 1, 2, 3 } : _user.RawData;
        if (scenario == "trailing")
            Array.Resize(ref encoded, encoded.Length + 1);
        if (scenario == "chain")
            encoded = CertificateFixture.EncodeChain(_user, _fixture.Certificates.Issuer);
        if (scenario == "oversized")
            encoded = new byte[UaCertificateChain.MaximumCertificateLength + 1];
        var token = new X509IdentityToken { PolicyId = "certificate", CertificateData = encoded };
        var signature = Sign(scenario == "key" ? _fixture.ClientCertificate : _user,
            scenario == "server" ? _fixture.ClientCertificate.RawData : server,
            scenario == "nonce" ? RandomNumberGenerator.GetBytes(32) : nonce, UaSecurityPolicies.Basic256Sha256);
        if (scenario == "algorithm")
            signature.Algorithm = UaSecurityPolicies.None;
        if (scenario == "signature")
            signature.Signature![0] ^= 1;
        var calls = 0;
        var authentication = Authentication(_ => { calls++; return true; });
        var exception = Assert.Throws<UaException>(() => UaUserCertificateToken.Validate(token, scenario == "null-signature" ? null : signature,
            UaRsaSecurityPolicies.Basic256Sha256, server, nonce, authentication));
        Assert.That(exception!.StatusCode, Is.EqualTo(scenario is "empty" or "malformed" or "trailing" or "chain" or "oversized"
            ? UaStatusCodes.BadIdentityTokenInvalid : UaStatusCodes.BadUserSignatureInvalid));
        Assert.That(calls, Is.Zero);
        UaUserCertificateToken.Validate(new X509IdentityToken { CertificateData = _user.RawData },
            Sign(_user, server, nonce, UaSecurityPolicies.Basic256Sha256), UaRsaSecurityPolicies.Basic256Sha256,
            server, nonce, authentication);
        Assert.That(calls, Is.EqualTo(1));
    }

    /// <summary>
    /// 显式用户信任、有效时间、签名用途和完整撤销各自拒绝，不能由受信应用通道授予用户访问。
    /// </summary>
    [TestCase("untrusted", TestName = "UserCertificate_RejectUntrusted")]
    [TestCase("expired", TestName = "UserCertificate_RejectExpired")]
    [TestCase("future", TestName = "UserCertificate_RejectNotYetValid")]
    [TestCase("usage", TestName = "UserCertificate_RejectNoSigningUsage")]
    [TestCase("authority", TestName = "UserCertificate_RejectCaIdentity")]
    [TestCase("eku", TestName = "UserCertificate_RejectServerOnlyPurpose")]
    [TestCase("weak-key", TestName = "UserCertificate_RejectWeakRsa")]
    [TestCase("revoked", TestName = "UserCertificate_RejectRevoked")]
    public void CertificateValidationPrecedesAccountCallback(string scenario)
    {
        using var leaf = _fixture.Certificates.CreateApplication(uri: null, host: null,
            usage: scenario == "usage" ? X509KeyUsageFlags.KeyEncipherment : X509KeyUsageFlags.DigitalSignature,
            client: scenario != "eku", server: scenario == "eku", authority: scenario == "authority", keySize: scenario == "weak-key" ? 1024 : 2048,
            notBefore: scenario == "future" ? CertificateFixture.Now.AddHours(1) : CertificateFixture.Now.AddDays(-1),
            notAfter: scenario == "expired" ? CertificateFixture.Now.AddHours(-1) : CertificateFixture.Now.AddDays(1));
        var calls = 0;
        var authentication = Authentication(_ => { calls++; return true; }, scenario != "untrusted", scenario == "revoked" ? leaf : null);
        var server = _fixture.ServerCertificate.RawData;
        var nonce = RandomNumberGenerator.GetBytes(32);
        var exception = Assert.Throws<UaException>(() => UaUserCertificateToken.Validate(
            new X509IdentityToken { CertificateData = leaf.RawData }, Sign(leaf, server, nonce, UaSecurityPolicies.Basic256Sha256),
            UaRsaSecurityPolicies.Basic256Sha256, server, nonce, authentication));
        Assert.That(exception!.StatusCode, Is.EqualTo(scenario is "usage" or "authority" or "eku" or "weak-key"
            ? UaStatusCodes.BadIdentityTokenInvalid : UaStatusCodes.BadIdentityTokenRejected));
        Assert.That(calls, Is.Zero);
        UaUserCertificateToken.Validate(new X509IdentityToken { CertificateData = _user.RawData },
            Sign(_user, server, nonce, UaSecurityPolicies.Basic256Sha256), UaRsaSecurityPolicies.Basic256Sha256,
            server, nonce, Authentication(_ => { calls++; return true; }));
        Assert.That(calls, Is.EqualTo(1));
    }

    /// <summary>
    /// 完整证明通过后仍须账户许可，拒绝不会消耗密码学输入或阻止合法后继认证。
    /// </summary>
    [Test]
    public void TrustedUserCertificateStillRequiresAccountPermission()
    {
        var server = _fixture.ServerCertificate.RawData;
        var nonce = RandomNumberGenerator.GetBytes(32);
        var token = new X509IdentityToken { CertificateData = _user.RawData };
        var signature = Sign(_user, server, nonce, UaSecurityPolicies.Basic256Sha256);
        var calls = 0;
        var allow = false;
        var authentication = Authentication(leaf => { calls++; return allow && leaf.RawDataMemory.Span.SequenceEqual(_user.RawDataMemory.Span); });
        var exception = Assert.Throws<UaException>(() => UaUserCertificateToken.Validate(token, signature,
            UaRsaSecurityPolicies.Basic256Sha256, server, nonce, authentication));
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(calls, Is.EqualTo(1));
        allow = true;
        UaUserCertificateToken.Validate(token, signature, UaRsaSecurityPolicies.Basic256Sha256, server, nonce, authentication);
        Assert.That(calls, Is.EqualTo(2));
    }

    /// <summary>
    /// 五策略双保护模式实际建立证书用户会话、读取极值、关闭并重新建立，调用方证书仍然可用。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Basic256Sha256, TestName = "UserCertificate_Session_Basic_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Basic256Sha256, TestName = "UserCertificate_Session_Basic_Encrypt")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Aes128_Sha256_RsaOaep, TestName = "UserCertificate_Session_Aes128_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Aes128_Sha256_RsaOaep, TestName = "UserCertificate_Session_Aes128_Encrypt")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Aes256_Sha256_RsaPss, TestName = "UserCertificate_Session_Pss_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Aes256_Sha256_RsaPss, TestName = "UserCertificate_Session_Pss_Encrypt")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Basic128Rsa15, TestName = "UserCertificate_Session_Rsa15_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Basic128Rsa15, TestName = "UserCertificate_Session_Rsa15_Encrypt")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Basic256, TestName = "UserCertificate_Session_Basic256_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Basic256, TestName = "UserCertificate_Session_Basic256_Encrypt")]
    public async Task CertificateSessionsUsePublishedPolicy(MessageSecurityMode mode, string uri)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var calls = 0;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock)
        {
            Security = _fixture.ServerOptions(mode, policyUri: uri),
            UserCertificateAuthentication = Authentication(leaf =>
            {
                Interlocked.Increment(ref calls);
                return leaf.RawDataMemory.Span.SequenceEqual(_user.RawDataMemory.Span);
            })
        };
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), new UaLocalizedText("Value"),
            UaNodeIds.UInt64, new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue))));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = _fixture.Clock,
            Security = _fixture.ClientOptions(mode, uri),
            CertificateIdentity = new UaUserCertificateIdentity { Certificate = _user }
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        var endpoints = await client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = endpoint }, timeout.Token);
        var policy = endpoints.Endpoints!.Single().UserIdentityTokens!.Single(token => token.TokenType == UserTokenType.Certificate);
        Assert.That(policy.SecurityPolicyUri, Is.EqualTo(uri));
        for (var round = 0; round < 2; round++)
        {
            await client.OpenSessionAsync(timeout.Token);
            Assert.That(client.AuthenticationToken.IsNull, Is.False);
            var response = await client.ReadAsync(new ReadRequest
            {
                NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
            }, timeout.Token);
            Assert.That(response.Results, Has.Length.EqualTo(1));
            Assert.That(response.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(response.Results[0].Value!.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue));
            await client.CloseSessionAsync(new CloseSessionRequest(), timeout.Token);
            Assert.That(client.AuthenticationToken.IsNull, Is.True);
        }
        Assert.That(calls, Is.EqualTo(2));
        using var retainedKey = _user.GetRSAPrivateKey();
        Assert.That(retainedKey, Is.Not.Null);
    }

    /// <summary>
    /// 失败证明、账户拒绝与旧签名不消费挑战，也不刷新单调闲置期限；到期后同通道可建立新会话。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign, TestName = "UserCertificate_RejectReplayAndExpire_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, TestName = "UserCertificate_RejectReplayAndExpire_Encrypt")]
    public async Task RejectedActivationPreservesChallengeAndIdleDeadline(MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        var calls = 0;
        var allow = false;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock)
        {
            Security = _fixture.ServerOptions(mode),
            UserCertificateAuthentication = Authentication(_ => { calls++; return allow; }, clock: clock)
        };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaSecureTestPeer(_fixture, mode);
        await peer.ConnectAsync(endpoint, timeout.Token);
        var created = await CreateRawSessionAsync(peer, mode, 1000, timeout.Token);
        var proof = Sign(_user, created.ServerCertificate!, created.ServerNonce!, UaSecurityPolicies.Basic256Sha256);
        var malformed = Sign(_user, created.ServerCertificate!, created.ServerNonce!, UaSecurityPolicies.Basic256Sha256);
        malformed.Algorithm = UaSecurityPolicies.None;
        var rejectedProof = await peer.RequestAsync(Activation(created.ServerCertificate!, created.ServerNonce!, _user, malformed), timeout.Token);
        Assert.That(rejectedProof.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadUserSignatureInvalid));
        Assert.That(calls, Is.Zero);
        var rejectedAccount = await peer.RequestAsync(Activation(created.ServerCertificate!, created.ServerNonce!, _user, proof), timeout.Token);
        Assert.That(rejectedAccount.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(calls, Is.EqualTo(1));
        allow = true;
        var activated = (ActivateSessionResponse)await peer.RequestAsync(Activation(created.ServerCertificate!, created.ServerNonce!, _user, proof), timeout.Token);
        Assert.That(activated.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(activated.ServerNonce, Is.Not.EqualTo(created.ServerNonce));
        Assert.That(calls, Is.EqualTo(2));
        var replay = await peer.RequestAsync(Activation(created.ServerCertificate!, activated.ServerNonce!, _user, proof), timeout.Token);
        Assert.That(replay.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadUserSignatureInvalid));
        Assert.That(calls, Is.EqualTo(2));
        await RequireValueAsync(peer, timeout.Token);
        clock.Advance(TimeSpan.FromMilliseconds(999));
        allow = false;
        var denied = await peer.RequestAsync(Activation(created.ServerCertificate!, activated.ServerNonce!, _user), timeout.Token);
        Assert.That(denied.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(calls, Is.EqualTo(3));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        allow = true;
        var expired = await peer.RequestAsync(Activation(created.ServerCertificate!, activated.ServerNonce!, _user), timeout.Token);
        Assert.That(expired.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(calls, Is.EqualTo(3));
        var next = await CreateRawSessionAsync(peer, mode, 1000, timeout.Token);
        Assert.That(next.AuthenticationToken, Is.Not.EqualTo(created.AuthenticationToken));
        var recovered = await peer.RequestAsync(Activation(next.ServerCertificate!, next.ServerNonce!, _user), timeout.Token);
        Assert.That(recovered.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        await RequireValueAsync(peer, timeout.Token);
        Assert.That(calls, Is.EqualTo(4));
    }

    /// <summary>
    /// 用户证书到期边界仍可读，越界一刻度后业务拒绝；会话可以关闭或在原挑战上切换为有效身份。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign, false, TestName = "UserCertificate_Expiry_Reauthenticate_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, false, TestName = "UserCertificate_Expiry_Reauthenticate_Encrypt")]
    [TestCase(MessageSecurityMode.Sign, true, TestName = "UserCertificate_Expiry_Close_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, true, TestName = "UserCertificate_Expiry_Close_Encrypt")]
    public async Task CredentialExpiryBlocksBusinessAndAllowsRecovery(MessageSecurityMode mode, bool close)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        using var shortUser = _fixture.Certificates.CreateApplication(uri: null, host: null,
            usage: X509KeyUsageFlags.DigitalSignature, server: false, notAfter: CertificateFixture.Now.AddSeconds(1));
        var calls = 0;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock)
        {
            Security = _fixture.ServerOptions(mode),
            UserCertificateAuthentication = Authentication(_ => { calls++; return true; }, clock: clock)
        };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaSecureTestPeer(_fixture, mode);
        await peer.ConnectAsync(endpoint, timeout.Token);
        var created = await CreateRawSessionAsync(peer, mode, 60000, timeout.Token);
        var activated = (ActivateSessionResponse)await peer.RequestAsync(Activation(created.ServerCertificate!, created.ServerNonce!, shortUser), timeout.Token);
        Assert.That(activated.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        await RequireValueAsync(peer, timeout.Token);
        clock.Advance(TimeSpan.FromSeconds(1));
        await RequireValueAsync(peer, timeout.Token);
        clock.Advance(TimeSpan.FromTicks(1));
        var expired = await peer.RequestAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(expired.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
        Assert.That(calls, Is.EqualTo(1));
        if (close)
        {
            var closed = await peer.RequestAsync(new CloseSessionRequest(), timeout.Token);
            Assert.That(closed.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
            var next = await CreateRawSessionAsync(peer, mode, 60000, timeout.Token);
            Assert.That(next.AuthenticationToken, Is.Not.EqualTo(created.AuthenticationToken));
            var recovered = await peer.RequestAsync(Activation(next.ServerCertificate!, next.ServerNonce!, _user), timeout.Token);
            Assert.That(recovered.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        }
        else
        {
            var rejected = await peer.RequestAsync(Activation(created.ServerCertificate!, activated.ServerNonce!, shortUser), timeout.Token);
            Assert.That(rejected.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadIdentityTokenRejected));
            Assert.That(calls, Is.EqualTo(1));
            var recovered = await peer.RequestAsync(Activation(created.ServerCertificate!, activated.ServerNonce!, _user), timeout.Token);
            Assert.That(recovered.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        }
        await RequireValueAsync(peer, timeout.Token);
        Assert.That(calls, Is.EqualTo(2));
    }

    /// <summary>
    /// 为认证后的读业务安装独立极值，避免只根据会话返回值判断恢复。
    /// </summary>
    private static void AddValue(UaServer server)
    {
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), new UaLocalizedText("Value"),
            UaNodeIds.UInt64, new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue))));
    }

    /// <summary>
    /// 原始对端只使用公开服务创建指定期限会话，认证头由测试自己的对端维护。
    /// </summary>
    private async Task<CreateSessionResponse> CreateRawSessionAsync(UaSecureTestPeer peer, MessageSecurityMode mode, double duration,
        CancellationToken cancellationToken)
    {
        var created = (CreateSessionResponse)await peer.RequestAsync(new CreateSessionRequest
        {
            ClientDescription = new ApplicationDescription { ApplicationUri = SecurityHandshakeFixture.ClientUri },
            ClientCertificate = _fixture.ClientOptions(mode).ApplicationCertificateChain.ToArray(),
            ClientNonce = RandomNumberGenerator.GetBytes(UaBasic256Sha256Parameters.SecureChannelNonceLength),
            RequestedSessionTimeout = duration
        }, cancellationToken);
        Assert.That(created.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(created.RevisedSessionTimeout, Is.EqualTo(duration));
        peer.AuthenticationToken = created.AuthenticationToken;
        return created;
    }

    /// <summary>
    /// 应用与用户分别使用各自私钥签名；可替换用户证明注入精确协议错误，不修改生产状态。
    /// </summary>
    private ActivateSessionRequest Activation(byte[] server, byte[] nonce, X509Certificate2 user, SignatureData? signature = null)
    {
        return new ActivateSessionRequest
        {
            ClientSignature = Sign(_fixture.ClientCertificate, server, nonce, UaSecurityPolicies.Basic256Sha256),
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new X509IdentityToken { PolicyId = "certificate", CertificateData = user.RawData }),
            UserTokenSignature = signature ?? Sign(user, server, nonce, UaSecurityPolicies.Basic256Sha256)
        };
    }

    /// <summary>
    /// 完整检查恢复后的逐项状态、类型和极值，服务故障或空结果不能伪装为正常业务。
    /// </summary>
    private static async Task RequireValueAsync(UaSecureTestPeer peer, CancellationToken cancellationToken)
    {
        var read = (ReadResponse)await peer.RequestAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        Assert.That(read.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results, Has.Length.EqualTo(1));
        Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results[0].Value!.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue));
    }

    /// <summary>
    /// 用户信任独立配置中间 CA 和完整撤销，不借用应用验证器的运行时状态。
    /// </summary>
    private UaUserCertificateAuthentication Authentication(UaUserCertificateValidator validator, bool trustRoot = true,
        X509Certificate2? revoked = null, TimeProvider? clock = null)
    {
        return new UaUserCertificateAuthentication
        {
            CertificateValidator = new UaCertificateValidator(new UaCertificateValidationOptions
            {
                TrustedCertificates = trustRoot ? new[] { _fixture.Certificates.Root } : Array.Empty<X509Certificate2>(),
                IssuerCertificates = new[] { _fixture.Certificates.Issuer },
                RevocationLists = new ReadOnlyMemory<byte>[]
                {
                    CertificateFixture.CreateCrl(_fixture.Certificates.Root),
                    CertificateFixture.CreateCrl(_fixture.Certificates.Issuer, revoked)
                },
                TimeProvider = clock ?? _fixture.Clock
            }),
            Validator = validator
        };
    }

    /// <summary>
    /// 预期签名直接由 BCL 计算精确 DER 与 nonce 串联，不调用生产签名器构造测试输入。
    /// </summary>
    private static SignatureData Sign(X509Certificate2 certificate, byte[] server, byte[] nonce, string uri)
    {
        using var key = certificate.GetRSAPrivateKey()!;
        var sha1 = uri is UaSecurityPolicies.Basic128Rsa15 or UaSecurityPolicies.Basic256;
        return new SignatureData
        {
            Algorithm = sha1 ? UaBasic128Rsa15Parameters.AsymmetricSignatureUri : uri == UaSecurityPolicies.Aes256_Sha256_RsaPss
                ? UaAes256_Sha256_RsaPssParameters.AsymmetricSignatureUri : UaBasic256Sha256Parameters.AsymmetricSignatureUri,
            Signature = key.SignData(server.Concat(nonce).ToArray(), sha1 ? HashAlgorithmName.SHA1 : HashAlgorithmName.SHA256,
                uri == UaSecurityPolicies.Aes256_Sha256_RsaPss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1)
        };
    }
}
