using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>标准事务诊断通过真实Session核对受影响对象、失败状态、取消完成和独占快照。</summary>
public sealed class ConfigurationDiagnosticsTests
{
    /// <summary>失败提交丢弃整批候选并报告错误；取消结果和进行中品质均遵守Part12而非伪造Good。</summary>
    [Test]
    public async Task StandardDiagnosticsReportStagedTargetsFailedApplyAndSuccessfulCancellation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25)); using var fixture = new SecurityHandshakeFixture();
        using var additional = CertificateFixture.CreateAuthority(null, "CN=Discarded Transaction Root");
        await using var server = ServerConfigurationTests.Server(fixture); var configuration = server.EnableServerConfiguration(new() { InApplicationSetup = true });
        server.EnableUserManagement(UserManagementTests.Options()).AddUser("admin", UserManagementTests.InitialPassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(client, endpoint, timeout.Token);
        var remote = new UaServerConfigurationClient(client); var capabilities = await remote.ReadCapabilitiesAsync(timeout.Token);
        Assert.That(capabilities.SupportsTransactions, Is.True); Assert.That(capabilities.InApplicationSetup, Is.True);
        var initial = await remote.ReadTransactionDiagnosticsAsync(timeout.Token); Assert.That(initial.HasStarted, Is.False); Assert.That(initial.Errors, Is.Empty);
        var emptyApply = await Assert.ThrowsAsync<UaException>(async () => await remote.ApplyChangesAsync(timeout.Token)); Assert.That(emptyApply!.StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
        var emptyCancel = await Assert.ThrowsAsync<UaException>(async () => await remote.CancelChangesAsync(timeout.Token)); Assert.That(emptyCancel!.StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
        var initialRead = await client.ReadAsync(new()
        {
            NodesToRead = UaServerConfigurationDeclarations.Diagnostics[^1].Fields.Select(field =>
            new ReadValueId { NodeId = field.InstanceId, AttributeId = UaAttributeIds.Value }).ToArray()
        }, timeout.Token);
        Assert.That(initialRead.Results!.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.BadOutOfService));
        await remote.DeleteCertificateAsync(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, timeout.Token);
        await new UaTrustListClient(client).AddCertificateAsync(additional.RawData, true, timeout.Token);
        var pending = await remote.ReadTransactionDiagnosticsAsync(timeout.Token);
        Assert.That(pending.HasStarted, Is.True); Assert.That(pending.IsActive, Is.True);
        Assert.That(pending.StartTime, Is.EqualTo(fixture.Clock.GetUtcNow().UtcDateTime)); Assert.That(pending.EndTime.Ticks, Is.Zero);
        Assert.That(pending.AffectedCertificateGroups, Is.EqualTo(new[] { UaServerConfigurationIds.DefaultApplicationGroup }));
        Assert.That(pending.AffectedTrustLists, Is.EqualTo(new[] { UaTrustListIds.Instance })); Assert.That(pending.Errors, Is.Empty);
        Assert.That(configuration.TrustList.Read().TrustedCertificates, Has.Length.EqualTo(2));
        var activeRead = await client.ReadAsync(new()
        {
            NodesToRead = UaServerConfigurationDeclarations.Diagnostics[^1].Fields.Select(field => new ReadValueId
            {
                NodeId = field.InstanceId,
                AttributeId = UaAttributeIds.Value
            }).ToArray()
        }, timeout.Token);
        Assert.That(activeRead.Results![2].StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        var error = await Assert.ThrowsAsync<UaException>(async () => await remote.ApplyChangesAsync(timeout.Token)); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        var failed = await remote.ReadTransactionDiagnosticsAsync(timeout.Token);
        Assert.That(failed.Result, Is.EqualTo(UaStatusCodes.BadInvalidState)); Assert.That(failed.EndTime, Is.EqualTo(fixture.Clock.GetUtcNow().UtcDateTime));
        Assert.That(failed.Errors.Single().TargetId, Is.EqualTo(UaServerConfigurationIds.InstanceId)); Assert.That(failed.Errors.Single().Error, Is.EqualTo(failed.Result));
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        Assert.That(failed.IsActive, Is.False); Assert.That(configuration.TrustList.Read().TrustedCertificates, Has.Length.EqualTo(1));
        error = await Assert.ThrowsAsync<UaException>(async () => await remote.ApplyChangesAsync(timeout.Token)); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
        var copied = configuration.GetTransactionDiagnostics(); copied.AffectedTrustLists[0] = default; copied.Errors[0].TargetId = default;
        var intact = configuration.GetTransactionDiagnostics(); Assert.That(intact.AffectedTrustLists.Single(), Is.EqualTo(UaTrustListIds.Instance));
        Assert.That(intact.Errors.Single().TargetId, Is.EqualTo(UaServerConfigurationIds.InstanceId));
        await remote.CreateSigningRequestAsync(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, null, false, null, timeout.Token);
        await remote.CancelChangesAsync(timeout.Token);
        var cancelled = await remote.ReadTransactionDiagnosticsAsync(timeout.Token); Assert.That(cancelled.Result, Is.EqualTo(UaStatusCodes.BadRequestCancelledByClient)); Assert.That(cancelled.Errors, Is.Empty);
        Assert.That(cancelled.EndTime, Is.EqualTo(fixture.Clock.GetUtcNow().UtcDateTime));
        await remote.CreateSigningRequestAsync(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, null, false, null, timeout.Token);
        var successor = await remote.ReadTransactionDiagnosticsAsync(timeout.Token); Assert.That(successor.AffectedTrustLists, Is.Empty); Assert.That(successor.EndTime.Ticks, Is.Zero);
        await remote.ApplyChangesAsync(timeout.Token);
        Assert.That((await remote.ReadTransactionDiagnosticsAsync(timeout.Token)).EndTime, Is.EqualTo(fixture.Clock.GetUtcNow().UtcDateTime));
    }

    /// <summary>未关闭的写句柄只延后Apply，原候选与拥有者不变；关闭后同一事务可以真实发布目录。</summary>
    [Test]
    public async Task ActiveWriterDefersApplyWithoutDiscardingTransactionAndCloseAllowsCommit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25)); using var fixture = new SecurityHandshakeFixture();
        using var additional = CertificateFixture.CreateAuthority(null, "CN=Writer Transaction Root");
        await using var server = ServerConfigurationTests.Server(fixture); var configuration = server.EnableServerConfiguration();
        server.EnableUserManagement(UserManagementTests.Options()).AddUser("admin", UserManagementTests.InitialPassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(client, endpoint, timeout.Token);
        var remote = new UaServerConfigurationClient(client); var trust = new UaTrustListClient(client); var files = new UaFileSystemClient(client);
        await trust.AddCertificateAsync(additional.RawData, true, timeout.Token);
        var handle = await files.OpenFileAsync(UaTrustListIds.Instance, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await remote.ApplyChangesAsync(timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState)); Assert.That((await remote.ReadTransactionDiagnosticsAsync(timeout.Token)).IsActive, Is.True);
        Assert.That(configuration.TrustList.Read().TrustedCertificates, Has.Length.EqualTo(2)); Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Has.Length.EqualTo(1));
        await files.CloseFileAsync(UaTrustListIds.Instance, handle, timeout.Token); await remote.ApplyChangesAsync(timeout.Token);
        Assert.That(configuration.TrustList.OpenCount, Is.Zero); Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates,
            Is.EquivalentTo(new[] { fixture.Certificates.Root.RawData, additional.RawData }));
        var completed = await remote.ReadTransactionDiagnosticsAsync(timeout.Token); Assert.That(completed.Result, Is.EqualTo(UaStatusCodes.Good)); Assert.That(completed.IsActive, Is.False);
    }

    /// <summary>坏品质允许省略Value；活动Result缺值和从未开始过的全坏品质均保持准确状态。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task DiagnosticQualityStatesAllowMissingBadValues(bool active)
    {
        using var fixture = new SecurityHandshakeFixture(); await using var server = ServerConfigurationTests.Server(fixture); var configuration = server.EnableServerConfiguration();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
        if (active) configuration.DeleteCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType);
        var remote = new UaServerConfigurationClient(ServerConfigurationTests.Local(server, response =>
        {
            if (response is ReadResponse read)
                for (var index = 0; index < read.Results!.Length; index++)
                    if (read.Results[index].StatusCode != UaStatusCodes.Good) read.Results[index] = read.Results[index] with { Value = null };
            return response;
        }));
        var snapshot = await remote.ReadTransactionDiagnosticsAsync(); Assert.That(snapshot.HasStarted, Is.EqualTo(active)); Assert.That(snapshot.IsActive, Is.EqualTo(active));
        if (active) Assert.That(snapshot.AffectedCertificateGroups, Is.EqualTo(new[] { UaServerConfigurationIds.DefaultApplicationGroup }));
    }

    /// <summary>标准浏览名允许非默认实例身份，客户端必须沿真实引用解析六字段而非硬编码数字节点。</summary>
    [Test]
    public async Task DiagnosticsResolveLegalCustomFieldIdentitiesThroughBrowsePaths()
    {
        await using var server = new UaServer(); var space = server.AddressSpace; var root = new UaNodeId("custom-diagnostics", 1);
        space.AddNode(new(UaServerConfigurationIds.InstanceId, NodeClass.Object, new(0, "ServerConfiguration"), default));
        space.AddNode(new(root, NodeClass.Object, new(0, "TransactionDiagnostics"), default)); space.AddReference(UaServerConfigurationIds.InstanceId, UaNodeIds.HasComponent, root);
        var now = CertificateFixture.Now.UtcDateTime;
        var values = new[] { UaVariant.FromDateTime(now), UaVariant.FromDateTime(now.AddSeconds(1)), UaVariant.FromStatusCode(UaStatusCodes.BadRequestCancelledByClient),
            new UaVariant(UaBuiltInType.NodeId, new[] { UaTrustListIds.Instance }, true), new UaVariant(UaBuiltInType.NodeId, new[] { UaServerConfigurationIds.DefaultApplicationGroup }, true),
            new UaVariant(UaBuiltInType.ExtensionObject, Array.Empty<UaExtensionObject>(), true) };
        var fields = UaServerConfigurationDeclarations.Diagnostics[^1].Fields;
        for (var index = 0; index < fields.Length; index++)
        {
            var field = fields[index]; var id = new UaNodeId("diagnostic/" + field.Name, 1);
            space.AddNode(new(id, NodeClass.Variable, new(0, field.Name), default, field.Argument.DataType, new(values[index]), valueRank: field.Argument.ValueRank));
            space.AddReference(root, UaNodeIds.HasProperty, id);
        }
        var snapshot = await new UaServerConfigurationClient(ServerConfigurationTests.Local(server)).ReadTransactionDiagnosticsAsync();
        Assert.That(snapshot.StartTime, Is.EqualTo(now)); Assert.That(snapshot.EndTime, Is.EqualTo(now.AddSeconds(1))); Assert.That(snapshot.HasStarted, Is.True); Assert.That(snapshot.IsActive, Is.False);
        Assert.That(snapshot.Result, Is.EqualTo(UaStatusCodes.BadRequestCancelledByClient)); Assert.That(snapshot.AffectedTrustLists.Single(), Is.EqualTo(UaTrustListIds.Instance));
        Assert.That(snapshot.AffectedCertificateGroups.Single(), Is.EqualTo(UaServerConfigurationIds.DefaultApplicationGroup)); Assert.That(snapshot.Errors, Is.Empty);
    }

    /// <summary>最后一个Session关闭不等待在途配置授权锁，原请求退役后候选被取消且既有维护任务最终退出。</summary>
    [Test]
    public async Task LastSessionCanCloseWhileItsConfigurationMutationHoldsTheGate()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25)); using var fixture = new SecurityHandshakeFixture();
        using var release = new ManualResetEventSlim(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var armed = 0; var checks = 0;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt),
            Authorization = new()
            {
                ResolveRoles = _ =>
                {
                    if (Volatile.Read(ref armed) != 0 && Interlocked.Increment(ref checks) == 2)
                    { entered.TrySetResult(); release.Wait(timeout.Token); }
                    return new[] { UaRoleIds.SecurityAdmin };
                }
            }
        };
        var configuration = server.EnableServerConfiguration(); server.EnableUserManagement(UserManagementTests.Options()).AddUser("admin", UserManagementTests.InitialPassword);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(client, endpoint, timeout.Token);
        var remote = new UaServerConfigurationClient(client); await remote.DeleteCertificateAsync(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, timeout.Token);
        Volatile.Write(ref armed, 1);
        var pending = Task.Run(async () => await remote.CreateSigningRequestAsync(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, null, false, null, timeout.Token));
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            var closed = await client.CloseSessionAsync(new() { DeleteSubscriptions = true }, timeout.Token);
            Assert.That(closed.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good)); Assert.That(configuration.NeedsSessionCleanup, Is.True);
        }
        finally { release.Set(); }
        var error = await Assert.ThrowsAsync<UaException>(async () => await pending); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        while (configuration.NeedsSessionCleanup) await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        var cancelled = configuration.GetTransactionDiagnostics(); Assert.That(cancelled.IsActive, Is.False); Assert.That(cancelled.Result, Is.EqualTo(UaStatusCodes.BadRequestCancelledByRequest));
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        await client.OpenSessionAsync(timeout.Token);
        Assert.That((await remote.GetCertificatesAsync(default, timeout.Token)).Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        configuration.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType); configuration.ApplyChanges();
        Assert.That(configuration.GetTransactionDiagnostics().Result, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>诊断响应缺项、坏类型、矩阵和错误结构均在一次读取后拒绝，不能伪造空错误或重放调用。</summary>
    [TestCase("count")]
    [TestCase("field-type")]
    [TestCase("matrix")]
    [TestCase("error-type")]
    [TestCase("error-target")]
    [TestCase("active-end")]
    public async Task MalformedTransactionDiagnosticsAreRejectedWithoutReplay(string fault)
    {
        using var fixture = new SecurityHandshakeFixture(); await using var server = ServerConfigurationTests.Server(fixture); var configuration = server.EnableServerConfiguration(); var reads = 0;
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint()); configuration.DeleteCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType);
        var remote = new UaServerConfigurationClient(ServerConfigurationTests.Local(server, response =>
        {
            if (response is ReadResponse read)
            {
                reads++;
                switch (fault)
                {
                    case "count": read.Results = read.Results![..^1]; break;
                    case "field-type": read.Results![0] = new(UaVariant.FromUInt32(1)); break;
                    case "matrix": read.Results![3] = new(new UaVariant(UaBuiltInType.NodeId, new[] { UaNodeIds.Server }, true, new[] { 1 })); break;
                    case "error-type": read.Results![5] = new(new UaVariant(UaBuiltInType.ExtensionObject, new[] { UaMessageEncoding.EncodeExtension(new Argument()) }, true)); break;
                    case "error-target": read.Results![5] = new(new UaVariant(UaBuiltInType.ExtensionObject, new[] { UaMessageEncoding.EncodeExtension(new TransactionErrorType { Error = UaStatusCodes.BadInvalidState }) }, true)); break;
                    case "active-end": read.Results![1] = new(UaVariant.FromDateTime(CertificateFixture.Now.UtcDateTime)); break;
                }
            }
            return response;
        }));
        var error = await Assert.ThrowsAsync<UaException>(async () => await remote.ReadTransactionDiagnosticsAsync());
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError)); Assert.That(reads, Is.EqualTo(1));
    }
}
