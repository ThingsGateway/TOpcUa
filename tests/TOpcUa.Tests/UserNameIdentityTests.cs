using System;
using System.Buffers.Binary;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 以独立 BCL 密码处理和真实 TCP 检查用户名令牌的格式、挑战、拒绝边界及会话恢复。
/// </summary>
public sealed class UserNameIdentityTests
{
    /// <summary>
    /// 读取成功必须来自当前服务端业务值，不能只依据 ActivateSession 返回成功。
    /// </summary>
    private static readonly UaNodeId ValueId = new("UserNameValue", 1);

    /// <summary>
    /// 独立测试身份为 RSA2048，密文块长不从被测策略计划读取。
    /// </summary>
    private const int CipherBlockLength = 256;

    /// <summary>
    /// BCL OAEP-SHA1 每块占用的固定字节数。
    /// </summary>
    private const int OaepSha1Overhead = 42;

    /// <summary>
    /// BCL OAEP-SHA256 每块占用的固定字节数。
    /// </summary>
    private const int OaepSha256Overhead = 66;

    /// <summary>
    /// PKCS1v1.5编码在RSA2048明文块中占用的最小字节数。
    /// </summary>
    private const int Pkcs1Overhead = 11;

    /// <summary>
    /// 同一测试类复用签发身份，实际连接及密钥分别独占。
    /// </summary>
    private SecurityHandshakeFixture _fixture = null!;

    /// <summary>
    /// 创建具有真实信任链的客户端和服务器证书。
    /// </summary>
    [OneTimeSetUp]
    public void CreateCertificates()
    {
        _fixture = new SecurityHandshakeFixture();
    }

    /// <summary>
    /// 等所有测试连接退出后释放本类证书。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseCertificates()
    {
        _fixture.Dispose();
    }

    /// <summary>
    /// 使用 BCL 独立解密每块，核对空密码、官方传统格式边界、完整块边界和最大密码的精确字节。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256, 0, TestName = "UserPassword_Basic_Empty")]
    [TestCase(UaSecurityPolicies.Basic256Sha256, 64, TestName = "UserPassword_Basic_ShortBoundary")]
    [TestCase(UaSecurityPolicies.Basic256Sha256, 178, TestName = "UserPassword_Basic_BlockBoundary")]
    [TestCase(UaSecurityPolicies.Basic256Sha256, 1024, TestName = "UserPassword_Basic_Maximum")]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, 0, TestName = "UserPassword_Aes128_Empty")]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, 64, TestName = "UserPassword_Aes128_ShortBoundary")]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, 178, TestName = "UserPassword_Aes128_BlockBoundary")]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, 1024, TestName = "UserPassword_Aes128_Maximum")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, 0, TestName = "UserPassword_Pss_Empty")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, 64, TestName = "UserPassword_Pss_ShortBoundary")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, 154, TestName = "UserPassword_Pss_BlockBoundary")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, 1024, TestName = "UserPassword_Pss_Maximum")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, 0, TestName = "UserPassword_Rsa15_Empty")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, 64, TestName = "UserPassword_Rsa15_ShortBoundary")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, 209, TestName = "UserPassword_Rsa15_BlockBoundary")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, 1024, TestName = "UserPassword_Rsa15_Maximum")]
    [TestCase(UaSecurityPolicies.Basic256, 0, TestName = "UserPassword_Basic256_Empty")]
    [TestCase(UaSecurityPolicies.Basic256, 64, TestName = "UserPassword_Basic256_ShortBoundary")]
    [TestCase(UaSecurityPolicies.Basic256, 178, TestName = "UserPassword_Basic256_BlockBoundary")]
    [TestCase(UaSecurityPolicies.Basic256, 1024, TestName = "UserPassword_Basic256_Maximum")]
    public void PasswordTokenHasIndependentRsaEncoding(string uri, int length)
    {
        var policy = UaRsaSecurityPolicy.Resolve(uri);
        using var key = _fixture.ServerCertificate.GetRSAPrivateKey()!;
        var password = RandomNumberGenerator.GetBytes(length);
        var original = password.AsSpan().ToArray();
        var nonce = RandomNumberGenerator.GetBytes(policy.SessionNonceLength);
        var token = UaUserNameToken.Encrypt(new UaUserNameIdentity { UserName = "用户", PasswordUtf8 = password },
            new UserTokenPolicy { PolicyId = "user-policy", SecurityPolicyUri = uri }, policy, key, nonce, MessageSecurityMode.Sign);
        var block = CipherBlockLength;
        var plainBlock = block - (uri == UaSecurityPolicies.Basic128Rsa15 ? Pkcs1Overhead
            : uri == UaSecurityPolicies.Aes256_Sha256_RsaPss ? OaepSha256Overhead : OaepSha1Overhead);
        var encrypted = token.Password!;
        var decoded = new byte[encrypted.Length / block * plainBlock];
        for (var offset = 0; offset < encrypted.Length; offset += block)
        {
            var bytes = key.Decrypt(encrypted.AsSpan(offset, block),
                uri == UaSecurityPolicies.Basic128Rsa15 ? RSAEncryptionPadding.Pkcs1
                    : uri == UaSecurityPolicies.Aes256_Sha256_RsaPss ? RSAEncryptionPadding.OaepSHA256 : RSAEncryptionPadding.OaepSHA1);
            Assert.That(bytes, Has.Length.EqualTo(plainBlock));
            bytes.CopyTo(decoded, offset / block * plainBlock);
        }
        Assert.That(token.PolicyId, Is.EqualTo("user-policy"));
        Assert.That(token.UserName, Is.EqualTo("用户"));
        Assert.That(token.EncryptionAlgorithm, Is.EqualTo(uri == UaSecurityPolicies.Basic128Rsa15
            ? "http://www.w3.org/2001/04/xmlenc#rsa-1_5" : uri == UaSecurityPolicies.Aes256_Sha256_RsaPss
            ? "http://opcfoundation.org/UA/security/rsa-oaep-sha2-256" : "http://www.w3.org/2001/04/xmlenc#rsa-oaep"));
        Assert.That(BinaryPrimitives.ReadInt32LittleEndian(decoded), Is.EqualTo(length + nonce.Length));
        Assert.That(decoded.AsSpan(sizeof(int), length).SequenceEqual(original), Is.True);
        Assert.That(decoded.AsSpan(sizeof(int) + length, nonce.Length).SequenceEqual(nonce), Is.True);
        Assert.That(decoded.AsSpan(sizeof(int) + length + nonce.Length).IndexOfAnyExcept((byte)0), Is.EqualTo(-1));
        Assert.That(password, Is.EqualTo(original));
    }

    /// <summary>
    /// 独立构造合法密文再损坏各个身份字段；错误令牌不得到达凭据验证器，后继合法请求仍可验证。
    /// </summary>
    [TestCase("algorithm", TestName = "UserPassword_RejectAlgorithm")]
    [TestCase("username", TestName = "UserPassword_RejectEmptyName")]
    [TestCase("negative", TestName = "UserPassword_RejectNegativeLength")]
    [TestCase("overflow", TestName = "UserPassword_RejectOverflowLength")]
    [TestCase("nonce", TestName = "UserPassword_RejectWrongChallenge")]
    [TestCase("truncated", TestName = "UserPassword_RejectTruncatedRsa")]
    [TestCase("oversized", TestName = "UserPassword_RejectOversizedRsa")]
    [TestCase("corrupt", TestName = "UserPassword_RejectCorruptRsa")]
    public void InvalidTokensNeverInvokeTheCredentialValidator(string mutation)
    {
        using var key = _fixture.ServerCertificate.GetRSAPrivateKey()!;
        var policy = UaRsaSecurityPolicies.Basic256Sha256;
        var nonce = RandomNumberGenerator.GetBytes(policy.NonceLength);
        var token = IndependentToken(key, nonce, "password"u8);
        var plain = new byte[CipherBlockLength - OaepSha1Overhead];
        if (mutation is "negative" or "overflow")
        {
            BinaryPrimitives.WriteInt32LittleEndian(plain, mutation == "negative" ? -1 : int.MaxValue);
            token.Password = key.Encrypt(plain, RSAEncryptionPadding.OaepSHA1);
        }
        switch (mutation)
        {
            case "algorithm": token.EncryptionAlgorithm = UaSecurityPolicies.Basic256Sha256; break;
            case "username": token.UserName = ""; break;
            case "nonce": nonce[0] ^= 1; break;
            case "truncated": token.Password = token.Password!.AsSpan(1).ToArray(); break;
            case "oversized": token.Password = new byte[CipherBlockLength * 7]; break;
            case "corrupt": token.Password![0] ^= 1; break;
        }
        var calls = 0;
        var exception = Assert.Throws<UaException>(() => UaUserNameToken.Validate(token, policy, key, nonce, (_, _) => { calls++; return true; }));
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
        Assert.That(calls, Is.Zero);
        UaUserNameToken.Validate(IndependentToken(key, nonce, "password"u8), policy, key, nonce, (name, password) =>
        {
            calls++;
            Assert.That(name, Is.EqualTo("operator"));
            Assert.That(password.SequenceEqual("password"u8), Is.True);
            return true;
        });
        Assert.That(calls, Is.EqualTo(1));
    }

    /// <summary>
    /// 五种策略和两种模式均在真实TCP上验证精确UTF-8密码、发现策略、业务读取及关闭后的新会话。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Basic256Sha256, TestName = "UserSession_Basic_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Basic256Sha256, TestName = "UserSession_Basic_Encrypt")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Aes128_Sha256_RsaOaep, TestName = "UserSession_Aes128_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Aes128_Sha256_RsaOaep, TestName = "UserSession_Aes128_Encrypt")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Aes256_Sha256_RsaPss, TestName = "UserSession_Pss_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Aes256_Sha256_RsaPss, TestName = "UserSession_Pss_Encrypt")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Basic128Rsa15, TestName = "UserSession_Rsa15_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Basic128Rsa15, TestName = "UserSession_Rsa15_Encrypt")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Basic256, TestName = "UserSession_Basic256_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Basic256, TestName = "UserSession_Basic256_Encrypt")]
    public async Task UserNameSessionsUseThePublishedPolicy(MessageSecurityMode mode, string uri)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var password = Encoding.UTF8.GetBytes("p\0中文🔑");
        var calls = 0;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock)
        {
            Security = _fixture.ServerOptions(mode, policyUri: uri),
            UserNameValidator = (name, secret) => { Interlocked.Increment(ref calls); return name == "operator" && secret.SequenceEqual(password); }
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
            UserIdentity = new UaUserNameIdentity { UserName = "operator", PasswordUtf8 = password }
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        for (var round = 0; round < 2; round++)
        {
            await client.OpenSessionAsync(timeout.Token);
            Assert.That(client.AuthenticationToken.IsNull, Is.False);
            var read = await client.ReadAsync(new ReadRequest
            {
                NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
            }, timeout.Token);
            Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(read.Results[0].Value!.Value.Value, Is.EqualTo(ulong.MaxValue));
            await client.CloseSessionAsync(new CloseSessionRequest(), timeout.Token);
            Assert.That(client.AuthenticationToken.IsNull, Is.True);
        }
        Assert.That(calls, Is.EqualTo(2));
        Assert.That(password, Is.EqualTo(Encoding.UTF8.GetBytes("p\0中文🔑")));
    }

    /// <summary>
    /// 长密码在传统策略的双保护模式下精确认证，账户拒绝后按高层客户端合同重新连接并完成续期和业务读取。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Basic128Rsa15, TestName = "UserSession_Rsa15_LongPasswordRecovery_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Basic128Rsa15, TestName = "UserSession_Rsa15_LongPasswordRecovery_Encrypt")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Basic256, TestName = "UserSession_Basic256_LongPasswordRecovery_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Basic256, TestName = "UserSession_Basic256_LongPasswordRecovery_Encrypt")]
    public async Task LegacyLongPasswordsRecoverAfterCredentialRejection(MessageSecurityMode mode, string uri)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var password = RandomNumberGenerator.GetBytes(65);
        var calls = 0;
        var allow = false;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock)
        {
            Security = _fixture.ServerOptions(mode, policyUri: uri),
            UserNameValidator = (name, secret) => { Interlocked.Increment(ref calls); return allow && name == "operator" && secret.SequenceEqual(password); }
        };
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), new UaLocalizedText("Value"),
            UaNodeIds.UInt64, new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue))));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        foreach (var length in new[] { 65, UaUserNameToken.MaximumPasswordLength })
        {
            password = RandomNumberGenerator.GetBytes(length);
            allow = false;
            var snapshot = password.AsSpan().ToArray();
            await using (var rejected = new UaClient
            {
                ApplicationUri = SecurityHandshakeFixture.ClientUri,
                TimeProvider = _fixture.Clock,
                Security = _fixture.ClientOptions(mode, uri),
                UserIdentity = new UaUserNameIdentity { UserName = "operator", PasswordUtf8 = password }
            })
            {
                await rejected.ConnectAsync(endpoint, timeout.Token);
                var denied = await Assert.ThrowsAsync<UaException>(async () => await rejected.OpenSessionAsync(timeout.Token));
                Assert.That(denied!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
                Assert.That(rejected.AuthenticationToken.IsNull, Is.True);
                await Assert.ThrowsAsync<InvalidOperationException>(async () => await rejected.OpenSessionAsync(timeout.Token));
            }
            allow = true;
            await using var client = new UaClient
            {
                ApplicationUri = SecurityHandshakeFixture.ClientUri,
                TimeProvider = _fixture.Clock,
                Security = _fixture.ClientOptions(mode, uri),
                UserIdentity = new UaUserNameIdentity { UserName = "operator", PasswordUtf8 = password }
            };
            await client.ConnectAsync(endpoint, timeout.Token);
            await client.OpenSessionAsync(timeout.Token);
            await client.RenewSecureChannelAsync(timeout.Token);
            var read = await client.ReadAsync(new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
            Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(read.Results!.Single().Value!.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue));
            Assert.That(password, Is.EqualTo(snapshot));
            await client.CloseSessionAsync(new CloseSessionRequest(), timeout.Token);
            Assert.That(client.AuthenticationToken.IsNull, Is.True);
        }
        Assert.That(calls, Is.EqualTo(4));
    }

    /// <summary>
    /// 不加密的端点不得接收用户名凭据，拒绝后仍可通过同一连接使用公开发现服务。
    /// </summary>
    [Test]
    public async Task UserNameCredentialsCannotUseAnUntrustedNoneChannel()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = new UaServer();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { UserIdentity = new UaUserNameIdentity { UserName = "operator", PasswordUtf8 = "secret"u8.ToArray() } };
        await client.ConnectAsync(endpoint, timeout.Token);
        var exception = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(timeout.Token));
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        var endpoints = await client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = endpoint }, timeout.Token);
        Assert.That(endpoints.Endpoints![0].UserIdentityTokens, Has.Length.EqualTo(1));
        Assert.That(endpoints.Endpoints[0].UserIdentityTokens![0].TokenType, Is.EqualTo(UserTokenType.Anonymous));
    }

    /// <summary>
    /// 应用签名先于密码验证，失败认证不改变挑战或续命；旧密码令牌不能使用新签名重放，过期后可重建。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Basic256Sha256, TestName = "UserActivation_RejectReplayAndExpire_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Basic256Sha256, TestName = "UserActivation_RejectReplayAndExpire_Encrypt")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Basic128Rsa15, TestName = "UserActivation_Rsa15_RejectReplayAndExpire_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Basic128Rsa15, TestName = "UserActivation_Rsa15_RejectReplayAndExpire_Encrypt")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Basic256, TestName = "UserActivation_Basic256_RejectReplayAndExpire_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Basic256, TestName = "UserActivation_Basic256_RejectReplayAndExpire_Encrypt")]
    public async Task FailedUserAuthenticationPreservesChallengeAndIdleDeadline(MessageSecurityMode mode, string uri)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        var calls = 0;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock)
        {
            Security = _fixture.ServerOptions(mode, policyUri: uri),
            UserNameValidator = (name, password) => { calls++; return name == "operator" && password.SequenceEqual("password"u8); }
        };
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), new UaLocalizedText("Value"),
            UaNodeIds.UInt64, new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue))));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaSecureTestPeer(_fixture, mode, uri);
        await peer.ConnectAsync(endpoint, timeout.Token);
        var created = await CreateRawSessionAsync(peer, mode, timeout.Token, uri);
        using var receiverKey = _fixture.ServerCertificate.GetRSAPrivateKey()!;
        var passwordToken = IndependentToken(receiverKey, created.ServerNonce!, "password"u8, uri);
        var wrongSignature = Sign(created.ServerCertificate!, created.ServerNonce!, uri);
        wrongSignature.Signature![0] ^= 1;
        var badSignature = await peer.RequestAsync(Activation(wrongSignature, passwordToken), timeout.Token);
        Assert.That(badSignature.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
        Assert.That(calls, Is.Zero);
        var badPassword = await peer.RequestAsync(Activation(Sign(created.ServerCertificate!, created.ServerNonce!, uri),
            IndependentToken(receiverKey, created.ServerNonce!, "wrong"u8, uri)), timeout.Token);
        Assert.That(badPassword.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(calls, Is.EqualTo(1));
        var activated = (ActivateSessionResponse)await peer.RequestAsync(Activation(Sign(created.ServerCertificate!, created.ServerNonce!, uri), passwordToken), timeout.Token);
        Assert.That(activated.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(calls, Is.EqualTo(2));
        Assert.That(activated.ServerNonce, Has.Length.EqualTo(UaBasic256Sha256Parameters.SessionNonceLength));
        var replay = await peer.RequestAsync(Activation(Sign(created.ServerCertificate!, activated.ServerNonce!, uri), passwordToken), timeout.Token);
        Assert.That(replay.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
        Assert.That(calls, Is.EqualTo(2));
        var read = await peer.RequestAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(((ReadResponse)read).Results![0].Value!.Value.Value, Is.EqualTo(ulong.MaxValue));
        clock.Advance(TimeSpan.FromMilliseconds(999));
        var denied = await peer.RequestAsync(Activation(Sign(created.ServerCertificate!, activated.ServerNonce!, uri),
            IndependentToken(receiverKey, activated.ServerNonce!, "wrong"u8, uri)), timeout.Token);
        Assert.That(denied.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(calls, Is.EqualTo(3));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var expired = await peer.RequestAsync(Activation(Sign(created.ServerCertificate!, activated.ServerNonce!, uri),
            IndependentToken(receiverKey, activated.ServerNonce!, "password"u8, uri)), timeout.Token);
        Assert.That(expired.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(calls, Is.EqualTo(3));
        var next = await CreateRawSessionAsync(peer, mode, timeout.Token, uri);
        Assert.That(next.AuthenticationToken, Is.Not.EqualTo(created.AuthenticationToken));
        var recovered = await peer.RequestAsync(Activation(Sign(next.ServerCertificate!, next.ServerNonce!, uri),
            IndependentToken(receiverKey, next.ServerNonce!, "password"u8, uri)), timeout.Token);
        Assert.That(recovered.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(calls, Is.EqualTo(4));
    }

    /// <summary>
    /// 原始测试对端创建短期限会话，证书和应用 URI 与已建立安全通道保持一致。
    /// </summary>
    private async Task<CreateSessionResponse> CreateRawSessionAsync(UaSecureTestPeer peer, MessageSecurityMode mode, CancellationToken cancellationToken,
        string uri = UaSecurityPolicies.Basic256Sha256)
    {
        var created = (CreateSessionResponse)await peer.RequestAsync(new CreateSessionRequest
        {
            ClientDescription = new ApplicationDescription { ApplicationUri = SecurityHandshakeFixture.ClientUri },
            ClientCertificate = _fixture.ClientOptions(mode, uri).ApplicationCertificateChain.ToArray(),
            ClientNonce = RandomNumberGenerator.GetBytes(UaBasic256Sha256Parameters.SessionNonceLength),
            RequestedSessionTimeout = 1000
        }, cancellationToken);
        Assert.That(created.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(created.ServerNonce, Has.Length.EqualTo(UaBasic256Sha256Parameters.SessionNonceLength));
        peer.AuthenticationToken = created.AuthenticationToken;
        return created;
    }

    /// <summary>
    /// 用 BCL 对精确线上证书及当前挑战签名，不使用生产签名构造函数。
    /// </summary>
    private SignatureData Sign(byte[] certificate, byte[] nonce, string uri = UaSecurityPolicies.Basic256Sha256)
    {
        using var key = _fixture.ClientCertificate.GetRSAPrivateKey()!;
        var sha1 = uri is UaSecurityPolicies.Basic128Rsa15 or UaSecurityPolicies.Basic256;
        return new SignatureData
        {
            Algorithm = sha1 ? UaBasic128Rsa15Parameters.AsymmetricSignatureUri : UaBasic256Sha256Parameters.AsymmetricSignatureUri,
            Signature = key.SignData(certificate.Concat(nonce).ToArray(), sha1 ? HashAlgorithmName.SHA1 : HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
        };
    }

    /// <summary>
    /// 每次激活独占扩展正文，重放测试只复用密码令牌的旧挑战，不复用服务句柄。
    /// </summary>
    private static ActivateSessionRequest Activation(SignatureData signature, UserNameIdentityToken token)
    {
        return new ActivateSessionRequest { ClientSignature = signature, UserIdentityToken = UaMessageEncoding.EncodeExtension(token) };
    }

    /// <summary>
    /// 独立BCL编码一个完整RSA块，不调用产品密码令牌构造函数来产生服务端测试输入。
    /// </summary>
    private static UserNameIdentityToken IndependentToken(RSA key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> password,
        string uri = UaSecurityPolicies.Basic256Sha256)
    {
        var rsa15 = uri == UaSecurityPolicies.Basic128Rsa15;
        var bytes = new byte[CipherBlockLength - (rsa15 ? Pkcs1Overhead : OaepSha1Overhead)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, password.Length + nonce.Length);
        password.CopyTo(bytes.AsSpan(sizeof(int)));
        nonce.CopyTo(bytes.AsSpan(sizeof(int) + password.Length));
        try
        {
            return new UserNameIdentityToken
            {
                PolicyId = "username",
                UserName = "operator",
                EncryptionAlgorithm = rsa15 ? "http://www.w3.org/2001/04/xmlenc#rsa-1_5" : "http://www.w3.org/2001/04/xmlenc#rsa-oaep",
                Password = key.Encrypt(bytes, rsa15 ? RSAEncryptionPadding.Pkcs1 : RSAEncryptionPadding.OaepSHA1)
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
