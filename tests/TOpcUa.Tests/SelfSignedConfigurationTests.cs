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

/// <summary>自签证书通过真实签验、事务槽位、TCP会话和独立客户端验证，不以同库编码往返替代身份验证。</summary>
public sealed class SelfSignedConfigurationTests
{
    /// <summary>RSA与四条ECC曲线均生成独立私钥；提交前端点保持原身份，提交后新客户端完成安全会话及读取。</summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256, TestName = "SelfSignedConfiguration_RSA")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, TestName = "SelfSignedConfiguration_LegacyRsa15")]
    [TestCase(UaSecurityPolicies.Basic256, TestName = "SelfSignedConfiguration_LegacyBasic256")]
    [TestCase(UaSecurityPolicies.ECC_nistP256, TestName = "SelfSignedConfiguration_NistP256")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, TestName = "SelfSignedConfiguration_NistP384")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, TestName = "SelfSignedConfiguration_BrainpoolP256")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, TestName = "SelfSignedConfiguration_BrainpoolP384")]
    public async Task DeleteThenCreatePublishesUsableSelfSignedIdentityOnlyAfterApply(string policy)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); using var fixture = new SecurityHandshakeFixture();
        var ecc = UaEccSecurityPolicies.Get(policy);
        var legacy = policy is UaSecurityPolicies.Basic128Rsa15 or UaSecurityPolicies.Basic256;
        using var initial = legacy ? fixture.Certificates.CreateApplication(SecurityHandshakeFixture.ServerUri, keySize: 1024) : ecc == null ? new X509Certificate2(fixture.ServerCertificate)
            : fixture.Certificates.CreateEllipticApplication(ecc.Curve, SecurityHandshakeFixture.ServerUri);
        using var clientCertificate = legacy ? fixture.Certificates.CreateApplication(SecurityHandshakeFixture.ClientUri, keySize: 1024) : ecc == null ? new X509Certificate2(fixture.ClientCertificate)
            : fixture.Certificates.CreateEllipticApplication(ecc.Curve, SecurityHandshakeFixture.ClientUri);
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = new()
            {
                ApplicationCertificate = initial,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(initial, fixture.Certificates.Issuer),
                CertificateValidator = fixture.Validator,
                SecurityPolicyUri = policy,
                SecurityMode = MessageSecurityMode.SignAndEncrypt
            }
        };
        var configuration = server.EnableServerConfiguration(); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        var type = configuration.GetCertificates().CertificateTypeIds.Single();
        configuration.DeleteCertificate(default, type, timeout.Token);
        var encoded = configuration.CreateSelfSignedCertificate(default, type, dnsNames: new[] { "localhost" }, ipAddresses: new[] { "127.0.0.1", "::1" }, cancellationToken: timeout.Token);
        using var leaf = X509CertificateLoader.LoadCertificate(encoded);
        Assert.That(leaf.HasPrivateKey, Is.False); Assert.That(leaf.SubjectName.RawData, Is.EqualTo(leaf.IssuerName.RawData));
        Assert.That(leaf.SubjectName.RawData, Is.EqualTo(initial.SubjectName.RawData));
        Assert.That(leaf.PublicKey.ExportSubjectPublicKeyInfo(), Is.Not.EqualTo(initial.PublicKey.ExportSubjectPublicKeyInfo()));
        Assert.That(leaf.NotAfter.ToUniversalTime(), Is.EqualTo(fixture.Clock.GetUtcNow().UtcDateTime.AddDays(365)));
        Assert.That(leaf.NotBefore.ToUniversalTime(), Is.EqualTo(fixture.Clock.GetUtcNow().UtcDateTime.AddDays(-1)));
        Assert.That(leaf.MatchesHostname("127.0.0.1", false, false), Is.True); Assert.That(leaf.MatchesHostname("::1", false, false), Is.True);
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(initial.RawData));
        encoded.AsSpan().Clear(); configuration.ApplyChanges(timeout.Token);
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(leaf.RawData));
        var validator = new UaCertificateValidator(new() { TrustedCertificates = new[] { leaf }, TimeProvider = fixture.Clock });
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = new()
            {
                ApplicationCertificate = clientCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(clientCertificate, fixture.Certificates.Issuer),
                ServerCertificate = leaf.RawData,
                ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
                CertificateValidator = validator,
                SecurityPolicyUri = policy,
                SecurityMode = MessageSecurityMode.SignAndEncrypt
            }
        };
        await ServerConfigurationTests.Open(client, endpoint, timeout.Token);
        var read = await client.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>创建和删除不传私钥，签名管理员可调用源生成方法；非法槽位、取消与拒绝的Apply不破坏正常连接。</summary>
    [Test]
    public async Task SignedAdministratorCanCreateAndDeleteAndEndpointReferencePreventsAnEmptyCommit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25)); using var fixture = new SecurityHandshakeFixture();
        await using var server = ServerConfigurationTests.Server(fixture, MessageSecurityMode.Sign); var configuration = server.EnableServerConfiguration();
        server.EnableUserManagement(UserManagementTests.Options()).AddUser("admin", UserManagementTests.InitialPassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = ServerConfigurationTests.Client(fixture, mode: MessageSecurityMode.Sign); await ServerConfigurationTests.Open(client, endpoint, timeout.Token);
        var remote = new UaServerConfigurationClient(client); var type = UaServerConfigurationIds.RsaSha256ApplicationCertificateType;
        var identity = await remote.ReadCapabilitiesAsync(timeout.Token);
        Assert.That(identity.ApplicationUri, Is.EqualTo(SecurityHandshakeFixture.ServerUri)); Assert.That(identity.ProductUri, Is.EqualTo(server.Information.ProductUri));
        Assert.That(identity.ApplicationType, Is.EqualTo(ApplicationType.Server)); Assert.That(identity.ApplicationNames.Single().Text, Is.EqualTo(server.Information.ProductName));
        Assert.That(identity.HasSecureElement, Is.False);
        var error = await Assert.ThrowsAsync<UaException>(async () => await remote.CreateSelfSignedCertificateAsync(default, type, null, new[] { "localhost" }, null, 1, 2048, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        await remote.DeleteCertificateAsync(default, type, timeout.Token);
        error = await Assert.ThrowsAsync<UaException>(async () => await remote.DeleteCertificateAsync(default, type, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        error = await Assert.ThrowsAsync<UaException>(async () => await remote.ApplyChangesAsync(timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        await remote.DeleteCertificateAsync(default, type, timeout.Token);
        var encoded = await remote.CreateSelfSignedCertificateAsync(default, type, "CN=Standalone Configuration", null, new[] { "127.0.0.1" }, 2, 2048, timeout.Token);
        using var leaf = X509CertificateLoader.LoadCertificate(encoded);
        Assert.That(leaf.Subject, Is.EqualTo("CN=Standalone Configuration")); Assert.That(leaf.NotAfter.ToUniversalTime(), Is.EqualTo(fixture.Clock.GetUtcNow().UtcDateTime.AddDays(2)));
        await remote.CancelChangesAsync(timeout.Token);
        error = await Assert.ThrowsAsync<UaException>(async () => await remote.ApplyChangesAsync(timeout.Token)); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
        Assert.That((await remote.GetCertificatesAsync(default, timeout.Token)).Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        var read = await client.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>参数错误、主机不匹配及取消均保留删除候选，随后合法创建和提交仍能恢复完整槽位。</summary>
    [TestCase("no-host", UaStatusCodes.BadInvalidArgument)]
    [TestCase("empty-host", UaStatusCodes.BadInvalidArgument)]
    [TestCase("invalid-dns", UaStatusCodes.BadInvalidArgument)]
    [TestCase("invalid-ip", UaStatusCodes.BadInvalidArgument)]
    [TestCase("scoped-ip", UaStatusCodes.BadInvalidArgument)]
    [TestCase("too-many-hosts", UaStatusCodes.BadInvalidArgument)]
    [TestCase("long-subject", UaStatusCodes.BadInvalidArgument)]
    [TestCase("small-key", UaStatusCodes.BadOutOfRange)]
    [TestCase("invalid-key", UaStatusCodes.BadOutOfRange)]
    [TestCase("large-key", UaStatusCodes.BadOutOfRange)]
    [TestCase("wrong-host", UaStatusCodes.BadCertificateHostNameInvalid)]
    [TestCase("wrong-group", UaStatusCodes.BadInvalidArgument)]
    [TestCase("wrong-type", UaStatusCodes.BadInvalidArgument)]
    public async Task InvalidCreationPreservesTransactionAndALegalSuccessorCanCommit(string fault, uint expected)
    {
        using var fixture = new SecurityHandshakeFixture(); await using var server = ServerConfigurationTests.Server(fixture); var configuration = server.EnableServerConfiguration();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint()); var type = UaServerConfigurationIds.RsaSha256ApplicationCertificateType;
        configuration.DeleteCertificate(default, type); string[]? dns = new[] { "localhost" }; string[]? ip = new[] { "127.0.0.1" }; ushort bits = 0; string? subject = null;
        switch (fault)
        {
            case "no-host": dns = null; ip = null; break;
            case "empty-host": dns = new[] { "", null! }; ip = new[] { "" }; break;
            case "invalid-dns": dns = new[] { "not a dns name" }; break;
            case "invalid-ip": ip = new[] { "invalid" }; break;
            case "scoped-ip": ip = new[] { "fe80::1%3" }; break;
            case "too-many-hosts": dns = Enumerable.Repeat("localhost", 257).ToArray(); break;
            case "long-subject": subject = new string('a', 4097); break;
            case "small-key": bits = 1024; break;
            case "invalid-key": bits = 2049; break;
            case "large-key": bits = 8192; break;
            case "wrong-host": dns = new[] { "other.example.test" }; ip = null; break;
        }
        var error = Assert.Throws<UaException>(() => configuration.CreateSelfSignedCertificate(fault == "wrong-group" ? UaNodeIds.Server : default,
            fault == "wrong-type" ? UaServerConfigurationIds.EccNistP256ApplicationCertificateType : type, subject, dns, ip, keySizeInBits: bits));
        Assert.That(error!.StatusCode, Is.EqualTo(expected)); Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        error = Assert.Throws<UaException>(() => configuration.ApplyChanges()); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        configuration.DeleteCertificate(default, type);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => configuration.CreateSelfSignedCertificate(default, type, ipAddresses: new[] { "127.0.0.1" }, cancellationToken: cancelled.Token));
        var encoded = configuration.CreateSelfSignedCertificate(default, type, ipAddresses: new[] { "127.0.0.1" }); configuration.ApplyChanges();
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(encoded));
    }

    /// <summary>同名管理员的两个真实Session仍隔离配置事务，取消或关闭拥有会话后释放候选，后继调用保持正常。</summary>
    [TestCase(false, TestName = "ConfigurationTransaction_CancelReleasesOwner")]
    [TestCase(true, TestName = "ConfigurationTransaction_CloseDiscardsOwner")]
    public async Task AnotherSessionCannotCommitCancelOrMutateTheOwnersConfiguration(bool closeOwner)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); using var fixture = new SecurityHandshakeFixture();
        await using var server = ServerConfigurationTests.Server(fixture); var configuration = server.EnableServerConfiguration();
        server.EnableUserManagement(UserManagementTests.Options()).AddUser("admin", UserManagementTests.InitialPassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var ownerClient = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(ownerClient, endpoint, timeout.Token);
        await using var otherClient = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(otherClient, endpoint, timeout.Token);
        var owner = new UaServerConfigurationClient(ownerClient); var other = new UaServerConfigurationClient(otherClient); var type = UaServerConfigurationIds.RsaSha256ApplicationCertificateType;
        await owner.DeleteCertificateAsync(default, type, timeout.Token);
        await owner.CreateSelfSignedCertificateAsync(default, type, null, null, new[] { "127.0.0.1" }, 1, 2048, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await other.ApplyChangesAsync(timeout.Token)); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        error = await Assert.ThrowsAsync<UaException>(async () => await other.CancelChangesAsync(timeout.Token)); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        error = await Assert.ThrowsAsync<UaException>(async () => await other.DeleteCertificateAsync(default, type, timeout.Token)); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTransactionPending));
        error = await Assert.ThrowsAsync<UaException>(async () => await new UaTrustListClient(otherClient).AddCertificateAsync(fixture.Certificates.Root.RawData, true, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTransactionPending));
        Assert.That((await other.GetCertificatesAsync(default, timeout.Token)).Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        if (closeOwner)
        {
            var closed = await ownerClient.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, timeout.Token);
            Assert.That(closed.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        }
        else await owner.CancelChangesAsync(timeout.Token);
        var diagnostic = await other.ReadTransactionDiagnosticsAsync(timeout.Token);
        Assert.That(diagnostic.IsActive, Is.False);
        Assert.That(diagnostic.Result, Is.EqualTo(closeOwner ? UaStatusCodes.BadRequestCancelledByRequest : UaStatusCodes.BadRequestCancelledByClient));
        error = await Assert.ThrowsAsync<UaException>(async () => await other.ApplyChangesAsync(timeout.Token)); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        var csr = await other.CreateSigningRequestAsync(default, type, null, false, null, timeout.Token);
        var request = CertificateRequest.LoadSigningRequest(csr, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.Default, RSASignaturePadding.Pkcs1);
        Assert.That(request.PublicKey.ExportSubjectPublicKeyInfo(), Is.EqualTo(fixture.ServerCertificate.PublicKey.ExportSubjectPublicKeyInfo()));
        await other.CancelChangesAsync(timeout.Token);
    }
}
