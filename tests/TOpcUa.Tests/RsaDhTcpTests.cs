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
/// 通过真实Client和Server公共入口验证RSA-DH全链路，平台不支持时确认拒绝先于网络副作用。
/// </summary>
public sealed class RsaDhTcpTests
{
    /// <summary>
    /// 本组独占离线CA，应用和用户身份分别签发，不修改任何机器信任设置。
    /// </summary>
    private CertificateFixture _issuer = null!;

    /// <summary>
    /// 在实际协议用例开始前创建独立签发者。
    /// </summary>
    [OneTimeSetUp]
    public void CreateIssuer() => _issuer = new CertificateFixture();

    /// <summary>
    /// 所有监听器及客户端关闭后释放CA及撤销夹具。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseIssuer() => _issuer.Dispose();

    /// <summary>
    /// 两种密码策略、双消息模式及三身份分别保留稳定报告身份，不把平台拒绝标成成功握手。
    /// </summary>
    public static IEnumerable<TestCaseData> Cases()
    {
        foreach (var uri in new[] { UaSecurityPolicies.RSA_DH_AesGcm, UaSecurityPolicies.RSA_DH_ChaChaPoly })
            foreach (var mode in new[] { MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt })
                foreach (var identity in new[] { "Anonymous", "UserName", "Certificate" })
                    yield return new TestCaseData(uri, mode, identity).SetName("RsaDhTcp_" + uri[(uri.IndexOf('#') + 1)..]
                        + "_" + mode + "_" + identity
                        + (!UaRsaDhSecurityPolicies.Get(uri)!.IsSupported ? "_PlatformRejection" : string.Empty));
    }

    /// <summary>
    /// 只需签名用途的RSA身份完成分块读写、并行请求、两代增强续期和关闭后会话重建。
    /// </summary>
    [TestCaseSource(nameof(Cases))]
    public async Task IdentitiesCompleteChunkedTrafficRenewalAndSessionRecreation(string uri, MessageSecurityMode mode, string identity)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var policy = UaRsaDhSecurityPolicies.Get(uri)!;
        using var serverCertificate = _issuer.CreateApplication(SecurityHandshakeFixture.ServerUri, usage: X509KeyUsageFlags.DigitalSignature);
        using var clientCertificate = _issuer.CreateApplication(SecurityHandshakeFixture.ClientUri, usage: X509KeyUsageFlags.DigitalSignature);
        using var userCertificate = identity == "Certificate"
            ? _issuer.CreateApplication(uri: null, usage: X509KeyUsageFlags.DigitalSignature, server: false) : null;
        var clientChain = CertificateFixture.EncodeChain(clientCertificate, _issuer.Issuer);
        var serverChain = CertificateFixture.EncodeChain(serverCertificate, _issuer.Issuer);
        var validator = new UaCertificateValidator(_issuer.Options());
        var clock = new CertificateClock(CertificateFixture.Now);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        var password = "RSA-DH会话密码-中文-123"u8.ToArray();
        var accounts = 0;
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
            UserNameValidator = identity == "UserName" ? (name, actual) =>
            {
                Interlocked.Increment(ref accounts);
                return name == "rsa-dh-user" && actual.SequenceEqual(password);
            }
            : null,
            UserCertificateAuthentication = userCertificate == null ? null : new UaUserCertificateAuthentication
            {
                CertificateValidator = validator,
                Validator = presented =>
                {
                    Interlocked.Increment(ref accounts);
                    return presented.RawDataMemory.Span.SequenceEqual(userCertificate.RawDataMemory.Span);
                }
            }
        };
        var clientSecurity = new UaClientSecurityOptions
        {
            ApplicationCertificate = clientCertificate,
            ApplicationCertificateChain = clientChain,
            CertificateValidator = validator,
            ServerCertificate = serverChain,
            ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
            SecurityMode = mode,
            SecurityPolicyUri = uri
        };
        var userIdentity = identity == "UserName" ? new UaUserNameIdentity { UserName = "rsa-dh-user", PasswordUtf8 = password } : null;
        var certificateIdentity = userCertificate == null ? null : new UaUserCertificateIdentity { Certificate = userCertificate };
        if (!policy.IsSupported)
        {
            Assert.That(!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()
                || policy.UsesChaCha && !ChaCha20Poly1305.IsSupported, Is.True);
            var rejected = await Assert.ThrowsAsync<UaException>(async () => await server.StartAsync(endpoint, timeout.Token));
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
            Assert.That(server.Endpoint, Is.Null);
            var listener = new TcpListener(IPAddress.Loopback, new Uri(endpoint).Port);
            try
            {
                listener.Start();
                await using var client = CreateClient(clientSecurity, userIdentity, certificateIdentity, clock);
                var failed = await Assert.ThrowsAsync<UaException>(async () => await client.ConnectAsync(endpoint, timeout.Token));
                Assert.That(failed!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
                Assert.That(listener.Pending(), Is.False);
                Assert.That(accounts, Is.Zero);
            }
            finally
            {
                listener.Stop();
            }
            return;
        }
        var nodeId = new UaNodeId("RsaDhChunkedValue", 1);
        var initial = RandomNumberGenerator.GetBytes(150001);
        server.AddressSpace.AddNode(new UaNode(nodeId, NodeClass.Variable, new UaQualifiedName(1, "RsaDhChunkedValue"),
            new UaLocalizedText("RsaDhChunkedValue"), UaNodeIds.ByteString,
            new UaDataValue(new UaVariant(UaBuiltInType.ByteString, initial)), true));
        await server.StartAsync(endpoint, timeout.Token);
        await using var connected = CreateClient(clientSecurity, userIdentity, certificateIdentity, clock);
        await connected.ConnectAsync(endpoint, timeout.Token);
        await connected.OpenSessionAsync(timeout.Token);
        await AssertValueAsync(connected, nodeId, initial, timeout.Token);
        var updated = RandomNumberGenerator.GetBytes(190007);
        var write = await connected.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
        {
            NodeId = nodeId, AttributeId = UaAttributeIds.Value,
            Value = new UaDataValue(new UaVariant(UaBuiltInType.ByteString, updated))
        } }
        }, timeout.Token);
        Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        await connected.RenewSecureChannelAsync(timeout.Token);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => AssertValueAsync(connected, nodeId, updated, timeout.Token)));
        await connected.RenewSecureChannelAsync(timeout.Token);
        await AssertValueAsync(connected, nodeId, updated, timeout.Token);
        await connected.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, timeout.Token);
        Assert.That(connected.AuthenticationToken.IsNull, Is.True);
        await connected.OpenSessionAsync(timeout.Token);
        await AssertValueAsync(connected, nodeId, updated, timeout.Token);
        Assert.That(accounts, Is.EqualTo(identity == "Anonymous" ? 0 : 2));
        await connected.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, timeout.Token);

    }

    /// <summary>
    /// 同一用例的正常与拒绝路径使用相同公开配置，不能用更弱身份代替待测连接。
    /// </summary>
    private static UaClient CreateClient(UaClientSecurityOptions security, UaUserNameIdentity? user,
        UaUserCertificateIdentity? certificate, TimeProvider clock) => new()
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = clock,
            Security = security,
            UserIdentity = user,
            CertificateIdentity = certificate
        };

    /// <summary>
    /// 精确断言完整字节串和逐项状态，连接在线或响应非空不能代替大消息协议验证。
    /// </summary>
    private static async Task AssertValueAsync(UaClient client, UaNodeId nodeId, byte[] expected, CancellationToken cancellationToken)
    {
        var response = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = nodeId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        Assert.That(response.Results, Has.Length.EqualTo(1));
        Assert.That(response.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results[0].Value?.Value, Is.EqualTo(expected));
    }
}
