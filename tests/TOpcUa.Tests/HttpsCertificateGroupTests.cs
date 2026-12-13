using System;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Https;
using TOpcUa.Protocol;
using TOpcUa.Verification;

using TouchSocket.Http;

namespace TOpcUa.Tests;

/// <summary>独立HTTPS组经正式配置、真实TLS及磁盘重启验证，不能仅靠节点模型冒充运行时支持。</summary>
public sealed class HttpsCertificateGroupTests
{
    /// <summary>未配置TLS身份时仅有标准声明，启用后普通无URI服务器叶具有准确Purpose、类型和独立目录。</summary>
    [Test]
    public async Task OptionalGroupUsesATlsIdentityWithoutAnApplicationUri()
    {
        using var fixture = new HttpsCertificateGroupFixture();
        await using (var disabled = fixture.CreateServer())
        {
            var configuration = disabled.EnableServerConfiguration();
            Assert.That(configuration.HttpsTrustList, Is.Null);
            Assert.That(disabled.AddressSpace.TryGetNode(UaServerConfigurationIds.DefaultHttpsGroup, out _), Is.False);
            Assert.That(disabled.AddressSpace.TryGetNode(UaTrustListIds.HttpsDeclaration, out _), Is.True);
        }
        await using var server = fixture.CreateServer(); var enabled = server.EnableServerConfiguration(fixture.Options());
        Assert.That(enabled.GetCertificates(UaServerConfigurationIds.DefaultHttpsGroup).Certificates.Single(), Is.EqualTo(fixture.Initial.RawData));
        Assert.That(enabled.HttpsTrustList!.Read().TrustedCertificates, Is.EquivalentTo(new[] { fixture.FirstClient.RawData, fixture.SecondClient.RawData }));
        Assert.That(server.AddressSpace.TryGetNode(UaServerConfigurationIds.HttpsPurpose, out var purpose), Is.True);
        Assert.That(server.AddressSpace.TryGetNode(UaServerConfigurationIds.HttpsCertificateTypes, out var types), Is.True);
        Assert.That(purpose!.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(UaServerConfigurationIds.HttpsCertificateType));
        Assert.That(types!.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new[] { UaServerConfigurationIds.HttpsCertificateType }));
        var declaration = await server.AddressSpace.CallAsync(new()
        {
            ObjectId = UaServerConfigurationIds.DefaultHttpsGroupDeclaration,
            MethodId = UaServerConfigurationIds.HttpsDeclarationGetRejectedListId
        });
        Assert.That(declaration.StatusCode, Is.EqualTo(UaStatusCodes.BadNotExecutable));
    }

    /// <summary>错误更新不能占有事务或覆盖已有合法候选，HTTPS必须验证附带签发者及准确私钥。</summary>
    [TestCase("type")]
    [TestCase("wrong-key")]
    [TestCase("self-signed-issuer")]
    [TestCase("trailing-leaf")]
    [TestCase("issuer-budget")]
    public async Task InvalidHttpsUpdatesPreserveTheStagedIdentity(string fault)
    {
        using var fixture = new HttpsCertificateGroupFixture(); await using var server = fixture.CreateServer();
        var configuration = server.EnableServerConfiguration(fixture.Options()); Stage(configuration, fixture.Next);
        var before = configuration.GetTransactionDiagnostics();
        var type = fault == "type" ? UaServerConfigurationIds.RsaSha256ApplicationCertificateType : UaServerConfigurationIds.HttpsCertificateType;
        var encoded = fault == "trailing-leaf" ? fixture.Next.RawData.Concat(new byte[] { 0 }).ToArray() : fixture.Next.RawData;
        var issuers = fault == "self-signed-issuer" ? new[] { fixture.Initial.RawData }
            : fault == "issuer-budget" ? Enumerable.Repeat(fixture.Initial.RawData, 17).ToArray() : null;
        var pfx = (fault == "wrong-key" ? fixture.Initial : fixture.Next).Export(X509ContentType.Pkcs12);
        try
        {
            var error = Assert.Throws<UaException>(() => configuration.UpdateCertificate(UaServerConfigurationIds.DefaultHttpsGroup, type, encoded, issuers, "PFX", pfx));
            Assert.That(error!.StatusCode, Is.EqualTo(fault is "type" or "issuer-budget" ? UaStatusCodes.BadInvalidArgument
                : fault is "self-signed-issuer" or "trailing-leaf" ? UaStatusCodes.BadCertificateInvalid : UaStatusCodes.BadSecurityChecksFailed));
            Assert.That(configuration.GetTransactionDiagnostics().StartTime, Is.EqualTo(before.StartTime));
            await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint()); configuration.ApplyChanges();
            Assert.That(configuration.GetCertificates(UaServerConfigurationIds.DefaultHttpsGroup).Certificates.Single(), Is.EqualTo(fixture.Next.RawData));
            Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.Application.ServerCertificate.RawData));
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    /// <summary>各组CSR密钥不能互相接管，新HTTPS公钥签发后仅在Apply生效，取消不改变原身份。</summary>
    [Test]
    public async Task SigningRequestRetainsItsOwnKeyAndCancelLeavesTheActiveIdentity()
    {
        using var fixture = new HttpsCertificateGroupFixture(); await using var server = fixture.CreateServer();
        var configuration = server.EnableServerConfiguration(fixture.Options()); var group = UaServerConfigurationIds.DefaultHttpsGroup;
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
        var request = configuration.CreateSigningRequest(group, UaServerConfigurationIds.HttpsCertificateType, regeneratePrivateKey: true,
            nonce: RandomNumberGenerator.GetBytes(SHA256.HashSizeInBytes));
        var csr = CertificateRequest.LoadSigningRequest(request, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions, RSASignaturePadding.Pkcs1);
        Assert.That(csr.PublicKey.ExportSubjectPublicKeyInfo(), Is.Not.EqualTo(fixture.Initial.PublicKey.ExportSubjectPublicKeyInfo()));
        using var issued = csr.Create(fixture.Application.Certificates.Issuer, CertificateFixture.Now.AddHours(-1), CertificateFixture.Now.AddHours(12), RandomNumberGenerator.GetBytes(16));
        configuration.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, regeneratePrivateKey: true,
            nonce: RandomNumberGenerator.GetBytes(SHA256.HashSizeInBytes));
        Assert.That(configuration.UpdateCertificate(group, UaServerConfigurationIds.HttpsCertificateType, issued.RawData,
            new[] { fixture.Application.Certificates.Issuer.RawData, fixture.Application.Certificates.Root.RawData }), Is.True);
        Assert.That(configuration.GetTransactionDiagnostics().AffectedCertificateGroups,
            Is.EquivalentTo(new[] { group, UaServerConfigurationIds.DefaultApplicationGroup }));
        configuration.CancelChanges();
        Assert.That(configuration.GetCertificates(group).Certificates.Single(), Is.EqualTo(fixture.Initial.RawData));
        Assert.That(configuration.GetTransactionDiagnostics().IsActive, Is.False);
    }

    /// <summary>仅删除仍被引用的TLS槽不能提交；同事务生成的自签叶无应用URI且带真实指定主机。</summary>
    [Test]
    public async Task DeleteAndSelfSignedUseTheHttpsSlotWithoutChangingTheApplication()
    {
        using var fixture = new HttpsCertificateGroupFixture(); await using var server = fixture.CreateServer();
        var configuration = server.EnableServerConfiguration(fixture.Options()); var group = UaServerConfigurationIds.DefaultHttpsGroup;
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
        configuration.DeleteCertificate(group, UaServerConfigurationIds.HttpsCertificateType);
        var error = Assert.Throws<UaException>(() => configuration.ApplyChanges());
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(configuration.GetCertificates(group).Certificates.Single(), Is.EqualTo(fixture.Initial.RawData));
        configuration.DeleteCertificate(group, UaServerConfigurationIds.HttpsCertificateType);
        var invalid = Assert.Throws<UaException>(() => configuration.CreateSelfSignedCertificate(group, UaServerConfigurationIds.HttpsCertificateType,
            "CN=other.example", new[] { "localhost" }));
        Assert.That(invalid!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        var bytes = configuration.CreateSelfSignedCertificate(group, UaServerConfigurationIds.HttpsCertificateType, "CN=localhost", new[] { "localhost" });
        using var certificate = X509CertificateLoader.LoadCertificate(bytes);
        Assert.That(certificate.MatchesHostname("localhost", false, false), Is.True);
        Assert.That(certificate.GetNameInfo(X509NameType.UrlName, false), Is.Empty);
        configuration.ApplyChanges();
        Assert.That(configuration.GetCertificates(group).Certificates.Single(), Is.EqualTo(bytes));
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.Application.ServerCertificate.RawData));
    }

    /// <summary>两份私钥和独立TLS目录同文件原子提交，失败不覆盖文件，重启恢复真实身份及准确信任。</summary>
    [Test]
    public async Task StoredTlsIdentityAndDirectoryRecoverAtomicallyAndFailedApplyRollsBack()
    {
        using var fixture = new HttpsCertificateGroupFixture();
        using var nextApplication = fixture.Application.Certificates.CreateApplication(SecurityHandshakeFixture.ServerUri);
        var folder = Path.Combine(Path.GetTempPath(), "https-group-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "certificates.json");
        try
        {
            await using (var server = fixture.CreateServer(users: true))
            {
                var configuration = server.EnableServerConfiguration(fixture.Options(file) with { EnableUserTokenGroup = true }); await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
                Stage(configuration, fixture.Next); configuration.HttpsTrustList!.RemoveCertificate(fixture.FirstClient.Thumbprint, true);
                configuration.UserTokenTrustList!.RemoveCertificate(fixture.SecondClient.Thumbprint, true);
                var applicationPfx = nextApplication.Export(X509ContentType.Pkcs12);
                try
                {
                    configuration.UpdateCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType,
                    nextApplication.RawData, privateKeyFormat: "PFX", privateKey: applicationPfx);
                }
                finally { CryptographicOperations.ZeroMemory(applicationPfx); }
                configuration.ApplyChanges(); var before = File.ReadAllBytes(file);
                Stage(configuration, fixture.Initial); configuration.HttpsTrustList.RemoveCertificate(fixture.SecondClient.Thumbprint, true);
                using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var error = Assert.Throws<UaException>(() => configuration.ApplyChanges());
                    Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
                }
                Assert.That(File.ReadAllBytes(file), Is.EqualTo(before));
                Assert.That(configuration.GetCertificates(UaServerConfigurationIds.DefaultHttpsGroup).Certificates.Single(), Is.EqualTo(fixture.Next.RawData));
                Assert.That(configuration.HttpsTrustList.Read().TrustedCertificates!.Single(), Is.EqualTo(fixture.SecondClient.RawData));
            }
            await using var restored = fixture.CreateServer(users: true); var loaded = restored.EnableServerConfiguration(fixture.Options(file) with { EnableUserTokenGroup = true });
            await restored.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
            Assert.That(loaded.GetCertificates(UaServerConfigurationIds.DefaultHttpsGroup).Certificates.Single(), Is.EqualTo(fixture.Next.RawData));
            Assert.That(loaded.HttpsTrustList!.Read().TrustedCertificates!.Single(), Is.EqualTo(fixture.SecondClient.RawData));
            Assert.That(loaded.UserTokenTrustList!.Read().TrustedCertificates!.Single(), Is.EqualTo(fixture.FirstClient.RawData));
            Assert.That(loaded.GetCertificates().Certificates.Single(), Is.EqualTo(nextApplication.RawData));
        }
        finally { Directory.Delete(folder, true); }
    }

    /// <summary>实际TouchSocket握手在暂存和取消期间保留旧叶，Apply后新连接得到新叶且旧连接在宽限后退出。</summary>
    [Test]
    public async Task RealTlsHandshakeUsesOnlyTheCommittedCertificateAndRetiresOldConnections()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30)); using var fixture = new HttpsCertificateGroupFixture();
        await using var server = fixture.CreateServer(); var configuration = server.EnableServerConfiguration(fixture.Options());
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), budget.Token);
        await using var host = new HttpsTlsHost(configuration);
        var observed = new TaskCompletionSource<UaHttpsSessionClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Run(async (session, context) => { observed.TrySetResult(session); await context.Response.SetContent("ready").AnswerAsync(); });
        await host.StartAsync(budget.Token); await using var first = new HttpsWireConnection();
        await first.ConnectAsync(host.Address, fixture.Initial, budget.Token); await Request(first, host.Address, budget.Token);
        var originalSession = await observed.Task.WaitAsync(budget.Token);
        Stage(configuration, fixture.Next);
        await using (var staged = new HttpsWireConnection())
        { await staged.ConnectAsync(host.Address, fixture.Initial, budget.Token); await Request(staged, host.Address, budget.Token); }
        configuration.CancelChanges(); await Request(first, host.Address, budget.Token);
        Stage(configuration, fixture.Next); configuration.ApplyChanges();
        await using var successor = new HttpsWireConnection();
        await successor.ConnectAsync(host.Address, fixture.Next, budget.Token); await Request(successor, host.Address, budget.Token);
        await Assert.ThrowsAsync<TaskCanceledException>(async () => await Task.Delay(Timeout.Infinite, originalSession.ClosedToken).WaitAsync(budget.Token));
        Assert.That(originalSession.ClosedToken.IsCancellationRequested, Is.True);
        await Request(successor, host.Address, budget.Token);
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.Application.ServerCertificate.RawData));
    }

    /// <summary>独立TLS目录暂存不撤权，提交后只关闭被撤销客户端并登记本组拒绝，另一主体保持正常HTTP业务。</summary>
    [Test]
    public async Task RealMutualTlsConsumesItsOwnDirectoryAndPreservesTrustedSuccessors()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(35)); using var fixture = new HttpsCertificateGroupFixture();
        await using var server = fixture.CreateServer(); var configuration = server.EnableServerConfiguration(fixture.Options(requestClient: true));
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), budget.Token);
        await using var host = new HttpsTlsHost(configuration);
        var observed = new TaskCompletionSource<UaHttpsSessionClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Run(async (session, context) =>
        {
            Assert.That(session.TlsClientCertificate.IsEmpty, Is.False);
            if (session.TlsClientCertificate.Span.SequenceEqual(fixture.FirstClient.RawDataMemory.Span)) observed.TrySetResult(session);
            await context.Response.SetContent("ready").AnswerAsync();
        });
        await host.StartAsync(budget.Token);
        await using var first = new HttpsWireConnection(); await first.ConnectAsync(host.Address, fixture.Initial, budget.Token, fixture.FirstClient);
        await Request(first, host.Address, budget.Token); var original = await observed.Task.WaitAsync(budget.Token);
        await using var second = new HttpsWireConnection(); await second.ConnectAsync(host.Address, fixture.Initial, budget.Token, fixture.SecondClient);
        await Request(second, host.Address, budget.Token);
        configuration.HttpsTrustList!.RemoveCertificate(fixture.FirstClient.Thumbprint, true); await Request(first, host.Address, budget.Token);
        configuration.ApplyChanges();
        await Assert.ThrowsAsync<TaskCanceledException>(async () => await Task.Delay(Timeout.Infinite, original.ClosedToken).WaitAsync(budget.Token));
        Assert.That(original.ClosedToken.IsCancellationRequested, Is.True); await Request(second, host.Address, budget.Token);
        var result = await server.AddressSpace.CallAsync(new()
        {
            ObjectId = UaServerConfigurationIds.DefaultHttpsGroup,
            MethodId = UaServerConfigurationIds.HttpsInstanceGetRejectedListId
        }, budget.Token);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((byte[][])result.OutputArguments!.Single().Value!, Has.One.EqualTo(fixture.FirstClient.RawData));
        var application = await server.AddressSpace.CallAsync(new()
        {
            ObjectId = UaServerConfigurationIds.DefaultApplicationGroup,
            MethodId = UaServerConfigurationIds.InstanceGetRejectedListId
        }, budget.Token);
        Assert.That((byte[][])application.OutputArguments!.Single().Value!, Is.Empty);
        await using var successor = new HttpsWireConnection(); await successor.ConnectAsync(host.Address, fixture.Initial, budget.Token, fixture.SecondClient);
        await Request(successor, host.Address, budget.Token);
    }

    /// <summary>离线完整签发链使用独立CA名称隔离平台证书查找，实际TLS必须发送中间CA，客户端只显式信任根且禁止下载。</summary>
    [Test]
    public async Task NativeTlsSendsTheConfiguredIntermediateChain()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25)); using var fixture = new HttpsCertificateGroupFixture();
        var start = DateTimeOffset.UtcNow.AddDays(-1); var end = CertificateFixture.Now.AddYears(2);
        var identity = Guid.NewGuid().ToString("N");
        using var root = CertificateFixture.CreateAuthority(null, "CN=TLS Push Root " + identity, notBefore: start, notAfter: end);
        using var issuer = CertificateFixture.CreateAuthority(root, "CN=TLS Push Intermediate " + identity, notBefore: start, notAfter: end.AddDays(-1));
        using var certificate = fixture.Application.Certificates.CreateApplication(uri: null, host: "localhost", client: false,
            notBefore: start, notAfter: end.AddDays(-2), issuer: issuer);
        await using var server = fixture.CreateServer(); var configuration = server.EnableServerConfiguration(fixture.Options());
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), budget.Token);
        var pfx = certificate.Export(X509ContentType.Pkcs12);
        try
        {
            configuration.UpdateCertificate(UaServerConfigurationIds.DefaultHttpsGroup, UaServerConfigurationIds.HttpsCertificateType,
            certificate.RawData, new[] { issuer.RawData, root.RawData }, "PFX", pfx);
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
        configuration.ApplyChanges();
        await using var host = new HttpsTlsHost(configuration); host.Run(async (_, context) => await context.Response.SetContent("ready").AnswerAsync());
        await host.StartAsync(budget.Token);
        using var socket = new TcpClient(); await socket.ConnectAsync(host.Address.Host, host.Address.Port, budget.Token);
        using var capture = new TlsCertificateCaptureStream(socket.GetStream());
        var sawIssuer = false;
        await using var tls = new SslStream(capture, true, (_, leaf, chain, errors) =>
        {
            if (leaf == null || chain == null || (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0) return false;
            foreach (var item in chain.ChainElements) sawIssuer |= item.Certificate.RawDataMemory.Span.SequenceEqual(issuer.RawDataMemory.Span);
            using var explicitChain = new X509Chain(); explicitChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            explicitChain.ChainPolicy.CustomTrustStore.Add(root); explicitChain.ChainPolicy.DisableCertificateDownloads = true;
            explicitChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            foreach (var item in chain.ChainElements) explicitChain.ChainPolicy.ExtraStore.Add(item.Certificate);
            using var peer = X509CertificateLoader.LoadCertificate(leaf.GetRawCertData());
            return sawIssuer && explicitChain.Build(peer);
        });
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = host.Address.Host,
            EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12
        }, budget.Token);
        Assert.That(sawIssuer, Is.True);
        var sent = capture.ReadCertificates();
        Assert.That(sent, Is.Not.Empty);
        Assert.That(sent[0], Is.EqualTo(certificate.RawData));
        Assert.That(sent.Skip(1), Has.One.EqualTo(issuer.RawData));
    }

    /// <summary>增强HTTPS证明必须使用该条真实TLS连接的轮换叶，客户端全新绑定后能建立会话并读写真实数据。</summary>
    [Test]
    public async Task EnhancedApplicationProofUsesTheActualRotatedTlsLeaf()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(35)); using var tlsFixture = new HttpsCertificateGroupFixture();
        await using var fixture = new HttpsEnhancedFixture(UaSecurityPolicies.RSA_DH_AesGcm);
        var configuration = fixture.Server.Server.EnableServerConfiguration(new()
        {
            HttpsCertificate = new()
            {
                Certificate = tlsFixture.Initial,
                CertificateValidator = tlsFixture.Validator,
                RequestClientCertificate = true
            }
        });
        UaHttpsEndpoint? entry = null;
        await using var host = new HttpsTlsHost(configuration); host.Run((session, context) => HttpsTlsHost.HandleAsync(entry!, session, context));
        await host.StartAsync(budget.Token); var uri = new Uri(host.Address, "/ua/online-tls");
        entry = new(await fixture.Server.Server.CreateHttpsTransportAsync(uri.AbsoluteUri, new() { RequireClientCertificate = true }, budget.Token));
        foreach (var certificate in new[] { tlsFixture.Initial, tlsFixture.Next })
        {
            if (ReferenceEquals(certificate, tlsFixture.Next)) { Stage(configuration, certificate); configuration.ApplyChanges(); }
            var binding = new UaHttpsTlsBinding(uri, certificate, tlsFixture.FirstClient);
            using var http = new UaHttpsConnectionPool(uri, new()
            {
                ClientCertificate = tlsFixture.FirstClient,
                TrustedRoot = certificate,
                ServerCertificateValidation = binding.ValidateServerCertificate
            });
            await using var client = new UaHttpsClient(uri, http, fixture.Options(UserTokenType.UserName) with { TlsBinding = binding });
            await client.OpenSessionAsync(budget.Token);
            Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), budget.Token)), Is.EqualTo(10));
            await client.CloseSessionAsync(budget.Token);
        }
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerApplication.RawData));
    }

    /// <summary>在线组缺少本次TLS服务器叶时拒绝增强证明，即使入口仍保留旧固定叶也不能冒充实际连接。</summary>
    [Test]
    public async Task EnhancedProofRejectsAMissingActualTlsLeaf()
    {
        using var tls = new HttpsCertificateGroupFixture(); await using var fixture = new HttpsEnhancedFixture(UaSecurityPolicies.RSA_DH_AesGcm);
        using var certificate = tls.Application.Certificates.CreateApplication(uri: null, host: CertificateFixture.HostName,
            client: false, server: true, selfSigned: true);
        fixture.Server.Server.EnableServerConfiguration(tls.Options() with
        {
            HttpsCertificate = new()
            {
                Certificate = certificate,
                CertificateValidator = tls.Validator
            }
        });
        await fixture.StartAsync(); Assert.That(fixture.ValidateTls(), Is.True);
        using var http = fixture.Server.CreateClient(); await using var client = new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, fixture.Options());
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(fixture.Server.Budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        var response = await client.GetEndpointsAsync(new() { EndpointUrl = HttpsEnhancedFixture.Endpoint.AbsoluteUri }, fixture.Server.Budget.Token);
        Assert.That(response.Endpoints!.Single().ServerCertificate, Is.Not.Empty);
    }

    /// <summary>真实mTLS客户端可以使用EC签名叶，HTTPS服务器槽的RSA类型不能错误限制独立客户端目录。</summary>
    [TestCase("P256")]
    [TestCase("P384")]
    public async Task MutualTlsAcceptsATrustedEllipticClient(string curve)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new HttpsCertificateGroupFixture();
        using var certificate = fixture.CreateEllipticTlsClient(curve == "P256" ? ECCurve.NamedCurves.nistP256 : ECCurve.NamedCurves.nistP384);
        var validator = new UaCertificateValidator(new() { TrustedCertificates = new[] { certificate }, CheckRevocation = false, TimeProvider = fixture.Application.Clock });
        await using var server = fixture.CreateServer(); var configuration = server.EnableServerConfiguration(fixture.Options() with
        {
            HttpsCertificate = new() { Certificate = fixture.Initial, CertificateValidator = validator, RequestClientCertificate = true }
        });
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), budget.Token);
        ReadOnlyMemory<byte> observed = default;
        await using var host = new HttpsTlsHost(configuration); host.Run(async (session, context) =>
        {
            observed = session.TlsClientCertificate; await context.Response.SetContent("ready").AnswerAsync();
        });
        await host.StartAsync(budget.Token);
        await using var wire = new HttpsWireConnection(); await wire.ConnectAsync(host.Address, fixture.Initial, budget.Token, certificate);
        await Request(wire, host.Address, budget.Token);
        Assert.That(observed.ToArray(), Is.EqualTo(certificate.RawData));
        Assert.That(configuration.GetRejectedList(), Is.Empty);
    }

    /// <summary>初始配置和恢复不能把未完整校验的TLS签发链交给原生握手，失败后仍可正常启用合法身份。</summary>
    [TestCase("missing-chain")]
    [TestCase("foreign-root")]
    [TestCase("ca-leaf")]
    [TestCase("client-only")]
    public async Task InvalidInitialTlsIdentityDoesNotInstallAPartialGroup(string fault)
    {
        using var fixture = new HttpsCertificateGroupFixture(); await using var server = fixture.CreateServer();
        using var certificate = fixture.Application.Certificates.CreateApplication(uri: null, authority: fault == "ca-leaf",
            server: fault != "client-only", client: true, selfSigned: fault is "ca-leaf" or "client-only");
        var chain = fault == "foreign-root" ? CertificateFixture.EncodeChain(certificate, fixture.Application.Certificates.Root) : certificate.RawData;
        var error = Assert.Throws<UaException>(() => server.EnableServerConfiguration(fixture.Options() with
        {
            HttpsCertificate = new() { Certificate = certificate, CertificateChain = chain, CertificateValidator = fixture.Validator }
        }));
        var expected = fault switch
        {
            "ca-leaf" or "client-only" => UaStatusCodes.BadCertificateUseNotAllowed,
            "foreign-root" => UaStatusCodes.BadCertificateInvalid,
            _ => UaStatusCodes.BadCertificateChainIncomplete
        };
        Assert.That(error!.StatusCode, Is.EqualTo(expected));
        Assert.That(server.Configuration, Is.Null); Assert.That(server.AddressSpace.TryGetNode(UaServerConfigurationIds.DefaultHttpsGroup, out _), Is.False);
        var configuration = server.EnableServerConfiguration(fixture.Options()); await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
        Assert.That(configuration.GetCertificates(UaServerConfigurationIds.DefaultHttpsGroup).Certificates.Single(), Is.EqualTo(fixture.Initial.RawData));
    }

    /// <summary>两个同名管理员仍按真实Session隔离TLS事务，HTTPS写句柄阻止三目录提交并在关闭后恢复。</summary>
    [Test]
    public async Task RemoteTlsTransactionAndWriterAdmissionUseTheSharedOwner()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25)); using var fixture = new HttpsCertificateGroupFixture();
        await using var server = fixture.CreateServer(); var configuration = server.EnableServerConfiguration(fixture.Options());
        server.EnableUserManagement(UserManagementTests.Options()).AddUser("admin", UserManagementTests.InitialPassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, budget.Token);
        await using var owner = ServerConfigurationTests.Client(fixture.Application); await ServerConfigurationTests.Open(owner, endpoint, budget.Token);
        await using var foreign = ServerConfigurationTests.Client(fixture.Application); await ServerConfigurationTests.Open(foreign, endpoint, budget.Token);
        var remote = new UaServerConfigurationClient(owner); var other = new UaServerConfigurationClient(foreign);
        var pfx = fixture.Next.Export(X509ContentType.Pkcs12);
        try
        {
            await remote.UpdateCertificateAsync(UaServerConfigurationIds.DefaultHttpsGroup, UaServerConfigurationIds.HttpsCertificateType,
            fixture.Next.RawData, issuerCertificates: null, privateKeyFormat: "PFX", privateKey: pfx, cancellationToken: budget.Token);
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
        var error = await Assert.ThrowsAsync<UaException>(async () => await other.ApplyChangesAsync(budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        error = await Assert.ThrowsAsync<UaException>(async () => await other.CreateSigningRequestAsync(
            UaServerConfigurationIds.DefaultHttpsGroup, UaServerConfigurationIds.HttpsCertificateType,
            "CN=competing-tls-owner", true, null, budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTransactionPending));
        var directory = new UaTrustListClient(owner, UaTrustListIds.HttpsInstance);
        var handle = await directory.Files.OpenFileAsync(directory.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, budget.Token);
        error = await Assert.ThrowsAsync<UaException>(async () => await remote.ApplyChangesAsync(budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(configuration.GetTransactionDiagnostics().IsActive, Is.True);
        await directory.Files.CloseFileAsync(directory.NodeId, handle, budget.Token); await remote.ApplyChangesAsync(budget.Token);
        Assert.That((await remote.GetCertificatesAsync(UaServerConfigurationIds.DefaultHttpsGroup, budget.Token)).Certificates.Single(), Is.EqualTo(fixture.Next.RawData));
        Assert.That(configuration.HttpsTrustList!.OpenCount, Is.Zero);
        Assert.That((await remote.ReadTransactionDiagnosticsAsync(budget.Token)).AffectedCertificateGroups, Is.EqualTo(new[] { UaServerConfigurationIds.DefaultHttpsGroup }));
    }

    /// <summary>更新只传入独立PFX暂存，调用后立刻清零测试缓冲，产品不得继续借用私钥字节。</summary>
    private static void Stage(UaServerConfiguration configuration, X509Certificate2 certificate)
    {
        var pfx = certificate.Export(X509ContentType.Pkcs12);
        try
        {
            Assert.That(configuration.UpdateCertificate(UaServerConfigurationIds.DefaultHttpsGroup, UaServerConfigurationIds.HttpsCertificateType,
            certificate.RawData, privateKeyFormat: "PFX", privateKey: pfx), Is.True);
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    /// <summary>复用同一真实TLS连接发送可保活请求，完整HTTP响应证明业务已经到达并正常发送。</summary>
    private static async Task Request(HttpsWireConnection connection, Uri address, CancellationToken token)
    {
        await connection.SendAsync("GET /probe HTTP/1.1\r\nHost: " + address.Authority + "\r\nContent-Length: 0\r\n\r\n", token);
        var response = await connection.ReadResponseAsync(token);
        Assert.That(response.Header, Does.StartWith("HTTP/1.1 200")); Assert.That(System.Text.Encoding.UTF8.GetString(response.Body), Is.EqualTo("ready"));
    }
}
