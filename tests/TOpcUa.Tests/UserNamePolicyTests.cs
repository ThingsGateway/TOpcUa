using System;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过受信原始 TCP 对端验证用户名策略顺序、可用算法和通道保护约束，不能只检查内部筛选函数。
/// </summary>
public sealed class UserNamePolicyTests
{
    /// <summary>
    /// 本类持有的双应用证书在全部真实连接结束后释放。
    /// </summary>
    private SecurityHandshakeFixture _fixture = null!;

    /// <summary>
    /// 不支持的策略仅是测试输入，不借用某个已实现标准策略伪造不可用状态。
    /// </summary>
    private const string UnsupportedPolicy = "urn:topcua:verification:unsupported-user-policy";

    /// <summary>
    /// 每类只签发一次独立证书，所有测试连接和挑战分别创建。
    /// </summary>
    [OneTimeSetUp]
    public void CreateCertificates()
    {
        _fixture = new SecurityHandshakeFixture();
    }

    /// <summary>
    /// 回收本类独占证书，不修改系统信任或其它测试实例。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseCertificates()
    {
        _fixture.Dispose();
    }

    /// <summary>
    /// 客户端跳过不可用策略并保持服务器顺序，缺省 URI 继承通道；所有不可用时清认证且不发送激活或密码。
    /// </summary>
    [TestCase("unsupportedFirst", MessageSecurityMode.Sign, TestName = "UserPolicy_SkipUnsupportedFirst")]
    [TestCase("plainFirst", MessageSecurityMode.Sign, TestName = "UserPolicy_SkipPlainOnSign")]
    [TestCase("emptyIdFirst", MessageSecurityMode.Sign, TestName = "UserPolicy_SkipEmptyPolicyId")]
    [TestCase("wrongTypeFirst", MessageSecurityMode.Sign, TestName = "UserPolicy_SkipOtherIdentityType")]
    [TestCase("inheritedNull", MessageSecurityMode.Sign, TestName = "UserPolicy_InheritNullUri")]
    [TestCase("inheritedEmpty", MessageSecurityMode.Sign, TestName = "UserPolicy_InheritEmptyUri")]
    [TestCase("plainEncrypted", MessageSecurityMode.SignAndEncrypt, TestName = "UserPolicy_PlainRequiresEncryptedChannel")]
    [TestCase("differentRsa", MessageSecurityMode.Sign, TestName = "UserPolicy_UseTokenRsaPolicy")]
    [TestCase("unsupportedOnly", MessageSecurityMode.Sign, TestName = "UserPolicy_RejectUnsupportedOnly")]
    [TestCase("plainOnly", MessageSecurityMode.Sign, TestName = "UserPolicy_RejectPlainOnSign")]
    [TestCase("wrongTypeOnly", MessageSecurityMode.Sign, TestName = "UserPolicy_RejectAbsentUserName")]
    public async Task ClientUsesTheFirstUsableUserNamePolicy(string scenario, MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var first = new UserTokenPolicy { PolicyId = "first", TokenType = UserTokenType.UserName };
        var fallback = new UserTokenPolicy
        {
            PolicyId = "fallback",
            TokenType = UserTokenType.UserName,
            SecurityPolicyUri = UaSecurityPolicies.Aes128_Sha256_RsaOaep
        };
        var expectedId = "first";
        var expectedUri = UaSecurityPolicies.Basic256Sha256;
        if (scenario is "unsupportedFirst" or "unsupportedOnly")
            first.SecurityPolicyUri = UnsupportedPolicy;
        if (scenario is "plainFirst" or "plainOnly" or "plainEncrypted")
            first.SecurityPolicyUri = UaSecurityPolicies.None;
        if (scenario == "emptyIdFirst")
            first.PolicyId = "";
        if (scenario is "wrongTypeFirst" or "wrongTypeOnly")
            first.TokenType = UserTokenType.Certificate;
        if (scenario == "inheritedEmpty")
            first.SecurityPolicyUri = "";
        if (scenario == "differentRsa")
            first.SecurityPolicyUri = UaSecurityPolicies.Aes256_Sha256_RsaPss;
        if (scenario.EndsWith("First", StringComparison.Ordinal))
        {
            expectedId = "fallback";
            expectedUri = UaSecurityPolicies.Aes128_Sha256_RsaOaep;
        }
        else if (scenario == "plainEncrypted")
            expectedUri = UaSecurityPolicies.None;
        else if (scenario == "differentRsa")
            expectedUri = UaSecurityPolicies.Aes256_Sha256_RsaPss;
        var rejected = scenario.EndsWith("Only", StringComparison.Ordinal);
        var policies = scenario.EndsWith("First", StringComparison.Ordinal) ? new[] { first, fallback } : new[] { first };
        using var server = new UaSecureTestServer(_fixture, mode);
        var serving = server.ServeUserPoliciesAsync(policies, rejected ? null : expectedId, expectedUri, timeout.Token);
        await using (var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = _fixture.Clock,
            Security = _fixture.ClientOptions(mode),
            UserIdentity = new UaUserNameIdentity { UserName = "policy-operator", PasswordUtf8 = "policy-password-中文"u8.ToArray() }
        })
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
    }
}
