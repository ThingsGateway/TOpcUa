using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 从真实受信对端检查证书用户策略及实际签名，避免用筛选函数或同库验签掩盖线上错误。
/// </summary>
public sealed class UserCertificatePolicyTests
{
    /// <summary>
    /// 应用证书与用户证书分别签发，测试类拥有全部私钥资源。
    /// </summary>
    private SecurityHandshakeFixture _fixture = null!;

    /// <summary>
    /// 用户叶只有签名用途，不借用应用身份的 SAN 和密钥封装能力。
    /// </summary>
    private X509Certificate2 _user = null!;

    /// <summary>
    /// 未实现算法使用独立 URI，不把现有标准算法误作不可用输入。
    /// </summary>
    private const string UnsupportedPolicy = "urn:topcua:verification:unsupported-certificate-policy";

    /// <summary>
    /// 全部连接共享只读身份，端点、挑战和通道状态由每例独占。
    /// </summary>
    [OneTimeSetUp]
    public void CreateCertificates()
    {
        _fixture = new SecurityHandshakeFixture();
        _user = _fixture.Certificates.CreateApplication(uri: null, host: null,
            usage: X509KeyUsageFlags.DigitalSignature, server: false);
    }

    /// <summary>
    /// 连接结束后先回收用户私钥，再回收应用信任链。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseCertificates()
    {
        _user.Dispose();
        _fixture.Dispose();
    }

    /// <summary>
    /// 保持服务端可用策略顺序，继承缺省 URI，用户签名独立于通道算法；不可用时不得发送激活。
    /// </summary>
    [TestCase("unsupportedFirst", MessageSecurityMode.Sign, TestName = "CertificatePolicy_SkipUnsupportedFirst")]
    [TestCase("noneFirst", MessageSecurityMode.Sign, TestName = "CertificatePolicy_SkipNoneOnSign")]
    [TestCase("noneFirst", MessageSecurityMode.SignAndEncrypt, TestName = "CertificatePolicy_SkipNoneOnEncrypt")]
    [TestCase("emptyIdFirst", MessageSecurityMode.Sign, TestName = "CertificatePolicy_SkipEmptyPolicyId")]
    [TestCase("wrongTypeFirst", MessageSecurityMode.Sign, TestName = "CertificatePolicy_SkipUserNamePolicy")]
    [TestCase("inheritedNull", MessageSecurityMode.Sign, TestName = "CertificatePolicy_InheritNullUri")]
    [TestCase("inheritedEmpty", MessageSecurityMode.Sign, TestName = "CertificatePolicy_InheritEmptyUri")]
    [TestCase("differentRsa", MessageSecurityMode.Sign, TestName = "CertificatePolicy_UseTokenPss")]
    [TestCase("bothUsable", MessageSecurityMode.Sign, TestName = "CertificatePolicy_PreserveServerOrder")]
    [TestCase("unsupportedOnly", MessageSecurityMode.Sign, TestName = "CertificatePolicy_RejectUnsupportedOnly")]
    [TestCase("noneOnly", MessageSecurityMode.Sign, TestName = "CertificatePolicy_RejectNoneOnSign")]
    [TestCase("noneOnly", MessageSecurityMode.SignAndEncrypt, TestName = "CertificatePolicy_RejectNoneOnEncrypt")]
    [TestCase("wrongTypeOnly", MessageSecurityMode.Sign, TestName = "CertificatePolicy_RejectAbsentCertificate")]
    public async Task ClientUsesTheFirstUsableCertificatePolicy(string scenario, MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var first = new UserTokenPolicy { PolicyId = "first", TokenType = UserTokenType.Certificate };
        var fallback = new UserTokenPolicy
        {
            PolicyId = "fallback",
            TokenType = UserTokenType.Certificate,
            SecurityPolicyUri = UaSecurityPolicies.Aes128_Sha256_RsaOaep
        };
        if (scenario is "unsupportedFirst" or "unsupportedOnly")
            first.SecurityPolicyUri = UnsupportedPolicy;
        if (scenario is "noneFirst" or "noneOnly")
            first.SecurityPolicyUri = UaSecurityPolicies.None;
        if (scenario == "emptyIdFirst")
            first.PolicyId = "";
        if (scenario is "wrongTypeFirst" or "wrongTypeOnly")
            first.TokenType = UserTokenType.UserName;
        if (scenario == "inheritedEmpty")
            first.SecurityPolicyUri = "";
        if (scenario == "differentRsa")
            first.SecurityPolicyUri = UaSecurityPolicies.Aes256_Sha256_RsaPss;
        var skipFirst = scenario.EndsWith("First", StringComparison.Ordinal);
        var rejected = scenario.EndsWith("Only", StringComparison.Ordinal);
        var policies = skipFirst || scenario == "bothUsable" ? new[] { first, fallback } : new[] { first };
        var expectedUri = skipFirst ? UaSecurityPolicies.Aes128_Sha256_RsaOaep
            : scenario == "differentRsa" ? UaSecurityPolicies.Aes256_Sha256_RsaPss : UaSecurityPolicies.Basic256Sha256;
        using var server = new UaSecureTestServer(_fixture, mode);
        var serving = server.ServeUserPoliciesAsync(policies, rejected ? null : skipFirst ? "fallback" : "first",
            expectedUri, timeout.Token, _user);
        await using (var client = CreateClient(mode, _user))
        {
            await client.ConnectAsync(server.Endpoint, timeout.Token);
            if (rejected)
            {
                var exception = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(timeout.Token));
                Assert.That(exception!.StatusCode, Is.EqualTo(scenario == "wrongTypeOnly"
                    ? UaStatusCodes.BadIdentityTokenInvalid : UaStatusCodes.BadSecurityPolicyRejected));
                Assert.That(client.AuthenticationToken.IsNull, Is.True);
            }
            else
            {
                await client.OpenSessionAsync(timeout.Token);
                var read = await client.ReadAsync(new ReadRequest
                {
                    NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerState, AttributeId = UaAttributeIds.Value } }
                }, timeout.Token);
                Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
                Assert.That(read.Results[0].Value!.Value.Value, Is.EqualTo(ulong.MaxValue));
            }
        }
        await serving;
        Assert.That(timeout.IsCancellationRequested, Is.False);
        Assert.That(_user.HasPrivateKey, Is.True);
    }

    /// <summary>
    /// 缺私钥或无效时间的本地身份不能进入激活，即使对端公布了可用证书用户策略。
    /// </summary>
    [TestCase("no-key", TestName = "CertificatePolicy_RejectPublicOnlyIdentity")]
    [TestCase("expired", TestName = "CertificatePolicy_RejectExpiredLocalIdentity")]
    [TestCase("future", TestName = "CertificatePolicy_RejectFutureLocalIdentity")]
    public async Task InvalidLocalIdentityIsNotSent(string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var selected = scenario == "no-key" ? X509CertificateLoader.LoadCertificate(_user.RawData)
            : _fixture.Certificates.CreateApplication(uri: null, host: null,
                usage: X509KeyUsageFlags.DigitalSignature, server: false,
                notBefore: scenario == "future" ? CertificateFixture.Now.AddHours(1) : CertificateFixture.Now.AddDays(-1),
                notAfter: scenario == "expired" ? CertificateFixture.Now.AddHours(-1) : CertificateFixture.Now.AddDays(1));
        using var server = new UaSecureTestServer(_fixture, MessageSecurityMode.Sign);
        var serving = server.ServeUserPoliciesAsync(new[] { new UserTokenPolicy
        {
            PolicyId = "certificate", TokenType = UserTokenType.Certificate
        } }, null, UaSecurityPolicies.Basic256Sha256, timeout.Token, _user);
        await using (var client = CreateClient(MessageSecurityMode.Sign, selected))
        {
            await client.ConnectAsync(server.Endpoint, timeout.Token);
            var exception = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(timeout.Token));
            Assert.That(exception!.StatusCode, Is.EqualTo(scenario == "no-key"
                ? UaStatusCodes.BadIdentityTokenInvalid : UaStatusCodes.BadCertificateTimeInvalid));
            Assert.That(client.AuthenticationToken.IsNull, Is.True);
        }
        await serving;
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>
    /// 冲突身份和无保护通道在创建会话前拒绝，公开发现服务仍可用，不把配置错误变成通道损坏。
    /// </summary>
    [TestCase(true, true, TestName = "CertificatePolicy_RejectConflictingSecureIdentities")]
    [TestCase(true, false, TestName = "CertificatePolicy_RejectConflictingPlainIdentities")]
    [TestCase(false, false, TestName = "CertificatePolicy_RejectUnprotectedIdentity")]
    public async Task InvalidIdentityConfigurationPreservesChannel(bool conflicting, bool secure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock)
        {
            Security = secure ? _fixture.ServerOptions(MessageSecurityMode.Sign) : null
        };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = _fixture.Clock,
            Security = secure ? _fixture.ClientOptions(MessageSecurityMode.Sign) : null,
            CertificateIdentity = new UaUserCertificateIdentity { Certificate = _user },
            UserIdentity = conflicting ? new UaUserNameIdentity { UserName = "conflicting", PasswordUtf8 = "unused"u8.ToArray() } : null
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        if (conflicting)
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await client.OpenSessionAsync(timeout.Token));
        else
        {
            var exception = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(timeout.Token));
            Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        }
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        var endpoints = await client.GetEndpointsAsync(new GetEndpointsRequest(), timeout.Token);
        Assert.That(endpoints.Endpoints, Has.Length.EqualTo(1));
        Assert.That(endpoints.Endpoints![0].EndpointUrl, Is.EqualTo(endpoint));
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>
    /// 只借用只读应用与用户身份，客户端释放不能销毁测试所属证书。
    /// </summary>
    private UaClient CreateClient(MessageSecurityMode mode, X509Certificate2 certificate)
    {
        return new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = _fixture.Clock,
            Security = _fixture.ClientOptions(mode),
            CertificateIdentity = new UaUserCertificateIdentity { Certificate = certificate }
        };
    }
}
