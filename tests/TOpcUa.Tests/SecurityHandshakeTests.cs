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

/// <summary>
/// 通过实际 Foundation 连接验证双向安全握手、会话签名、续期及失败后的业务边界。
/// </summary>
public sealed class SecurityHandshakeTests
{
    /// <summary>
    /// 独立测试业务节点，使用字符串身份避免混入标准数值编号。
    /// </summary>
    private static readonly UaNodeId ValueId = new("SecureValue", 1);

    /// <summary>
    /// 同一测试类共享只读证书和信任快照，不共享任何运行中连接。
    /// </summary>
    private SecurityHandshakeFixture _fixture = null!;

    /// <summary>
    /// 在执行前签发真实 CA 和双应用身份。
    /// </summary>
    [OneTimeSetUp]
    public void CreateCertificates()
    {
        _fixture = new SecurityHandshakeFixture();
    }

    /// <summary>
    /// 每个连接已由测试释放，最后回收当前测试类独占的原始证书。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseCertificates()
    {
        _fixture.Dispose();
    }

    /// <summary>
    /// 双模式真实服务覆盖完整链、会话双签名、大块分段、显式续期与并发结果关联。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Basic256Sha256, TestName = "SecureTcp_SignSessionRenewalAndChunks")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Basic256Sha256, TestName = "SecureTcp_EncryptSessionRenewalAndChunks")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Aes128_Sha256_RsaOaep, TestName = "SecureTcp_Aes128SignSessionRenewalAndChunks")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Aes128_Sha256_RsaOaep, TestName = "SecureTcp_Aes128EncryptSessionRenewalAndChunks")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Aes256_Sha256_RsaPss, TestName = "SecureTcp_PssSignSessionRenewalAndChunks")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Aes256_Sha256_RsaPss, TestName = "SecureTcp_PssEncryptSessionRenewalAndChunks")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Basic128Rsa15, TestName = "SecureTcp_Rsa15SignSessionRenewalAndChunks")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Basic128Rsa15, TestName = "SecureTcp_Rsa15EncryptSessionRenewalAndChunks")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Basic256, TestName = "SecureTcp_Basic256SignSessionRenewalAndChunks")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Basic256, TestName = "SecureTcp_Basic256EncryptSessionRenewalAndChunks")]
    public async Task SecureSessionRenewalAndChunkedServicesUseAuthenticatedIdentities(MessageSecurityMode mode, string policyUri)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = CreateServer(mode, policyUri: policyUri);
        var payload = Enumerable.Range(0, 150000).Select(index => (byte)index).ToArray();
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "SecureValue"),
            new UaLocalizedText("SecureValue"), UaNodeIds.ByteString, new UaDataValue(new UaVariant(UaBuiltInType.ByteString, payload)), true));
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = CreateClient(mode, policyUri);
        await client.ConnectAsync(endpoint, timeout.Token);
        var endpoints = await client.GetEndpointsAsync(new GetEndpointsRequest(), timeout.Token);
        Assert.That(endpoints.Endpoints, Has.Length.EqualTo(1));
        Assert.That(endpoints.Endpoints![0].SecurityMode, Is.EqualTo(mode));
        Assert.That(endpoints.Endpoints[0].SecurityPolicyUri, Is.EqualTo(policyUri));
        Assert.That(endpoints.Endpoints[0].ServerCertificate, Is.EqualTo(_fixture.ServerOptions(mode).ApplicationCertificateChain.ToArray()));
        await client.OpenSessionAsync(timeout.Token);
        Assert.That(client.AuthenticationToken.IsNull, Is.False);
        await client.RenewSecureChannelAsync(timeout.Token);
        var reads = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ => await client.ReadAsync(ReadValue(), timeout.Token)));
        foreach (var read in reads)
        {
            Assert.That(read.Results, Has.Length.EqualTo(1));
            Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(read.Results[0].Value!.Value.Value, Is.EqualTo(payload));
        }
        Array.Reverse(payload);
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = ValueId, AttributeId = UaAttributeIds.Value,
                Value = new UaDataValue(new UaVariant(UaBuiltInType.ByteString, payload)) } }
        }, timeout.Token);
        Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        await client.RenewSecureChannelAsync(timeout.Token);
        var result = await client.ReadAsync(ReadValue(), timeout.Token);
        Assert.That(result.Results![0].Value!.Value.Value, Is.EqualTo(payload));
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>
    /// 所选策略在真实业务路径上到达续期边界，旧Token过期后仍按所选算法读取完整值。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Aes128_Sha256_RsaOaep, TestName = "Aes128_AutomaticRenewal_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Aes128_Sha256_RsaOaep, TestName = "Aes128_AutomaticRenewal_Encrypt")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Aes256_Sha256_RsaPss, TestName = "Pss_AutomaticRenewal_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Aes256_Sha256_RsaPss, TestName = "Pss_AutomaticRenewal_Encrypt")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Basic128Rsa15, TestName = "Rsa15_AutomaticRenewal_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Basic128Rsa15, TestName = "Rsa15_AutomaticRenewal_Encrypt")]
    [TestCase(MessageSecurityMode.Sign, UaSecurityPolicies.Basic256, TestName = "Basic256_AutomaticRenewal_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.Basic256, TestName = "Basic256_AutomaticRenewal_Encrypt")]
    public async Task ModernPoliciesRenewBeforeTheOriginalTokenExpires(MessageSecurityMode mode, string policyUri)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock) { Security = _fixture.ServerOptions(mode, policyUri: policyUri) };
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "SecureValue"),
            new UaLocalizedText("SecureValue"), UaNodeIds.UInt64, new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue))));
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = clock,
            Security = _fixture.ClientOptions(mode, policyUri)
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var shortened = await client.OpenSecureChannelAsync(new OpenSecureChannelRequest
        {
            SecurityMode = mode,
            RequestType = SecurityTokenRequestType.Renew,
            ClientNonce = RandomNumberGenerator.GetBytes(UaRsaSecurityPolicy.Resolve(policyUri).NonceLength),
            RequestedLifetime = 10000
        }, timeout.Token);
        Assert.That(shortened.SecurityToken.RevisedLifetime, Is.EqualTo(10000));
        clock.Advance(TimeSpan.FromMilliseconds(7500));
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ => await client.ReadAsync(ReadValue(), timeout.Token)));
        foreach (var read in concurrent)
            Assert.That(read.Results!.Single().Value!.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue));
        clock.Advance(TimeSpan.FromMilliseconds(2501));
        var final = await client.ReadAsync(ReadValue(), timeout.Token);
        Assert.That(final.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(final.Results!.Single().Value!.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue));
        var advertised = await client.GetEndpointsAsync(new GetEndpointsRequest(), timeout.Token);
        Assert.That(advertised.Endpoints!.Single().SecurityPolicyUri, Is.EqualTo(policyUri));
        Assert.That(client.AuthenticationToken.IsNull, Is.False);
    }

    /// <summary>
    /// 未生成策略及 None 密码配置在建立网络前被拒绝，不能产生可连接端点或认证状态。
    /// </summary>
    [TestCase("", TestName = "PolicySelection_EmptyRejectedBeforeNetwork")]
    [TestCase(UaSecurityPolicies.None, TestName = "PolicySelection_NoneRejectedBeforeNetwork")]
    [TestCase("http://opcfoundation.org/UA/SecurityPolicy#Unimplemented", TestName = "PolicySelection_UnknownRejectedBeforeNetwork")]
    public async Task UnsupportedPoliciesAreRejectedBeforeConnectingOrListening(string policyUri)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = CreateServer(MessageSecurityMode.Sign, policyUri: policyUri);
        var rejectedServer = await Assert.ThrowsAsync<UaException>(async () => await server.StartAsync(endpoint, timeout.Token));
        Assert.That(rejectedServer!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        Assert.That(server.Endpoint, Is.Null);
        await using var client = CreateClient(MessageSecurityMode.Sign, policyUri);
        var rejectedClient = await Assert.ThrowsAsync<UaException>(async () => await client.ConnectAsync(endpoint, timeout.Token));
        Assert.That(rejectedClient!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        Assert.That(client.Endpoint, Is.Null);
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
    }

    /// <summary>
    /// 对端采用另一有效算法也必须关闭失败通道；监听器随后仍可完成原策略会话，禁止策略降级。
    /// </summary>
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, UaSecurityPolicies.Aes256_Sha256_RsaPss, TestName = "PolicySelection_Aes128ListenerRejectsPss")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, UaSecurityPolicies.Basic256Sha256, TestName = "PolicySelection_PssListenerRejectsBasic")]
    public async Task DifferentValidPoliciesCannotShareAChannelOrDisableTheListener(string serverPolicy, string clientPolicy)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = CreateServer(MessageSecurityMode.SignAndEncrypt, policyUri: serverPolicy);
        await server.StartAsync(endpoint, timeout.Token);
        await using var rejected = CreateClient(MessageSecurityMode.SignAndEncrypt, clientPolicy);
        var failure = await Assert.ThrowsAsync<UaException>(async () => await rejected.ConnectAsync(endpoint, timeout.Token));
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
        Assert.That(rejected.AuthenticationToken.IsNull, Is.True);
        await using var valid = CreateClient(MessageSecurityMode.SignAndEncrypt, serverPolicy);
        await valid.ConnectAsync(endpoint, timeout.Token);
        await valid.OpenSessionAsync(timeout.Token);
        Assert.That(valid.AuthenticationToken.IsNull, Is.False);
        var endpointResult = await valid.GetEndpointsAsync(new GetEndpointsRequest(), timeout.Token);
        Assert.That(endpointResult.Endpoints!.Single().SecurityPolicyUri, Is.EqualTo(serverPolicy));
    }

    /// <summary>
    /// 安全监听器保留标准 None 发现，但不能通过该连接绕过双向应用认证创建会话。
    /// </summary>
    [Test]
    public async Task NoneDiscoveryCannotCreateASessionOnASecureListener()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = CreateServer(MessageSecurityMode.SignAndEncrypt);
        await server.StartAsync(endpoint, timeout.Token);
        await using var discovery = new UaClient();
        await discovery.ConnectAsync(endpoint, timeout.Token);
        var endpoints = await discovery.GetEndpointsAsync(new GetEndpointsRequest(), timeout.Token);
        Assert.That(endpoints.Endpoints!.Single().SecurityMode, Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await discovery.OpenSessionAsync(timeout.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        Assert.That(discovery.AuthenticationToken.IsNull, Is.True);
        var followup = await discovery.FindServersAsync(new FindServersRequest(), timeout.Token);
        Assert.That(followup.Servers!.Single().ApplicationUri, Is.EqualTo(SecurityHandshakeFixture.ServerUri));
    }

    /// <summary>
    /// 错误客户端会话 URI 在提交认证状态前拒绝，正确后继请求仍能创建并激活会话。
    /// </summary>
    [Test]
    public async Task SessionIdentityMismatchDoesNotReserveOrActivateASession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = CreateServer(MessageSecurityMode.Sign);
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = CreateClient(MessageSecurityMode.Sign);
        await client.ConnectAsync(endpoint, timeout.Token);
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await client.CreateSessionAsync(new CreateSessionRequest
        {
            ClientDescription = new ApplicationDescription { ApplicationUri = SecurityHandshakeFixture.ServerUri },
            ClientCertificate = _fixture.ClientOptions(MessageSecurityMode.Sign).ApplicationCertificateChain.ToArray(),
            ClientNonce = RandomNumberGenerator.GetBytes(32),
            RequestedSessionTimeout = 60000
        }, timeout.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateUriInvalid));
        await client.OpenSessionAsync(timeout.Token);
        Assert.That(client.AuthenticationToken.IsNull, Is.False);
        var endpoints = await client.GetEndpointsAsync(new GetEndpointsRequest(), timeout.Token);
        Assert.That(endpoints.Endpoints!.Single().Server.ApplicationUri, Is.EqualTo(SecurityHandshakeFixture.ServerUri));
    }

    /// <summary>
    /// 受信客户端失败不影响监听器，后继合法连接仍完成双向握手和发现。
    /// </summary>
    [Test]
    public async Task UntrustedClientCannotOpenAChannelOrDisableTheListener()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = CreateServer(MessageSecurityMode.Sign, false);
        await server.StartAsync(endpoint, timeout.Token);
        await using var rejectedClient = CreateClient(MessageSecurityMode.Sign);
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await rejectedClient.ConnectAsync(endpoint, timeout.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
        Assert.That(rejectedClient.AuthenticationToken.IsNull, Is.True);
        await using var discovery = new UaClient();
        await discovery.ConnectAsync(endpoint, timeout.Token);
        var response = await discovery.GetEndpointsAsync(new GetEndpointsRequest(), timeout.Token);
        Assert.That(response.Endpoints!.Single().SecurityMode, Is.EqualTo(MessageSecurityMode.Sign));
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>
    /// 普通服务在四分之三期限准确触发续期，并在原 Token 已过期后继续使用有效新代。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task BusinessRequestsRenewTheChannelAtTheActivationBoundary(MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock) { Security = _fixture.ServerOptions(mode) };
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { ApplicationUri = SecurityHandshakeFixture.ClientUri, TimeProvider = clock, Security = _fixture.ClientOptions(mode) };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var shortened = await client.OpenSecureChannelAsync(new OpenSecureChannelRequest
        {
            SecurityMode = mode,
            RequestType = SecurityTokenRequestType.Renew,
            ClientNonce = RandomNumberGenerator.GetBytes(UaBasic256Sha256Parameters.SecureChannelNonceLength),
            RequestedLifetime = 10000
        }, timeout.Token);
        Assert.That(shortened.SecurityToken.RevisedLifetime, Is.EqualTo(10000));
        clock.Advance(TimeSpan.FromMilliseconds(7500));
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ => await client.GetEndpointsAsync(new GetEndpointsRequest(), timeout.Token)));
        Assert.That(concurrent.All(result => result.Endpoints!.Single().SecurityMode == mode), Is.True);
        clock.Advance(TimeSpan.FromMilliseconds(2501));
        var afterExpiry = await client.GetEndpointsAsync(new GetEndpointsRequest(), timeout.Token);
        Assert.That(afterExpiry.Endpoints!.Single().SecurityMode, Is.EqualTo(mode));
        Assert.That(client.AuthenticationToken.IsNull, Is.False);
    }

    /// <summary>
    /// 错算法、错签名、错证书和错 nonce 均不能激活；失败后合法签名可用，已消费签名不能重放。
    /// </summary>
    [TestCase(0, TestName = "SessionActivation_MissingSignature")]
    [TestCase(1, TestName = "SessionActivation_WrongAlgorithm")]
    [TestCase(2, TestName = "SessionActivation_ChangedSignature")]
    [TestCase(3, TestName = "SessionActivation_WrongCertificateBytes")]
    [TestCase(4, TestName = "SessionActivation_WrongNonce")]
    public async Task SessionActivationAuthenticatesExactInputsAndRejectsReplayedSignatures(int corruption)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = CreateServer(MessageSecurityMode.SignAndEncrypt);
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "SecureValue"),
            new UaLocalizedText("SecureValue"), UaNodeIds.UInt64, new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue))));
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaSecureTestPeer(_fixture, MessageSecurityMode.SignAndEncrypt);
        await peer.ConnectAsync(endpoint, timeout.Token);
        var clientNonce = RandomNumberGenerator.GetBytes(32);
        var clientCertificate = _fixture.ClientOptions(MessageSecurityMode.SignAndEncrypt).ApplicationCertificateChain.ToArray();
        var created = (CreateSessionResponse)await peer.RequestAsync(new CreateSessionRequest
        {
            ClientDescription = new ApplicationDescription { ApplicationUri = SecurityHandshakeFixture.ClientUri },
            ClientCertificate = clientCertificate,
            ClientNonce = clientNonce,
            RequestedSessionTimeout = 60000
        }, timeout.Token);
        peer.AuthenticationToken = created.AuthenticationToken;
        Assert.That(created.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        using var serverKey = _fixture.ServerCertificate.GetRSAPublicKey()!;
        Assert.That(created.ServerSignature.Algorithm, Is.EqualTo(UaBasic256Sha256Parameters.AsymmetricSignatureUri));
        Assert.That(serverKey.VerifyData(clientCertificate.Concat(clientNonce).ToArray(), created.ServerSignature.Signature!,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Is.True);
        var valid = SignClientChallenge(created.ServerCertificate!, created.ServerNonce!);
        var invalid = SignClientChallenge(corruption == 3 ? clientCertificate : created.ServerCertificate!,
            corruption == 4 ? clientNonce : created.ServerNonce!);
        if (corruption == 0)
            invalid = new SignatureData();
        else if (corruption == 1)
            invalid.Algorithm = UaSecurityPolicies.None;
        else if (corruption == 2)
            invalid.Signature![0] ^= 1;
        var rejected = await peer.RequestAsync(Activation(invalid), timeout.Token);
        Assert.That(rejected.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
        var inactive = await peer.RequestAsync(ReadValue(), timeout.Token);
        Assert.That(inactive.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionNotActivated));
        var activated = (ActivateSessionResponse)await peer.RequestAsync(Activation(valid), timeout.Token);
        Assert.That(activated.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(activated.ServerNonce, Has.Length.EqualTo(32));
        Assert.That(activated.ServerNonce, Is.Not.EqualTo(created.ServerNonce));
        var replay = await peer.RequestAsync(Activation(valid), timeout.Token);
        Assert.That(replay.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
        var read = (ReadResponse)await peer.RequestAsync(ReadValue(), timeout.Token);
        Assert.That(read.Results![0].Value!.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue));
        var reactivated = (ActivateSessionResponse)await peer.RequestAsync(Activation(SignClientChallenge(created.ServerCertificate!, activated.ServerNonce!)), timeout.Token);
        Assert.That(reactivated.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(reactivated.ServerNonce, Is.Not.EqualTo(activated.ServerNonce));
    }

    /// <summary>
    /// 独立 BCL 原文签署服务器实际交付的证书和挑战，不借用产品签名助手生成预期值。
    /// </summary>
    private SignatureData SignClientChallenge(byte[] certificate, byte[] nonce)
    {
        using var key = _fixture.ClientCertificate.GetRSAPrivateKey()!;
        return new SignatureData
        {
            Algorithm = "http://www.w3.org/2001/04/xmldsig-more#rsa-sha256",
            Signature = key.SignData(certificate.Concat(nonce).ToArray(), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
        };
    }

    /// <summary>
    /// 客户端必须验证真实受保护响应内的服务器签名、证书、nonce 和端点 URI，失败后关闭连接且不激活。
    /// </summary>
    [TestCase(0, UaStatusCodes.BadApplicationSignatureInvalid, TestName = "SessionServer_ChangedSignature")]
    [TestCase(1, UaStatusCodes.BadApplicationSignatureInvalid, TestName = "SessionServer_WrongAlgorithm")]
    [TestCase(2, UaStatusCodes.BadCertificateInvalid, TestName = "SessionServer_ReplacedCertificate")]
    [TestCase(3, UaStatusCodes.BadNonceInvalid, TestName = "SessionServer_ZeroNonce")]
    [TestCase(4, UaStatusCodes.BadNonceInvalid, TestName = "SessionServer_ReusedChannelNonce")]
    [TestCase(5, UaStatusCodes.BadCertificateUriInvalid, TestName = "SessionServer_ReplacedApplicationUri")]
    [TestCase(6, UaStatusCodes.BadSessionIdInvalid, TestName = "SessionServer_MissingAuthenticationToken")]
    [TestCase(7, UaStatusCodes.BadSessionIdInvalid, TestName = "SessionServer_MissingSessionId")]
    [TestCase(8, UaStatusCodes.BadCertificateInvalid, TestName = "SessionServer_ReplacedEndpointCertificate")]
    public async Task ClientRejectsUnauthenticatedSessionResponsesBeforeActivation(int corruption, uint status)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var server = new UaSecureTestServer(_fixture);
        var serving = server.ServeRejectedSessionAsync(corruption, timeout.Token);
        await using var client = CreateClient(MessageSecurityMode.SignAndEncrypt);
        await client.ConnectAsync(server.Endpoint, timeout.Token);
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(timeout.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(status));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        await serving;
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>
    /// 激活响应不能重用创建会话的挑战；已发送激活时仍需清除认证状态并关闭不可信连接。
    /// </summary>
    [Test]
    public async Task ClientRejectsReusedActivationNonceAndClearsAuthentication()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var server = new UaSecureTestServer(_fixture);
        var serving = server.ServeRejectedSessionAsync(9, timeout.Token);
        await using var client = CreateClient(MessageSecurityMode.SignAndEncrypt);
        await client.ConnectAsync(server.Endpoint, timeout.Token);
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(timeout.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadNonceInvalid));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        await serving;
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>
    /// 所有激活尝试使用端点公布的匿名身份，唯一变化限定在应用签名输入。
    /// </summary>
    private static ActivateSessionRequest Activation(SignatureData signature)
    {
        return new ActivateSessionRequest
        {
            ClientSignature = signature,
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" })
        };
    }

    /// <summary>
    /// 为每个测试创建独占监听器和显式安全策略，不共享会话状态。
    /// </summary>
    private UaServer CreateServer(MessageSecurityMode mode, bool trustClients = true, string policyUri = UaSecurityPolicies.Basic256Sha256)
    {
        return new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock) { Security = _fixture.ServerOptions(mode, trustClients, policyUri) };
    }

    /// <summary>
    /// 通过公开安全配置选择客户端身份和预选服务器，不修改内部通道状态。
    /// </summary>
    private UaClient CreateClient(MessageSecurityMode mode, string policyUri = UaSecurityPolicies.Basic256Sha256)
    {
        return new UaClient { ApplicationUri = SecurityHandshakeFixture.ClientUri, TimeProvider = _fixture.Clock, Security = _fixture.ClientOptions(mode, policyUri) };
    }

    /// <summary>
    /// 统一真实业务读请求，验证数据结果而非仅核对握手是否没有抛错。
    /// </summary>
    private static ReadRequest ReadValue()
    {
        return new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
        };
    }
}
