using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

namespace TOpcUa.Tests;

/// <summary>
/// 单文件内容绑定的真实TCP、不可变快照、直接流预算及提交生命周期回归。
/// </summary>
public sealed class FileContentTests
{
    /// <summary>在指定Object下直接挂FileType，全部标准流方法对应一次精确提交及线上元数据。</summary>
    [Test]
    public async Task ContentBindingPublishesFileRootAndCommitsExactBytesOverTcp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        byte[]? committed = null;
        var commits = 0;
        var provider = new UaContentFileProvider(new byte[] { 1, 2 }, (content, _) =>
        {
            committed = content.ToArray();
            commits++;
            return ValueTask.CompletedTask;
        }, maximumBytes: 8, mimeType: "application/octet-stream");
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token,
            new UaFileSystemOptions { Name = "Content.bin", ParentNodeId = UaNodeIds.Server }, decorate: _ => provider);
        Assert.That(await fixture.Files.FindChildAsync(UaNodeIds.Server, "Content.bin", timeout.Token), Is.EqualTo(fixture.Mount.RootId));
        var file = fixture.Mount.RootId;
        var handle = await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Read | UaFileOpenMode.Write, timeout.Token);
        Assert.That(await fixture.Files.ReadFileAsync(file, handle, 1, timeout.Token), Is.EqualTo(new byte[] { 1 }));
        await fixture.Files.WriteFileAsync(file, handle, new byte[] { 8, 9 }, timeout.Token);
        await fixture.Files.SetPositionAsync(file, handle, 0, timeout.Token);
        Assert.That(await fixture.Files.ReadFileAsync(file, handle, 8, timeout.Token), Is.EqualTo(new byte[] { 1, 8, 9 }));
        Assert.That(await fixture.Files.GetPositionAsync(file, handle, timeout.Token), Is.EqualTo(3));
        await fixture.Files.CloseFileAsync(file, handle, timeout.Token);
        Assert.That(committed, Is.EqualTo(new byte[] { 1, 8, 9 }));
        Assert.That(commits, Is.EqualTo(1));
        Assert.That(fixture.Mount.OpenCount, Is.Zero);
        var properties = await fixture.PropertiesAsync(file, timeout.Token);
        Assert.That(properties["Size"].GetUInt64(), Is.EqualTo(3));
        Assert.That(properties["MimeType"].Value, Is.EqualTo("application/octet-stream"));
        Assert.That(Directory.EnumerateFileSystemEntries(fixture.DirectoryPath), Is.Empty);
    }

    /// <summary>构造与更新都复制外部输入；已有读句柄保留旧正文，后继打开和显式刷新看到新内容。</summary>
    [Test]
    public async Task ContentUpdateRetainsExistingReaderSnapshotAndPublishesNewOpens()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var original = new byte[] { 2, 3 };
        var provider = new UaContentFileProvider(original, maximumBytes: 8);
        original[0] = 99;
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token, decorate: _ => provider);
        var file = fixture.Mount.RootId;
        var reader = await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Read, timeout.Token);
        var replacement = new byte[] { 4, 5, 6 };
        await provider.UpdateContentAsync(replacement, timeout.Token);
        replacement[0] = 88;
        await fixture.Mount.RefreshAsync(timeout.Token);
        Assert.That(await fixture.Files.ReadFileAsync(file, reader, 8, timeout.Token), Is.EqualTo(new byte[] { 2, 3 }));
        var next = await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Read, timeout.Token);
        Assert.That(await fixture.Files.ReadFileAsync(file, next, 8, timeout.Token), Is.EqualTo(new byte[] { 4, 5, 6 }));
        Assert.That((await fixture.PropertiesAsync(file, timeout.Token))["Size"].GetUInt64(), Is.EqualTo(3));
        var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Write, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        await fixture.Files.CloseFileAsync(file, reader, timeout.Token);
        await fixture.Files.CloseFileAsync(file, next, timeout.Token);
        Assert.That(fixture.Mount.OpenCount, Is.Zero);
    }

    /// <summary>直接Stream也限制能力、共享/独占和精确增长上限，拒绝后保留原正文及游标。</summary>
    [Test]
    public async Task ContentStreamsEnforceModeOwnershipAndExactGrowthBudget()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        byte[]? committed = null;
        var provider = new UaContentFileProvider(new byte[] { 1, 2 }, (content, _) => { committed = content.ToArray(); return ValueTask.CompletedTask; }, maximumBytes: 4);
        var invalid = await Assert.ThrowsAsync<UaException>(async () => await provider.OpenAsync("", UaFileOpenMode.Read | UaFileOpenMode.EraseExisting, timeout.Token));
        Assert.That(invalid!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        await using (var reader = await provider.OpenAsync("/", UaFileOpenMode.Read, timeout.Token))
        {
            var conflict = await Assert.ThrowsAsync<UaException>(async () => await provider.OpenAsync("", UaFileOpenMode.Write, timeout.Token));
            Assert.That(conflict!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
            Assert.Throws<NotSupportedException>(() => reader.WriteByte(1));
            Assert.That(reader.Position, Is.Zero);
            var bytes = new byte[2];
            Assert.That(await reader.ReadAsync(bytes, timeout.Token), Is.EqualTo(2));
            Assert.That(bytes, Is.EqualTo(new byte[] { 1, 2 }));
            var closing = reader.DisposeAsync();
            Assert.That(closing.IsCompletedSuccessfully, Is.True);
            await closing;
        }
        await using (var writer = await provider.OpenAsync("", UaFileOpenMode.Write | UaFileOpenMode.Append, timeout.Token))
        {
            Assert.That(writer.Position, Is.EqualTo(2));
            Assert.Throws<NotSupportedException>(() => writer.ReadByte());
            await writer.WriteAsync(new byte[] { 3, 4 }, timeout.Token);
            var overflow = await Assert.ThrowsAsync<UaException>(async () => await writer.WriteAsync(new byte[] { 5 }, timeout.Token));
            Assert.That(overflow!.StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfRange));
            Assert.That(writer.Position, Is.EqualTo(4));
            Assert.That(writer.Length, Is.EqualTo(4));
            Assert.Throws<UaException>(() => writer.SetLength(5));
            Assert.Throws<UaException>(() => writer.Seek(long.MinValue, SeekOrigin.Current));
            var updating = await Assert.ThrowsAsync<UaException>(async () => await provider.UpdateContentAsync(new byte[] { 9 }, timeout.Token));
            Assert.That(updating!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        }
        Assert.That(committed, Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
        await using var final = await provider.OpenAsync("", UaFileOpenMode.Read, timeout.Token);
        var result = new byte[4];
        Assert.That(await final.ReadAsync(result, timeout.Token), Is.EqualTo(4));
        Assert.That(result, Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
        var tooLarge = await Assert.ThrowsAsync<UaException>(async () => await provider.UpdateContentAsync(new byte[5], timeout.Token));
        Assert.That(tooLarge!.StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfRange));
        Assert.That((await provider.GetEntryAsync("", timeout.Token)).Size, Is.EqualTo(4));
    }

    /// <summary>提交失败保留原已提交内容与写者；协议第二次Close重试相同正文并释放容量。</summary>
    [Test]
    public async Task FailedContentCommitRetainsWriterUntilSuccessfulCloseRetry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var attempts = 0;
        byte[]? committed = null;
        var provider = new UaContentFileProvider(new byte[] { 1 }, (content, _) =>
        {
            Assert.That(content.ToArray(), Is.EqualTo(new byte[] { 7, 8 }));
            if (++attempts == 1) throw new IOException("The content commit did not complete.");
            committed = content.ToArray();
            return ValueTask.CompletedTask;
        }, maximumBytes: 8);
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token, decorate: _ => provider);
        var file = fixture.Mount.RootId;
        var handle = await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        await fixture.Files.WriteFileAsync(file, handle, new byte[] { 7, 8 }, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.CloseFileAsync(file, handle, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(fixture.Mount.OpenCount, Is.EqualTo(1));
        Assert.That((await provider.GetEntryAsync("", timeout.Token)).Size, Is.EqualTo(1));
        error = await Assert.ThrowsAsync<UaException>(async () => await provider.OpenAsync("", UaFileOpenMode.Read, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(committed, Is.Null);
        await fixture.Files.CloseFileAsync(file, handle, timeout.Token);
        Assert.That(attempts, Is.EqualTo(2));
        Assert.That(committed, Is.EqualTo(new byte[] { 7, 8 }));
        Assert.That(fixture.Mount.OpenCount, Is.Zero);
        using var downloaded = new MemoryStream();
        await fixture.Files.DownloadAsync(file, downloaded, timeout.Token);
        Assert.That(downloaded.ToArray(), Is.EqualTo(new byte[] { 7, 8 }));
    }

    /// <summary>同一异步提交未完成时并发Dispose只执行一次宿主回调，写者仍阻止打开和更新。</summary>
    [Test]
    public async Task ConcurrentContentCloseSharesCommitAndRetainsAdmissionUntilCompletion()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commits = 0;
        var provider = new UaContentFileProvider(ReadOnlyMemory<byte>.Empty, async (content, _) =>
        {
            Assert.That(content.ToArray(), Is.EqualTo(new byte[] { 5 }));
            Interlocked.Increment(ref commits);
            entered.TrySetResult();
            await proceed.Task;
        }, maximumBytes: 4);
        var stream = await provider.OpenAsync("", UaFileOpenMode.Write, timeout.Token);
        await stream.WriteAsync(new byte[] { 5 }, timeout.Token);
        try
        {
            var first = stream.DisposeAsync().AsTask();
            await entered.Task.WaitAsync(timeout.Token);
            var second = stream.DisposeAsync().AsTask();
            Assert.That(second, Is.SameAs(first));
            Assert.That(first.IsCompleted, Is.False);
            Assert.Throws<ObjectDisposedException>(() => stream.WriteByte(9));
            var conflict = await Assert.ThrowsAsync<UaException>(async () => await provider.OpenAsync("", UaFileOpenMode.Read, timeout.Token));
            Assert.That(conflict!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
            Assert.That((await provider.GetEntryAsync("", timeout.Token)).Size, Is.Zero);
            proceed.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(timeout.Token);
            Assert.That(commits, Is.EqualTo(1));
            Assert.That((await provider.GetEntryAsync("", timeout.Token)).Size, Is.EqualTo(1));
            await stream.DisposeAsync();
            Assert.That(commits, Is.EqualTo(1));
            await using var reader = await provider.OpenAsync("", UaFileOpenMode.Read, timeout.Token);
            Assert.That(reader.ReadByte(), Is.EqualTo(5));
        }
        finally { proceed.TrySetResult(); await stream.DisposeAsync(); }
    }

    /// <summary>不存在父节点或非Object父节点在provider打开前拒绝，后继合法绑定仍可成功读取。</summary>
    [TestCase(false, TestName = "ContentBindingParent_Missing")]
    [TestCase(true, TestName = "ContentBindingParent_Variable")]
    public async Task InvalidBindingParentDoesNotPublishOrOpenContent(bool variable)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var provider = new UaContentFileProvider(new byte[] { 3 });
        var error = await Assert.ThrowsAsync<UaException>(async () => await server.MountFileSystemAsync(provider,
            new UaFileSystemOptions { ParentNodeId = variable ? UaNodeIds.NamespaceArray : new UaNodeId("MissingContentParent", 1) }, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadParentNodeIdInvalid));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token, decorate: _ => provider, server: server);
        using var downloaded = new MemoryStream();
        await fixture.Files.DownloadAsync(fixture.Mount.RootId, downloaded, timeout.Token);
        Assert.That(downloaded.ToArray(), Is.EqualTo(new byte[] { 3 }));
    }
}
