using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过公共配置API及真实加密TCP验证暂存、生效、CSR、标准签名及身份资源生命周期。</summary>
public sealed class ServerConfigurationTests
{
    /// <summary>未启用的证书组保持缺省，已启用组的空字节及正文仍按真实状态往返。</summary>
    [Test]
    public void StoredCertificatePreservesAbsentAndEmptyOptionalGroups()
    {
        var stored = new UaStoredApplicationCertificate { Pfx = [1, 2], Chain = [3, 4] };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(stored, UaServerConfigurationJsonContext.Default.UaStoredApplicationCertificate);
        var restored = JsonSerializer.Deserialize(bytes, UaServerConfigurationJsonContext.Default.UaStoredApplicationCertificate)!;
        Assert.That(restored.TrustList, Is.Null);
        Assert.That(restored.UserTokenTrustList, Is.Null);
        Assert.That(restored.HttpsPfx, Is.Null);
        Assert.That(restored.HttpsChain, Is.Null);
        Assert.That(restored.HttpsTrustList, Is.Null);
        stored = stored with { TrustList = [], UserTokenTrustList = [5], HttpsPfx = [6], HttpsChain = [7], HttpsTrustList = [] };
        bytes = JsonSerializer.SerializeToUtf8Bytes(stored, UaServerConfigurationJsonContext.Default.UaStoredApplicationCertificate);
        restored = JsonSerializer.Deserialize(bytes, UaServerConfigurationJsonContext.Default.UaStoredApplicationCertificate)!;
        Assert.That(restored.TrustList, Is.Empty);
        Assert.That(restored.UserTokenTrustList, Is.EqualTo(new byte[] { 5 }));
        Assert.That(restored.HttpsPfx, Is.EqualTo(new byte[] { 6 }));
        Assert.That(restored.HttpsChain, Is.EqualTo(new byte[] { 7 }));
        Assert.That(restored.HttpsTrustList, Is.Empty);
    }

    /// <summary>用户管理和在线配置任意启用顺序都保留标准共享根的原身份和已有方法。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ConfigurationAndUserManagementShareOriginalRootsInEitherInstallationOrder(bool usersFirst)
    {
        using var fixture = new SecurityHandshakeFixture(); await using var server = Server(fixture);
        if (usersFirst) server.EnableUserManagement(UserManagementTests.Options()); else server.EnableServerConfiguration();
        server.AddressSpace.TryGetNode(UaServerConfigurationIds.InstanceId, out var root);
        server.AddressSpace.TryGetNode(UaServerConfigurationIds.TypeId, out var type);
        if (usersFirst) server.EnableServerConfiguration(); else server.EnableUserManagement(UserManagementTests.Options());
        Assert.That(server.AddressSpace.TryGetNode(UaServerConfigurationIds.InstanceId, out var actual), Is.True); Assert.That(actual, Is.SameAs(root));
        Assert.That(server.AddressSpace.TryGetNode(UaServerConfigurationIds.TypeId, out actual), Is.True); Assert.That(actual, Is.SameAs(type));
        server.UserManagement!.AddUser("operator", UserManagementTests.InitialPassword);
        Assert.That(server.UserManagement.GetUsers().Single().UserName, Is.EqualTo("operator"));
        var transport = Local(server);
        var capabilities = await new UaServerConfigurationClient(transport).ReadCapabilitiesAsync();
        Assert.That(capabilities.SupportedPrivateKeyFormats, Is.EqualTo(new[] { "PEM", "PFX" })); Assert.That(capabilities.MulticastDnsEnabled, Is.False);
        Assert.That(server.AddressSpace.TryGetNode(UaServerConfigurationIds.DefaultApplicationGroup, out var group), Is.True);
        Assert.That(group!.TypeDefinition, Is.EqualTo(UaServerConfigurationIds.CertificateGroupType));
    }

    /// <summary>应用组按规范忽略附带签发者，只有已暂存TrustList可补齐新链，不能从方法参数注入信任。</summary>
    [Test]
    public async Task ApplicationGroupIgnoresSuppliedIssuersAndUsesOnlyItsAssociatedTrustList()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)); using var fixture = new SecurityHandshakeFixture();
        using var issuer = CertificateFixture.CreateAuthority(fixture.Certificates.Root, "CN=New Application Issuer");
        using var next = fixture.Certificates.CreateApplication(SecurityHandshakeFixture.ServerUri, issuer: issuer);
        await using var server = Server(fixture); var configuration = server.EnableServerConfiguration();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        var ignored = new[] { new byte[] { 1 } }; var pfx = next.Export(X509ContentType.Pkcs12); var issuerCrl = CertificateFixture.CreateCrl(issuer);
        try
        {
            Assert.That(configuration.UpdateCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType,
                fixture.ServerCertificate.RawData, ignored), Is.True);
            var missing = Assert.Throws<UaException>(() => configuration.UpdateCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType,
                next.RawData, new[] { issuer.RawData }, "PFX", pfx, timeout.Token));
            Assert.That(missing!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateChainIncomplete));
            configuration.ApplyChanges(timeout.Token);
            Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
            Assert.That(server.CertificateValidator.ExportTrustList().IssuerCertificates, Is.EqualTo(new[] { fixture.Certificates.Issuer.RawData }));
            configuration.TrustList.Update(new()
            {
                SpecifiedLists = (uint)(TrustListMasks.IssuerCertificates | TrustListMasks.IssuerCrls),
                IssuerCertificates = new[] { fixture.Certificates.Issuer.RawData, issuer.RawData },
                IssuerCrls = new[] { issuerCrl }
            }, timeout.Token);
            Assert.That(configuration.UpdateCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType,
                next.RawData, ignored, "PFX", pfx, timeout.Token), Is.True);
            Assert.That(server.CertificateValidator.ExportTrustList().IssuerCertificates, Has.Length.EqualTo(1));
            configuration.ApplyChanges(timeout.Token);
            Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(next.RawData));
            Assert.That(server.CertificateValidator.ExportTrustList().IssuerCertificates, Is.EqualTo(new[] { fixture.Certificates.Issuer.RawData, issuer.RawData }));
            Assert.That(configuration.TrustList.Read().IssuerCrls, Is.EqualTo(new[] { issuerCrl }));
            var validator = new UaCertificateValidator(new()
            {
                TrustedCertificates = new[] { fixture.Certificates.Root },
                TimeProvider = fixture.Clock,
                RevocationLists = new ReadOnlyMemory<byte>[] { CertificateFixture.CreateCrl(fixture.Certificates.Root), issuerCrl }
            });
            await using var client = new UaClient
            {
                ApplicationUri = SecurityHandshakeFixture.ClientUri,
                TimeProvider = fixture.Clock,
                Security = new()
                {
                    ApplicationCertificate = fixture.ClientCertificate,
                    ApplicationCertificateChain = CertificateFixture.EncodeChain(fixture.ClientCertificate, fixture.Certificates.Issuer),
                    ServerCertificate = CertificateFixture.EncodeChain(next, issuer),
                    ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
                    CertificateValidator = validator,
                    SecurityMode = MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256
                }
            };
            await Open(client, endpoint, timeout.Token);
            var read = await client.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
            Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    /// <summary>三种RSA策略线上执行五方法，暂存不改变当前身份，生效回复后新连接使用准确新证书。</summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256)]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep)]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss)]
    public async Task AllFiveMethodsRoundTripAndCertificateRotationPublishesOnlyAfterApplyChanges(string policy)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40)); using var fixture = new SecurityHandshakeFixture();
        await using var server = Server(fixture, policy: policy); var configuration = server.EnableServerConfiguration();
        server.EnableUserManagement(UserManagementTests.Options()).AddUser("admin", UserManagementTests.InitialPassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = Client(fixture, policy: policy); await Open(admin, endpoint, timeout.Token);
        var remote = new UaServerConfigurationClient(admin);
        var original = await remote.GetCertificatesAsync(default, timeout.Token);
        Assert.That(original.CertificateTypeIds, Is.EqualTo(new[] { UaServerConfigurationIds.RsaSha256ApplicationCertificateType }));
        Assert.That(original.Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        Assert.That(await remote.GetRejectedListAsync(timeout.Token), Is.Empty);
        var csr = await remote.CreateSigningRequestAsync(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, null, false, null, timeout.Token);
        var request = CertificateRequest.LoadSigningRequest(csr, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions, RSASignaturePadding.Pkcs1);
        using var oldKey = fixture.ServerCertificate.GetRSAPublicKey();
        Assert.That(request.PublicKey.ExportSubjectPublicKeyInfo(), Is.EqualTo(oldKey!.ExportSubjectPublicKeyInfo()));
        using var next = fixture.Certificates.CreateApplication(SecurityHandshakeFixture.ServerUri);
        var pfx = next.Export(X509ContentType.Pkcs12);
        try
        {
            Assert.That(await remote.UpdateCertificateAsync(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, next.RawData,
                new[] { fixture.Certificates.Issuer.RawData }, "PFX", pfx, timeout.Token), Is.True);
            Assert.That((await remote.GetCertificatesAsync(default, timeout.Token)).Certificates, Is.EqualTo(original.Certificates));
            await remote.ApplyChangesAsync(timeout.Token);
            Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(next.RawData));
            await using var successor = Client(fixture, next, policy: policy); await Open(successor, endpoint, timeout.Token);
            var observed = await new UaServerConfigurationClient(successor).GetCertificatesAsync(default, timeout.Token);
            Assert.That(observed.Certificates.Single(), Is.EqualTo(next.RawData));
            var read = await successor.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
            Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    /// <summary>原密钥CSR由独立CA签发后可不携带私钥更新，非法后继保持已有暂存候选和准确错误。</summary>
    [Test]
    public async Task SigningRequestCertificateUsesOwnedKeyAndInvalidUpdatePreservesThePendingSuccessor()
    {
        using var fixture = new SecurityHandshakeFixture(); await using var server = Server(fixture); var configuration = server.EnableServerConfiguration();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
        var csr = configuration.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, "CN=Renewed Application");
        var request = CertificateRequest.LoadSigningRequest(csr, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions, RSASignaturePadding.Pkcs1);
        using var signed = request.Create(fixture.Certificates.Issuer, CertificateFixture.Now.AddDays(-1), CertificateFixture.Now.AddMonths(2), RandomNumberGenerator.GetBytes(16));
        Assert.That(configuration.UpdateCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, signed.RawData,
            new[] { fixture.Certificates.Issuer.RawData }), Is.True);
        var error = Assert.Throws<UaException>(() => configuration.UpdateCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, new byte[] { 1 }));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => configuration.ApplyChanges(cancelled.Token));
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        configuration.ApplyChanges();
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(signed.RawData));
        var nextCsr = configuration.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType);
        Assert.That(CertificateRequest.LoadSigningRequest(nextCsr, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.Default, RSASignaturePadding.Pkcs1).SubjectName.Name,
            Is.EqualTo("CN=Renewed Application"));
    }

    /// <summary>CancelChanges同时清理证书、CSR密钥和信任目录候选，取消后Apply不会改变已生效身份。</summary>
    [Test]
    public async Task CancelChangesDiscardsCertificateAndTrustCandidatesWithoutChangingActiveConfiguration()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)); using var fixture = new SecurityHandshakeFixture();
        using var additional = CertificateFixture.CreateAuthority(null, "CN=Cancelled Trust Root"); using var next = fixture.Certificates.CreateApplication(SecurityHandshakeFixture.ServerUri);
        await using var server = Server(fixture); var configuration = server.EnableServerConfiguration();
        server.EnableUserManagement(UserManagementTests.Options()).AddUser("admin", UserManagementTests.InitialPassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = Client(fixture); await Open(admin, endpoint, timeout.Token); var remote = new UaServerConfigurationClient(admin);
        var originalCertificate = configuration.GetCertificates().Certificates.Single(); var originalTrust = configuration.TrustList.Read().TrustedCertificates!.Single();
        var pfx = next.Export(X509ContentType.Pkcs12);
        try
        {
            Assert.That(await remote.UpdateCertificateAsync(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, next.RawData,
                new[] { fixture.Certificates.Issuer.RawData }, "PFX", pfx, timeout.Token), Is.True);
            configuration.TrustList.AddCertificate(additional.RawData, true, timeout.Token);
            Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(originalCertificate));
            Assert.That(configuration.TrustList.Read().TrustedCertificates, Has.Length.EqualTo(2));
            await remote.CancelChangesAsync(timeout.Token);
            Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(originalCertificate));
            Assert.That(configuration.TrustList.Read().TrustedCertificates, Is.EqualTo(new[] { originalTrust }));
            var noChanges = await Assert.ThrowsAsync<UaException>(async () => await remote.ApplyChangesAsync(timeout.Token));
            Assert.That(noChanges!.StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
            Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(originalCertificate));
            Assert.That(configuration.TrustList.Read().TrustedCertificates, Is.EqualTo(new[] { originalTrust }));
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    /// <summary>RSA及四条ECC曲线的重建CSR通过独立签验，签发证书无须上传私钥即可建立新安全会话。</summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256)]
    [TestCase(UaSecurityPolicies.ECC_nistP256)]
    [TestCase(UaSecurityPolicies.ECC_nistP384)]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1)]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1)]
    public async Task RegeneratedSigningKeyIsIndependentAndItsSignedCertificateCanOpenANewSecureSession(string policyUri)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45)); using var fixture = new SecurityHandshakeFixture();
        var ecc = UaEccSecurityPolicies.Get(policyUri);
        using var certificate = ecc == null ? new X509Certificate2(fixture.ServerCertificate)
            : fixture.Certificates.CreateEllipticApplication(ecc.Curve, SecurityHandshakeFixture.ServerUri);
        using var clientCertificate = ecc == null ? new X509Certificate2(fixture.ClientCertificate)
            : fixture.Certificates.CreateEllipticApplication(ecc.Curve, SecurityHandshakeFixture.ClientUri);
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = new()
            {
                ApplicationCertificate = certificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(certificate, fixture.Certificates.Issuer),
                CertificateValidator = fixture.Validator,
                SecurityPolicyUri = policyUri,
                SecurityMode = MessageSecurityMode.SignAndEncrypt
            }
        };
        var configuration = server.EnableServerConfiguration(); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        var type = configuration.GetCertificates().CertificateTypeIds.Single(); var nonce = RandomNumberGenerator.GetBytes(32); var originalNonce = nonce.ToArray();
        var csr = configuration.CreateSigningRequest(default, type, regeneratePrivateKey: true, nonce: nonce, cancellationToken: timeout.Token);
        var request = CertificateRequest.LoadSigningRequest(csr, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions,
            ecc == null ? RSASignaturePadding.Pkcs1 : null);
        Assert.That(request.PublicKey.ExportSubjectPublicKeyInfo(), Is.Not.EqualTo(certificate.PublicKey.ExportSubjectPublicKeyInfo()));
        Assert.That(nonce, Is.EqualTo(originalNonce));
        using var issuerKey = fixture.Certificates.Issuer.GetRSAPrivateKey();
        using var signed = request.Create(fixture.Certificates.Issuer.SubjectName, X509SignatureGenerator.CreateForRSA(issuerKey!, RSASignaturePadding.Pkcs1),
            CertificateFixture.Now.AddHours(-1), CertificateFixture.Now.AddHours(1), RandomNumberGenerator.GetBytes(16));
        Assert.That(configuration.UpdateCertificate(default, type, signed.RawData), Is.True); configuration.ApplyChanges();
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = new()
            {
                ApplicationCertificate = clientCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(clientCertificate, fixture.Certificates.Issuer),
                ServerCertificate = CertificateFixture.EncodeChain(signed, fixture.Certificates.Issuer),
                ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
                CertificateValidator = fixture.Validator,
                SecurityPolicyUri = policyUri,
                SecurityMode = MessageSecurityMode.SignAndEncrypt
            }
        };
        await Open(client, endpoint, timeout.Token);
        var read = await client.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(signed.RawData));
    }

    /// <summary>PEM导入不修改调用方缓冲，本地提交同样关闭旧身份通道且新连接继续读写。</summary>
    [Test]
    public async Task PemRotationRetiresOldChannelsAfterGraceAndPreservesTheNewChannel()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)); using var fixture = new SecurityHandshakeFixture();
        using var next = fixture.Certificates.CreateApplication(SecurityHandshakeFixture.ServerUri); using var key = next.GetRSAPrivateKey();
        var pem = System.Text.Encoding.UTF8.GetBytes(key!.ExportPkcs8PrivateKeyPem()); var original = pem.ToArray();
        await using var server = Server(fixture); var configuration = server.EnableServerConfiguration();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var old = Client(fixture, name: null); await Open(old, endpoint, timeout.Token);
        var oldChannel = old.Channel!; var closed = oldChannel.ClosedToken;
        Assert.That(configuration.UpdateCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, next.RawData,
            privateKeyFormat: "PEM", privateKey: pem), Is.True); configuration.ApplyChanges();
        Assert.That(closed.IsCancellationRequested, Is.False); Assert.That(pem, Is.EqualTo(original));
        await using var successor = Client(fixture, next, name: null); await Open(successor, endpoint, timeout.Token);
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = closed.Register(() => retired.TrySetResult()); await retired.Task.WaitAsync(timeout.Token);
        Assert.That(successor.Channel!.ClosedToken.IsCancellationRequested, Is.False);
        var read = await successor.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        CryptographicOperations.ZeroMemory(pem); CryptographicOperations.ZeroMemory(original);
    }

    /// <summary>敏感配置需要加密和实际管理员角色，签名管理员只可读取非敏感证书材料。</summary>
    [TestCase(MessageSecurityMode.Sign, "admin", UaStatusCodes.BadSecurityModeInsufficient)]
    [TestCase(MessageSecurityMode.SignAndEncrypt, "operator", UaStatusCodes.BadUserAccessDenied)]
    [TestCase(MessageSecurityMode.SignAndEncrypt, null, UaStatusCodes.BadUserAccessDenied)]
    public async Task UnauthorizedConfigurationCannotMutateIdentityAndNormalReadsRemainAvailable(MessageSecurityMode mode, string? name, uint expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)); using var fixture = new SecurityHandshakeFixture();
        await using var server = Server(fixture, mode); var configuration = server.EnableServerConfiguration();
        var users = server.EnableUserManagement(UserManagementTests.Options()); users.AddUser("admin", UserManagementTests.InitialPassword); users.AddUser("operator", UserManagementTests.InitialPassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = Client(fixture, mode: mode, name: name); await Open(client, endpoint, timeout.Token); var remote = new UaServerConfigurationClient(client);
        var error = await Assert.ThrowsAsync<UaException>(async () => await remote.CreateSigningRequestAsync(default,
            UaServerConfigurationIds.RsaSha256ApplicationCertificateType, null, false, null, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(expected));
        if (name == "admin") Assert.That((await remote.GetCertificatesAsync(default, timeout.Token)).Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        else
        {
            error = await Assert.ThrowsAsync<UaException>(async () => await remote.GetCertificatesAsync(default, timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        }
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        var read = await client.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>默认组、证书类型、密钥格式、Nonce边界及取消都保留当前身份，合法后继仍可调用。</summary>
    [TestCase("group", UaStatusCodes.BadInvalidArgument)]
    [TestCase("type", UaStatusCodes.BadInvalidArgument)]
    [TestCase("nonce-null", UaStatusCodes.BadInvalidArgument)]
    [TestCase("nonce-short", UaStatusCodes.BadInvalidArgument)]
    [TestCase("key-format", UaStatusCodes.BadNotSupported)]
    [TestCase("wrong-key", UaStatusCodes.BadSecurityChecksFailed)]
    public async Task InvalidConfigurationInputsHaveExactStatusesAndDoNotReplaceTheActiveIdentity(string fault, uint expected)
    {
        using var fixture = new SecurityHandshakeFixture(); await using var server = Server(fixture); var configuration = server.EnableServerConfiguration();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
        var error = Assert.Throws<UaException>(() =>
        {
            if (fault.StartsWith("nonce", StringComparison.Ordinal)) configuration.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType,
                regeneratePrivateKey: true, nonce: fault == "nonce-null" ? null : new byte[31]);
            else configuration.UpdateCertificate(fault == "group" ? UaNodeIds.ObjectsFolder : default,
                fault == "type" ? UaServerConfigurationIds.EccNistP256ApplicationCertificateType : UaServerConfigurationIds.RsaSha256ApplicationCertificateType,
                fixture.ServerCertificate.RawData, privateKeyFormat: fault == "key-format" ? "DER" : "PEM", privateKey: fault == "wrong-key" ? new byte[] { 1 } : new byte[] { 2 });
        });
        Assert.That(error!.StatusCode, Is.EqualTo(expected));
        error = Assert.Throws<UaException>(() => configuration.ApplyChanges()); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
        configuration.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType); configuration.ApplyChanges();
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        Assert.That(configuration.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType), Is.Not.Empty);
    }

    /// <summary>本地文件租约、原子替换失败及真实实例重启共同核对证书和私钥恢复，没有静默内存回退。</summary>
    [Test]
    public async Task CertificateStoreRestoresTheAppliedIdentityAndFailedReplacementCanBeRetried()
    {
        using var fixture = new SecurityHandshakeFixture(); using var next = fixture.Certificates.CreateApplication(SecurityHandshakeFixture.ServerUri);
        var directory = Directory.CreateTempSubdirectory("TOpcUa-server-").FullName;
        var path = Path.Combine(directory, "application.json");
        var options = new UaServerConfigurationOptions { CertificateFile = path, CertificatePassword = "local-fixture-password" };
        var pfx = next.Export(X509ContentType.Pkcs12);
        try
        {
            await using (var first = Server(fixture))
            {
                var configuration = first.EnableServerConfiguration(options);
                await using var collision = Server(fixture);
                Assert.Throws<IOException>(() => collision.EnableServerConfiguration(options)); Assert.That(collision.Configuration, Is.Null);
                await first.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
                configuration.UpdateCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, next.RawData, new[] { fixture.Certificates.Issuer.RawData }, "PFX", pfx);
                Directory.CreateDirectory(path);
                var error = Assert.Throws<UaException>(() => configuration.ApplyChanges()); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
                Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
                Directory.Delete(path);
                error = Assert.Throws<UaException>(() => configuration.ApplyChanges()); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
                configuration.UpdateCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, next.RawData, new[] { fixture.Certificates.Issuer.RawData }, "PFX", pfx);
                configuration.ApplyChanges(); Assert.That(File.Exists(path), Is.True);
                Assert.That(Directory.GetFiles(directory, "*.tmp"), Is.Empty);
            }
            await using var restored = Server(fixture); var recovered = restored.EnableServerConfiguration(options);
            await restored.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
            Assert.That(recovered.GetCertificates().Certificates.Single(), Is.EqualTo(next.RawData));
            var csr = recovered.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType);
            using var key = next.GetRSAPublicKey();
            Assert.That(CertificateRequest.LoadSigningRequest(csr, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.Default, RSASignaturePadding.Pkcs1).PublicKey.ExportSubjectPublicKeyInfo(),
                Is.EqualTo(key!.ExportSubjectPublicKeyInfo()));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>测试服务器显式提供独立安全配置，不创建默认管理员或后台配置服务。</summary>
    internal static UaServer Server(SecurityHandshakeFixture fixture, MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt, string policy = UaSecurityPolicies.Basic256Sha256)
        => new(SecurityHandshakeFixture.ServerUri, fixture.Clock) { Security = fixture.ServerOptions(mode, policyUri: policy) };

    /// <summary>新证书连接保留客户端独立身份及同一CA信任，管理身份由服务器另行明确授予。</summary>
    internal static UaClient Client(SecurityHandshakeFixture fixture, X509Certificate2? serverCertificate = null,
        MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt, string policy = UaSecurityPolicies.Basic256Sha256, string? name = "admin")
        => new()
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = serverCertificate == null ? fixture.ClientOptions(mode, policy) : new()
            {
                SecurityMode = mode,
                SecurityPolicyUri = policy,
                ApplicationCertificate = fixture.ClientCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(fixture.ClientCertificate, fixture.Certificates.Issuer),
                ServerCertificate = CertificateFixture.EncodeChain(serverCertificate, fixture.Certificates.Issuer),
                ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
                CertificateValidator = fixture.Validator
            },
            UserIdentity = name == null ? null : new() { UserName = name, PasswordUtf8 = UaUserCredential.Utf8.GetBytes(UserManagementTests.InitialPassword) }
        };

    /// <summary>激活后才进入管理方法，不能把TCP成功误记为权限正确。</summary>
    internal static async Task Open(UaClient client, string endpoint, CancellationToken token) { await client.ConnectAsync(endpoint, token); await client.OpenSessionAsync(token); }

    /// <summary>本地服务替身仍通过正式AddressSpace方法验证，只在完整响应边界注入坏包。</summary>
    internal static IUaServiceTransport Local(UaServer server, Func<IUaServiceResponse, IUaServiceResponse>? transform = null)
        => new UaTypeDiscoveryTransport(async (request, token) =>
        {
            IUaServiceResponse response = request switch
            {
                TranslateBrowsePathsToNodeIdsRequest paths => new TranslateBrowsePathsToNodeIdsResponse { ResponseHeader = new(), Results = paths.BrowsePaths!.Select(server.AddressSpace.Translate).ToArray() },
                ReadRequest read => new ReadResponse
                {
                    ResponseHeader = new(),
                    Results = read.NodesToRead!.Select(item => server.AddressSpace.TryGetNode(item.NodeId, out var node)
                    ? node!.Read(item.AttributeId) : new UaDataValue(default, UaStatusCodes.BadNodeIdUnknown)).ToArray()
                },
                CallRequest call => new CallResponse { ResponseHeader = new(), Results = new[] { await server.AddressSpace.CallAsync(call.MethodsToCall![0], token) } },
                _ => throw new InvalidOperationException("Unexpected server configuration request.")
            };
            return transform?.Invoke(response) ?? response;
        });
}
