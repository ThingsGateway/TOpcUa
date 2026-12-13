using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>恢复默认配置通过真实安全Session、响应屏障、单调期限及实际退场验证，不以方法存在代替行为。</summary>
public sealed class ConfigurationResetTests
{
    /// <summary>成功响应后先公布关机，早到调度不能提前恢复；准确到期只执行一次，恢复完成后监听真实退出。</summary>
    [Test]
    public async Task SuccessfulResponseAdvertisesShutdownAndResetRunsOnceAfterTheMonotonicDeadline()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new SecurityHandshakeFixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var setting = "configured";
        var provider = new ConfigurationResetProvider(async token => { entered.TrySetResult(); await release.Task.WaitAsync(token); setting = "vendor-default"; });
        var clock = new HandshakeClock();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock) { Security = fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt) };
        var configuration = server.EnableServerConfiguration(new() { ResetProvider = provider, ResetShutdownDelay = TimeSpan.FromMilliseconds(100) });
        Administrator(server); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(client, endpoint, timeout.Token);
        var remote = new UaServerConfigurationClient(client); await remote.ResetToServerDefaultsAsync(timeout.Token);
        await Until(() => server.ServerStatus.State == ServerState.Shutdown, timeout.Token);
        Assert.That(provider.Calls, Is.Zero); Assert.That(setting, Is.EqualTo("configured"));
        Assert.That(server.ServerStatus.SecondsTillShutdown, Is.EqualTo(1));
        var snapshot = server.ServerStatus.Current; Assert.That(snapshot.State, Is.EqualTo(ServerState.Shutdown));
        Assert.That(snapshot.ShutdownReason.Text, Does.Contain("credentials")); Assert.That(snapshot.SecondsTillShutdown, Is.EqualTo(1));
        snapshot.ShutdownReason = default; snapshot.State = ServerState.Running;
        Assert.That(server.ServerStatus.ShutdownReason.Text, Does.Contain("credentials"));
        var duplicate = await Assert.ThrowsAsync<UaException>(async () => await remote.ResetToServerDefaultsAsync(timeout.Token));
        Assert.That(duplicate!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        var mutation = Assert.Throws<UaException>(() => configuration.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType));
        Assert.That(mutation!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        await Task.Delay(TimeSpan.FromMilliseconds(150), timeout.Token); Assert.That(provider.Calls, Is.Zero);
        clock.Advance(TimeSpan.FromMilliseconds(100) - TimeSpan.FromTicks(1));
        await Task.Delay(TimeSpan.FromMilliseconds(150), timeout.Token); Assert.That(provider.Calls, Is.Zero);
        clock.Advance(TimeSpan.FromTicks(1)); await entered.Task.WaitAsync(timeout.Token);
        Assert.That(server.ServerStatus.SecondsTillShutdown, Is.Zero); Assert.That(provider.Calls, Is.EqualTo(1));
        var completed = configuration.WaitForResetAsync(timeout.Token); Assert.That(completed.IsCompleted, Is.False);
        release.TrySetResult(); await completed;
        Assert.That(setting, Is.EqualTo("vendor-default")); Assert.That(provider.Calls, Is.EqualTo(1));
        Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Shutdown));
        Assert.Throws<ObjectDisposedException>(() => configuration.GetCertificates());
    }

    /// <summary>供应商失败不停止监听或清除原配置，宿主得到真实异常，后继显式重试能够成功并停止。</summary>
    [Test]
    public async Task ProviderFailureRestoresRunningStatusPreservesTheTransactionAndAllowsExplicitRetry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new SecurityHandshakeFixture(); var attempts = 0; var setting = "original";
        var provider = new ConfigurationResetProvider(_ =>
        {
            if (Interlocked.Increment(ref attempts) == 1) throw new InvalidOperationException("The vendor reset failed.");
            setting = "default"; return ValueTask.CompletedTask;
        });
        await using var server = ServerConfigurationTests.Server(fixture);
        var configuration = server.EnableServerConfiguration(new() { ResetProvider = provider, ResetShutdownDelay = TimeSpan.Zero });
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        configuration.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType);
        configuration.ResetToServerDefaults(timeout.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await configuration.WaitForResetAsync(timeout.Token));
        Assert.That(setting, Is.EqualTo("original")); Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Running));
        Assert.That(server.ServerStatus.ShutdownReason, Is.EqualTo(default(UaLocalizedText))); Assert.That(server.ServerStatus.SecondsTillShutdown, Is.Zero);
        Assert.That(configuration.GetTransactionDiagnostics().IsActive, Is.True);
        configuration.CancelChanges(); configuration.ResetToServerDefaults(timeout.Token); await configuration.WaitForResetAsync(timeout.Token);
        Assert.That(provider.Calls, Is.EqualTo(2)); Assert.That(setting, Is.EqualTo("default"));
        Assert.Throws<ObjectDisposedException>(() => configuration.GetCertificates());
    }

    /// <summary>停止必须取消并排空在途供应商，提供者退场前服务器释放不能提前完成或重新报告Running。</summary>
    [Test]
    public async Task ServerStopCancelsAndDrainsAnExecutingResetWithoutWaitingForItsOwnShutdown()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new SecurityHandshakeFixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ConfigurationResetProvider(async token =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { cancelled.TrySetResult(); await release.Task.WaitAsync(timeout.Token); throw; }
        });
        await using var server = ServerConfigurationTests.Server(fixture);
        var configuration = server.EnableServerConfiguration(new() { ResetProvider = provider, ResetShutdownDelay = TimeSpan.Zero });
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token); configuration.ResetToServerDefaults();
        await entered.Task.WaitAsync(timeout.Token); var stopping = server.DisposeAsync().AsTask();
        try
        {
            await cancelled.Task.WaitAsync(timeout.Token); Assert.That(stopping.IsCompleted, Is.False);
            Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Shutdown));
        }
        finally { release.TrySetResult(); }
        await stopping.WaitAsync(timeout.Token);
        await Assert.CatchAsync<OperationCanceledException>(async () => await configuration.WaitForResetAsync(timeout.Token));
        Assert.That(provider.Calls, Is.EqualTo(1)); Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Shutdown));
    }

    /// <summary>宽限内普通停机取消恢复；只取消宿主等待不会撤回已经接受的远端动作。</summary>
    [Test]
    public async Task StoppingDuringGraceSkipsTheProviderAndCancelledWaitingDoesNotCancelTheAcceptedReset()
    {
        using var fixture = new SecurityHandshakeFixture(); var provider = new ConfigurationResetProvider();
        await using var server = ServerConfigurationTests.Server(fixture);
        var configuration = server.EnableServerConfiguration(new() { ResetProvider = provider, ResetShutdownDelay = TimeSpan.FromSeconds(5) });
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint()); configuration.ResetToServerDefaults();
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(async () => await configuration.WaitForResetAsync(cancelled.Token));
        Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Shutdown)); Assert.That(server.ServerStatus.SecondsTillShutdown, Is.EqualTo(5));
        await server.DisposeAsync(); Assert.That(provider.Calls, Is.Zero); Assert.That(server.ServerStatus.SecondsTillShutdown, Is.Zero);
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await configuration.WaitForResetAsync());
        Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Shutdown));
    }

    /// <summary>另一个真实Session拥有事务时恢复被拒绝；拥有者取消后后继恢复才可执行，不能只按用户名隔离。</summary>
    [Test]
    public async Task AnotherSessionCannotResetAnOwnedTransactionAndCanResetAfterTheOwnerCancels()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new SecurityHandshakeFixture(); var provider = new ConfigurationResetProvider();
        var clock = new HandshakeClock();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock) { Security = fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt) };
        var configuration = server.EnableServerConfiguration(new() { ResetProvider = provider, ResetShutdownDelay = TimeSpan.FromMilliseconds(20) });
        Administrator(server); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var first = ServerConfigurationTests.Client(fixture); await using var second = ServerConfigurationTests.Client(fixture);
        await ServerConfigurationTests.Open(first, endpoint, timeout.Token); await ServerConfigurationTests.Open(second, endpoint, timeout.Token);
        var owner = new UaServerConfigurationClient(first); var other = new UaServerConfigurationClient(second);
        await owner.CreateSigningRequestAsync(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, null, false, null, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await other.ResetToServerDefaultsAsync(timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTransactionPending)); Assert.That(provider.Calls, Is.Zero);
        Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Running)); Assert.That(configuration.GetTransactionDiagnostics().IsActive, Is.True);
        await owner.CancelChangesAsync(timeout.Token); await other.ResetToServerDefaultsAsync(timeout.Token);
        await Until(() => server.ServerStatus.State == ServerState.Shutdown, timeout.Token);
        clock.Advance(TimeSpan.FromMilliseconds(20)); await configuration.WaitForResetAsync(timeout.Token);
        Assert.That(provider.Calls, Is.EqualTo(1)); Assert.Throws<ObjectDisposedException>(() => configuration.GetCertificates());
    }

    /// <summary>同一个Call后续方法被取消时整条响应失败，尚未回包的恢复必须释放，原事务及合法业务仍然可用。</summary>
    [Test]
    public async Task CancelledCallBatchDoesNotRunAResetWhoseSuccessfulItemWasNeverReturned()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new SecurityHandshakeFixture(); var provider = new ConfigurationResetProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = ServerConfigurationTests.Server(fixture);
        var configuration = server.EnableServerConfiguration(new() { ResetProvider = provider, ResetShutdownDelay = TimeSpan.Zero });
        Administrator(server); var hold = new UaNodeId("configuration-reset-hold", 1);
        server.AddressSpace.AddMethod(UaNodeIds.Server, new(hold, NodeClass.Method, new(1, "Hold"), default, method: new(Array.Empty<Argument>(), Array.Empty<Argument>(), async (_, token) =>
        {
            entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); return new();
        })));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(client, endpoint, timeout.Token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var pending = client.CallAsync(new()
        {
            MethodsToCall = new[] {
            new CallMethodRequest { ObjectId = UaServerConfigurationIds.InstanceId, MethodId = UaServerConfigurationIds.ResetToServerDefaultsInstanceId },
            new CallMethodRequest { ObjectId = UaNodeIds.Server, MethodId = hold } }
        }, cancel.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        Assert.That(provider.Calls, Is.Zero); Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Running));
        var reset = configuration.WaitForResetAsync(timeout.Token); cancel.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await pending);
        var error = await Assert.ThrowsAsync<UaException>(async () => await reset); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadRequestCancelledByRequest));
        Assert.That(provider.Calls, Is.Zero); Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Running));
        var remote = new UaServerConfigurationClient(client);
        Assert.That(await remote.CreateSigningRequestAsync(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, null, false, null, timeout.Token), Is.Not.Empty);
        await remote.CancelChangesAsync(timeout.Token); Assert.That(configuration.GetTransactionDiagnostics().Result, Is.EqualTo(UaStatusCodes.BadRequestCancelledByClient));
    }

    /// <summary>回包前的撤权或原模型失效阻止恢复；同批其它项的普通错误不撤销已经完整返回的成功项。</summary>
    [TestCase("role", UaStatusCodes.BadUserAccessDenied)]
    [TestCase("model", UaStatusCodes.BadNodeIdUnknown)]
    [TestCase("partial", UaStatusCodes.Good)]
    public async Task ResponseBoundaryRechecksOriginalAuthorityAndPreservesSuccessfulPartialResults(string fault, uint expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new SecurityHandshakeFixture(); var provider = new ConfigurationResetProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = ServerConfigurationTests.Server(fixture);
        var configuration = server.EnableServerConfiguration(new() { ResetProvider = provider, ResetShutdownDelay = TimeSpan.Zero });
        Administrator(server); var hold = new UaNodeId("configuration-reset-boundary", 1);
        server.AddressSpace.AddMethod(UaNodeIds.Server, new(hold, NodeClass.Method, new(1, "Boundary"), default,
            method: new(Array.Empty<Argument>(), Array.Empty<Argument>(), async (_, token) =>
            {
                entered.TrySetResult(); await release.Task.WaitAsync(token);
                return new() { StatusCode = fault == "partial" ? UaStatusCodes.BadOutOfRange : UaStatusCodes.Good };
            })));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(client, endpoint, timeout.Token);
        var pending = client.CallAsync(new()
        {
            MethodsToCall = new[] {
            new CallMethodRequest { ObjectId = UaServerConfigurationIds.InstanceId, MethodId = UaServerConfigurationIds.ResetToServerDefaultsInstanceId },
            new CallMethodRequest { ObjectId = UaNodeIds.Server, MethodId = hold } }
        }, timeout.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token); var reset = configuration.WaitForResetAsync(timeout.Token);
        try
        {
            Assert.That(provider.Calls, Is.Zero); Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Running));
            if (fault == "role") server.Roles.RemoveIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
            if (fault == "model") Assert.That(server.AddressSpace.DeleteReference(new()
            {
                SourceNodeId = UaNodeIds.Server,
                ReferenceTypeId = UaNodeIds.HasComponent,
                TargetNodeId = new(UaServerConfigurationIds.InstanceId),
                IsForward = true,
                DeleteBidirectional = true
            }), Is.EqualTo(UaStatusCodes.Good));
        }
        finally { release.TrySetResult(); }
        var response = await pending; Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        if (fault == "partial")
        {
            Assert.That(response.Results[1].StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfRange));
            await reset; Assert.That(provider.Calls, Is.EqualTo(1)); Assert.Throws<ObjectDisposedException>(() => configuration.GetCertificates()); return;
        }
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await reset); Assert.That(rejected!.StatusCode, Is.EqualTo(expected));
        Assert.That(provider.Calls, Is.Zero); Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Running));
        if (fault == "role") server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        if (fault == "model") server.AddressSpace.AddReference(UaNodeIds.Server, UaNodeIds.HasComponent, UaServerConfigurationIds.InstanceId);
        await new UaServerConfigurationClient(client).ResetToServerDefaultsAsync(timeout.Token);
        await configuration.WaitForResetAsync(timeout.Token); Assert.That(provider.Calls, Is.EqualTo(1));
    }

    /// <summary>未授予SecurityAdmin的真实已认证用户无法触发恢复，授权后相同连接的合法请求可执行。</summary>
    [Test]
    public async Task MissingRoleRejectsResetWithoutEffectsAndGrantingTheRoleEnablesTheSuccessor()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new SecurityHandshakeFixture(); var provider = new ConfigurationResetProvider();
        await using var server = ServerConfigurationTests.Server(fixture);
        var configuration = server.EnableServerConfiguration(new() { ResetProvider = provider, ResetShutdownDelay = TimeSpan.Zero });
        server.EnableUserManagement(UserManagementTests.Options()).AddUser("admin", UserManagementTests.InitialPassword);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(client, endpoint, timeout.Token);
        var remote = new UaServerConfigurationClient(client);
        var error = await Assert.ThrowsAsync<UaException>(async () => await remote.ResetToServerDefaultsAsync(timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied)); Assert.That(provider.Calls, Is.Zero);
        Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Running));
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        await remote.ResetToServerDefaultsAsync(timeout.Token); await configuration.WaitForResetAsync(timeout.Token); Assert.That(provider.Calls, Is.EqualTo(1));
    }

    /// <summary>未启动、取消、未提供恢复者和被替代的原模型准确拒绝，供应商始终没有副作用。</summary>
    [TestCase("not-started", UaStatusCodes.BadInvalidState)]
    [TestCase("cancelled", UaStatusCodes.BadRequestCancelledByClient)]
    [TestCase("no-provider", UaStatusCodes.BadNotSupported)]
    [TestCase("removed-model", UaStatusCodes.BadNodeIdUnknown)]
    public async Task InvalidResetAdmissionPreservesTheExistingIdentityAndNormalSuccessor(string fault, uint expected)
    {
        using var fixture = new SecurityHandshakeFixture(); var provider = new ConfigurationResetProvider();
        await using var server = ServerConfigurationTests.Server(fixture);
        var configuration = server.EnableServerConfiguration(new() { ResetProvider = fault == "no-provider" ? null : provider });
        if (fault != "not-started") await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
        if (fault == "removed-model") Assert.That(server.AddressSpace.DeleteReference(new()
        {
            SourceNodeId = UaNodeIds.Server,
            ReferenceTypeId = UaNodeIds.HasComponent,
            TargetNodeId = new(UaServerConfigurationIds.InstanceId),
            IsForward = true,
            DeleteBidirectional = true
        }), Is.EqualTo(UaStatusCodes.Good));
        using var cancelled = new CancellationTokenSource(); if (fault == "cancelled") cancelled.Cancel();
        if (fault == "cancelled") Assert.Throws<OperationCanceledException>(() => configuration.ResetToServerDefaults(cancelled.Token));
        else { var error = Assert.Throws<UaException>(() => configuration.ResetToServerDefaults()); Assert.That(error!.StatusCode, Is.EqualTo(expected)); }
        Assert.That(provider.Calls, Is.Zero);
        if (fault == "removed-model") server.AddressSpace.AddReference(UaNodeIds.Server, UaNodeIds.HasComponent, UaServerConfigurationIds.InstanceId);
        if (fault == "not-started") await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        Assert.That(configuration.CreateSigningRequest(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType), Is.Not.Empty);
        configuration.CancelChanges(); Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Running));
    }

    /// <summary>非法宽限必须在安装模型或持有恢复资源前拒绝，同实例仍可启用合法配置。</summary>
    [TestCase(-1)]
    [TestCase(86400001)]
    public async Task InvalidGraceDoesNotInstallAPartialConfiguration(int milliseconds)
    {
        using var fixture = new SecurityHandshakeFixture(); await using var server = ServerConfigurationTests.Server(fixture);
        Assert.Throws<ArgumentOutOfRangeException>(() => server.EnableServerConfiguration(new() { ResetProvider = new ConfigurationResetProvider(), ResetShutdownDelay = TimeSpan.FromMilliseconds(milliseconds) }));
        Assert.That(server.Configuration, Is.Null); Assert.That(server.AddressSpace.TryGetNode(UaServerConfigurationIds.InstanceId, out _), Is.False);
        Assert.That(server.EnableServerConfiguration().GetTransactionDiagnostics().HasStarted, Is.False);
    }

    /// <summary>演示管理员只在当前独立服务器中创建，角色由标准目录显式授予。</summary>
    private static void Administrator(UaServer server)
    {
        server.EnableUserManagement(UserManagementTests.Options()).AddUser("admin", UserManagementTests.InitialPassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
    }

    /// <summary>等待配置状态满足指定条件，等待期限由调用方令牌控制。</summary>
    private static async Task Until(Func<bool> condition, CancellationToken token)
    { while (!condition()) await Task.Delay(TimeSpan.FromMilliseconds(10), token); }
}
