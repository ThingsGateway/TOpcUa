using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 文件句柄跨会话恢复、关闭/到期、慢provider取消及服务器停机的真实生命周期回归。
/// </summary>
public sealed class FileSystemLifecycleTests
{
    /// <summary>取消回调抛错后物理流已释放，迟到的原句柄引用共享原关闭结果，不能再次取消已释放的源。</summary>
    [Test]
    public async Task CancellationCallbackFailureReleasesTheStreamWithoutRepeatingRetirement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        FileSystemBlockingProvider provider = null!;
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token,
            initialize: path => File.WriteAllBytes(Path.Combine(path, "callback.bin"), new byte[] { 2, 4 }),
            decorate: inner => provider = new FileSystemBlockingProvider(inner, "read", failCancellation: true));
        var file = await fixture.Files.FindChildAsync(fixture.Mount.RootId, "callback.bin", timeout.Token);
        var handle = await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Read | UaFileOpenMode.Write, timeout.Token);
        var session = fixture.Server.FindSession(fixture.Client.AuthenticationToken);
        UaOpenFile opened;
        lock (session.Gate) opened = session.OpenFiles!.Single();
        var read = fixture.Files.ReadFileAsync(file, handle, 2, timeout.Token).AsTask();
        try
        {
            await provider.Entered.Task.WaitAsync(timeout.Token);
            var closing = fixture.Files.CloseFileAsync(file, handle, timeout.Token).AsTask();
            await provider.CancellationSeen.Task.WaitAsync(timeout.Token);
            var retirement = opened.Retire();
            Assert.That(fixture.Mount.OpenCount, Is.EqualTo(1));
            provider.Proceed.TrySetResult();
            var readError = await Assert.ThrowsAsync<UaException>(async () => await read.WaitAsync(timeout.Token));
            Assert.That(readError!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
            var closeError = await Assert.ThrowsAsync<UaException>(async () => await closing.WaitAsync(timeout.Token));
            Assert.That(closeError!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
            Assert.That(opened.Retire(), Is.SameAs(retirement));
            Assert.That(provider.Closed, Is.EqualTo(1));
            Assert.That(fixture.Mount.OpenCount, Is.Zero);
            Assert.That(fixture.Mount.CloseFailureCount, Is.EqualTo(1));
            var next = await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Write, timeout.Token);
            await fixture.Files.WriteFileAsync(file, next, new byte[] { 8 }, timeout.Token);
            await fixture.Files.CloseFileAsync(file, next, timeout.Token);
            Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.DirectoryPath, "callback.bin"), timeout.Token), Is.EqualTo(new byte[] { 8, 4 }));
        }
        finally { provider.Proceed.TrySetResult(); }
    }

    /// <summary>物理释放失败保持写者及容量，下一次Close可重试，失败不会变成未观察的后台异常。</summary>
    [Test]
    public async Task FailedPhysicalCloseRetainsOwnershipUntilSuccessfulRetry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token,
            initialize: path => File.WriteAllBytes(Path.Combine(path, "retry.bin"), new byte[] { 3 }),
            decorate: inner => new FileSystemFaultProvider(inner, "close"));
        await using var second = await fixture.ConnectAsync(timeout.Token);
        var other = new UaFileSystemClient(second);
        var file = await fixture.Files.FindChildAsync(fixture.Mount.RootId, "retry.bin", timeout.Token);
        var handle = await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Write, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.CloseFileAsync(file, handle, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(fixture.Mount.CloseFailureCount, Is.EqualTo(1));
        Assert.That(fixture.Mount.OpenCount, Is.EqualTo(1));
        error = await Assert.ThrowsAsync<UaException>(async () => await other.OpenFileAsync(file, UaFileOpenMode.Read, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        await fixture.Files.CloseFileAsync(file, handle, timeout.Token);
        Assert.That(fixture.Mount.OpenCount, Is.Zero);
        var next = await other.OpenFileAsync(file, UaFileOpenMode.Read, timeout.Token);
        Assert.That(await other.ReadFileAsync(file, next, 1, timeout.Token), Is.EqualTo(new byte[] { 3 }));
        await other.CloseFileAsync(file, next, timeout.Token);
    }

    /// <summary>物理断线不释放句柄，恢复同一逻辑会话后保留独占写者、正文和精确游标。</summary>
    [Test]
    public async Task SessionRecoveryPreservesFileHandleAndCursorUntilExplicitClose()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        var file = await fixture.Files.CreateFileAsync(fixture.Mount.RootId, "recovery.bin", cancellationToken: timeout.Token);
        var handle = await fixture.Files.OpenFileAsync(file.FileNodeId, UaFileOpenMode.Read | UaFileOpenMode.Write, timeout.Token);
        await fixture.Files.WriteFileAsync(file.FileNodeId, handle, new byte[] { 10, 20, 30, 40 }, timeout.Token);
        await fixture.Files.SetPositionAsync(file.FileNodeId, handle, 1, timeout.Token);
        using var recovery = fixture.Client.CaptureSessionRecovery();
        var token = fixture.Client.AuthenticationToken;
        await fixture.Client.DisposeAsync();
        Assert.That(fixture.Mount.OpenCount, Is.EqualTo(1));
        await using var resumed = new UaClient();
        await resumed.ConnectAsync(fixture.Server.Endpoint!.AbsoluteUri, timeout.Token);
        await resumed.RecoverSessionAsync(recovery, timeout.Token);
        Assert.That(resumed.AuthenticationToken, Is.EqualTo(token));
        var files = new UaFileSystemClient(resumed);
        Assert.That(await files.GetPositionAsync(file.FileNodeId, handle, timeout.Token), Is.EqualTo(1));
        Assert.That(await files.ReadFileAsync(file.FileNodeId, handle, 3, timeout.Token), Is.EqualTo(new byte[] { 20, 30, 40 }));
        await files.WriteFileAsync(file.FileNodeId, handle, new byte[] { 50 }, timeout.Token);
        await files.CloseFileAsync(file.FileNodeId, handle, timeout.Token);
        Assert.That(fixture.Mount.OpenCount, Is.Zero);
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.DirectoryPath, "recovery.bin"), timeout.Token), Is.EqualTo(new byte[] { 10, 20, 30, 40, 50 }));
    }

    /// <summary>关闭和精确单调到期都回收逻辑会话的真实流，后继会话能再次独占写入。</summary>
    [TestCase(false, TestName = "FileSessionRetire_ExplicitClose")]
    [TestCase(true, TestName = "FileSessionRetire_ExactExpiry")]
    public async Task SessionRetirementReleasesFileResources(bool expire)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token, server: new UaServer(timeProvider: clock));
        var file = await fixture.Files.CreateFileAsync(fixture.Mount.RootId, "retire.bin", true, timeout.Token);
        await fixture.Files.WriteFileAsync(file.FileNodeId, file.FileHandle, new byte[] { 1 }, timeout.Token);
        if (expire)
        {
            clock.Advance(TimeSpan.FromMilliseconds(60000));
            var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.GetPositionAsync(file.FileNodeId, file.FileHandle, timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        }
        else await fixture.Client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = false }, timeout.Token);
        while (fixture.Mount.OpenCount != 0) await Task.Delay(10, timeout.Token);
        await using var next = await fixture.ConnectAsync(timeout.Token);
        var files = new UaFileSystemClient(next);
        var handle = await files.OpenFileAsync(file.FileNodeId, UaFileOpenMode.Write | UaFileOpenMode.Append, timeout.Token);
        await files.WriteFileAsync(file.FileNodeId, handle, new byte[] { 2 }, timeout.Token);
        await files.CloseFileAsync(file.FileNodeId, handle, timeout.Token);
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.DirectoryPath, "retire.bin"), timeout.Token), Is.EqualTo(new byte[] { 1, 2 }));
    }

    /// <summary>关闭取消在途Read，但被取消的provider真正退出前写者及容量不能归还。</summary>
    [Test]
    public async Task CloseCancelsReadAndRetainsCapacityUntilTheStreamActuallyExits()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        FileSystemBlockingProvider provider = null!;
        var options = new UaFileSystemOptions { MaximumOpenFiles = 1, MaximumOpenFilesPerSession = 1 };
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token, options,
            initialize: path => File.WriteAllBytes(Path.Combine(path, "slow.bin"), new byte[] { 3, 4 }),
            decorate: inner => provider = new FileSystemBlockingProvider(inner, "read"));
        await using var second = await fixture.ConnectAsync(timeout.Token);
        var other = new UaFileSystemClient(second);
        var file = await fixture.Files.FindChildAsync(fixture.Mount.RootId, "slow.bin", timeout.Token);
        var handle = await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Read | UaFileOpenMode.Write, timeout.Token);
        var read = fixture.Files.ReadFileAsync(file, handle, 2, timeout.Token).AsTask();
        try
        {
            await provider.Entered.Task.WaitAsync(timeout.Token);
            var closing = fixture.Files.CloseFileAsync(file, handle, timeout.Token).AsTask();
            await provider.CancellationSeen.Task.WaitAsync(timeout.Token);
            Assert.That(closing.IsCompleted, Is.False);
            Assert.That(fixture.Mount.OpenCount, Is.EqualTo(1));
            Assert.That(provider.Closed, Is.Zero);
            var blocked = await Assert.ThrowsAsync<UaException>(async () => await other.OpenFileAsync(file, UaFileOpenMode.Write, timeout.Token));
            Assert.That(blocked!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
            provider.Proceed.TrySetResult();
            var error = await Assert.ThrowsAsync<UaException>(async () => await read.WaitAsync(timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
            await closing.WaitAsync(timeout.Token);
            Assert.That(provider.Opened, Is.EqualTo(1));
            Assert.That(provider.Closed, Is.EqualTo(1));
            Assert.That(fixture.Mount.OpenCount, Is.Zero);
            var next = await other.OpenFileAsync(file, UaFileOpenMode.Write, timeout.Token);
            await other.WriteFileAsync(file, next, new byte[] { 9 }, timeout.Token);
            await other.CloseFileAsync(file, next, timeout.Token);
            Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.DirectoryPath, "slow.bin"), timeout.Token), Is.EqualTo(new byte[] { 9, 4 }));
        }
        finally { provider.Proceed.TrySetResult(); }
    }

    /// <summary>会话关闭发生于Open等待期间时，不得返回可用句柄或在迟到流退出前回收容量。</summary>
    [Test]
    public async Task SessionCloseDuringSlowOpenDrainsTheLateProviderStream()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        FileSystemBlockingProvider provider = null!;
        var options = new UaFileSystemOptions { MaximumOpenFiles = 1, MaximumOpenFilesPerSession = 1 };
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token, options,
            initialize: path => File.WriteAllBytes(Path.Combine(path, "open.bin"), new byte[] { 5 }),
            decorate: inner => provider = new FileSystemBlockingProvider(inner, "open"));
        await using var next = await fixture.ConnectAsync(timeout.Token);
        var other = new UaFileSystemClient(next);
        var file = await fixture.Files.FindChildAsync(fixture.Mount.RootId, "open.bin", timeout.Token);
        var pending = fixture.Files.OpenFileAsync(file, UaFileOpenMode.Write, timeout.Token).AsTask();
        try
        {
            await provider.Entered.Task.WaitAsync(timeout.Token);
            await fixture.Client.CloseSessionAsync(new CloseSessionRequest(), timeout.Token);
            await provider.CancellationSeen.Task.WaitAsync(timeout.Token);
            Assert.That(fixture.Mount.OpenCount, Is.EqualTo(1));
            Assert.That(provider.Closed, Is.Zero);
            var blocked = await Assert.ThrowsAsync<UaException>(async () => await other.OpenFileAsync(file, UaFileOpenMode.Write, timeout.Token));
            Assert.That(blocked!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
            provider.Proceed.TrySetResult();
            var error = await Assert.ThrowsAsync<UaException>(async () => await pending.WaitAsync(timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
            Assert.That(provider.Opened, Is.EqualTo(1));
            Assert.That(provider.Closed, Is.EqualTo(1));
            Assert.That(fixture.Mount.OpenCount, Is.Zero);
            var handle = await other.OpenFileAsync(file, UaFileOpenMode.Write, timeout.Token);
            await other.WriteFileAsync(file, handle, new byte[] { 7 }, timeout.Token);
            await other.CloseFileAsync(file, handle, timeout.Token);
            Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.DirectoryPath, "open.bin"), timeout.Token), Is.EqualTo(new byte[] { 7 }));
        }
        finally { provider.Proceed.TrySetResult(); }
    }

    /// <summary>服务器停机也必须等待已进入的慢Open，回收迟到流且不释放宿主provider。</summary>
    [Test]
    public async Task ServerStopWaitsForSlowOpenAndPreservesProviderOwnership()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        FileSystemBlockingProvider provider = null!;
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token,
            initialize: path => File.WriteAllBytes(Path.Combine(path, "stop.bin"), new byte[] { 6 }),
            decorate: inner => provider = new FileSystemBlockingProvider(inner, "open"));
        var file = await fixture.Files.FindChildAsync(fixture.Mount.RootId, "stop.bin", timeout.Token);
        var opening = fixture.Files.OpenFileAsync(file, UaFileOpenMode.Write, timeout.Token).AsTask();
        try
        {
            await provider.Entered.Task.WaitAsync(timeout.Token);
            var stopping = fixture.Server.DisposeAsync().AsTask();
            await provider.CancellationSeen.Task.WaitAsync(timeout.Token);
            Assert.That(stopping.IsCompleted, Is.False);
            Assert.That(fixture.Mount.OpenCount, Is.EqualTo(1));
            provider.Proceed.TrySetResult();
            await stopping.WaitAsync(timeout.Token);
            await Assert.CatchAsync<Exception>(async () => await opening.WaitAsync(timeout.Token));
            Assert.That(provider.Opened, Is.EqualTo(1));
            Assert.That(provider.Closed, Is.EqualTo(1));
            Assert.That(provider.Disposed, Is.Zero);
            Assert.That(fixture.Mount.OpenCount, Is.Zero);
            Assert.That((await provider.GetEntryAsync("stop.bin", timeout.Token)).Size, Is.EqualTo(1));
            Assert.That(fixture.Server.AddressSpace.TryGetNode(file, out _), Is.False);
        }
        finally { provider.Proceed.TrySetResult(); }
    }

    /// <summary>已开始的物理Dispose未完成时，OpenCount与独占写者保持占用而不是提前变零。</summary>
    [Test]
    public async Task PendingPhysicalDisposeRetainsTheFileWriterAndOpenCount()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        FileSystemBlockingProvider provider = null!;
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token,
            initialize: path => File.WriteAllBytes(Path.Combine(path, "dispose.bin"), new byte[] { 1 }),
            decorate: inner => provider = new FileSystemBlockingProvider(inner, "dispose"));
        await using var second = await fixture.ConnectAsync(timeout.Token);
        var other = new UaFileSystemClient(second);
        var file = await fixture.Files.FindChildAsync(fixture.Mount.RootId, "dispose.bin", timeout.Token);
        var handle = await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Write, timeout.Token);
        var closing = fixture.Files.CloseFileAsync(file, handle, timeout.Token).AsTask();
        try
        {
            await provider.Entered.Task.WaitAsync(timeout.Token);
            Assert.That(closing.IsCompleted, Is.False);
            Assert.That(fixture.Mount.OpenCount, Is.EqualTo(1));
            var blocked = await Assert.ThrowsAsync<UaException>(async () => await other.OpenFileAsync(file, UaFileOpenMode.Read, timeout.Token));
            Assert.That(blocked!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
            provider.Proceed.TrySetResult();
            await closing.WaitAsync(timeout.Token);
            Assert.That(provider.Closed, Is.EqualTo(1));
            var next = await other.OpenFileAsync(file, UaFileOpenMode.Read, timeout.Token);
            Assert.That(await other.ReadFileAsync(file, next, 1, timeout.Token), Is.EqualTo(new byte[] { 1 }));
            await other.CloseFileAsync(file, next, timeout.Token);
        }
        finally { provider.Proceed.TrySetResult(); }
    }

    /// <summary>显式卸载回收全部子节点与方法，独立服务器和其它挂载仍可正常建立会话并读文件。</summary>
    [Test]
    public async Task UnmountDrainsFilesWithoutStoppingTheIndependentServer()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        var file = await fixture.Files.CreateFileAsync(fixture.Mount.RootId, "unmount.bin", true, timeout.Token);
        await fixture.Files.WriteFileAsync(file.FileNodeId, file.FileHandle, new byte[] { 6, 7 }, timeout.Token);
        await fixture.Mount.DisposeAsync();
        Assert.That(fixture.Mount.OpenCount, Is.Zero);
        Assert.That(fixture.Server.AddressSpace.TryGetNode(file.FileNodeId, out _), Is.False);
        await using var next = await fixture.Server.MountFileSystemAsync(fixture.Provider, new UaFileSystemOptions { Name = "Next" }, timeout.Token);
        await using var client = await fixture.ConnectAsync(timeout.Token);
        var files = new UaFileSystemClient(client);
        var mounted = await files.FindChildAsync(next.RootId, "unmount.bin", timeout.Token);
        var handle = await files.OpenFileAsync(mounted, UaFileOpenMode.Read, timeout.Token);
        Assert.That(await files.ReadFileAsync(mounted, handle, 2, timeout.Token), Is.EqualTo(new byte[] { 6, 7 }));
        await files.CloseFileAsync(mounted, handle, timeout.Token);
    }
}
