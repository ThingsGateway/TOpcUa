using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>标准信任目录通过真实安全TCP验证选择位、分块更新、信任生效、文件资源和错误回滚。</summary>
public sealed class TrustListTests
{
    /// <summary>远端十个继承/扩展方法共同验证准确布局，分块写入在ApplyChanges前不能改变握手信任。</summary>
    [Test]
    public async Task MaskedRoundTripAndAllTenMethodsKeepStagedTrustSeparateFromActiveValidation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)); using var fixture = new SecurityHandshakeFixture();
        using var additional = CertificateFixture.CreateAuthority(null, "CN=Additional Trust Root");
        await using var server = Server(fixture); var configuration = server.EnableServerConfiguration(); ConfigureUsers(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token);
        var remote = new UaTrustListClient(admin, blockSize: 113); var original = await remote.ReadAsync(cancellationToken: timeout.Token);
        Assert.That(original.TrustedCertificates!.Single(), Is.EqualTo(fixture.Certificates.Root.RawData));
        Assert.That(original.IssuerCertificates!.Single(), Is.EqualTo(fixture.Certificates.Issuer.RawData)); Assert.That(configuration.TrustList.OpenCount, Is.Zero);
        var selected = await remote.ReadAsync((uint)TrustListMasks.IssuerCertificates, timeout.Token);
        Assert.That(selected.TrustedCertificates, Is.Null); Assert.That(selected.TrustedCrls, Is.Null); Assert.That(selected.IssuerCertificates, Is.EqualTo(original.IssuerCertificates));
        var none = await remote.ReadAsync((uint)TrustListMasks.None, timeout.Token); Assert.That(none.TrustedCertificates, Is.Null); Assert.That(none.IssuerCertificates, Is.Null);
        var handle = await remote.Files.OpenFileAsync(remote.NodeId, UaFileOpenMode.Read, timeout.Token);
        var first = await remote.Files.ReadFileAsync(remote.NodeId, handle, 17, timeout.Token);
        Assert.That(await remote.Files.GetPositionAsync(remote.NodeId, handle, timeout.Token), Is.EqualTo(17));
        await remote.Files.SetPositionAsync(remote.NodeId, handle, 0, timeout.Token);
        Assert.That(await remote.Files.ReadFileAsync(remote.NodeId, handle, 17, timeout.Token), Is.EqualTo(first));
        await remote.Files.CloseFileAsync(remote.NodeId, handle, timeout.Token);
        await remote.AddCertificateAsync(additional.RawData, true, timeout.Token); await remote.AddCertificateAsync(additional.RawData, true, timeout.Token);
        Assert.That(configuration.TrustList.Read().TrustedCertificates, Has.Length.EqualTo(2));
        Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Has.Length.EqualTo(1));
        await new UaServerConfigurationClient(admin).ApplyChangesAsync(timeout.Token);
        Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Has.Length.EqualTo(2));
        await remote.RemoveCertificateAsync(additional.Thumbprint.ToLowerInvariant(), true, timeout.Token);
        Assert.That(await remote.WriteAsync(new TrustListDataType
        {
            SpecifiedLists = (uint)TrustListMasks.TrustedCertificates,
            TrustedCertificates = new[] { fixture.Certificates.Root.RawData, additional.RawData }
        }, timeout.Token), Is.True);
        var updated = await remote.ReadAsync(cancellationToken: timeout.Token);
        Assert.That(updated.IssuerCertificates, Is.EqualTo(original.IssuerCertificates)); Assert.That(updated.TrustedCrls, Is.EqualTo(original.TrustedCrls));
        await new UaServerConfigurationClient(admin).ApplyChangesAsync(timeout.Token); Assert.That(configuration.TrustList.OpenCount, Is.Zero);
        Assert.That(configuration.TrustList.CloseFailureCount, Is.Zero); Assert.That(admin.Channel!.ClosedToken.IsCancellationRequested, Is.False);
    }

    /// <summary>移除根信任提交后关闭原失信通道；只恢复根仍缺撤销证据，补齐CRL后新连接通过真实协议。</summary>
    [Test]
    public async Task RemovingTrustedRootRetiresExistingPeerAndRejectsNewHandshakeUntilTrustIsRestored()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); using var fixture = new SecurityHandshakeFixture();
        await using var server = Server(fixture); var configuration = server.EnableServerConfiguration(); ConfigureUsers(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token);
        var closed = admin.Channel!.ClosedToken; var remote = new UaTrustListClient(admin);
        Assert.That(await remote.WriteAsync(new()
        {
            SpecifiedLists = (uint)TrustListMasks.IssuerCertificates,
            IssuerCertificates = new[] { fixture.Certificates.Issuer.RawData, fixture.Certificates.Root.RawData }
        }, timeout.Token), Is.True);
        await remote.RemoveCertificateAsync(fixture.Certificates.Root.Thumbprint, true, timeout.Token);
        Assert.That(closed.IsCancellationRequested, Is.False);
        await using (var before = ServerConfigurationTests.Client(fixture)) { await ServerConfigurationTests.Open(before, endpoint, timeout.Token); }
        await new UaServerConfigurationClient(admin).ApplyChangesAsync(timeout.Token);
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); using var registration = closed.Register(() => retired.TrySetResult());
        await retired.Task.WaitAsync(timeout.Token);
        await using (var rejected = ServerConfigurationTests.Client(fixture))
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await rejected.ConnectAsync(endpoint, timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
            var validation = Assert.Throws<UaException>(() => server.CertificateValidator.ValidateChain(
                CertificateFixture.EncodeChain(fixture.ClientCertificate, fixture.Certificates.Issuer), SecurityHandshakeFixture.ClientUri));
            Assert.That(validation!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateUntrusted));
        }
        Assert.That(configuration.GetRejectedList().Single(), Is.EqualTo(fixture.ClientCertificate.RawData));
        configuration.TrustList.AddCertificate(fixture.Certificates.Root.RawData, true); configuration.ApplyChanges();
        var missingCrl = Assert.Throws<UaException>(() => server.CertificateValidator.ValidateChain(
            CertificateFixture.EncodeChain(fixture.ClientCertificate, fixture.Certificates.Issuer), SecurityHandshakeFixture.ClientUri));
        Assert.That(missingCrl!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateIssuerRevocationUnknown));
        await using (var incomplete = ServerConfigurationTests.Client(fixture))
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await incomplete.ConnectAsync(endpoint, timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
        }
        configuration.TrustList.Update(new()
        {
            SpecifiedLists = (uint)TrustListMasks.TrustedCrls,
            TrustedCrls = configuration.TrustList.Read().TrustedCrls!.Append(CertificateFixture.CreateCrl(fixture.Certificates.Root)).ToArray()
        });
        configuration.ApplyChanges();
        await using var recovered = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(recovered, endpoint, timeout.Token);
        Assert.That((await new UaTrustListClient(recovered).ReadAsync(cancellationToken: timeout.Token)).TrustedCertificates!.Single(), Is.EqualTo(fixture.Certificates.Root.RawData));
    }

    /// <summary>文件句柄只属于原Session，读写冲突和坏提交都保留合法写者，修正后可用同句柄重试。</summary>
    [Test]
    public async Task HandlesAreSessionOwnedAndMalformedCommitCanBeRepairedWithoutLosingTheWriter()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25)); using var fixture = new SecurityHandshakeFixture();
        await using var server = Server(fixture); var configuration = server.EnableServerConfiguration(); ConfigureUsers(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token);
        await using var other = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(other, endpoint, timeout.Token);
        var remote = new UaTrustListClient(admin); var foreign = new UaTrustListClient(other);
        var handle = await remote.Files.OpenFileAsync(remote.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await foreign.Files.CloseFileAsync(remote.NodeId, handle, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        error = await Assert.ThrowsAsync<UaException>(async () => await remote.OpenWithMasksAsync((uint)TrustListMasks.All, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        await remote.Files.WriteFileAsync(remote.NodeId, handle, new byte[] { 1 }, timeout.Token);
        error = await Assert.ThrowsAsync<UaException>(async () => await remote.CloseAndUpdateAsync(handle, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError)); Assert.That(configuration.TrustList.OpenCount, Is.EqualTo(1));
        await remote.Files.SetPositionAsync(remote.NodeId, handle, 0, timeout.Token);
        var bytes = UaMessageEncoding.EncodeExtension(new TrustListDataType
        {
            SpecifiedLists = (uint)TrustListMasks.TrustedCertificates,
            TrustedCertificates = new[] { fixture.Certificates.Root.RawData }
        }).Body!;
        await remote.Files.WriteFileAsync(remote.NodeId, handle, bytes, timeout.Token); Assert.That(await remote.CloseAndUpdateAsync(handle, timeout.Token), Is.True);
        Assert.That(configuration.TrustList.OpenCount, Is.Zero);
        handle = await remote.Files.OpenFileAsync(remote.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        await remote.Files.WriteFileAsync(remote.NodeId, handle, new byte[] { 2 }, timeout.Token); await remote.Files.CloseFileAsync(remote.NodeId, handle, timeout.Token);
        Assert.That((await remote.ReadAsync(cancellationToken: timeout.Token)).TrustedCertificates!.Single(), Is.EqualTo(fixture.Certificates.Root.RawData));
        handle = await remote.OpenWithMasksAsync((uint)TrustListMasks.All, timeout.Token); Assert.That(configuration.TrustList.OpenCount, Is.EqualTo(1));
        await admin.CloseSessionAsync(new() { DeleteSubscriptions = true }, timeout.Token);
        while (configuration.TrustList.OpenCount != 0) await Task.Delay(10, timeout.Token);
        Assert.That(configuration.TrustList.CloseFailureCount, Is.Zero);
    }

    /// <summary>错误选择位、坏DER/CRL和尾随字节均拒绝，原信任与合法后继不受失败影响。</summary>
    [TestCase("mask", UaStatusCodes.BadInvalidArgument)]
    [TestCase("certificate", UaStatusCodes.BadCertificateInvalid)]
    [TestCase("certificate-tail", UaStatusCodes.BadCertificateInvalid)]
    [TestCase("empty-item", UaStatusCodes.BadCertificateInvalid)]
    [TestCase("duplicate", UaStatusCodes.BadCertificateInvalid)]
    [TestCase("crl", UaStatusCodes.BadCertificateInvalid)]
    [TestCase("null-add", UaStatusCodes.BadInvalidArgument)]
    [TestCase("bad-thumbprint", UaStatusCodes.BadInvalidArgument)]
    public async Task InvalidTrustMutationPreservesTheOriginalAndAcceptsALegalSuccessor(string fault, uint expected)
    {
        using var fixture = new SecurityHandshakeFixture(); await using var server = Server(fixture); var configuration = server.EnableServerConfiguration();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint()); var original = configuration.TrustList.Read();
        var error = Assert.Throws<UaException>(() =>
        {
            if (fault == "null-add") configuration.TrustList.AddCertificate(null!, true);
            else if (fault == "bad-thumbprint") configuration.TrustList.RemoveCertificate("bad", true);
            else configuration.TrustList.Update(new()
            {
                SpecifiedLists = fault == "mask" ? uint.MaxValue : fault == "crl" ? (uint)TrustListMasks.TrustedCrls : (uint)TrustListMasks.TrustedCertificates,
                TrustedCertificates = fault switch
                {
                    "certificate" => new[] { new byte[] { 1 } },
                    "certificate-tail" => new[] { fixture.Certificates.Root.RawData.Concat(new byte[] { 0 }).ToArray() },
                    "empty-item" => new[] { Array.Empty<byte>() },
                    "duplicate" => new[] { fixture.Certificates.Root.RawData, fixture.Certificates.Root.RawData },
                    _ => null
                },
                TrustedCrls = new[] { new byte[] { 1 } }
            });
        });
        Assert.That(error!.StatusCode, Is.EqualTo(expected)); Assert.That(configuration.TrustList.Read().TrustedCertificates, Is.EqualTo(original.TrustedCertificates));
        error = Assert.Throws<UaException>(() => configuration.ApplyChanges()); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
        Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Is.EqualTo(original.TrustedCertificates));
        configuration.TrustList.Update(original); configuration.ApplyChanges(); Assert.That(configuration.TrustList.Read().TrustedCertificates, Is.EqualTo(original.TrustedCertificates));
    }

    /// <summary>证书和信任目录在同一原子文件中恢复，失败替换不会只发布其中一半。</summary>
    [Test]
    public async Task TrustAndCertificateArePersistedTogetherAndRestoredByANewServerInstance()
    {
        using var fixture = new SecurityHandshakeFixture(); using var extra = CertificateFixture.CreateAuthority(null, "CN=Persisted Trust Root");
        var directory = Directory.CreateTempSubdirectory("TOpcUa-trust-").FullName;
        var path = Path.Combine(directory, "identity.json"); var options = new UaServerConfigurationOptions { CertificateFile = path, CertificatePassword = "test-password" };
        try
        {
            await using (var first = Server(fixture))
            {
                var configuration = first.EnableServerConfiguration(options); await first.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
                configuration.TrustList.AddCertificate(extra.RawData, true); Directory.CreateDirectory(path);
                var error = Assert.Throws<UaException>(() => configuration.ApplyChanges()); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
                Assert.That(first.CertificateValidator.ExportTrustList().TrustedCertificates, Has.Length.EqualTo(1)); Directory.Delete(path);
                error = Assert.Throws<UaException>(() => configuration.ApplyChanges()); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
                configuration.TrustList.AddCertificate(extra.RawData, true); configuration.ApplyChanges();
            }
            await using var restored = Server(fixture); var recovered = restored.EnableServerConfiguration(options); await restored.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
            Assert.That(recovered.TrustList.Read().TrustedCertificates, Is.EquivalentTo(new[] { fixture.Certificates.Root.RawData, extra.RawData }));
            Assert.That(restored.CertificateValidator.ExportTrustList().TrustedCertificates, Is.EquivalentTo(new[] { fixture.Certificates.Root.RawData, extra.RawData }));
            Assert.That(recovered.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData)); Assert.That(Directory.GetFiles(directory, "*.tmp"), Is.Empty);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>完整目录检查不能只解析DER；断链、非CA、坏签名和不真实的撤销材料都不得成为候选。</summary>
    [TestCase("missing-issuer")]
    [TestCase("non-ca-issuer")]
    [TestCase("certificate-signature")]
    [TestCase("crl-signature")]
    [TestCase("crl-unknown-issuer")]
    [TestCase("crl-revokes-issuer")]
    [TestCase("add-issuer")]
    [TestCase("add-missing-issuer")]
    public async Task InvalidDirectoryContentNeverReplacesTheCandidateOrRecordsARejectedPeer(string fault)
    {
        using var fixture = new SecurityHandshakeFixture(); using var other = CertificateFixture.CreateAuthority(null, "CN=Unlisted CA");
        using var unlistedLeaf = fixture.Certificates.CreateApplication(issuer: other);
        await using var server = Server(fixture); var configuration = server.EnableServerConfiguration();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint()); var original = configuration.TrustList.Read();
        var badSignature = fixture.Certificates.Root.RawData; badSignature[^1] ^= 1;
        var error = Assert.Throws<UaException>(() =>
        {
            if (fault == "add-issuer") configuration.TrustList.AddCertificate(other.RawData, false);
            else if (fault == "add-missing-issuer") configuration.TrustList.AddCertificate(unlistedLeaf.RawData, true);
            else configuration.TrustList.Update(fault switch
            {
                "missing-issuer" => new() { SpecifiedLists = (uint)TrustListMasks.TrustedCertificates, TrustedCertificates = Array.Empty<byte[]>() },
                "non-ca-issuer" => new() { SpecifiedLists = (uint)TrustListMasks.IssuerCertificates, IssuerCertificates = new[] { fixture.ClientCertificate.RawData } },
                "certificate-signature" => new() { SpecifiedLists = (uint)TrustListMasks.TrustedCertificates, TrustedCertificates = new[] { badSignature } },
                "crl-signature" => new() { SpecifiedLists = (uint)TrustListMasks.TrustedCrls, TrustedCrls = new[] { CertificateFixture.CreateCrl(fixture.Certificates.Root, signingIdentity: other) } },
                "crl-unknown-issuer" => new() { SpecifiedLists = (uint)TrustListMasks.IssuerCrls, IssuerCrls = new[] { CertificateFixture.CreateCrl(other) } },
                "crl-revokes-issuer" => new() { SpecifiedLists = (uint)TrustListMasks.TrustedCrls, TrustedCrls = new[] { CertificateFixture.CreateCrl(fixture.Certificates.Root, fixture.Certificates.Issuer) } },
                _ => throw new InvalidOperationException("Unknown directory validation fault.")
            });
        });
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateInvalid));
        Assert.That(configuration.TrustList.Read().TrustedCertificates, Is.EqualTo(original.TrustedCertificates));
        Assert.That(configuration.TrustList.Read().IssuerCertificates, Is.EqualTo(original.IssuerCertificates));
        Assert.That(configuration.GetRejectedList(), Is.Empty);
        error = Assert.Throws<UaException>(() => configuration.ApplyChanges()); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
        configuration.TrustList.AddCertificate(other.RawData, true); configuration.ApplyChanges();
        Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Is.EquivalentTo(new[] { fixture.Certificates.Root.RawData, other.RawData }));
    }

    /// <summary>删除依赖CA准确报告断链；删除独立CA同时移除同组已认证CRL，不能留下孤立撤销材料。</summary>
    [Test]
    public async Task RequiredIssuerRemovalIsRejectedAndIndependentAuthorityRemovalAlsoRemovesItsCrl()
    {
        using var fixture = new SecurityHandshakeFixture(); using var extra = CertificateFixture.CreateAuthority(null, "CN=Removable CA");
        await using var server = Server(fixture); var configuration = server.EnableServerConfiguration(); await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
        var error = Assert.Throws<UaException>(() => configuration.TrustList.RemoveCertificate(fixture.Certificates.Root.Thumbprint, true));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateChainIncomplete), error.ToString());
        configuration.TrustList.Update(new()
        {
            SpecifiedLists = (uint)(TrustListMasks.TrustedCertificates | TrustListMasks.TrustedCrls),
            TrustedCertificates = new[] { fixture.Certificates.Root.RawData, extra.RawData },
            TrustedCrls = new[] { CertificateFixture.CreateCrl(extra) }
        });
        error = Assert.Throws<UaException>(() => configuration.TrustList.Update(new()
        {
            SpecifiedLists = (uint)TrustListMasks.TrustedCertificates,
            TrustedCertificates = new[] { fixture.Certificates.Root.RawData }
        }));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateInvalid));
        Assert.That(configuration.TrustList.Read().TrustedCertificates, Has.Length.EqualTo(2)); Assert.That(configuration.TrustList.Read().TrustedCrls, Has.Length.EqualTo(1));
        configuration.TrustList.RemoveCertificate(extra.Thumbprint, true); configuration.ApplyChanges();
        var result = configuration.TrustList.Read(); Assert.That(result.TrustedCertificates!.Single(), Is.EqualTo(fixture.Certificates.Root.RawData));
        Assert.That(result.TrustedCrls, Is.Empty); Assert.That(configuration.GetRejectedList(), Is.Empty);
    }

    /// <summary>Part12允许导入时间错误供后续修复，目录验证不能把此抑制带到真实对端认证。</summary>
    [Test]
    public async Task ImportMaySuppressCertificateTimeButPeerValidationStillRejectsTheExpiredLeaf()
    {
        using var fixture = new SecurityHandshakeFixture();
        using var expired = fixture.Certificates.CreateApplication(notBefore: CertificateFixture.Now.AddDays(-3), notAfter: CertificateFixture.Now.AddDays(-1));
        await using var server = Server(fixture); var configuration = server.EnableServerConfiguration(); await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
        configuration.TrustList.AddCertificate(expired.RawData, true); configuration.ApplyChanges();
        Assert.That(configuration.TrustList.Read().TrustedCertificates, Has.Length.EqualTo(2));
        var error = Assert.Throws<UaException>(() => server.CertificateValidator.ValidateChain(CertificateFixture.EncodeChain(expired, fixture.Certificates.Issuer), CertificateFixture.ApplicationUri));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateTimeInvalid));
        server.CertificateValidator.ValidateChain(CertificateFixture.EncodeChain(fixture.ClientCertificate, fixture.Certificates.Issuer), SecurityHandshakeFixture.ClientUri);
    }

    /// <summary>文件准入占用真实容量，单证书/本地目录修改及超额块失败后原句柄和合法后继仍可使用。</summary>
    [Test]
    public async Task OpenCapacityAndMutationExclusionKeepOriginalHandlesUsableAfterFailures()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); using var fixture = new SecurityHandshakeFixture();
        await using var server = Server(fixture); var configuration = server.EnableServerConfiguration(new() { MaximumOpenTrustLists = 2, MaximumTrustListBlockBytes = 32 }); ConfigureUsers(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token);
        var remote = new UaTrustListClient(admin, blockSize: 32); var first = await remote.OpenWithMasksAsync((uint)TrustListMasks.All, timeout.Token);
        var second = await remote.OpenWithMasksAsync((uint)TrustListMasks.None, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await remote.OpenWithMasksAsync((uint)TrustListMasks.All, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        error = Assert.Throws<UaException>(() => configuration.TrustList.AddCertificate(fixture.Certificates.Root.RawData, true)); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        error = Assert.Throws<UaException>(() => configuration.TrustList.Update(configuration.TrustList.Read())); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        error = await Assert.ThrowsAsync<UaException>(async () => await remote.Files.ReadFileAsync(remote.NodeId, first, 33, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(await remote.Files.GetPositionAsync(remote.NodeId, first, timeout.Token), Is.Zero);
        Assert.That(await remote.Files.ReadFileAsync(remote.NodeId, first, 32, timeout.Token), Has.Length.EqualTo(32));
        await remote.Files.CloseFileAsync(remote.NodeId, second, timeout.Token); var replacement = await remote.OpenWithMasksAsync((uint)TrustListMasks.None, timeout.Token);
        Assert.That(replacement, Is.Not.EqualTo(second)); await remote.Files.CloseFileAsync(remote.NodeId, first, timeout.Token);
        await remote.Files.CloseFileAsync(remote.NodeId, replacement, timeout.Token);
        var writer = await remote.Files.OpenFileAsync(remote.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        error = await Assert.ThrowsAsync<UaException>(async () => await remote.AddCertificateAsync(fixture.Certificates.Root.RawData, true, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState)); await remote.Files.CloseFileAsync(remote.NodeId, writer, timeout.Token);
        configuration.TrustList.AddCertificate(fixture.Certificates.Root.RawData, true); configuration.ApplyChanges();
        Assert.That((await remote.ReadAsync(cancellationToken: timeout.Token)).TrustedCertificates!.Single(), Is.EqualTo(fixture.Certificates.Root.RawData));
        Assert.That(configuration.TrustList.OpenCount, Is.Zero); Assert.That(configuration.TrustList.CloseFailureCount, Is.Zero);
    }

    /// <summary>取消不发布候选，输入与返回值均独占复制；并发添加合并到同一候选，停止后禁止所有宿主入口。</summary>
    [Test]
    public async Task CancellationSnapshotsConcurrentAddsAndStoppedAdmissionPreserveDirectoryOwnership()
    {
        using var fixture = new SecurityHandshakeFixture(); using var first = CertificateFixture.CreateAuthority(null, "CN=Concurrent CA One");
        using var second = CertificateFixture.CreateAuthority(null, "CN=Concurrent CA Two");
        await using var server = Server(fixture); var configuration = server.EnableServerConfiguration(); await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => configuration.TrustList.AddCertificate(first.RawData, true, cancelled.Token));
        Assert.That(configuration.TrustList.Read().TrustedCertificates, Has.Length.EqualTo(1));
        var bytes = first.RawData; configuration.TrustList.AddCertificate(bytes, true); bytes.AsSpan().Clear();
        var read = configuration.TrustList.Read(); read.TrustedCertificates![0]!.AsSpan().Clear(); read.IssuerCertificates = Array.Empty<byte[]>();
        await Task.WhenAll(Task.Run(() => configuration.TrustList.AddCertificate(first.RawData, true)), Task.Run(() => configuration.TrustList.AddCertificate(second.RawData, true)));
        Assert.Throws<OperationCanceledException>(() => configuration.ApplyChanges(cancelled.Token));
        Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Has.Length.EqualTo(1)); configuration.ApplyChanges();
        Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Is.EquivalentTo(new[] { fixture.Certificates.Root.RawData, first.RawData, second.RawData }));
        await server.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => configuration.TrustList.Read());
        Assert.Throws<ObjectDisposedException>(() => configuration.TrustList.AddCertificate(first.RawData, true));
        Assert.Throws<ObjectDisposedException>(() => configuration.TrustList.Update(new()));
    }

    /// <summary>后部TrustList碰撞不得提前安装FileType或配置根，移除冲突后可重新完成整份安装。</summary>
    [Test]
    public async Task InstallationCollisionRollsBackTheFileTypesAndTheConfigurationModelTogether()
    {
        using var fixture = new SecurityHandshakeFixture(); await using var server = Server(fixture);
        Assert.That(server.AddressSpace.TryGetNode(UaNodeIds.FileType, out _), Is.False);
        var conflict = new UaNode(UaTrustListIds.InstanceRead, NodeClass.Variable, new(0, "ConflictingTrustMethod"), default, UaNodeIds.String);
        server.AddressSpace.AddNode(conflict);
        var error = Assert.Throws<UaException>(() => server.EnableServerConfiguration()); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(server.Configuration, Is.Null); Assert.That(server.AddressSpace.TryGetNode(UaNodeIds.FileType, out _), Is.False);
        Assert.That(server.AddressSpace.TryGetNode(UaNodeIds.FileSystem, out _), Is.False); Assert.That(server.AddressSpace.TryGetNode(UaServerConfigurationIds.InstanceId, out _), Is.False);
        Assert.That(server.AddressSpace.TryGetNode(conflict.NodeId, out var actual), Is.True); Assert.That(actual, Is.SameAs(conflict));
        await server.DisposeAsync();
        await using var repaired = Server(fixture); repaired.EnableServerConfiguration();
        Assert.That(repaired.AddressSpace.TryGetNode(UaTrustListIds.InstanceRead, out actual), Is.True); Assert.That(actual!.NodeClass, Is.EqualTo(NodeClass.Method));
    }

    /// <summary>测试使用真实安全配置，不自动授予默认管理员或修改系统信任。</summary>
    private static UaServer Server(SecurityHandshakeFixture fixture) => ServerConfigurationTests.Server(fixture);
    /// <summary>管理权限来自实际用户名映射，与是否持有客户端证书分开。</summary>
    private static void ConfigureUsers(UaServer server)
    {
        server.EnableUserManagement(UserManagementTests.Options()).AddUser("admin", UserManagementTests.InitialPassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
    }
}
