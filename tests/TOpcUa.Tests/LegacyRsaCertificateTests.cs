using System;
using System.Collections.Generic;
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
/// 使用真实签发的不同位数叶证书，验证显式传统策略的合法边界及默认策略隔离。
/// </summary>
public sealed class LegacyRsaCertificateTests
{
    /// <summary>
    /// 位数分别位于传统策略下界、范围内部、上界以及上界之外，不用默认现代策略推导预期。
    /// </summary>
    private const int MinimumKeyBits = 1024, InteriorKeyBits = 1536, MaximumKeyBits = 2048, OversizedKeyBits = 3072;

    /// <summary>
    /// 夹具签发者及其完整撤销列表由测试类独占，验证时钟固定在证书有效期内。
    /// </summary>
    private CertificateFixture _fixture = null!;

    /// <summary>
    /// 每种真实密钥只生成一次，状态机、通道和私钥借用句柄仍逐用例独立。
    /// </summary>
    private readonly Dictionary<int, X509Certificate2> _certificates = new();

    /// <summary>
    /// 独立BCL签发者生成各位数叶，证书签名使用SHA256，不把通道SHA1与证书签名混为一谈。
    /// </summary>
    [OneTimeSetUp]
    public void CreateCertificates()
    {
        _fixture = new CertificateFixture();
        foreach (var bits in new[] { MinimumKeyBits, InteriorKeyBits, MaximumKeyBits, OversizedKeyBits })
            _certificates.Add(bits, _fixture.CreateApplication(keySize: bits));
    }

    /// <summary>
    /// 最后一个通道排空后释放测试叶及签发者，不修改系统信任存储。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseCertificates()
    {
        foreach (var certificate in _certificates.Values)
            certificate.Dispose();
        _fixture.Dispose();
    }

    /// <summary>
    /// 本地身份按所选策略核对上下界；调用方证书在成功释放或拒绝后仍保有原私钥。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic128Rsa15, MinimumKeyBits, true, TestName = "LegacyCertificate_Rsa15_LocalMinimum")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, InteriorKeyBits, true, TestName = "LegacyCertificate_Rsa15_LocalInterior")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, MaximumKeyBits, true, TestName = "LegacyCertificate_Rsa15_LocalMaximum")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, OversizedKeyBits, false, TestName = "LegacyCertificate_Rsa15_LocalAboveMaximum")]
    [TestCase(UaSecurityPolicies.Basic256, MinimumKeyBits, true, TestName = "LegacyCertificate_Basic256_LocalMinimum")]
    [TestCase(UaSecurityPolicies.Basic256, InteriorKeyBits, true, TestName = "LegacyCertificate_Basic256_LocalInterior")]
    [TestCase(UaSecurityPolicies.Basic256, MaximumKeyBits, true, TestName = "LegacyCertificate_Basic256_LocalMaximum")]
    [TestCase(UaSecurityPolicies.Basic256, OversizedKeyBits, false, TestName = "LegacyCertificate_Basic256_LocalAboveMaximum")]
    public void ApplicationIdentityHonorsTheSelectedRsaKeyRange(string uri, int bits, bool accepted)
    {
        var certificate = _certificates[bits];
        var chain = CertificateFixture.EncodeChain(certificate, _fixture.Issuer);
        if (accepted)
        {
            using var identity = CreateIdentity(certificate, chain, uri);
            Assert.That(identity.Certificate.RawData, Is.EqualTo(certificate.RawData));
            Assert.That(identity.Certificate.HasPrivateKey, Is.True);
            Assert.That(identity.Policy.Uri, Is.EqualTo(uri));
        }
        else
        {
            var rejected = Assert.Throws<UaException>(() => { using var identity = CreateIdentity(certificate, chain, uri); });
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateUseNotAllowed));
        }
        using var key = certificate.GetRSAPrivateKey();
        Assert.That(key!.KeySize, Is.EqualTo(bits));
    }

    /// <summary>
    /// 合法与拒绝分支都通过同一生产身份入口，核对默认验证和显式策略之间的约束交接。
    /// </summary>
    private static UaApplicationIdentity CreateIdentity(X509Certificate2 certificate, byte[] chain, string uri)
    {
        return new UaApplicationIdentity(MessageSecurityMode.SignAndEncrypt, certificate, chain,
            CertificateFixture.ApplicationUri, CertificateFixture.HostName, new CertificateClock(CertificateFixture.Now), UaRsaSecurityPolicy.Resolve(uri));
    }

    /// <summary>
    /// 用户证明由BCL单独签名，合法1024位用户到达账户验证；超限用户不能借信任绕过策略。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic128Rsa15, MinimumKeyBits, true, TestName = "LegacyCertificate_Rsa15_UserMinimum")]
    [TestCase(UaSecurityPolicies.Basic256, MinimumKeyBits, true, TestName = "LegacyCertificate_Basic256_UserMinimum")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, OversizedKeyBits, false, TestName = "LegacyCertificate_Rsa15_UserAboveMaximum")]
    [TestCase(UaSecurityPolicies.Basic256, OversizedKeyBits, false, TestName = "LegacyCertificate_Basic256_UserAboveMaximum")]
    public void UserCertificateValidationUsesTheTokenPolicy(string uri, int bits, bool accepted)
    {
        var policy = UaRsaSecurityPolicy.Resolve(uri);
        var certificate = _certificates[bits];
        var server = _fixture.Application.RawData;
        var nonce = RandomNumberGenerator.GetBytes(UaBasic256Sha256Parameters.SessionNonceLength);
        using var key = certificate.GetRSAPrivateKey();
        var signature = new SignatureData
        {
            Algorithm = policy.SignatureUri,
            Signature = key!.SignData(server.Concat(nonce).ToArray(), HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1)
        };
        var calls = 0;
        var authentication = new UaUserCertificateAuthentication
        {
            CertificateValidator = new UaCertificateValidator(_fixture.Options()),
            Validator = presented => { calls++; return presented.RawDataMemory.Span.SequenceEqual(certificate.RawDataMemory.Span); }
        };
        var token = new X509IdentityToken { CertificateData = certificate.RawData };
        if (accepted)
            Assert.That(UaUserCertificateToken.Validate(token, signature, policy, server, nonce, authentication), Is.EqualTo(certificate.NotAfter.ToUniversalTime()));
        else
        {
            var rejected = Assert.Throws<UaException>(() => UaUserCertificateToken.Validate(token, signature, policy, server, nonce, authentication));
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
        }
        Assert.That(calls, Is.EqualTo(accepted ? 1 : 0));
    }

    /// <summary>
    /// 默认现代验证器继续拒绝1024位，显式传统身份创建不能改变另一调用或实例的安全策略。
    /// </summary>
    [Test]
    public void ExplicitLegacyIdentityDoesNotRelaxDefaultCertificateValidation()
    {
        var validator = new UaCertificateValidator(_fixture.Options());
        var rejected = Assert.Throws<UaException>(() => validator.Validate(_certificates[MinimumKeyBits], CertificateFixture.ApplicationUri));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateUseNotAllowed));
        Assert.DoesNotThrow(() => validator.Validate(_certificates[MinimumKeyBits], CertificateFixture.ApplicationUri,
            securityPolicyUri: UaSecurityPolicies.Basic128Rsa15));
        rejected = Assert.Throws<UaException>(() => validator.Validate(_certificates[MinimumKeyBits], CertificateFixture.ApplicationUri));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateUseNotAllowed));
        Assert.DoesNotThrow(() => validator.Validate(_certificates[MaximumKeyBits], CertificateFixture.ApplicationUri));
    }

    /// <summary>
    /// 同一不可变信任实例并行验证不同策略，传统的最小位数与现代的较大位数不能互相污染。
    /// </summary>
    [Test]
    public void SharedTrustSnapshotKeepsConcurrentPolicyRangesIndependent()
    {
        var validator = new UaCertificateValidator(_fixture.Options());
        Parallel.For(0, 16, _ =>
        {
            validator.ValidateChain(CertificateFixture.EncodeChain(_certificates[MinimumKeyBits], _fixture.Issuer),
                CertificateFixture.ApplicationUri, securityPolicyUri: UaSecurityPolicies.Basic256);
            validator.Validate(_certificates[OversizedKeyBits], CertificateFixture.ApplicationUri);
            var rejected = Assert.Throws<UaException>(() => validator.Validate(_certificates[OversizedKeyBits], CertificateFixture.ApplicationUri,
                securityPolicyUri: UaSecurityPolicies.Basic256));
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateUseNotAllowed));
            rejected = Assert.Throws<UaException>(() => validator.ValidateUserCertificate(_certificates[MinimumKeyBits]));
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateUseNotAllowed));
        });
    }

    /// <summary>
    /// 无策略和未知策略不能借证书验证回退为默认策略，也不能改变后继合法调用。
    /// </summary>
    [TestCase(UaSecurityPolicies.None, TestName = "LegacyCertificate_RejectNonePolicy")]
    [TestCase("urn:unsupported:certificate-policy", TestName = "LegacyCertificate_RejectUnknownPolicy")]
    public void CertificateValidationRejectsUnimplementedPoliciesBeforeTrust(string uri)
    {
        var validator = new UaCertificateValidator(_fixture.Options());
        var rejected = Assert.Throws<UaException>(() => validator.Validate(_certificates[MaximumKeyBits], CertificateFixture.ApplicationUri,
            securityPolicyUri: uri));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        Assert.DoesNotThrow(() => validator.Validate(_certificates[MaximumKeyBits], CertificateFixture.ApplicationUri));
    }

    /// <summary>
    /// 真实TCP两角色均使用1024位叶，应用认证和独立用户证明通过后读取业务值并完成会话关闭。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic128Rsa15, MessageSecurityMode.Sign, false, TestName = "LegacyCertificate_Rsa15_TcpSignAnonymous")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, MessageSecurityMode.SignAndEncrypt, false, TestName = "LegacyCertificate_Rsa15_TcpEncryptAnonymous")]
    [TestCase(UaSecurityPolicies.Basic256, MessageSecurityMode.Sign, false, TestName = "LegacyCertificate_Basic256_TcpSignAnonymous")]
    [TestCase(UaSecurityPolicies.Basic256, MessageSecurityMode.SignAndEncrypt, false, TestName = "LegacyCertificate_Basic256_TcpEncryptAnonymous")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, MessageSecurityMode.Sign, true, TestName = "LegacyCertificate_Rsa15_TcpSignCertificate")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, MessageSecurityMode.SignAndEncrypt, true, TestName = "LegacyCertificate_Rsa15_TcpEncryptCertificate")]
    [TestCase(UaSecurityPolicies.Basic256, MessageSecurityMode.Sign, true, TestName = "LegacyCertificate_Basic256_TcpSignCertificate")]
    [TestCase(UaSecurityPolicies.Basic256, MessageSecurityMode.SignAndEncrypt, true, TestName = "LegacyCertificate_Basic256_TcpEncryptCertificate")]
    public async Task MinimumSizeApplicationsAndUsersCompleteRealTcpSessions(string uri, MessageSecurityMode mode, bool userCertificate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        var certificate = _certificates[MinimumKeyBits];
        var chain = CertificateFixture.EncodeChain(certificate, _fixture.Issuer);
        var validator = new UaCertificateValidator(_fixture.Options());
        var clock = new CertificateClock(CertificateFixture.Now);
        var nodeId = new UaNodeId("LegacyCertificateValue", 1);
        await using var server = new UaServer(CertificateFixture.ApplicationUri, clock)
        {
            Security = new UaServerSecurityOptions
            {
                ApplicationCertificate = certificate,
                ApplicationCertificateChain = chain,
                CertificateValidator = validator,
                SecurityMode = mode,
                SecurityPolicyUri = uri
            },
            UserCertificateAuthentication = userCertificate ? new UaUserCertificateAuthentication { CertificateValidator = validator, Validator = _ => true } : null
        };
        server.AddressSpace.AddNode(new UaNode(nodeId, NodeClass.Variable, new UaQualifiedName(1, "LegacyCertificateValue"),
            new UaLocalizedText("LegacyCertificateValue"), UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(73))));
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient
        {
            ApplicationUri = CertificateFixture.ApplicationUri,
            TimeProvider = clock,
            Security = new UaClientSecurityOptions
            {
                ApplicationCertificate = certificate,
                ApplicationCertificateChain = chain,
                CertificateValidator = validator,
                ServerCertificate = chain,
                ServerApplicationUri = CertificateFixture.ApplicationUri,
                SecurityMode = mode,
                SecurityPolicyUri = uri
            },
            CertificateIdentity = userCertificate ? new UaUserCertificateIdentity { Certificate = certificate } : null
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var response = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = nodeId, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(response.Results, Has.Length.EqualTo(1));
        Assert.That(response.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results[0].Value?.GetInt32(), Is.EqualTo(73));
        await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, timeout.Token);
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
    }
}
