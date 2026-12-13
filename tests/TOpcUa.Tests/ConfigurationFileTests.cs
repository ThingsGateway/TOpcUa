using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过真实加密TCP验证配置文件正文、目标、版本、会话、权限和持久事务生命周期。</summary>
public sealed class ConfigurationFileTests
{
    /// <summary>标准声明的读回调只描述静态合同，外部保留声明节点不应延长已停止配置文件实例的寿命。</summary>
    [Test]
    public async Task RetainedDeclarationsReleaseStoppedConfigurationFile()
    {
        using var security = new SecurityHandshakeFixture();
        await using var server = ServerConfigurationTests.Server(security);
        var configuration = server.EnableServerConfiguration();
        var retained = await CreateStoppedConfigurationDeclarations(configuration, server)
            .ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        Assert.That(retained.Instance.IsAlive, Is.False);
        Assert.That(retained.Declarations, Is.Not.Empty);
        foreach (var node in retained.Declarations)
            Assert.That(node.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfService));
        GC.KeepAlive(retained.Declarations);
        GC.KeepAlive(server);
    }

    /// <summary>用独立栈帧停止未安装的实例，仅将真实声明节点与弱引用交给生命周期断言。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(UaNode[] Declarations, WeakReference Instance)> CreateStoppedConfigurationDeclarations(
        UaServerConfiguration configuration, UaServer server)
    {
        var instance = new UaConfigurationFile(configuration, server, new() { Provider = new ConfigurationFileProvider() });
        var nodes = new List<UaNode>();
        UaConfigurationFile.AppendModel(instance, nodes, new List<UaModelReference>());
        var declarations = UaConfigurationFileDeclarations.Layouts.Where(static layout => layout.Name != "Instance")
            .SelectMany(static layout => layout.Properties).Select(static property => property.Id).ToHashSet();
        await instance.StopAsync();
        return (nodes.Where(node => declarations.Contains(node.NodeId)).ToArray(), new WeakReference(instance));
    }

    /// <summary>八个文件方法共同验证源生成标准正文，Size不支持仍可完整分块下载。</summary>
    [Test]
    public async Task EncryptedFileMethodsRoundTripStandardBinaryConfigurationAndVersion()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)); await using var fixture = new ConfigurationFileFixture();
        await fixture.StartAsync(timeout.Token); var remote = fixture.Remote;
        Assert.That(await remote.ReadVersionAsync(timeout.Token), Is.EqualTo(ConfigurationFileProvider.InitialVersion));
        var original = await remote.ReadAsync(timeout.Token);
        Assert.That(ConfigurationFileProvider.Decode(original).ConfigurationVersion, Is.EqualTo(ConfigurationFileProvider.InitialVersion));
        var handle = await remote.Files.OpenFileAsync(remote.NodeId, UaFileOpenMode.Read, timeout.Token);
        var prefix = await remote.Files.ReadFileAsync(remote.NodeId, handle, 7, timeout.Token);
        Assert.That(prefix, Is.EqualTo(original[..7])); Assert.That(await remote.Files.GetPositionAsync(remote.NodeId, handle, timeout.Token), Is.EqualTo(7));
        await remote.Files.SetPositionAsync(remote.NodeId, handle, 0, timeout.Token);
        Assert.That(await remote.Files.ReadFileAsync(remote.NodeId, handle, 7, timeout.Token), Is.EqualTo(prefix));
        await remote.Files.CloseFileAsync(remote.NodeId, handle, timeout.Token);
        var properties = await fixture.Client.ReadAsync(new()
        {
            NodesToRead = new[] {
            new ReadValueId { NodeId = UaConfigurationFileIds.InstanceSize, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = UaConfigurationFileIds.InstanceSupportedDataType, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = UaConfigurationFileIds.InstanceAvailableNetworks, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(properties.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadNotSupported));
        Assert.That(properties.Results[1].Value!.Value.Value, Is.EqualTo(new UaNodeId(UaDataTypeIds.ApplicationConfigurationDataType)));
        Assert.That(properties.Results[2].Value!.Value.Value, Is.EqualTo(new[] { "loopback" }));
        var result = await remote.WriteAsync(ConfigurationFileProvider.Encode(ConfigurationFileProvider.UpdatedVersion, "urn:configuration:updated"),
            ConfigurationFileProvider.InitialVersion, ConfigurationFileFixture.Targets(), cancellationToken: timeout.Token);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(result.NewVersion, Is.EqualTo(ConfigurationFileProvider.UpdatedVersion)); Assert.That(result.UpdateId, Is.EqualTo(Guid.Empty));
        Assert.That(result.TargetResults, Is.EqualTo(new[] { UaStatusCodes.Good })); Assert.That(fixture.Provider.ApplyCalls, Is.EqualTo(1));
        Assert.That(await remote.ReadVersionAsync(timeout.Token), Is.EqualTo(ConfigurationFileProvider.UpdatedVersion));
        Assert.That(fixture.Provider.LastTargets.Single().Path, Is.EqualTo("ApplicationIdentity"));
        var updated = ConfigurationFileProvider.Decode(await remote.ReadAsync(timeout.Token));
        Assert.That(updated.ApplicationIdentity!.ApplicationUri, Is.EqualTo("urn:configuration:updated"));
        Assert.That(fixture.Server.Configuration!.ConfigurationFile!.OpenCount, Is.Zero);
        Assert.That(fixture.Server.AddressSpace.IsSubtypeOf(UaConfigurationFileIds.ApplicationType, UaNodeIds.FileType), Is.True);
    }

    /// <summary>无提供者时只安装完整类型及可选声明，不公布不能执行的实例。</summary>
    [Test]
    public async Task OptionalConfigurationFileInstanceRequiresAnExplicitProvider()
    {
        using var security = new SecurityHandshakeFixture(); await using var server = ServerConfigurationTests.Server(security);
        server.EnableServerConfiguration();
        Assert.That(server.AddressSpace.TryGetNode(UaConfigurationFileIds.Instance, out _), Is.False);
        Assert.That(server.AddressSpace.TryGetNode(UaConfigurationFileIds.Declaration, out var declaration), Is.True);
        Assert.That(declaration!.TypeDefinition, Is.EqualTo(UaConfigurationFileIds.ApplicationType));
        Assert.That(server.AddressSpace.IsSubtypeOf(UaConfigurationFileIds.ApplicationType, UaConfigurationFileIds.Type), Is.True);
        var signature = server.AddressSpace.Browse(new() { NodeId = UaConfigurationFileIds.MethodTypeCloseAndUpdate, ResultMask = UaBrowseResultMasks.All });
        Assert.That(signature.Select(value => value.NodeId.NodeId), Does.Contain(UaConfigurationFileIds.MethodTypeCloseAndUpdateInput));
    }

    /// <summary>版本冲突和宿主目标拒绝都不应用，目标拒绝必须保留Uncertain及逐项状态。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task VersionConflictOrRejectedTargetsLeaveTheActiveConfigurationUntouched(bool targetRejected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); var provider = new ConfigurationFileProvider { RejectTarget = targetRejected };
        await using var fixture = new ConfigurationFileFixture(provider); await fixture.StartAsync(timeout.Token);
        var proposed = ConfigurationFileProvider.Encode(ConfigurationFileProvider.UpdatedVersion, "urn:configuration:rejected");
        if (targetRejected)
        {
            var result = await fixture.Remote.WriteAsync(proposed, ConfigurationFileProvider.InitialVersion, ConfigurationFileFixture.Targets(), cancellationToken: timeout.Token);
            Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Uncertain)); Assert.That(result.TargetResults, Is.EqualTo(new[] { UaStatusCodes.BadNotSupported }));
            Assert.That(result.NewVersion, Is.Zero); Assert.That(result.UpdateId, Is.EqualTo(Guid.Empty));
        }
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Remote.WriteAsync(proposed, ConfigurationFileProvider.UpdatedVersion, ConfigurationFileFixture.Targets(), cancellationToken: timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        }
        Assert.That(provider.ApplyCalls, Is.Zero); Assert.That(provider.CurrentVersion, Is.EqualTo(ConfigurationFileProvider.InitialVersion));
        Assert.That(fixture.Server.Configuration!.ConfigurationFile!.OpenCount, Is.Zero);
        provider.RejectTarget = false;
        var success = await fixture.Remote.WriteAsync(proposed, ConfigurationFileProvider.InitialVersion, ConfigurationFileFixture.Targets(), cancellationToken: timeout.Token);
        Assert.That(success.StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(provider.ApplyCalls, Is.EqualTo(1));
    }

    /// <summary>原句柄只能由原Session操作，写入和证书事务双向互斥，普通关闭放弃写入并归还独占。</summary>
    [Test]
    public async Task SessionOwnershipAndPushTransactionsRemainExclusiveUntilTheWriterReallyCloses()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)); await using var fixture = new ConfigurationFileFixture(); await fixture.StartAsync(timeout.Token);
        await using var other = ServerConfigurationTests.Client(fixture.Security); await ServerConfigurationTests.Open(other, fixture.Endpoint, timeout.Token);
        var remote = fixture.Remote; var handle = await remote.Files.OpenFileAsync(remote.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await new UaFileSystemClient(other).CloseFileAsync(remote.NodeId, handle, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        error = Assert.Throws<UaException>(() => fixture.Server.Configuration!.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTransactionPending));
        await remote.Files.CloseFileAsync(remote.NodeId, handle, timeout.Token);
        Assert.That(fixture.Provider.ApplyCalls, Is.Zero); Assert.That(fixture.Server.Configuration!.ConfigurationFile!.OpenCount, Is.Zero);
        fixture.Server.Configuration.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType);
        error = await Assert.ThrowsAsync<UaException>(async () => await remote.Files.OpenFileAsync(remote.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTransactionPending)); fixture.Server.Configuration.CancelChanges();
        handle = await remote.Files.OpenFileAsync(remote.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        await remote.Files.CloseFileAsync(remote.NodeId, handle, timeout.Token);
    }

    /// <summary>确认必须指定当前已生效的准确身份，错误身份不改变状态，重复正确确认幂等。</summary>
    [Test]
    public async Task ConfirmationUsesTheExactAppliedUpdateIdentityAndReleasesTransactionOnlyOnce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); var provider = new ConfigurationFileProvider(true);
        await using var fixture = new ConfigurationFileFixture(provider); await fixture.StartAsync(timeout.Token);
        var update = await fixture.Remote.WriteAsync(ConfigurationFileProvider.Encode(ConfigurationFileProvider.UpdatedVersion, "urn:configuration:confirmed"),
            ConfigurationFileProvider.InitialVersion, ConfigurationFileFixture.Targets(), TimeSpan.FromSeconds(10), cancellationToken: timeout.Token);
        Assert.That(update.UpdateId, Is.Not.EqualTo(Guid.Empty)); Assert.That(provider.ApplyCalls, Is.EqualTo(1));
        var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Remote.ConfirmUpdateAsync(Guid.NewGuid(), timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState)); Assert.That(provider.ConfirmCalls, Is.Zero);
        Assert.That(fixture.Server.Configuration!.ConfigurationFile!.PendingUpdateId, Is.EqualTo(update.UpdateId));
        await fixture.Remote.ConfirmUpdateAsync(update.UpdateId, timeout.Token); await fixture.Remote.ConfirmUpdateAsync(update.UpdateId, timeout.Token);
        Assert.That(provider.ConfirmCalls, Is.EqualTo(1)); Assert.That(fixture.Server.Configuration.ConfigurationFile.PendingUpdateId, Is.Null);
        Assert.That((await provider.GetPendingAsync(timeout.Token)), Is.Null);
        fixture.Server.Configuration.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType); fixture.Server.Configuration.CancelChanges();
    }

    /// <summary>截止前可确认，准确截止及截止后必须先回滚并拒绝确认，不能多给一轮维护宽限。</summary>
    [TestCase(-1)]
    [TestCase(0)]
    [TestCase(1)]
    public async Task ConfirmationDeadlineHasAnExactUtcBoundary(int offsetTicks)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); var clock = new HandshakeClock(); var provider = new ConfigurationFileProvider(true);
        await using var fixture = new ConfigurationFileFixture(provider, clock: clock); await fixture.StartAsync(timeout.Token);
        var update = await fixture.Remote.WriteAsync(ConfigurationFileProvider.Encode(ConfigurationFileProvider.UpdatedVersion, "urn:configuration:deadline"),
            ConfigurationFileProvider.InitialVersion, ConfigurationFileFixture.Targets(), TimeSpan.FromSeconds(5), cancellationToken: timeout.Token);
        clock.Advance(TimeSpan.FromSeconds(5) + TimeSpan.FromTicks(offsetTicks));
        if (offsetTicks < 0) { await fixture.Remote.ConfirmUpdateAsync(update.UpdateId, timeout.Token); Assert.That(provider.ConfirmCalls, Is.EqualTo(1)); Assert.That(provider.RevertCalls, Is.Zero); }
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Remote.ConfirmUpdateAsync(update.UpdateId, timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState)); Assert.That(provider.ConfirmCalls, Is.Zero); Assert.That(provider.RevertCalls, Is.EqualTo(1));
            Assert.That(provider.CurrentVersion, Is.EqualTo(ConfigurationFileProvider.InitialVersion));
        }
    }

    /// <summary>重启恢复先判断已经过期的候选，不把停机期间过期的配置短暂应用。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task StartupRecoveryRevertsExpiredStagedOrAppliedUpdatesBeforeServingRequests(bool applied)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); var provider = new ConfigurationFileProvider(true); var clock = new HandshakeClock();
        var now = clock.GetUtcNow().UtcDateTime; var pending = new UaPendingConfigurationUpdate(Guid.NewGuid(), ConfigurationFileProvider.InitialVersion,
            ConfigurationFileProvider.UpdatedVersion, now, now.AddSeconds(1), false);
        await provider.StageAsync(pending, ConfigurationFileProvider.Encode(pending.NewVersion, "urn:configuration:recovery"), ConfigurationFileFixture.Targets(), timeout.Token);
        if (applied) await provider.ApplyPendingAsync(pending.UpdateId, timeout.Token);
        clock.Advance(TimeSpan.FromSeconds(1)); await using var fixture = new ConfigurationFileFixture(provider, clock: clock); await fixture.StartAsync(timeout.Token);
        Assert.That(provider.RevertCalls, Is.EqualTo(1)); Assert.That(provider.ApplyCalls, Is.EqualTo(applied ? 1 : 0)); Assert.That(await provider.GetPendingAsync(timeout.Token), Is.Null);
        Assert.That(ConfigurationFileProvider.Decode(await fixture.Remote.ReadAsync(timeout.Token)).ConfigurationVersion, Is.EqualTo(ConfigurationFileProvider.InitialVersion));
    }

    /// <summary>停止保留已应用待确认事务，再挂载同一提供者后仍只接受原准确身份。</summary>
    [Test]
    public async Task StopAndReattachPreserveTheOriginalPendingIdentityAndAllowConfirmation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40)); var provider = new ConfigurationFileProvider(true); Guid id;
        await using (var first = new ConfigurationFileFixture(provider))
        {
            await first.StartAsync(timeout.Token);
            id = (await first.Remote.WriteAsync(ConfigurationFileProvider.Encode(ConfigurationFileProvider.UpdatedVersion, "urn:configuration:reattach"),
                ConfigurationFileProvider.InitialVersion, ConfigurationFileFixture.Targets(), cancellationToken: timeout.Token)).UpdateId;
        }
        Assert.That((await provider.GetPendingAsync(timeout.Token))!.Value.UpdateId, Is.EqualTo(id));
        await using var next = new ConfigurationFileFixture(provider); await next.StartAsync(timeout.Token);
        Assert.That(next.Server.Configuration!.ConfigurationFile!.PendingUpdateId, Is.EqualTo(id));
        await next.Remote.ConfirmUpdateAsync(id, timeout.Token); Assert.That(provider.ApplyCalls, Is.EqualTo(1)); Assert.That(provider.ConfirmCalls, Is.EqualTo(1));
    }

    /// <summary>延迟更新先返回候选版本；原配置在到期前不变，到期后台只应用一次并清除非确认事务。</summary>
    [Test]
    public async Task InterruptingUpdateReturnsBeforeApplyingAndAppliesOnlyAfterItsDeadline()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); var provider = new ConfigurationFileProvider { InterruptsSessions = true }; var clock = new HandshakeClock();
        await using var fixture = new ConfigurationFileFixture(provider, clock: clock); await fixture.StartAsync(timeout.Token);
        var update = await fixture.Remote.WriteAsync(ConfigurationFileProvider.Encode(ConfigurationFileProvider.UpdatedVersion, "urn:configuration:delayed"),
            ConfigurationFileProvider.InitialVersion, ConfigurationFileFixture.Targets(), restartDelayTime: TimeSpan.FromMilliseconds(150), cancellationToken: timeout.Token);
        Assert.That(update.NewVersion, Is.EqualTo(ConfigurationFileProvider.UpdatedVersion)); Assert.That(provider.ApplyCalls, Is.Zero);
        while ((await provider.GetPendingAsync(timeout.Token))?.ResponsePending != false) await Task.Delay(10, timeout.Token);
        Assert.That((await provider.GetPendingAsync(timeout.Token))!.Value.ApplyAtUtc, Is.EqualTo(clock.GetUtcNow().UtcDateTime.AddMilliseconds(150)));
        clock.Advance(TimeSpan.FromMilliseconds(150));
        await UntilAsync(() => provider.ApplyCalls == 1 && fixture.Server.Configuration!.ConfigurationFile!.PendingUpdateId == null, timeout.Token);
        Assert.That(provider.ConfirmCalls, Is.EqualTo(1)); Assert.That(provider.CurrentVersion, Is.EqualTo(update.NewVersion));
    }

    /// <summary>真实空闲TimerX释放放弃的写句柄，Session关闭也沿相同文件引擎归还独占。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task IdleTimeoutOrSessionCloseReleasesTheAbandonedWriter(bool closeSession)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); await using var fixture = new ConfigurationFileFixture(options: options => options with { ActivityTimeout = TimeSpan.FromMilliseconds(100) });
        await fixture.StartAsync(timeout.Token); var file = fixture.Server.Configuration!.ConfigurationFile!;
        _ = await fixture.Remote.Files.OpenFileAsync(file.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        if (closeSession) await fixture.Client.CloseSessionAsync(new() { DeleteSubscriptions = true }, timeout.Token);
        await UntilAsync(() => file.OpenCount == 0, timeout.Token);
        Assert.That(fixture.Provider.ApplyCalls, Is.Zero); Assert.That(file.CloseFailureCount, Is.Zero);
        fixture.Server.Configuration.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType); fixture.Server.Configuration.CancelChanges();
    }

    /// <summary>提供者打开期间停止服务器会取消原操作并排空，不能留下流或执行迟到配置。</summary>
    [Test]
    public async Task StopCancelsAProviderReadAndDrainsItsRegisteredFileResource()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var provider = new ConfigurationFileProvider
        {
            BeforeRead = async token =>
            {
                entered.TrySetResult(); try { await Task.Delay(Timeout.Infinite, token); } finally { cancelled.TrySetResult(); }
            }
        };
        await using var fixture = new ConfigurationFileFixture(provider); await fixture.StartAsync(timeout.Token);
        var opening = fixture.Remote.Files.OpenFileAsync(fixture.Remote.NodeId, UaFileOpenMode.Read, timeout.Token).AsTask(); await entered.Task.WaitAsync(timeout.Token);
        await fixture.Server.DisposeAsync(); await cancelled.Task.WaitAsync(timeout.Token);
        Assert.That(fixture.Server.Configuration!.ConfigurationFile!.OpenCount, Is.Zero); Assert.That(provider.ApplyCalls, Is.Zero);
        Assert.That(async () => await opening, Throws.Exception);
    }

    /// <summary>立即应用和持久应用失败都保留旧配置，关闭句柄并允许修正后的同一版本更新。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task AtomicProviderFailureLeavesThePreviousVersionAndAllowsAValidSuccessor(bool durable)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)); var provider = new ConfigurationFileProvider(durable) { FailApply = true };
        await using var fixture = new ConfigurationFileFixture(provider); await fixture.StartAsync(timeout.Token);
        var proposed = ConfigurationFileProvider.Encode(ConfigurationFileProvider.UpdatedVersion, "urn:configuration:atomic");
        var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Remote.WriteAsync(proposed, ConfigurationFileProvider.InitialVersion,
            ConfigurationFileFixture.Targets(), cancellationToken: timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadConfigurationError)); Assert.That(provider.CurrentVersion, Is.EqualTo(ConfigurationFileProvider.InitialVersion));
        Assert.That(provider.ApplyCalls, Is.Zero); Assert.That(await provider.GetPendingAsync(timeout.Token), Is.Null);
        Assert.That(fixture.Server.Configuration!.ConfigurationFile!.OpenCount, Is.Zero);
        provider.FailApply = false;
        var success = await fixture.Remote.WriteAsync(proposed, ConfigurationFileProvider.InitialVersion, ConfigurationFileFixture.Targets(), cancellationToken: timeout.Token);
        Assert.That(success.NewVersion, Is.EqualTo(ConfigurationFileProvider.UpdatedVersion)); Assert.That(provider.ApplyCalls, Is.EqualTo(1));
        if (durable) await fixture.Remote.ConfirmUpdateAsync(success.UpdateId, timeout.Token);
    }

    /// <summary>回滚存储失败保留原准确事务和配置独占，存储恢复后同一身份可重试回滚。</summary>
    [Test]
    public async Task FailedRollbackRetainsItsIdentityAndReservationUntilAnExactRetrySucceeds()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); var provider = new ConfigurationFileProvider(true) { FailRevert = true }; var clock = new HandshakeClock();
        await using var fixture = new ConfigurationFileFixture(provider, clock: clock); await fixture.StartAsync(timeout.Token);
        var update = await fixture.Remote.WriteAsync(ConfigurationFileProvider.Encode(ConfigurationFileProvider.UpdatedVersion, "urn:configuration:rollback"),
            ConfigurationFileProvider.InitialVersion, ConfigurationFileFixture.Targets(), TimeSpan.FromSeconds(10), cancellationToken: timeout.Token);
        clock.Advance(TimeSpan.FromSeconds(10));
        var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Remote.ConfirmUpdateAsync(update.UpdateId, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable)); Assert.That(fixture.Server.Configuration!.ConfigurationFile!.PendingUpdateId, Is.EqualTo(update.UpdateId));
        error = Assert.Throws<UaException>(() => fixture.Server.Configuration.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTransactionPending));
        provider.FailRevert = false;
        error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Remote.ConfirmUpdateAsync(update.UpdateId, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState)); Assert.That(provider.RevertCalls, Is.EqualTo(1));
        Assert.That(provider.CurrentVersion, Is.EqualTo(ConfigurationFileProvider.InitialVersion)); Assert.That(fixture.Server.Configuration.ConfigurationFile.PendingUpdateId, Is.Null);
    }

    /// <summary>宿主异步验证期间仍保留准确独占，另一个Session和本地证书事务均不能交错进入。</summary>
    [Test]
    public async Task PendingValidationKeepsTheWriterAndPushTransactionsExclusive()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var provider = new ConfigurationFileProvider
        {
            BeforeValidate = async token => { entered.TrySetResult(); await release.Task.WaitAsync(token); }
        };
        await using var fixture = new ConfigurationFileFixture(provider); await fixture.StartAsync(timeout.Token);
        await using var other = ServerConfigurationTests.Client(fixture.Security); await ServerConfigurationTests.Open(other, fixture.Endpoint, timeout.Token);
        var applying = fixture.Remote.WriteAsync(ConfigurationFileProvider.Encode(ConfigurationFileProvider.UpdatedVersion, "urn:configuration:concurrent"),
            ConfigurationFileProvider.InitialVersion, ConfigurationFileFixture.Targets(), cancellationToken: timeout.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            var error = Assert.Throws<UaException>(() => fixture.Server.Configuration!.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTransactionPending));
            error = await Assert.ThrowsAsync<UaException>(async () => await new UaFileSystemClient(other).OpenFileAsync(fixture.Remote.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTransactionPending)); Assert.That(provider.ApplyCalls, Is.Zero);
        }
        finally { release.TrySetResult(); }
        Assert.That((await applying).StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(provider.ApplyCalls, Is.EqualTo(1));
        Assert.That(fixture.Server.Configuration!.ConfigurationFile!.OpenCount, Is.Zero);
    }

    /// <summary>同批后继调用取消导致整条响应未返回时，持久候选只能放弃，不能后台应用。</summary>
    [Test]
    public async Task CancelledCallBatchAbandonsTheUnreturnedInterruptingConfiguration()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)); var provider = new ConfigurationFileProvider { InterruptsSessions = true };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new ConfigurationFileFixture(provider); var hold = new UaNodeId("configuration-file-response-hold", 1);
        fixture.Server.AddressSpace.AddMethod(UaNodeIds.Server, new(hold, NodeClass.Method, new(1, "Hold"), default,
            method: new(Array.Empty<Argument>(), Array.Empty<Argument>(), async (_, token) => { entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); return new(); })));
        await fixture.StartAsync(timeout.Token);
        var handle = await fixture.Remote.Files.OpenFileAsync(fixture.Remote.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        await fixture.Remote.Files.WriteFileAsync(fixture.Remote.NodeId, handle, ConfigurationFileProvider.Encode(ConfigurationFileProvider.UpdatedVersion, "urn:configuration:unreturned"), timeout.Token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var pending = fixture.Client.CallAsync(new() { MethodsToCall = new[] { UpdateRequest(handle), new CallMethodRequest { ObjectId = UaNodeIds.Server, MethodId = hold } } }, cancel.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        Assert.That((await provider.GetPendingAsync(timeout.Token))!.Value.ResponsePending, Is.True); Assert.That(provider.ApplyCalls, Is.Zero);
        cancel.Cancel(); await Assert.CatchAsync<OperationCanceledException>(async () => await pending);
        await UntilAsync(() => fixture.Server.Configuration!.ConfigurationFile!.PendingUpdateId == null, timeout.Token);
        Assert.That(provider.ApplyCalls, Is.Zero); Assert.That(provider.RevertCalls, Is.EqualTo(1)); Assert.That(provider.CurrentVersion, Is.EqualTo(ConfigurationFileProvider.InitialVersion));
        fixture.Server.Configuration!.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType); fixture.Server.Configuration.CancelChanges();
    }

    /// <summary>未记录完整响应的持久候选重启后优先放弃，不能根据过期ApplyAt猜测客户端已收到成功。</summary>
    [Test]
    public async Task StartupDiscardsAStagedUpdateWhoseResponseWasNeverCommitted()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); var provider = new ConfigurationFileProvider(); var clock = new HandshakeClock();
        var pending = new UaPendingConfigurationUpdate(Guid.NewGuid(), ConfigurationFileProvider.InitialVersion, ConfigurationFileProvider.UpdatedVersion,
            clock.GetUtcNow().UtcDateTime.AddSeconds(-1), null, false, true);
        await provider.StageAsync(pending, ConfigurationFileProvider.Encode(pending.NewVersion, "urn:configuration:uncommitted"), ConfigurationFileFixture.Targets(), timeout.Token);
        await using var fixture = new ConfigurationFileFixture(provider, clock: clock); await fixture.StartAsync(timeout.Token);
        Assert.That(provider.RevertCalls, Is.EqualTo(1)); Assert.That(provider.ApplyCalls, Is.Zero); Assert.That(await provider.GetPendingAsync(timeout.Token), Is.Null);
        Assert.That(fixture.Server.Configuration!.ConfigurationFile!.PendingUpdateId, Is.Null);
    }

    /// <summary>恢复元数据必须与生效版本、UTC期限和就绪阶段一致，损坏记录在监听前拒绝且不执行候选。</summary>
    [TestCase("empty-id")]
    [TestCase("same-version")]
    [TestCase("local-apply-time")]
    [TestCase("local-revert-time")]
    [TestCase("revert-before-apply")]
    [TestCase("applied-with-pending-response")]
    [TestCase("active-version-mismatch")]
    public async Task InvalidDurableMetadataIsRejectedBeforeTheServerAcceptsRequests(string fault)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); var provider = new ConfigurationFileProvider(true); var clock = new HandshakeClock();
        var now = clock.GetUtcNow().UtcDateTime; var pending = new UaPendingConfigurationUpdate(Guid.NewGuid(), ConfigurationFileProvider.InitialVersion,
            ConfigurationFileProvider.UpdatedVersion, now.AddMinutes(1), now.AddMinutes(2), false);
        pending = fault switch
        {
            "empty-id" => pending with { UpdateId = Guid.Empty },
            "same-version" => pending with { NewVersion = pending.PreviousVersion },
            "local-apply-time" => pending with { ApplyAtUtc = DateTime.SpecifyKind(pending.ApplyAtUtc, DateTimeKind.Local) },
            "local-revert-time" => pending with { RevertAtUtc = DateTime.SpecifyKind(pending.RevertAtUtc!.Value, DateTimeKind.Unspecified) },
            "revert-before-apply" => pending with { RevertAtUtc = now },
            "applied-with-pending-response" => pending with { IsApplied = true, ResponsePending = true },
            "active-version-mismatch" => pending with { IsApplied = true },
            _ => throw new InvalidOperationException("Unknown durable metadata test.")
        };
        await provider.StageAsync(pending, ConfigurationFileProvider.Encode(pending.NewVersion, "urn:configuration:corrupt"), ConfigurationFileFixture.Targets(), timeout.Token);
        await using var fixture = new ConfigurationFileFixture(provider, clock: clock);
        var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.StartAsync(timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadConfigurationError)); Assert.That(provider.ApplyCalls, Is.Zero); Assert.That(provider.RevertCalls, Is.Zero);
        Assert.That(provider.CurrentVersion, Is.EqualTo(ConfigurationFileProvider.InitialVersion)); Assert.That(await provider.GetPendingAsync(timeout.Token), Is.EqualTo(pending));
        Assert.That(fixture.Server.Configuration!.ConfigurationFile!.OpenCount, Is.Zero);
    }

    /// <summary>同批耗时不会提前消耗RestartDelayTime，延期从完整响应提交后开始计时。</summary>
    [Test]
    public async Task RestartDelayStartsAfterTheWholeCallResponseRatherThanAfterValidation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)); var provider = new ConfigurationFileProvider { InterruptsSessions = true }; var clock = new HandshakeClock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new ConfigurationFileFixture(provider, clock: clock); var hold = new UaNodeId("configuration-file-delay-boundary", 1);
        fixture.Server.AddressSpace.AddMethod(UaNodeIds.Server, new(hold, NodeClass.Method, new(1, "Hold"), default,
            method: new(Array.Empty<Argument>(), Array.Empty<Argument>(), async (_, token) => { entered.TrySetResult(); await release.Task.WaitAsync(token); return new(); })));
        await fixture.StartAsync(timeout.Token); var handle = await fixture.Remote.Files.OpenFileAsync(fixture.Remote.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        await fixture.Remote.Files.WriteFileAsync(fixture.Remote.NodeId, handle, ConfigurationFileProvider.Encode(ConfigurationFileProvider.UpdatedVersion, "urn:configuration:whole-response"), timeout.Token);
        var request = UpdateRequest(handle); request.InputArguments![4] = new(UaBuiltInType.Double, 100d);
        var calling = fixture.Client.CallAsync(new() { MethodsToCall = new[] { request, new CallMethodRequest { ObjectId = UaNodeIds.Server, MethodId = hold } } }, timeout.Token).AsTask();
        try { await entered.Task.WaitAsync(timeout.Token); clock.Advance(TimeSpan.FromSeconds(1)); Assert.That(provider.ApplyCalls, Is.Zero); }
        finally { release.TrySetResult(); }
        Assert.That((await calling).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        while ((await provider.GetPendingAsync(timeout.Token))?.ResponsePending != false) await Task.Delay(10, timeout.Token);
        Assert.That((await provider.GetPendingAsync(timeout.Token))!.Value.ApplyAtUtc, Is.EqualTo(clock.GetUtcNow().UtcDateTime.AddMilliseconds(100)));
        clock.Advance(TimeSpan.FromMilliseconds(100)); await UntilAsync(() => provider.ApplyCalls == 1, timeout.Token);
        Assert.That(provider.CurrentVersion, Is.EqualTo(ConfigurationFileProvider.UpdatedVersion));
    }

    /// <summary>完整响应之前撤权或删除原图阻止候选就绪，普通后继项失败仍保留已完整返回的成功更新。</summary>
    [TestCase("role")]
    [TestCase("model")]
    [TestCase("partial")]
    public async Task ResponseBoundaryPreservesOriginalAuthorityAndIndependentSuccessfulResults(string fault)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)); var provider = new ConfigurationFileProvider { InterruptsSessions = true };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new ConfigurationFileFixture(provider); var hold = new UaNodeId("configuration-file-authority-boundary", 1);
        fixture.Server.AddressSpace.AddMethod(UaNodeIds.Server, new(hold, NodeClass.Method, new(1, "Hold"), default,
            method: new(Array.Empty<Argument>(), Array.Empty<Argument>(), async (_, token) =>
            {
                entered.TrySetResult(); await release.Task.WaitAsync(token);
                return new() { StatusCode = fault == "partial" ? UaStatusCodes.BadOutOfRange : UaStatusCodes.Good };
            })));
        await fixture.StartAsync(timeout.Token); var handle = await fixture.Remote.Files.OpenFileAsync(fixture.Remote.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        await fixture.Remote.Files.WriteFileAsync(fixture.Remote.NodeId, handle, ConfigurationFileProvider.Encode(ConfigurationFileProvider.UpdatedVersion, "urn:configuration:authority"), timeout.Token);
        var calling = fixture.Client.CallAsync(new() { MethodsToCall = new[] { UpdateRequest(handle), new CallMethodRequest { ObjectId = UaNodeIds.Server, MethodId = hold } } }, timeout.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(timeout.Token); Assert.That(provider.ApplyCalls, Is.Zero);
            if (fault == "role") fixture.Server.Roles.RemoveIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
            if (fault == "model") Assert.That(fixture.Server.AddressSpace.DeleteReference(new()
            {
                SourceNodeId = UaServerConfigurationIds.InstanceId,
                ReferenceTypeId = UaNodeIds.HasComponent,
                TargetNodeId = new(UaConfigurationFileIds.Instance),
                IsForward = true,
                DeleteBidirectional = true
            }), Is.EqualTo(UaStatusCodes.Good));
        }
        finally { release.TrySetResult(); }
        var response = await calling; Assert.That(response.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        await UntilAsync(() => fixture.Server.Configuration!.ConfigurationFile!.PendingUpdateId == null, timeout.Token);
        Assert.That(provider.ApplyCalls, Is.EqualTo(fault == "partial" ? 1 : 0)); Assert.That(provider.RevertCalls, Is.EqualTo(fault == "partial" ? 0 : 1));
        Assert.That(provider.CurrentVersion, Is.EqualTo(fault == "partial" ? ConfigurationFileProvider.UpdatedVersion : ConfigurationFileProvider.InitialVersion));
        if (fault == "partial") { Assert.That(response.Results[1].StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfRange)); return; }
        if (fault == "role") fixture.Server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        else fixture.Server.AddressSpace.AddReference(UaServerConfigurationIds.InstanceId, UaNodeIds.HasComponent, UaConfigurationFileIds.Instance);
        fixture.Server.Configuration!.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType); fixture.Server.Configuration.CancelChanges();
    }

    /// <summary>快照超限在复制前拒绝并释放登记资源，失败的读者不能阻止合法写者取得配置独占。</summary>
    [Test]
    public async Task OversizedSnapshotDoesNotLeakItsHandleOrBlockTheNextWriter()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); var provider = new ConfigurationFileProvider();
        var size = (await provider.ReadAsync(timeout.Token)).Length;
        await using var fixture = new ConfigurationFileFixture(provider, options: options => options with { MaximumBytes = size - 1, MaximumBlockBytes = 16 });
        await fixture.StartAsync(timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Remote.ReadAsync(timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded)); Assert.That(fixture.Server.Configuration!.ConfigurationFile!.OpenCount, Is.Zero);
        var handle = await fixture.Remote.Files.OpenFileAsync(fixture.Remote.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        await fixture.Remote.Files.CloseFileAsync(fixture.Remote.NodeId, handle, timeout.Token); Assert.That(provider.ApplyCalls, Is.Zero);
    }

    /// <summary>分块与累计预算分别在实际I/O前检查，拒绝后游标不变，准确上限仍可完整写入再放弃。</summary>
    [Test]
    public async Task BlockAndTotalByteBudgetsPreserveTheWriterPositionOnRejection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fixture = new ConfigurationFileFixture(options: options => options with { MaximumBytes = 16, MaximumBlockBytes = 4 });
        await fixture.StartAsync(timeout.Token); var files = fixture.Remote.Files; var id = fixture.Remote.NodeId;
        var handle = await files.OpenFileAsync(id, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await files.WriteFileAsync(id, handle, new byte[5], timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded)); Assert.That(await files.GetPositionAsync(id, handle, timeout.Token), Is.Zero);
        for (var index = 0; index < 4; index++) await files.WriteFileAsync(id, handle, new byte[4], timeout.Token);
        error = await Assert.ThrowsAsync<UaException>(async () => await files.WriteFileAsync(id, handle, new byte[1], timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfRange)); Assert.That(await files.GetPositionAsync(id, handle, timeout.Token), Is.EqualTo(16));
        await files.CloseFileAsync(id, handle, timeout.Token); Assert.That(fixture.Server.Configuration!.ConfigurationFile!.OpenCount, Is.Zero); Assert.That(fixture.Provider.ApplyCalls, Is.Zero);
    }

    /// <summary>读句柄达到上限后拒绝额外读者，仍有读者时拒绝写者；真实关闭后额度与配置独占均可再次使用。</summary>
    [Test]
    public async Task ReaderHandleBudgetAndWriterExclusionRecoverAfterActualClose()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fixture = new ConfigurationFileFixture(options: options => options with { MaximumOpenFiles = 2 }); await fixture.StartAsync(timeout.Token);
        var files = fixture.Remote.Files; var id = fixture.Remote.NodeId;
        var first = await files.OpenFileAsync(id, UaFileOpenMode.Read, timeout.Token); var second = await files.OpenFileAsync(id, UaFileOpenMode.Read, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await files.OpenFileAsync(id, UaFileOpenMode.Read, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        error = await Assert.ThrowsAsync<UaException>(async () => await files.OpenFileAsync(id, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState)); Assert.That(fixture.Server.Configuration!.ConfigurationFile!.OpenCount, Is.EqualTo(2));
        await files.CloseFileAsync(id, first, timeout.Token); var replacement = await files.OpenFileAsync(id, UaFileOpenMode.Read, timeout.Token);
        await files.CloseFileAsync(id, second, timeout.Token); await files.CloseFileAsync(id, replacement, timeout.Token);
        var writer = await files.OpenFileAsync(id, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        await files.CloseFileAsync(id, writer, timeout.Token); Assert.That(fixture.Server.Configuration.ConfigurationFile.OpenCount, Is.Zero);
    }

    /// <summary>批量Call使用真实标准签名及源生成目标编码，不借便利客户端隐藏响应边界。</summary>
    private static CallMethodRequest UpdateRequest(uint handle) => new()
    {
        ObjectId = UaConfigurationFileIds.Instance,
        MethodId = UaConfigurationFileIds.InstanceCloseAndUpdate,
        InputArguments = new[] { UaVariant.FromUInt32(handle), UaVariant.FromUInt32(ConfigurationFileProvider.InitialVersion),
            new(UaBuiltInType.ExtensionObject, ConfigurationFileFixture.Targets().Select(value => UaMessageEncoding.EncodeExtension(value)).ToArray(), true),
            new(UaBuiltInType.Double, 0d), new(UaBuiltInType.Double, 0d) }
    };

    /// <summary>合法签名中的非法业务参数在宿主验证前拒绝，而且关闭有效写句柄归还独占。</summary>
    [TestCase("empty-targets")]
    [TestCase("empty-path")]
    [TestCase("unknown-operation")]
    [TestCase("not-finite")]
    [TestCase("negative-duration")]
    [TestCase("duration-over-limit")]
    [TestCase("targets-over-limit")]
    [TestCase("path-over-limit")]
    public async Task InvalidUpdateArgumentsCloseTheWriterWithoutInvokingTheProvider(string fault)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fixture = new ConfigurationFileFixture(options: options => options with { MaximumTargets = 1, MaximumTargetPathCharacters = "ApplicationIdentity".Length }); await fixture.StartAsync(timeout.Token);
        var targets = ConfigurationFileFixture.Targets(); var delay = 0d;
        switch (fault)
        {
            case "empty-targets": targets = Array.Empty<ConfigurationUpdateTargetType>(); break;
            case "empty-path": targets[0].Path = string.Empty; break;
            case "unknown-operation": targets[0].UpdateType = (ConfigurationUpdateType)int.MaxValue; break;
            case "not-finite": delay = double.NaN; break;
            case "negative-duration": delay = -1; break;
            case "duration-over-limit": delay = TimeSpan.FromDays(1).TotalMilliseconds + 1; break;
            case "targets-over-limit": targets = new[] { targets[0], targets[0] }; break;
            case "path-over-limit": targets[0].Path = "ApplicationIdentity_"; break;
            default: throw new InvalidOperationException("Unknown update argument test.");
        }
        var handle = await fixture.Remote.Files.OpenFileAsync(fixture.Remote.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        await fixture.Remote.Files.WriteFileAsync(fixture.Remote.NodeId, handle, ConfigurationFileProvider.Encode(ConfigurationFileProvider.UpdatedVersion, "urn:configuration:invalid"), timeout.Token);
        var response = await fixture.Client.CallAsync(new()
        {
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = fixture.Remote.NodeId, MethodId = UaConfigurationFileIds.InstanceCloseAndUpdate,
            InputArguments = new[] { UaVariant.FromUInt32(handle), UaVariant.FromUInt32(ConfigurationFileProvider.InitialVersion),
                new(UaBuiltInType.ExtensionObject, targets.Select(value => UaMessageEncoding.EncodeExtension(value)).ToArray(), true), new(UaBuiltInType.Double, delay), new(UaBuiltInType.Double, 0d) } } }
        }, timeout.Token);
        Assert.That(response.Results!.Single().StatusCode, Is.EqualTo(fault.Contains("duration", StringComparison.Ordinal) || fault == "not-finite" ? UaStatusCodes.BadOutOfRange : UaStatusCodes.BadInvalidArgument));
        Assert.That(fixture.Provider.LastTargets, Is.Empty); Assert.That(fixture.Provider.ApplyCalls, Is.Zero); Assert.That(fixture.Server.Configuration!.ConfigurationFile!.OpenCount, Is.Zero);
        var valid = await fixture.Remote.WriteAsync(ConfigurationFileProvider.Encode(ConfigurationFileProvider.UpdatedVersion, "urn:configuration:valid"),
            ConfigurationFileProvider.InitialVersion, ConfigurationFileFixture.Targets(), cancellationToken: timeout.Token);
        Assert.That(valid.StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(fixture.Provider.ApplyCalls, Is.EqualTo(1));
    }

    /// <summary>管理员角色与加密要求分别验证，拒绝后合法管理员仍能正常读取。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ConfigurationFilesRejectNonAdministratorsAndUnencryptedChannels(bool signOnly)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); await using var fixture = new ConfigurationFileFixture(mode: signOnly ? MessageSecurityMode.Sign : MessageSecurityMode.SignAndEncrypt);
        await fixture.StartAsync(timeout.Token); UaClient? anonymous = null;
        try
        {
            var remote = fixture.Remote;
            if (!signOnly) { anonymous = ServerConfigurationTests.Client(fixture.Security, name: null); await ServerConfigurationTests.Open(anonymous, fixture.Endpoint, timeout.Token); remote = new(anonymous); }
            var error = await Assert.ThrowsAsync<UaException>(async () => await remote.ReadAsync(timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(signOnly ? UaStatusCodes.BadSecurityModeInsufficient : UaStatusCodes.BadUserAccessDenied));
            Assert.That(fixture.Server.Configuration!.ConfigurationFile!.OpenCount, Is.Zero); Assert.That(fixture.Provider.ApplyCalls, Is.Zero);
            if (!signOnly) Assert.That(ConfigurationFileProvider.Decode(await fixture.Remote.ReadAsync(timeout.Token)).ConfigurationVersion, Is.EqualTo(ConfigurationFileProvider.InitialVersion));
        }
        finally { if (anonymous != null) await anonymous.DisposeAsync(); }
    }

    /// <summary>只等待可观察业务状态，超时令牌防止错误实现令测试无限等待。</summary>
    private static async Task UntilAsync(Func<bool> predicate, CancellationToken token)
    { while (!predicate()) await Task.Delay(10, token); }
}
