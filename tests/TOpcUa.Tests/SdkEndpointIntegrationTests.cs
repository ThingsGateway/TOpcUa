using System;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>组合验证多地址、多策略、用户名与证书选择及可恢复的客户端会话配置。</summary>
public sealed class SdkEndpointIntegrationTests
{
    /// <summary>跨监听共享的可写业务节点。</summary>
    private static readonly UaNodeId ValueId = new("sdk-options-value", 1);

    /// <summary>本类复用只读证书素材，每次测试独占服务器与客户端。</summary>
    private SecurityHandshakeFixture _fixture = null!;

    /// <summary>生成应用双端和签发者证书，实际网络连接仍走各自验证器。</summary>
    [OneTimeSetUp]
    public void CreateCertificates() => _fixture = new();

    /// <summary>所有网络实例退出后释放原始证书句柄。</summary>
    [OneTimeTearDown]
    public void ReleaseCertificates() => _fixture.Dispose();

    /// <summary>真实 TCP 同时验证发布的身份、跨地址值、续期、会话恢复和实例描述。</summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256, false)]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, false)]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, false)]
    [TestCase(UaSecurityPolicies.Basic256Sha256, true)]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, true)]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, true)]
    public async Task CombinedOptionsPreserveAuthenticationAndSharedRuntime(string policy, bool acceptUntrusted)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var validator = new UaCertificateValidator(new UaCertificateValidationOptions
        {
            AcceptUntrustedCertificates = acceptUntrusted,
            TrustedCertificates = acceptUntrusted ? Array.Empty<X509Certificate2>() : new[] { _fixture.Certificates.Root },
            IssuerCertificates = new[] { _fixture.Certificates.Root },
            RevocationLists = new ReadOnlyMemory<byte>[]
            {
                CertificateFixture.CreateCrl(_fixture.Certificates.Root),
                CertificateFixture.CreateCrl(_fixture.Certificates.Issuer)
            },
            TimeProvider = _fixture.Clock
        });
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock)
        {
            AllowAnonymous = false,
            UserNameValidator = static (name, password) => name == "operator" && password.SequenceEqual("password"u8),
            Security = new UaServerSecurityOptions
            {
                ApplicationCertificate = _fixture.ServerCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(_fixture.ServerCertificate, _fixture.Certificates.Issuer),
                CertificateValidator = validator,
                AdditionalSecurityPolicyUris = new[] { UaSecurityPolicies.Aes128_Sha256_RsaOaep, UaSecurityPolicies.Aes256_Sha256_RsaPss }
            }
        };
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "CombinedValue"),
            new UaLocalizedText("CombinedValue"), UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(1)), writable: true));
        var first = SecurityHandshakeFixture.AllocateEndpoint();
        string second;
        using (var reservation = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, new Uri(first).Port))
        {
            reservation.Start();
            second = SecurityHandshakeFixture.AllocateEndpoint();
        }
        await server.StartAsync(new[] { first, second }, timeout.Token);
        var security = new UaClientSecurityOptions
        {
            ApplicationCertificate = _fixture.ClientCertificate,
            ApplicationCertificateChain = CertificateFixture.EncodeChain(_fixture.ClientCertificate, _fixture.Certificates.Issuer),
            ServerCertificate = CertificateFixture.EncodeChain(_fixture.ServerCertificate, _fixture.Certificates.Issuer),
            ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
            SecurityPolicyUri = policy,
            CertificateValidator = validator
        };
        await using var writer = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            ApplicationName = "Combined client",
            ProductUri = "urn:combined:product",
            SessionName = "Combined session",
            RequestedSessionTimeout = 12345,
            Security = security,
            TimeProvider = _fixture.Clock,
            UserIdentity = new UaUserNameIdentity { UserName = "operator", PasswordUtf8 = "password"u8.ToArray() }
        };
        await writer.ConnectAsync(first, timeout.Token);
        await writer.OpenSessionAsync(timeout.Token);
        var endpoints = (await writer.GetEndpointsAsync(new(), timeout.Token)).Endpoints!;
        Assert.That(endpoints, Has.Length.EqualTo(6));
        Assert.That(endpoints.All(static endpoint => endpoint.UserIdentityTokens!.All(
            token => token.TokenType == UserTokenType.UserName && token.SecurityPolicyUri == endpoint.SecurityPolicyUri)), Is.True);
        Assert.That(writer.RevisedSessionTimeout, Is.EqualTo(12345));
        var diagnostic = server.FindSession(writer.AuthenticationToken).Diagnostics!.Capture();
        Assert.That(diagnostic.ClientDescription.ApplicationName.Text, Is.EqualTo("Combined client"));
        Assert.That(diagnostic.ClientDescription.ProductUri, Is.EqualTo("urn:combined:product"));
        Assert.That(diagnostic.SessionName, Is.EqualTo("Combined session"));
        Assert.That((await writer.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
        {
            NodeId = ValueId, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromInt32(42))
        } }
        }, timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        await writer.RenewSecureChannelAsync(timeout.Token);
        var token = writer.AuthenticationToken;
        await using var restored = await writer.ReconnectAsync(timeout.Token);
        Assert.That(restored.AuthenticationToken, Is.EqualTo(token));
        Assert.That(restored.RevisedSessionTimeout, Is.EqualTo(writer.RevisedSessionTimeout));
        Assert.That(restored.SessionName, Is.EqualTo(writer.SessionName));
        await using var reader = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            Security = security,
            TimeProvider = _fixture.Clock,
            UserIdentity = writer.UserIdentity
        };
        await reader.ConnectAsync(second, timeout.Token);
        await reader.OpenSessionAsync(timeout.Token);
        var values = (await reader.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
        {
            NodeId = ValueId, AttributeId = UaAttributeIds.Value
        } }
        }, timeout.Token)).Results!;
        Assert.That(values[0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(values[0].Value!.Value.GetInt32(), Is.EqualTo(42));
        if (acceptUntrusted) Assert.That(validator.ExportTrustList().TrustedCertificates, Is.Empty);
    }
}
