using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>通过宿主异步屏障和真实TCP验证临时文件在取消、超时、释放及撤权交错中的资源合同。</summary>
public sealed class TemporaryFileTransferLifecycleTests
{
    /// <summary>关闭尚在物理释放中的流继续占用配额，完成后才能生成新文件。</summary>
    [Test]
    public async Task TemporaryCloseRetainsQuotaUntilPhysicalDisposeCompletes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        var provider = new TemporaryFileProvider { BeforeDispose = async () => { entered.TrySetResult(); await release.Task.WaitAsync(timeout.Token); } };
        var transfer = fixture.Server.CreateTemporaryFileTransfer(provider, new UaTemporaryFileTransferOptions { MaximumOpenFiles = 1, MaximumOpenFilesPerSession = 1 });
        var client = new UaTemporaryFileTransferClient(fixture.Client, transfer.RootId);
        var file = await client.GenerateForWriteAsync(cancellationToken: timeout.Token);
        var closing = file.CloseAsync(timeout.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            Assert.That(closing.IsCompleted, Is.False);
            Assert.That(provider.Closed, Is.Zero);
            Assert.That(transfer.OpenCount, Is.EqualTo(1));
            var capacity = await Assert.ThrowsAsync<UaException>(async () => await client.GenerateForWriteAsync(cancellationToken: timeout.Token));
            Assert.That(capacity!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
            Assert.That(provider.Writes, Is.EqualTo(1));
        }
        finally { release.TrySetResult(); }
        await closing;
        Assert.That(provider.Closed, Is.EqualTo(1));
        Assert.That(provider.Commits, Is.Zero);
        provider.BeforeDispose = null;
        await using var next = await client.GenerateForWriteAsync(cancellationToken: timeout.Token);
        await next.WriteAsync(new byte[] { 21 }, timeout.Token);
        await next.CommitAsync(timeout.Token);
        Assert.That(provider.Content, Is.EqualTo(new byte[] { 21 }));
    }

    /// <summary>提交在途时并发请求只能提交一次，服务器自身等待不计算客户端空闲。</summary>
    [Test]
    public async Task ConcurrentTemporaryCommitsPublishOnlyOnceAndExcludeServerWaitFromIdle()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token, server: new UaServer(SecurityHandshakeFixture.ServerUri, clock));
        var provider = new TemporaryFileProvider { Commit = async (_, _, _) => { entered.TrySetResult(); await release.Task.WaitAsync(timeout.Token); } };
        var transfer = fixture.Server.CreateTemporaryFileTransfer(provider, new UaTemporaryFileTransferOptions { ClientProcessingTimeout = TimeSpan.FromMilliseconds(20) });
        var client = new UaTemporaryFileTransferClient(fixture.Client, transfer.RootId);
        var file = await client.GenerateForWriteAsync(cancellationToken: timeout.Token);
        await file.WriteAsync(new byte[] { 3, 5, 7 }, timeout.Token);
        var first = fixture.CallAsync(transfer.RootId, UaNodeIds.TemporaryFileTransferTypeCloseAndCommit, timeout.Token, UaVariant.FromUInt32(file.FileHandle)).AsTask();
        Task<CallMethodResult> second;
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            second = fixture.CallAsync(transfer.RootId, UaNodeIds.TemporaryFileTransferTypeCloseAndCommit, timeout.Token, UaVariant.FromUInt32(file.FileHandle)).AsTask();
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(40, timeout.Token);
            Assert.That(provider.Commits, Is.EqualTo(1));
            Assert.That(provider.Closed, Is.Zero);
            Assert.That(transfer.OpenCount, Is.EqualTo(1));
        }
        finally { release.TrySetResult(); }
        Assert.That((await first).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await second).StatusCode, Is.AnyOf(UaStatusCodes.Good, UaStatusCodes.BadInvalidState));
        Assert.That(provider.Commits, Is.EqualTo(1));
        Assert.That(provider.Content, Is.EqualTo(new byte[] { 3, 5, 7 }));
        Assert.That(provider.Closed, Is.EqualTo(1));
        Assert.That(transfer.OpenCount, Is.Zero);
    }

    /// <summary>慢生成期间退役原会话，晚到流必须实际释放且不能发布模型或偷占后继会话配额。</summary>
    [Test]
    public async Task LateTemporaryGenerationIsReclaimedAfterOriginalSessionRetires()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        var provider = new TemporaryFileProvider();
        provider.Generate = async (_, _, token) =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task.WaitAsync(timeout.Token);
            return new TemporaryFileStream(provider, new byte[] { 9 });
        };
        var transfer = fixture.Server.CreateTemporaryFileTransfer(provider, new UaTemporaryFileTransferOptions { MaximumOpenFiles = 1, MaximumOpenFilesPerSession = 1 });
        var client = new UaTemporaryFileTransferClient(fixture.Client, transfer.RootId);
        var generating = client.GenerateForReadAsync(cancellationToken: timeout.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            await fixture.Client.CloseSessionAsync(new CloseSessionRequest(), timeout.Token);
            await cancelled.Task.WaitAsync(timeout.Token);
            Assert.That(transfer.OpenCount, Is.EqualTo(1));
            Assert.That(provider.Closed, Is.Zero);
        }
        finally { release.TrySetResult(); }
        var error = await Assert.ThrowsAsync<UaException>(async () => await generating);
        Assert.That(error!.StatusCode, Is.AnyOf(UaStatusCodes.BadSessionIdInvalid, UaStatusCodes.BadSessionClosed, UaStatusCodes.BadInvalidState));
        await WaitForClosedAsync(transfer, timeout.Token);
        Assert.That(provider.Closed, Is.EqualTo(1));
        provider.Generate = null;
        await fixture.Client.OpenSessionAsync(timeout.Token);
        await using var next = await client.GenerateForWriteAsync(cancellationToken: timeout.Token);
        await next.WriteAsync(new byte[] { 8 }, timeout.Token);
        await next.CommitAsync(timeout.Token);
        Assert.That(provider.Content, Is.EqualTo(new byte[] { 8 }));
    }

    /// <summary>真实停机必须等待慢Dispose，不提前释放挂载、配额或由宿主所有的provider。</summary>
    [Test]
    public async Task ServerShutdownWaitsForTemporaryPhysicalStreamExit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        var provider = new TemporaryFileProvider { BeforeDispose = async () => { entered.TrySetResult(); await release.Task.WaitAsync(timeout.Token); } };
        var transfer = fixture.Server.CreateTemporaryFileTransfer(provider);
        _ = await new UaTemporaryFileTransferClient(fixture.Client, transfer.RootId).GenerateForWriteAsync(cancellationToken: timeout.Token);
        var stopping = fixture.Server.DisposeAsync().AsTask();
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            Assert.That(stopping.IsCompleted, Is.False);
            Assert.That(transfer.OpenCount, Is.EqualTo(1));
            Assert.That(provider.Closed, Is.Zero);
        }
        finally { release.TrySetResult(); }
        await stopping.WaitAsync(timeout.Token);
        Assert.That(provider.Commits, Is.Zero);
        Assert.That(provider.Closed, Is.EqualTo(1));
        Assert.That(transfer.OpenCount, Is.Zero);
        Assert.That(fixture.Server.AddressSpace.TryGetNode(transfer.RootId, out _), Is.False);
    }

    /// <summary>期限前的真实访问刷新租期，精确到期后回收写暂存但不提交，后继生成保持正常。</summary>
    [Test]
    public async Task TemporaryIdleExpiryIncludesExactBoundaryAndDiscardsStaging()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token, server: new UaServer(SecurityHandshakeFixture.ServerUri, clock));
        var provider = new TemporaryFileProvider();
        var transfer = fixture.Server.CreateTemporaryFileTransfer(provider, new UaTemporaryFileTransferOptions { ClientProcessingTimeout = TimeSpan.FromSeconds(1) });
        var client = new UaTemporaryFileTransferClient(fixture.Client, transfer.RootId);
        var file = await client.GenerateForWriteAsync(cancellationToken: timeout.Token);
        await file.WriteAsync(new byte[] { 99 }, timeout.Token);
        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.That(await file.GetPositionAsync(timeout.Token), Is.EqualTo(1));
        Assert.That(provider.Closed, Is.Zero);
        clock.Advance(TimeSpan.FromSeconds(1));
        var expired = await fixture.CallAsync(file.FileNodeId, UaNodeIds.FileTypeGetPosition, timeout.Token, UaVariant.FromUInt32(file.FileHandle));
        Assert.That(expired.StatusCode, Is.AnyOf(UaStatusCodes.BadInvalidState, UaStatusCodes.BadNodeIdUnknown));
        await WaitForClosedAsync(transfer, timeout.Token);
        Assert.That(provider.Content, Is.EqualTo(new byte[] { 1, 2, 3, 4, 5 }));
        Assert.That(provider.Commits, Is.Zero);
        Assert.That(provider.Closed, Is.EqualTo(1));
        await using var next = await client.GenerateForReadAsync(cancellationToken: timeout.Token);
        Assert.That(await next.ReadAsync(2, timeout.Token), Is.EqualTo(new byte[] { 1, 2 }));
    }

    /// <summary>自删除Close只豁免存在性；释放期间撤销角色后仍拒绝返回成功。</summary>
    [Test]
    public async Task TemporarySelfRemovingCloseStillRechecksRevokedRole()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var role = new UaNodeId("temporary-owner", 1);
        var allowed = true;
        var server = new UaServer { Authorization = new UaAuthorizationOptions { ResolveRoles = _ => allowed ? new[] { role } : Array.Empty<UaNodeId>() } };
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token, server: server);
        var provider = new TemporaryFileProvider { BeforeDispose = async () => { entered.TrySetResult(); await release.Task.WaitAsync(timeout.Token); } };
        var transfer = server.CreateTemporaryFileTransfer(provider, new UaTemporaryFileTransferOptions
        {
            NodeOptions = new UaNodeOptions { RolePermissions = new[] { new RolePermissionType { RoleId = role, Permissions = PermissionType.Call | PermissionType.Browse | PermissionType.Read } } }
        });
        var file = await new UaTemporaryFileTransferClient(fixture.Client, transfer.RootId).GenerateForReadAsync(cancellationToken: timeout.Token);
        var close = fixture.CallAsync(file.FileNodeId, UaNodeIds.FileTypeClose, timeout.Token, UaVariant.FromUInt32(file.FileHandle)).AsTask();
        try { await entered.Task.WaitAsync(timeout.Token); allowed = false; }
        finally { release.TrySetResult(); }
        Assert.That((await close).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(provider.Closed, Is.EqualTo(1));
        Assert.That(transfer.OpenCount, Is.Zero);
    }

    /// <summary>异步物理退出通过真实资源计数等待，超时由用例自身拥有，不依赖日志或反射。</summary>
    private static async Task WaitForClosedAsync(UaTemporaryFileTransfer transfer, CancellationToken cancellationToken)
    {
        while (transfer.OpenCount != 0) await Task.Delay(1, cancellationToken);
    }
}
