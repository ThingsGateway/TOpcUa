using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 反向TCP方向不得绕过应用证书、三种用户身份、密码计划或后续安全通道续期。
/// </summary>
public sealed class ReverseConnectSecurityTests
{
    /// <summary>
    /// 每组叶证书独立签发，共享离线签发者只减少无关的CA生成时间。
    /// </summary>
    private CertificateFixture _issuer = null!;

    /// <summary>
    /// 在联网前创建测试签发者，不读取或修改系统信任。
    /// </summary>
    [OneTimeSetUp]
    public void CreateIssuer() => _issuer = new CertificateFixture();

    /// <summary>
    /// 全部客户端和服务器退出后释放签发者。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseIssuer() => _issuer.Dispose();

    /// <summary>
    /// 五种不同密码计划各自覆盖双模式与三身份，不能把None成功等同于安全反向握手成功。
    /// </summary>
    public static IEnumerable<TestCaseData> SecureCases()
    {
        foreach (var policy in new[] { UaSecurityPolicies.Basic256Sha256, UaSecurityPolicies.Aes256_Sha256_RsaPss,
            UaSecurityPolicies.ECC_nistP256, UaSecurityPolicies.ECC_nistP256_AesGcm, UaSecurityPolicies.RSA_DH_AesGcm })
            foreach (var mode in new[] { MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt })
                foreach (var identity in new[] { UserTokenType.Anonymous, UserTokenType.UserName, UserTokenType.Certificate })
                    yield return new TestCaseData(policy, mode, identity).SetName("ReverseSecurity_" + policy[(policy.IndexOf('#') + 1)..] + "_" + mode + "_" + identity);
    }

    /// <summary>
    /// 真实反向安全链路验证精确UInt64、用户验证次数、业务写入和OPN续期后的后继读取。
    /// </summary>
    [TestCaseSource(nameof(SecureCases))]
    public async Task ReverseSecurityPreservesApplicationAndUserProofs(string policy, MessageSecurityMode mode, UserTokenType identity)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var serverCertificate = Certificate(policy, SecurityHandshakeFixture.ServerUri);
        using var clientCertificate = Certificate(policy, SecurityHandshakeFixture.ClientUri);
        using var userCertificate = Certificate(policy, null);
        var validator = new UaCertificateValidator(_issuer.Options());
        var clock = new CertificateClock(CertificateFixture.Now);
        var calls = 0;
        var valueId = new UaNodeId("ReverseSecureValue", 1);
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock)
        {
            Security = new UaServerSecurityOptions
            {
                ApplicationCertificate = serverCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(serverCertificate, _issuer.Issuer),
                CertificateValidator = validator,
                SecurityMode = mode,
                SecurityPolicyUri = policy
            },
            UserNameValidator = (name, password) => { Interlocked.Increment(ref calls); return name == "reverse-user" && password.SequenceEqual("reverse-password"u8); },
            UserCertificateAuthentication = new UaUserCertificateAuthentication
            {
                CertificateValidator = validator,
                Validator = certificate => { Interlocked.Increment(ref calls); return certificate.RawDataMemory.Span.SequenceEqual(userCertificate.RawDataMemory.Span); }
            }
        };
        server.AddressSpace.AddNode(new UaNode(valueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), new UaLocalizedText("Value"),
            UaNodeIds.UInt64, new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue)), true));
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var listener = new UaReverseConnectListener();
        await listener.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = clock,
            Security = new UaClientSecurityOptions
            {
                ApplicationCertificate = clientCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(clientCertificate, _issuer.Issuer),
                ServerCertificate = CertificateFixture.EncodeChain(serverCertificate, _issuer.Issuer),
                ServerApplicationUri = server.ApplicationUri,
                CertificateValidator = validator,
                SecurityMode = mode,
                SecurityPolicyUri = policy
            },
            UserIdentity = identity == UserTokenType.UserName ? new UaUserNameIdentity { UserName = "reverse-user", PasswordUtf8 = "reverse-password"u8.ToArray() } : null,
            CertificateIdentity = identity == UserTokenType.Certificate ? new UaUserCertificateIdentity { Certificate = userCertificate } : null
        };
        var accepting = client.ConnectReverseAsync(listener, server.Endpoint!.AbsoluteUri, server.ApplicationUri, timeout.Token).AsTask();
        await using var connection = await server.ConnectReverseAsync(listener.Endpoint!.AbsoluteUri, cancellationToken: timeout.Token);
        await accepting;
        await client.OpenSessionAsync(timeout.Token);
        Assert.That(calls, Is.EqualTo(identity == UserTokenType.Anonymous ? 0 : 1));
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = valueId,
            AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue - 1)) } }
        }, timeout.Token);
        Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        await client.RenewSecureChannelAsync(timeout.Token);
        var read = await client.ReadAsync(new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = valueId, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
        Assert.That(read.Results, Has.Length.EqualTo(1));
        Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results[0].Value!.Value.Type, Is.EqualTo(UaBuiltInType.UInt64));
        Assert.That(read.Results[0].Value!.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue - 1));
        await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, timeout.Token);
    }

    /// <summary>
    /// RHE声明不能改变配置方的受信应用身份，冲突在登记等待者和任何网络之前拒绝。
    /// </summary>
    [Test]
    public async Task ReverseAdvertisementCannotReplaceTheConfiguredSecurityIdentity()
    {
        using var fixture = new SecurityHandshakeFixture();
        await using var listener = new UaReverseConnectListener();
        await using var client = new UaClient { Security = fixture.ClientOptions(MessageSecurityMode.Sign), TimeProvider = fixture.Clock };
        var failure = await Assert.ThrowsAsync<UaException>(async () => await client.ConnectReverseAsync(listener, "opc.tcp://localhost:4840/test", "urn:another:server"));
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateUriInvalid));
        Assert.That(client.Channel, Is.Null);
    }

    /// <summary>
    /// 应用和用户密钥族与生成策略一致，ECC使用P256，其余选择独立RSA叶。
    /// </summary>
    private X509Certificate2 Certificate(string policy, string? uri)
        => policy.Contains("ECC_", StringComparison.Ordinal) ? _issuer.CreateEllipticApplication(ECCurve.NamedCurves.nistP256, uri) : _issuer.CreateApplication(uri);
}
