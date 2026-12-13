using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 真实TCP验证ECC策略的应用认证、分块、续期和三身份；平台拒绝必须发生在监听及联网之前。
/// </summary>
public sealed class EccSecureChannelTests
{
    /// <summary>
    /// 真实独立签发者及离线撤销来源由整组用例拥有，客户端和服务端各自使用不同叶密钥。
    /// </summary>
    private CertificateFixture _fixture = null!;

    /// <summary>
    /// 创建唯一CA，叶和通道逐例独立，避免安全状态在参数行之间泄漏。
    /// </summary>
    [OneTimeSetUp]
    public void CreateIssuer() => _fixture = new CertificateFixture();

    /// <summary>
    /// 全部通道排空后释放签发者，不修改系统证书信任。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseIssuer() => _fixture.Dispose();

    /// <summary>
    /// 八种增强策略逐一核对两模式和三身份，完整参数名保留在结构化测试报告中。
    /// </summary>
    public static IEnumerable<TestCaseData> AeadSessions()
    {
        foreach (var uri in new[] { UaSecurityPolicies.ECC_nistP256_AesGcm, UaSecurityPolicies.ECC_nistP384_AesGcm,
            UaSecurityPolicies.ECC_brainpoolP256r1_AesGcm, UaSecurityPolicies.ECC_brainpoolP384r1_AesGcm,
            UaSecurityPolicies.ECC_nistP256_ChaChaPoly, UaSecurityPolicies.ECC_nistP384_ChaChaPoly,
            UaSecurityPolicies.ECC_brainpoolP256r1_ChaChaPoly, UaSecurityPolicies.ECC_brainpoolP384r1_ChaChaPoly })
            foreach (var mode in new[] { MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt })
                foreach (var identity in new[] { "Anonymous", "Certificate", "UserName" })
                    yield return new TestCaseData(uri, mode, identity == "Certificate", identity == "UserName")
                        .SetName("EccAeadTcp_" + uri[(uri.IndexOf('#') + 1)..] + "_" + mode + "_" + identity
                            + (uri.EndsWith("_ChaChaPoly", StringComparison.Ordinal) && !ChaCha20Poly1305.IsSupported ? "_PlatformRejection" : string.Empty));
    }

    /// <summary>
    /// 合法会话完成大字节串读写、并行读取、Token续期及关闭重建，证书账户回调只能在完整证明后执行。
    /// </summary>
    [TestCase(UaSecurityPolicies.ECC_nistP256, MessageSecurityMode.Sign, false, TestName = "EccTcp_Nist256_SignAnonymous")]
    [TestCase(UaSecurityPolicies.ECC_nistP256, MessageSecurityMode.SignAndEncrypt, false, TestName = "EccTcp_Nist256_EncryptAnonymous")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, MessageSecurityMode.Sign, false, TestName = "EccTcp_Nist384_SignAnonymous")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, MessageSecurityMode.SignAndEncrypt, false, TestName = "EccTcp_Nist384_EncryptAnonymous")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, MessageSecurityMode.Sign, false, TestName = "EccTcp_Brainpool256_SignAnonymous")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, MessageSecurityMode.SignAndEncrypt, false, TestName = "EccTcp_Brainpool256_EncryptAnonymous")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, MessageSecurityMode.Sign, false, TestName = "EccTcp_Brainpool384_SignAnonymous")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, MessageSecurityMode.SignAndEncrypt, false, TestName = "EccTcp_Brainpool384_EncryptAnonymous")]
    [TestCase(UaSecurityPolicies.ECC_nistP256, MessageSecurityMode.Sign, true, TestName = "EccTcp_Nist256_SignCertificate")]
    [TestCase(UaSecurityPolicies.ECC_nistP256, MessageSecurityMode.SignAndEncrypt, true, TestName = "EccTcp_Nist256_EncryptCertificate")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, MessageSecurityMode.Sign, true, TestName = "EccTcp_Nist384_SignCertificate")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, MessageSecurityMode.SignAndEncrypt, true, TestName = "EccTcp_Nist384_EncryptCertificate")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, MessageSecurityMode.Sign, true, TestName = "EccTcp_Brainpool256_SignCertificate")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, MessageSecurityMode.SignAndEncrypt, true, TestName = "EccTcp_Brainpool256_EncryptCertificate")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, MessageSecurityMode.Sign, true, TestName = "EccTcp_Brainpool384_SignCertificate")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, MessageSecurityMode.SignAndEncrypt, true, TestName = "EccTcp_Brainpool384_EncryptCertificate")]
    [TestCase(UaSecurityPolicies.ECC_nistP256, MessageSecurityMode.Sign, false, true, TestName = "EccTcp_Nist256_SignUserName")]
    [TestCase(UaSecurityPolicies.ECC_nistP256, MessageSecurityMode.SignAndEncrypt, false, true, TestName = "EccTcp_Nist256_EncryptUserName")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, MessageSecurityMode.Sign, false, true, TestName = "EccTcp_Nist384_SignUserName")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, MessageSecurityMode.SignAndEncrypt, false, true, TestName = "EccTcp_Nist384_EncryptUserName")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, MessageSecurityMode.Sign, false, true, TestName = "EccTcp_Brainpool256_SignUserName")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, MessageSecurityMode.SignAndEncrypt, false, true, TestName = "EccTcp_Brainpool256_EncryptUserName")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, MessageSecurityMode.Sign, false, true, TestName = "EccTcp_Brainpool384_SignUserName")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, MessageSecurityMode.SignAndEncrypt, false, true, TestName = "EccTcp_Brainpool384_EncryptUserName")]
    [TestCaseSource(nameof(AeadSessions))]
    public async Task ApplicationsAndUsersCompleteChunkedTcpAndRenewal(string uri, MessageSecurityMode mode, bool userCertificate, bool userName = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var policy = UaEccSecurityPolicies.Get(uri)!;
        using var clientCertificate = _fixture.CreateEllipticApplication(policy.Curve, SecurityHandshakeFixture.ClientUri);
        using var serverCertificate = _fixture.CreateEllipticApplication(policy.Curve, SecurityHandshakeFixture.ServerUri);
        using var user = _fixture.CreateEllipticApplication(policy.Curve, uri: null, server: false);
        var clientChain = CertificateFixture.EncodeChain(clientCertificate, _fixture.Issuer);
        var serverChain = CertificateFixture.EncodeChain(serverCertificate, _fixture.Issuer);
        var clock = new CertificateClock(CertificateFixture.Now);
        var validator = new UaCertificateValidator(_fixture.Options());
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        var userCalls = 0;
        var password = "ECC会话密码-中文-123"u8.ToArray();
        var nodeId = new UaNodeId("EccChunkedValue", 1);
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock)
        {
            Security = new UaServerSecurityOptions
            {
                ApplicationCertificate = serverCertificate,
                ApplicationCertificateChain = serverChain,
                CertificateValidator = validator,
                SecurityMode = mode,
                SecurityPolicyUri = uri
            },
            UserNameValidator = userName ? (name, secret) => { Interlocked.Increment(ref userCalls); return name == "ecc-user" && secret.SequenceEqual(password); } : null,
            UserCertificateAuthentication = userCertificate ? new UaUserCertificateAuthentication
            {
                CertificateValidator = validator,
                Validator = presented => { Interlocked.Increment(ref userCalls); return presented.RawDataMemory.Span.SequenceEqual(user.RawDataMemory.Span); }
            } : null
        };
        var initial = RandomNumberGenerator.GetBytes(150001);
        server.AddressSpace.AddNode(new UaNode(nodeId, NodeClass.Variable, new UaQualifiedName(1, "EccChunkedValue"),
            new UaLocalizedText("EccChunkedValue"), UaNodeIds.ByteString, new UaDataValue(new UaVariant(UaBuiltInType.ByteString, initial)), true));
        if (!policy.IsSupported)
        {
            Assert.That(policy.UsesChaCha && !ChaCha20Poly1305.IsSupported, Is.True);
            var rejected = await Assert.ThrowsAsync<UaException>(async () => await server.StartAsync(endpoint, timeout.Token));
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
            Assert.That(server.Endpoint, Is.Null);
            var listener = new TcpListener(IPAddress.Loopback, new Uri(endpoint).Port);
            try
            {
                listener.Start();
                await using var unavailable = new UaClient
                {
                    ApplicationUri = SecurityHandshakeFixture.ClientUri,
                    TimeProvider = clock,
                    Security = new UaClientSecurityOptions
                    {
                        ApplicationCertificate = clientCertificate,
                        ApplicationCertificateChain = clientChain,
                        CertificateValidator = validator,
                        ServerCertificate = serverChain,
                        ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
                        SecurityMode = mode,
                        SecurityPolicyUri = uri
                    }
                };
                var clientRejected = await Assert.ThrowsAsync<UaException>(async () => await unavailable.ConnectAsync(endpoint, timeout.Token));
                Assert.That(clientRejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
                Assert.That(listener.Pending(), Is.False);
            }
            finally
            {
                listener.Stop();
            }
            return;
        }
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = clock,
            Security = new UaClientSecurityOptions
            {
                ApplicationCertificate = clientCertificate,
                ApplicationCertificateChain = clientChain,
                CertificateValidator = validator,
                ServerCertificate = serverChain,
                ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
                SecurityMode = mode,
                SecurityPolicyUri = uri
            },
            CertificateIdentity = userCertificate ? new UaUserCertificateIdentity { Certificate = user } : null,
            UserIdentity = userName ? new UaUserNameIdentity { UserName = "ecc-user", PasswordUtf8 = password } : null
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        await AssertReadAsync(client, nodeId, initial, timeout.Token);
        var updated = RandomNumberGenerator.GetBytes(190007);
        var write = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = nodeId,
            AttributeId = UaAttributeIds.Value, Value = new UaDataValue(new UaVariant(UaBuiltInType.ByteString, updated)) } }
        }, timeout.Token);
        Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        await client.RenewSecureChannelAsync(timeout.Token);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => AssertReadAsync(client, nodeId, updated, timeout.Token)));
        await client.RenewSecureChannelAsync(timeout.Token);
        await AssertReadAsync(client, nodeId, updated, timeout.Token);
        await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, timeout.Token);
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        await client.OpenSessionAsync(timeout.Token);
        await AssertReadAsync(client, nodeId, updated, timeout.Token);
        Assert.That(userCalls, Is.EqualTo(userCertificate || userName ? 2 : 0));
        await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, timeout.Token);
    }

    /// <summary>
    /// 精确核对唯一节点、品质及全部字节，不能只用通道在线或响应非空证明分块业务正确。
    /// </summary>
    private static async Task AssertReadAsync(UaClient client, UaNodeId nodeId, byte[] expected, CancellationToken cancellationToken)
    {
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = nodeId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        Assert.That(read.Results, Has.Length.EqualTo(1));
        Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results[0].Value?.Value, Is.EqualTo(expected));
    }

    /// <summary>
    /// 畸形Create扩展不能占用会话槽位，错误Activate扩展不能激活会话；同一通道随后可合法认证并读取。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task MalformedSessionParametersDoNotCommitSessionAndValidRequestsRecover(MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var policy = UaEccSecurityPolicies.ECC_nistP256;
        using var clientCertificate = _fixture.CreateEllipticApplication(policy.Curve, SecurityHandshakeFixture.ClientUri);
        using var serverCertificate = _fixture.CreateEllipticApplication(policy.Curve, SecurityHandshakeFixture.ServerUri);
        var validator = new UaCertificateValidator(_fixture.Options());
        var clock = new CertificateClock(CertificateFixture.Now);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        var nodeId = new UaNodeId("EccRecovery", 1);
        var expected = "recovered-ecc-session"u8.ToArray();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock)
        {
            Security = new UaServerSecurityOptions
            {
                ApplicationCertificate = serverCertificate,
                CertificateValidator = validator,
                SecurityMode = mode,
                SecurityPolicyUri = policy.Uri
            }
        };
        server.AddressSpace.AddNode(new UaNode(nodeId, NodeClass.Variable, new UaQualifiedName(1, "EccRecovery"),
            new UaLocalizedText("EccRecovery"), UaNodeIds.ByteString, new UaDataValue(new UaVariant(UaBuiltInType.ByteString, expected))));
        await server.StartAsync(endpoint, timeout.Token);
        using var client = new UaSecureTestPeer(policy.CreateProtection(mode, clientCertificate, serverCertificate,
            CertificateFixture.EncodeChain(clientCertificate, _fixture.Issuer), serverCertificate.RawDataMemory), mode, clock);
        await client.ConnectAsync(endpoint, timeout.Token);
        var malformed = new UaExtensionObject(new UaNodeId(new AdditionalParametersType().BinaryEncodingId),
            (byte)UaExtensionObjectEncodings.Binary, new byte[] { 1 });
        var create = new CreateSessionRequest
        {
            RequestHeader = new RequestHeader { AdditionalHeader = malformed },
            ClientDescription = new ApplicationDescription { ApplicationUri = SecurityHandshakeFixture.ClientUri, ApplicationType = ApplicationType.Client },
            ClientCertificate = clientCertificate.RawData,
            ClientNonce = RandomNumberGenerator.GetBytes(policy.SessionNonceLength),
            EndpointUrl = endpoint,
            RequestedSessionTimeout = 60000
        };
        var failedCreate = await client.RequestAsync(create, timeout.Token);
        Assert.That(failedCreate.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadDecodingError));
        create.RequestHeader.AdditionalHeader = UaEphemeralSessionKey.Request(policy.Uri);
        var created = (CreateSessionResponse)await client.RequestAsync(create, timeout.Token);
        client.AuthenticationToken = created.AuthenticationToken;
        Assert.That(created.AuthenticationToken.IsNull, Is.False);
        Assert.That(UaEphemeralSessionKey.ReadResponse(created.ResponseHeader.AdditionalHeader, policy, serverCertificate), Has.Length.EqualTo(policy.NonceLength));
        var activate = new ActivateSessionRequest
        {
            RequestHeader = new RequestHeader { AuthenticationToken = created.AuthenticationToken, AdditionalHeader = malformed },
            ClientSignature = policy.SignApplication(clientCertificate, created.ServerCertificate, created.ServerNonce),
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" })
        };
        var failedActivate = await client.RequestAsync(activate, timeout.Token);
        Assert.That(failedActivate.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadDecodingError));
        var read = new ReadRequest
        {
            RequestHeader = new RequestHeader { AuthenticationToken = created.AuthenticationToken },
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = nodeId, AttributeId = UaAttributeIds.Value } }
        };
        var inactive = await client.RequestAsync(read, timeout.Token);
        Assert.That(inactive.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionNotActivated));
        activate.RequestHeader.AdditionalHeader = default;
        var activated = (ActivateSessionResponse)await client.RequestAsync(activate, timeout.Token);
        Assert.That(activated.ServerNonce, Is.Not.EqualTo(created.ServerNonce));
        var recovered = (ReadResponse)await client.RequestAsync(read, timeout.Token);
        Assert.That(recovered.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(recovered.Results[0].Value?.Value, Is.EqualTo(expected));
        await client.RequestAsync(new CloseSessionRequest
        {
            RequestHeader = new RequestHeader { AuthenticationToken = created.AuthenticationToken },
            DeleteSubscriptions = true
        }, timeout.Token);
    }

    /// <summary>
    /// 默认RSA验证不因一次ECC验证而放宽；跨族、弱曲线和缺少签名用途均由实际叶验证入口拒绝。
    /// </summary>
    [TestCase(UaSecurityPolicies.ECC_nistP256, TestName = "EccCertificate_Nist256_PolicyIsolation")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, TestName = "EccCertificate_Nist384_PolicyIsolation")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, TestName = "EccCertificate_Brainpool256_PolicyIsolation")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, TestName = "EccCertificate_Brainpool384_PolicyIsolation")]
    public void CertificateTrustDoesNotOverrideKeyFamilyAndUsage(string uri)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        var validator = new UaCertificateValidator(_fixture.Options());
        using var valid = _fixture.CreateEllipticApplication(policy.Curve);
        Assert.DoesNotThrow(() => validator.Validate(valid, CertificateFixture.ApplicationUri, securityPolicyUri: uri));
        Assert.That(Assert.Throws<UaException>(() => validator.Validate(valid, CertificateFixture.ApplicationUri))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadCertificateUseNotAllowed));
        using var wrongUsage = _fixture.CreateEllipticApplication(policy.Curve, usage: X509KeyUsageFlags.None);
        Assert.That(Assert.Throws<UaException>(() => validator.Validate(wrongUsage, CertificateFixture.ApplicationUri, securityPolicyUri: uri))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadCertificateUseNotAllowed));
        using var wrongFamily = _fixture.CreateEllipticApplication(uri.Contains("brainpool", StringComparison.Ordinal)
            ? ECCurve.NamedCurves.nistP384 : ECCurve.NamedCurves.brainpoolP384r1);
        Assert.That(Assert.Throws<UaException>(() => validator.Validate(wrongFamily, CertificateFixture.ApplicationUri, securityPolicyUri: uri))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadCertificateUseNotAllowed));
        Assert.DoesNotThrow(() => validator.Validate(valid, CertificateFixture.ApplicationUri, securityPolicyUri: uri));
        Assert.DoesNotThrow(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri));
    }
}
