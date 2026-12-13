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

/// <summary>真实加密TCP订阅区分配置请求与实际生效，核对身份、关联、失败及敏感参数脱敏。</summary>
public sealed class ConfigurationAuditTests
{
    /// <summary>成功、业务拒绝、参数缺失、多余参数与撤权调用均保留原请求身份，私钥及Nonce不能进入正文。</summary>
    [Test]
    public async Task CertificateRequestsPreserveActualResultsAndIdentityWithoutLeakingPrivateKeyOrNonce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40)); using var fixture = new SecurityHandshakeFixture();
        using var next = fixture.Certificates.CreateApplication(SecurityHandshakeFixture.ServerUri);
        await using var server = Server(fixture); var configuration = server.EnableServerConfiguration();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token);
        await using var denied = ServerConfigurationTests.Client(fixture, name: "operator"); await ServerConfigurationTests.Open(denied, endpoint, timeout.Token);
        await Subscribe(admin, timeout.Token); var pfx = next.Export(X509ContentType.Pkcs12); var originalPfx = pfx.ToArray();
        try
        {
            var inputs = CertificateInputs(fixture, next, pfx);
            Assert.That((await Call(admin, UaServerConfigurationIds.InstanceId, UaServerConfigurationIds.UpdateCertificateInstanceId, inputs, "accepted", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
            var invalid = inputs.ToArray(); invalid[0] = new(UaBuiltInType.NodeId, UaNodeIds.ObjectsFolder);
            Assert.That((await Call(admin, UaServerConfigurationIds.InstanceId, UaServerConfigurationIds.UpdateCertificateInstanceId, invalid, "invalid", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
            Assert.That((await Call(admin, UaServerConfigurationIds.InstanceId, UaServerConfigurationIds.UpdateCertificateInstanceId, inputs.Take(5).ToArray(), "missing", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadArgumentsMissing));
            Assert.That((await Call(admin, UaServerConfigurationIds.InstanceId, UaServerConfigurationIds.UpdateCertificateInstanceId, inputs.Append(new(UaBuiltInType.ByteString, pfx)).ToArray(), "extra", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyArguments));
            Assert.That((await Call(denied, UaServerConfigurationIds.InstanceId, UaServerConfigurationIds.UpdateCertificateInstanceId, inputs, "denied", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
            var nonce = RandomNumberGenerator.GetBytes(31);
            Assert.That((await Call(admin, UaServerConfigurationIds.InstanceId, UaServerConfigurationIds.CreateSigningRequestInstanceId, new[] {
                new UaVariant(UaBuiltInType.NodeId, default(UaNodeId)), new(UaBuiltInType.NodeId, UaServerConfigurationIds.RsaSha256ApplicationCertificateType),
                new(UaBuiltInType.String, null), UaVariant.FromBoolean(true), new(UaBuiltInType.ByteString, nonce) }, "nonce", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
            await new UaServerConfigurationClient(admin).CancelChangesAsync(timeout.Token);
            var events = await ThroughBarrier(admin, "certificate-barrier", timeout.Token);
            var requests = events.Where(item => item.Type == UaNodeIds.CertificateUpdateRequestedAuditEventType).ToArray();
            Assert.That(requests.Select(item => item.Entry), Is.EqualTo(new[] { "accepted", "invalid", "missing", "extra", "denied" }));
            Assert.That(requests.Select(item => item.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadInvalidArgument,
                UaStatusCodes.BadArgumentsMissing, UaStatusCodes.BadTooManyArguments, UaStatusCodes.BadUserAccessDenied }));
            Assert.That(requests.Select(item => item.Status), Is.EqualTo(new[] { true, false, false, false, false }));
            Assert.That(requests.Select(item => item.Source), Is.All.EqualTo(UaServerConfigurationIds.InstanceId));
            Assert.That(requests.Select(item => item.Method), Is.All.EqualTo(UaServerConfigurationIds.UpdateCertificateInstanceId));
            Assert.That(requests.Select(item => item.User), Is.EqualTo(new[] { "admin", "admin", "admin", "admin", "operator" }));
            Assert.That(requests.Select(item => item.Application), Is.All.EqualTo(SecurityHandshakeFixture.ClientUri));
            Assert.That(requests.Select(item => item.Inputs.Length), Is.EqualTo(new[] { 6, 6, 5, 7, 6 }));
            foreach (var request in requests)
            {
                Assert.That(request.Inputs[2].Value, Is.EqualTo(next.RawData));
                Assert.That(request.Inputs[3].Value, Is.EqualTo(new[] { fixture.Certificates.Issuer.RawData }));
                Assert.That(request.Inputs[4].Value, Is.EqualTo("PFX"));
                Assert.That(request.Inputs.Skip(5).Select(item => item.Type), Is.All.EqualTo(UaBuiltInType.Null));
                Assert.That(request.Inputs.Skip(5).Select(item => item.Value), Is.All.Null);
            }
            var nonceAudit = events.Single(item => item.Entry == "nonce");
            Assert.That(nonceAudit.Type, Is.EqualTo(UaNodeIds.AuditUpdateMethodEventType));
            Assert.That(nonceAudit.Inputs[4].Type, Is.EqualTo(UaBuiltInType.Null)); Assert.That(nonceAudit.Inputs[4].Value, Is.Null);
            Assert.That(events.Any(IsUpdated), Is.False);
            Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
            Assert.That(pfx, Is.EqualTo(originalPfx));
            Assert.That((await new UaServerConfigurationClient(admin).GetCertificatesAsync(default, timeout.Token)).Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        }
        finally { CryptographicOperations.ZeroMemory(pfx); CryptographicOperations.ZeroMemory(originalPfx); }
    }

    /// <summary>三个标准目录修改方法的成功、坏输入和授权拒绝使用实际TrustList来源，暂存不报告生效。</summary>
    [TestCase("AddCertificate")]
    [TestCase("RemoveCertificate")]
    [TestCase("CloseAndUpdate")]
    public async Task TrustRequestsReportEveryOutcomeAndOnlyApplyReportsTheActualDirectoryChange(string operation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40)); using var fixture = new SecurityHandshakeFixture();
        using var extra = CertificateFixture.CreateAuthority(null, "CN=Audited Trust Root");
        await using var server = Server(fixture); var configuration = server.EnableServerConfiguration();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token);
        await using var denied = ServerConfigurationTests.Client(fixture, name: "operator"); await ServerConfigurationTests.Open(denied, endpoint, timeout.Token);
        var remote = new UaTrustListClient(admin); var method = operation switch
        {
            "AddCertificate" => UaTrustListIds.InstanceAddCertificate,
            "RemoveCertificate" => UaTrustListIds.InstanceRemoveCertificate,
            _ => UaTrustListIds.InstanceCloseAndUpdate
        };
        if (operation == "RemoveCertificate") { await remote.AddCertificateAsync(extra.RawData, true, timeout.Token); await new UaServerConfigurationClient(admin).ApplyChangesAsync(timeout.Token); }
        var before = server.CertificateValidator.ExportTrustList().TrustedCertificates;
        await Subscribe(admin, timeout.Token);
        var inputs = operation == "AddCertificate" ? new[] { new UaVariant(UaBuiltInType.ByteString, extra.RawData), UaVariant.FromBoolean(true) }
            : operation == "RemoveCertificate" ? new[] { new UaVariant(UaBuiltInType.String, extra.Thumbprint), UaVariant.FromBoolean(true) }
            : new[] { UaVariant.FromUInt32(0) };
        var invalid = inputs.ToArray(); invalid[0] = operation == "AddCertificate" ? new(UaBuiltInType.ByteString, null)
            : operation == "RemoveCertificate" ? new(UaBuiltInType.String, "not-a-thumbprint") : UaVariant.FromUInt32(0);
        Assert.That((await Call(admin, remote.NodeId, method, invalid, "invalid", timeout.Token)).StatusCode,
            Is.EqualTo(operation == "CloseAndUpdate" ? UaStatusCodes.BadInvalidState : UaStatusCodes.BadInvalidArgument));
        Assert.That((await Call(denied, remote.NodeId, method, inputs, "denied", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        if (operation == "CloseAndUpdate")
        {
            var handle = await remote.Files.OpenFileAsync(remote.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
            var bytes = UaMessageEncoding.EncodeExtension(new TrustListDataType
            {
                SpecifiedLists = (uint)TrustListMasks.TrustedCertificates,
                TrustedCertificates = new[] { fixture.Certificates.Root.RawData, extra.RawData }
            }).Body!;
            await remote.Files.WriteFileAsync(remote.NodeId, handle, bytes, timeout.Token); inputs[0] = UaVariant.FromUInt32(handle);
        }
        Assert.That((await Call(admin, remote.NodeId, method, inputs, "accepted", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var staged = await ThroughBarrier(admin, "trust-staged", timeout.Token);
        var requests = staged.Where(item => item.Type == UaNodeIds.TrustListUpdateRequestedAuditEventType).ToArray();
        Assert.That(requests.Select(item => item.Entry), Is.EqualTo(new[] { "invalid", "denied", "accepted" }));
        Assert.That(requests.Select(item => item.StatusCode), Is.EqualTo(new[] { operation == "CloseAndUpdate" ? UaStatusCodes.BadInvalidState : UaStatusCodes.BadInvalidArgument,
            UaStatusCodes.BadUserAccessDenied, UaStatusCodes.Good }));
        Assert.That(requests.Select(item => item.Status), Is.EqualTo(new[] { false, false, true }));
        Assert.That(requests.Select(item => item.Source), Is.All.EqualTo(UaTrustListIds.Instance));
        Assert.That(requests.Select(item => item.Method), Is.All.EqualTo(method));
        Assert.That(requests.Select(item => item.User), Is.EqualTo(new[] { "admin", "operator", "admin" }));
        Assert.That(requests.Select(item => item.Application), Is.All.EqualTo(SecurityHandshakeFixture.ClientUri));
        Assert.That(requests[^1].Inputs.Select(item => item.Value), Is.EqualTo(inputs.Select(item => item.Value)));
        Assert.That(staged.Any(IsUpdated), Is.False); Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Is.EqualTo(before));
        Assert.That((await Call(admin, UaServerConfigurationIds.InstanceId, UaServerConfigurationIds.ApplyChangesInstanceId, Array.Empty<UaVariant>(), "trust-apply", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var completed = await ThroughBarrier(admin, "trust-complete", timeout.Token); var updated = completed.Single(IsUpdated);
        Assert.That(updated.Type, Is.EqualTo(UaNodeIds.TrustListUpdatedAuditEventType)); Assert.That(updated.TrustList, Is.EqualTo(UaTrustListIds.Instance));
        AssertApplied(updated, "trust-apply", "admin", SecurityHandshakeFixture.ClientUri);
        Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Is.EqualTo(configuration.TrustList.Read().TrustedCertificates));
        Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Has.Length.EqualTo(operation == "RemoveCertificate" ? 1 : 2));
        Assert.That(configuration.TrustList.OpenCount, Is.Zero);
    }

    /// <summary>组合事务只有实际提交才各报告一次，远端和可信本地提交分别使用真实生效者的关联。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CombinedCommitReportsEachActualChangeWithTheApplyingIdentityAndMethod(bool local)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40)); using var fixture = new SecurityHandshakeFixture();
        using var next = fixture.Certificates.CreateApplication(SecurityHandshakeFixture.ServerUri);
        using var extra = CertificateFixture.CreateAuthority(null, "CN=Combined Audit Root");
        await using var server = Server(fixture); var configuration = server.EnableServerConfiguration();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token); await Subscribe(admin, timeout.Token);
        var pfx = next.Export(X509ContentType.Pkcs12);
        try
        {
            Assert.That((await Call(admin, UaServerConfigurationIds.InstanceId, UaServerConfigurationIds.UpdateCertificateInstanceId,
                CertificateInputs(fixture, next, pfx), "certificate-stage", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
            await new UaTrustListClient(admin).AddCertificateAsync(extra.RawData, true, timeout.Token);
            Assert.That((await ThroughBarrier(admin, "combined-staged", timeout.Token)).Any(IsUpdated), Is.False);
            if (local) configuration.ApplyChanges(timeout.Token);
            else Assert.That((await Call(admin, UaServerConfigurationIds.InstanceId, UaServerConfigurationIds.ApplyChangesInstanceId,
                Array.Empty<UaVariant>(), "combined-apply", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
            var completed = await ThroughBarrier(admin, "combined-complete", timeout.Token); var changed = completed.Where(IsUpdated).ToArray();
            Assert.That(changed.Select(item => item.Type), Is.EquivalentTo(new[] { UaNodeIds.CertificateUpdatedAuditEventType, UaNodeIds.TrustListUpdatedAuditEventType }));
            foreach (var updated in changed) AssertApplied(updated, local ? null : "combined-apply", local ? null : "admin", local ? null : SecurityHandshakeFixture.ClientUri);
            var certificate = changed.Single(item => item.Type == UaNodeIds.CertificateUpdatedAuditEventType);
            Assert.That(certificate.CertificateGroup, Is.EqualTo(UaServerConfigurationIds.DefaultApplicationGroup));
            Assert.That(certificate.CertificateType, Is.EqualTo(UaServerConfigurationIds.RsaSha256ApplicationCertificateType)); Assert.That(certificate.TrustList.IsNull, Is.True);
            var trust = changed.Single(item => item.Type == UaNodeIds.TrustListUpdatedAuditEventType);
            Assert.That(trust.TrustList, Is.EqualTo(UaTrustListIds.Instance)); Assert.That(trust.CertificateGroup.IsNull, Is.True); Assert.That(trust.CertificateType.IsNull, Is.True);
            Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(next.RawData));
            Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Has.Length.EqualTo(2));
            await using var successor = ServerConfigurationTests.Client(fixture, next); await ServerConfigurationTests.Open(successor, endpoint, timeout.Token);
            Assert.That((await new UaServerConfigurationClient(successor).GetCertificatesAsync(default, timeout.Token)).Certificates.Single(), Is.EqualTo(next.RawData));
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    /// <summary>重复证书和重复信任项虽然成功完成事务，但正文没有改变时不产生虚假的Updated事件。</summary>
    [Test]
    public async Task UnchangedCertificateAndDuplicateTrustEntryDoNotReportAnActualUpdate()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40)); using var fixture = new SecurityHandshakeFixture();
        await using var server = Server(fixture); var configuration = server.EnableServerConfiguration();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token); await Subscribe(admin, timeout.Token);
        var pfx = fixture.ServerCertificate.Export(X509ContentType.Pkcs12);
        try
        {
            Assert.That((await Call(admin, UaServerConfigurationIds.InstanceId, UaServerConfigurationIds.UpdateCertificateInstanceId,
                CertificateInputs(fixture, fixture.ServerCertificate, pfx), "same-certificate", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
            await new UaTrustListClient(admin).AddCertificateAsync(fixture.Certificates.Root.RawData, true, timeout.Token);
            await new UaServerConfigurationClient(admin).ApplyChangesAsync(timeout.Token);
            Assert.That((await Call(admin, UaServerConfigurationIds.InstanceId, UaServerConfigurationIds.ApplyChangesInstanceId,
                Array.Empty<UaVariant>(), "empty-apply", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
            var events = await ThroughBarrier(admin, "unchanged-complete", timeout.Token);
            Assert.That(events.Count(item => item.Type == UaNodeIds.CertificateUpdateRequestedAuditEventType), Is.EqualTo(1));
            Assert.That(events.Count(item => item.Type == UaNodeIds.TrustListUpdateRequestedAuditEventType), Is.EqualTo(1));
            Assert.That(events.Any(IsUpdated), Is.False);
            Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
            Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Is.EqualTo(new[] { fixture.Certificates.Root.RawData }));
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    /// <summary>取消、失败和预先取消令牌不会冒充生效，同订阅随后必须收到真实后继事务的Updated。</summary>
    [TestCase("cancel")]
    [TestCase("failed")]
    [TestCase("cancelled-token")]
    public async Task CancelledAndFailedTransactionsDoNotReportAnUpdateAndTheSuccessorStillCommits(string failure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40)); using var fixture = new SecurityHandshakeFixture();
        using var extra = CertificateFixture.CreateAuthority(null, "CN=Cancelled Audit Root");
        await using var server = Server(fixture); var configuration = server.EnableServerConfiguration();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token); await Subscribe(admin, timeout.Token);
        var remote = new UaServerConfigurationClient(admin); var trust = new UaTrustListClient(admin);
        await trust.AddCertificateAsync(extra.RawData, true, timeout.Token);
        if (failure == "failed")
        {
            await remote.DeleteCertificateAsync(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, timeout.Token);
            Assert.That((await Call(admin, UaServerConfigurationIds.InstanceId, UaServerConfigurationIds.ApplyChangesInstanceId,
                Array.Empty<UaVariant>(), "failed-apply", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        }
        else
        {
            if (failure == "cancelled-token")
            {
                using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
                Assert.Throws<OperationCanceledException>(() => configuration.ApplyChanges(cancelled.Token));
            }
            await remote.CancelChangesAsync(timeout.Token);
            Assert.That((await Call(admin, UaServerConfigurationIds.InstanceId, UaServerConfigurationIds.ApplyChangesInstanceId,
                Array.Empty<UaVariant>(), "cancelled-apply", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
        }
        var failed = await ThroughBarrier(admin, "failure-complete", timeout.Token);
        Assert.That(failed.Count(item => item.Type == UaNodeIds.TrustListUpdateRequestedAuditEventType), Is.EqualTo(1)); Assert.That(failed.Any(IsUpdated), Is.False);
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Is.EqualTo(new[] { fixture.Certificates.Root.RawData }));
        await trust.AddCertificateAsync(extra.RawData, true, timeout.Token); await remote.ApplyChangesAsync(timeout.Token);
        var recovered = await ThroughBarrier(admin, "successor-complete", timeout.Token);
        Assert.That(recovered.Where(IsUpdated).Select(item => item.Type), Is.EqualTo(new[] { UaNodeIds.TrustListUpdatedAuditEventType }));
        Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Has.Length.EqualTo(2));
    }

    /// <summary>用户目录请求保留真实来源，取消不报告生效，两目录原子提交分别报告准确的目录身份。</summary>
    [Test]
    public async Task UserDirectoryAuditPreservesItsSourceAndOnlyReportsEachCommittedDirectory()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40)); using var fixture = new SecurityHandshakeFixture();
        using var extra = CertificateFixture.CreateAuthority(null, "CN=Audited User Trust Root");
        await using var server = Server(fixture, userCertificates: new()
        {
            CertificateValidator = new(new()
            {
                TrustedCertificates = new[] { fixture.Certificates.Root },
                TimeProvider = fixture.Clock
            }),
            Validator = _ => true
        });
        var configuration = server.EnableServerConfiguration(new() { EnableUserTokenGroup = true });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token);
        await Subscribe(admin, timeout.Token);
        var inputs = new[] { new UaVariant(UaBuiltInType.ByteString, extra.RawData), UaVariant.FromBoolean(true) };
        Assert.That((await Call(admin, UaTrustListIds.UserInstance, UaTrustListIds.UserInstanceAddCertificate,
            new[] { new UaVariant(UaBuiltInType.ByteString, null), UaVariant.FromBoolean(true) }, "user-invalid", timeout.Token)).StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        Assert.That((await Call(admin, UaTrustListIds.UserInstance, UaTrustListIds.UserInstanceAddCertificate, inputs,
            "user-cancelled", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        await new UaServerConfigurationClient(admin).CancelChangesAsync(timeout.Token);
        var cancelled = await ThroughBarrier(admin, "user-cancel-complete", timeout.Token);
        var requests = cancelled.Where(item => item.Type == UaNodeIds.TrustListUpdateRequestedAuditEventType).ToArray();
        Assert.That(requests.Select(item => item.Entry), Is.EqualTo(new[] { "user-invalid", "user-cancelled" }));
        Assert.That(requests.Select(item => item.StatusCode), Is.EqualTo(new[] { UaStatusCodes.BadInvalidArgument, UaStatusCodes.Good }));
        Assert.That(requests.Select(item => item.Source), Is.All.EqualTo(UaTrustListIds.UserInstance));
        Assert.That(requests.Select(item => item.Method), Is.All.EqualTo(UaTrustListIds.UserInstanceAddCertificate));
        Assert.That(cancelled.Any(IsUpdated), Is.False);
        Assert.That(configuration.UserTokenTrustList!.Read().TrustedCertificates!.Single(), Is.EqualTo(fixture.Certificates.Root.RawData));
        Assert.That((await Call(admin, UaTrustListIds.Instance, UaTrustListIds.InstanceAddCertificate, inputs,
            "application-staged", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Call(admin, UaTrustListIds.UserInstance, UaTrustListIds.UserInstanceAddCertificate, inputs,
            "user-staged", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Call(admin, UaServerConfigurationIds.InstanceId, UaServerConfigurationIds.ApplyChangesInstanceId,
            Array.Empty<UaVariant>(), "multi-group-apply", timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var applied = await ThroughBarrier(admin, "user-apply-complete", timeout.Token);
        requests = applied.Where(item => item.Type == UaNodeIds.TrustListUpdateRequestedAuditEventType).ToArray();
        Assert.That(requests.Select(item => item.Source), Is.EqualTo(new[] { UaTrustListIds.Instance, UaTrustListIds.UserInstance }));
        var updated = applied.Where(IsUpdated).ToArray();
        Assert.That(updated.Select(item => item.Type), Is.All.EqualTo(UaNodeIds.TrustListUpdatedAuditEventType));
        Assert.That(updated.Select(item => item.TrustList), Is.EquivalentTo(new[] { UaTrustListIds.Instance, UaTrustListIds.UserInstance }));
        foreach (var item in updated) AssertApplied(item, "multi-group-apply", "admin", SecurityHandshakeFixture.ClientUri);
        Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Has.Length.EqualTo(2));
        Assert.That(configuration.UserTokenTrustList.Read().TrustedCertificates, Has.Length.EqualTo(2));
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
    }

    /// <summary>宿主固定的审计开关同时控制请求与生效，普通事件和实际提交仍通过原订阅工作。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task AuditingSettingControlsRequestsAndCompletionWhileEventsRemainAvailable(bool auditing)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)); using var fixture = new SecurityHandshakeFixture();
        using var extra = CertificateFixture.CreateAuthority(null, "CN=Audit Switch Root");
        await using var server = Server(fixture, auditing); server.EnableServerConfiguration();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token); await Subscribe(admin, timeout.Token, includeControl: true);
        var trust = new UaTrustListClient(admin); await trust.AddCertificateAsync(extra.RawData, true, timeout.Token);
        await new UaServerConfigurationClient(admin).ApplyChangesAsync(timeout.Token);
        server.ReportEvent(new(UaNodeIds.BaseEventType, UaNodeIds.Server, "AuditControl", fixture.Clock.GetUtcNow().UtcDateTime,
            new("Ordinary event delivery remains available."), UaEvent.MinimumSeverity));
        var events = await Until(admin, item => item.Type == UaNodeIds.BaseEventType, timeout.Token);
        Assert.That(events.Count(item => item.Type == UaNodeIds.TrustListUpdateRequestedAuditEventType), Is.EqualTo(auditing ? 1 : 0));
        Assert.That(events.Count(IsUpdated), Is.EqualTo(auditing ? 1 : 0)); Assert.That(events.Count(item => item.Type == UaNodeIds.BaseEventType), Is.EqualTo(1));
        Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Has.Length.EqualTo(2));
        await trust.RemoveCertificateAsync(extra.Thumbprint, true, timeout.Token); await new UaServerConfigurationClient(admin).ApplyChangesAsync(timeout.Token);
        server.ReportEvent(new(UaNodeIds.BaseEventType, UaNodeIds.Server, "AuditControl", fixture.Clock.GetUtcNow().UtcDateTime,
            new("The successor transaction completed."), UaEvent.MinimumSeverity));
        Assert.That((await Until(admin, item => item.Type == UaNodeIds.BaseEventType, timeout.Token)).Count(IsUpdated), Is.EqualTo(auditing ? 1 : 0));
        Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Has.Length.EqualTo(1));
    }

    /// <summary>两种启用顺序都补齐共享根事件关系；原关系退役后拒绝配置，恢复关系后正常业务继续。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task SharedConfigurationRootKeepsItsEventRouteAndRechecksRemovalInEitherInstallationOrder(bool usersFirst)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); using var fixture = new SecurityHandshakeFixture();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock) { Security = fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt), Auditing = true };
        if (usersFirst) server.EnableUserManagement(UserManagementTests.Options()); else server.EnableServerConfiguration();
        var configuration = server.Configuration ?? server.EnableServerConfiguration();
        var users = server.UserManagement ?? server.EnableUserManagement(UserManagementTests.Options()); users.AddUser("admin", UserManagementTests.InitialPassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token); await Subscribe(admin, timeout.Token);
        var remote = new UaServerConfigurationClient(admin);
        Assert.That((await remote.GetCertificatesAsync(default, timeout.Token)).Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        Assert.That((await ThroughBarrier(admin, "original-route", timeout.Token)).Last().Source, Is.EqualTo(UaServerConfigurationIds.InstanceId));
        var route = new UaModelReference(UaNodeIds.Server, UaNodeIds.HasEventSource, UaServerConfigurationIds.InstanceId);
        server.AddressSpace.ApplyUpdate(new(removedReferences: new[] { route }));
        var failure = await Assert.ThrowsAsync<UaException>(async () => await remote.CreateSigningRequestAsync(default,
            UaServerConfigurationIds.RsaSha256ApplicationCertificateType, null, false, null, timeout.Token));
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        server.AddressSpace.ApplyUpdate(new(addedReferences: new[] { route }));
        Assert.That(await remote.CreateSigningRequestAsync(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, null, false, null, timeout.Token), Is.Not.Empty);
        await remote.CancelChangesAsync(timeout.Token);
        Assert.That((await ThroughBarrier(admin, "restored-route", timeout.Token)).Last().Entry, Is.EqualTo("restored-route"));
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
    }

    /// <summary>显式初始化两个真实账号，只授予其中一个SecurityAdmin，不依赖默认凭据或隐式权限。</summary>
    private static UaServer Server(SecurityHandshakeFixture fixture, bool auditing = true, UaUserCertificateAuthentication? userCertificates = null)
    {
        var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt),
            Auditing = auditing,
            UserCertificateAuthentication = userCertificates
        };
        var users = server.EnableUserManagement(UserManagementTests.Options());
        users.AddUser("admin", UserManagementTests.InitialPassword); users.AddUser("operator", UserManagementTests.InitialPassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin")); return server;
    }

    /// <summary>证书和公开签发链可审计，最后一个私钥参数只借用本次独占PFX并由测试最终清零。</summary>
    private static UaVariant[] CertificateInputs(SecurityHandshakeFixture fixture, X509Certificate2 certificate, byte[] pfx) => new[] {
        new UaVariant(UaBuiltInType.NodeId, default(UaNodeId)), new(UaBuiltInType.NodeId, UaServerConfigurationIds.RsaSha256ApplicationCertificateType),
        new(UaBuiltInType.ByteString, certificate.RawData), new(UaBuiltInType.ByteString, new[] { fixture.Certificates.Issuer.RawData }, true),
        new(UaBuiltInType.String, "PFX"), new(UaBuiltInType.ByteString, pfx) };

    /// <summary>不经过方便客户端吞掉逐项失败，保留精确输入及RequestHeader关联来核对实际审计。</summary>
    private static async Task<CallMethodResult> Call(UaClient client, UaNodeId source, UaNodeId method, UaVariant[] inputs, string entry, CancellationToken token)
        => (await client.CallAsync(new()
        {
            RequestHeader = new() { AuditEntryId = entry },
            MethodsToCall = new[] {
            new CallMethodRequest { ObjectId = source, MethodId = method, InputArguments = inputs } }
        }, token)).Results!.Single();

    /// <summary>从Server订阅继承的审计字段和三个专用字段，筛选类型必须走真实AddressSpace继承关系。</summary>
    private static async Task Subscribe(UaClient client, CancellationToken token, bool includeControl = false)
    {
        var subscription = (await client.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, token)).SubscriptionId;
        var selected = new[] { Field(UaNodeIds.BaseEventType, "EventType"), Field(UaNodeIds.BaseEventType, "SourceNode"),
            Field(UaNodeIds.AuditUpdateMethodEventType, "MethodId"), Field(UaNodeIds.AuditEventType, "Status"),
            Field(UaNodeIds.AuditUpdateMethodEventType, "StatusCodeId"), Field(UaNodeIds.AuditEventType, "ClientAuditEntryId"),
            Field(UaNodeIds.AuditEventType, "ClientUserId"), Field(UaNodeIds.AuditEventType, "ClientApplicationUri"),
            Field(UaNodeIds.AuditUpdateMethodEventType, "InputArguments"), Field(UaNodeIds.CertificateUpdatedAuditEventType, "CertificateGroup"),
            Field(UaNodeIds.CertificateUpdatedAuditEventType, "CertificateType"), Field(UaNodeIds.TrustListUpdatedAuditEventType, "TrustListId") };
        var result = await client.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { QueueSize = 64, ClientHandle = 1, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(new EventFilter { SelectClauses = selected, WhereClause = new() { Elements = new[] {
                        new ContentFilterElement { FilterOperator = FilterOperator.OfType, FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new LiteralOperand {
                            Value = new(UaBuiltInType.NodeId, includeControl ? UaNodeIds.BaseEventType : UaNodeIds.AuditUpdateMethodEventType) }) } } } } }) } } }
        }, token);
        Assert.That(result.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>同一Session顺序调用的可见审计作屏障，排除请求未到达或订阅停住造成的无事件假通过。</summary>
    private static async Task<AuditObservation[]> ThroughBarrier(UaClient client, string barrier, CancellationToken token)
    {
        Assert.That((await Call(client, UaServerConfigurationIds.InstanceId, UaServerConfigurationIds.GetCertificatesInstanceId,
            new[] { new UaVariant(UaBuiltInType.NodeId, default(UaNodeId)) }, barrier, token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return await Until(client, item => item.Entry == barrier, token);
    }

    /// <summary>实际Publish可以先返回保活，直到收到明确业务屏障才停止；普通控制事件没有审计专用字段。</summary>
    private static async Task<AuditObservation[]> Until(UaClient client, Func<AuditObservation, bool> completed, CancellationToken token)
    {
        var events = new List<AuditObservation>();
        while (true)
        {
            var published = await client.PublishAsync(new(), token);
            foreach (var extension in published.NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>())
                if (UaMessageEncoding.DecodeExtension(extension) is EventNotificationList notification)
                    foreach (var item in notification.Events!)
                    {
                        var fields = item.EventFields!;
                        events.Add(new((UaNodeId)fields[0].Value!, (UaNodeId)fields[1].Value!, fields[2].Value is UaNodeId method ? method : default,
                            fields[3].Type == UaBuiltInType.Boolean && fields[3].GetBoolean(), fields[4].Type == UaBuiltInType.StatusCode ? fields[4].GetStatusCode() : UaStatusCodes.Good,
                            (string?)fields[5].Value, (string?)fields[6].Value, (string?)fields[7].Value,
                            (UaVariant[]?)fields[8].Value ?? Array.Empty<UaVariant>(), fields[9].Value is UaNodeId group ? group : default,
                            fields[10].Value is UaNodeId type ? type : default, fields[11].Value is UaNodeId trust ? trust : default));
                    }
            if (events.Any(completed)) return events.ToArray();
        }
    }

    /// <summary>两个专用生效类型不与普通方法成功混淆，调用方仍须逐项验证目标及关联。</summary>
    private static bool IsUpdated(AuditObservation item) => item.Type == UaNodeIds.CertificateUpdatedAuditEventType || item.Type == UaNodeIds.TrustListUpdatedAuditEventType;

    /// <summary>实际提交事件属于ApplyChanges而非早先暂存请求，可信本地操作没有虚构的远端用户。</summary>
    private static void AssertApplied(AuditObservation item, string? entry, string? user, string? application)
    {
        Assert.That(item.Source, Is.EqualTo(UaServerConfigurationIds.InstanceId)); Assert.That(item.Method, Is.EqualTo(UaServerConfigurationIds.ApplyChangesInstanceId));
        Assert.That(item.Status, Is.True); Assert.That(item.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(item.Entry, Is.EqualTo(entry)); Assert.That(item.User, Is.EqualTo(user)); Assert.That(item.Application, Is.EqualTo(application)); Assert.That(item.Inputs, Is.Empty);
    }

    /// <summary>字段声明类型限制路径解释，不能仅按同名额外字段断言专用事件合同。</summary>
    private static SimpleAttributeOperand Field(UaNodeId owner, string name) => new()
    {
        TypeDefinitionId = owner,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = new[] { new UaQualifiedName(0, name) }
    };

    /// <summary>从 Publish 通知读出的配置审计字段，包含会话主体、输入参数和操作结果。</summary>
    private sealed record AuditObservation(UaNodeId Type, UaNodeId Source, UaNodeId Method, bool Status, uint StatusCode,
        string? Entry, string? User, string? Application, UaVariant[] Inputs, UaNodeId CertificateGroup, UaNodeId CertificateType, UaNodeId TrustList);
}
