using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>标准临时文件的真实TCP协议、会话所有权、发布/放弃及实际资源配额回归。</summary>
public sealed class TemporaryFileTransferTests
{
    /// <summary>分块下载、上传提交、Close放弃均核对真实正文，终结删除文件全部节点而保留传输根。</summary>
    [Test]
    public async Task TemporaryRoundtripCommitsAndDiscardsExactBytesOverTcp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        var provider = new TemporaryFileProvider();
        var transfer = fixture.Server.CreateTemporaryFileTransfer(provider);
        var client = new UaTemporaryFileTransferClient(fixture.Client, transfer.RootId, new UaTemporaryFileClientOptions { BlockSize = 3 });
        using var downloaded = new MemoryStream();
        await client.DownloadAsync(downloaded, 5, UaVariant.FromInt32(11), timeout.Token);
        Assert.That(downloaded.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3, 4, 5 }));
        Assert.That(downloaded.CanWrite, Is.True);
        Assert.That(provider.LastOptions.GetInt32(), Is.EqualTo(11));
        using var uploaded = new MemoryStream(new byte[] { 9, 8, 7, 6, 5, 4, 3 });
        await client.UploadAsync(uploaded, uploaded.Length, UaVariant.FromInt32(12), timeout.Token);
        Assert.That(provider.Content, Is.EqualTo(new byte[] { 9, 8, 7, 6, 5, 4, 3 }));
        Assert.That(provider.Commits, Is.EqualTo(1));
        Assert.That(uploaded.CanRead, Is.True);
        var abandoned = await client.GenerateForWriteAsync(cancellationToken: timeout.Token);
        await abandoned.WriteAsync(new byte[] { 42 }, timeout.Token);
        Assert.That(await abandoned.GetPositionAsync(timeout.Token), Is.EqualTo(1));
        Assert.That(fixture.Server.AddressSpace.TryGetNode(abandoned.FileNodeId, out _), Is.True);
        await abandoned.DisposeAsync();
        Assert.That(fixture.Server.AddressSpace.TryGetNode(abandoned.FileNodeId, out _), Is.False);
        Assert.That(provider.Content, Is.EqualTo(new byte[] { 9, 8, 7, 6, 5, 4, 3 }));
        Assert.That(provider.Commits, Is.EqualTo(1));
        Assert.That(provider.Reads, Is.EqualTo(1));
        Assert.That(provider.Writes, Is.EqualTo(2));
        Assert.That(provider.Closed, Is.EqualTo(3));
        Assert.That(transfer.OpenCount, Is.Zero);
        var properties = await fixture.PropertiesAsync(transfer.RootId, timeout.Token);
        Assert.That(properties["ClientProcessingTimeout"].Value, Is.EqualTo(60000d));
        Assert.That(transfer.ModelCleanupFailureCount, Is.Zero);
        await transfer.DisposeAsync();
        Assert.That(fixture.Server.AddressSpace.TryGetNode(transfer.RootId, out _), Is.False);
    }

    /// <summary>仅UInt32提交句柄仍必须唯一，错会话和错文件拒绝且不破坏两个合法写者。</summary>
    [Test]
    public async Task TemporaryHandlesAreUniqueAndBoundToOriginalSessionAndFile()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        var provider = new TemporaryFileProvider();
        var transfer = fixture.Server.CreateTemporaryFileTransfer(provider);
        var client = new UaTemporaryFileTransferClient(fixture.Client, transfer.RootId);
        await using var first = await client.GenerateForWriteAsync(cancellationToken: timeout.Token);
        await using var second = await client.GenerateForWriteAsync(cancellationToken: timeout.Token);
        Assert.That(first.FileHandle, Is.Not.EqualTo(second.FileHandle));
        Assert.That(first.FileNodeId, Is.Not.EqualTo(second.FileNodeId));
        var wrongFile = await fixture.CallAsync(second.FileNodeId, UaNodeIds.FileTypeWrite, timeout.Token,
            UaVariant.FromUInt32(first.FileHandle), new UaVariant(UaBuiltInType.ByteString, new byte[] { 99 }));
        Assert.That(wrongFile.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        await using var outsider = await fixture.ConnectAsync(timeout.Token);
        var wrongSession = await outsider.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest
        {
            ObjectId = transfer.RootId, MethodId = UaNodeIds.TemporaryFileTransferTypeCloseAndCommit,
            InputArguments = new[] { UaVariant.FromUInt32(first.FileHandle) }
        } }
        }, timeout.Token);
        Assert.That(wrongSession.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(provider.Commits, Is.Zero);
        await first.WriteAsync(new byte[] { 1, 3 }, timeout.Token);
        await first.CommitAsync(timeout.Token);
        Assert.That(provider.Content, Is.EqualTo(new byte[] { 1, 3 }));
        await second.WriteAsync(new byte[] { 2, 4 }, timeout.Token);
        await second.CommitAsync(timeout.Token);
        Assert.That(provider.Content, Is.EqualTo(new byte[] { 2, 4 }));
        Assert.That(provider.Commits, Is.EqualTo(2));
        Assert.That(transfer.OpenCount, Is.Zero);
    }

    /// <summary>明确失败的Commit不关闭写者，恢复原游标后可追加并显式重试；只读句柄不能提交。</summary>
    [Test]
    public async Task TemporaryCommitFailurePreservesStagingCursorAndExplicitRetry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        var provider = new TemporaryFileProvider();
        var fail = true;
        provider.Commit = (stream, options, _) =>
        {
            Assert.That(stream.Position, Is.Zero);
            Assert.That(options.GetInt32(), Is.EqualTo(17));
            if (fail) { fail = false; stream.Position = 1; throw new IOException("The host rejected this commit."); }
            return ValueTask.CompletedTask;
        };
        var transfer = fixture.Server.CreateTemporaryFileTransfer(provider);
        var client = new UaTemporaryFileTransferClient(fixture.Client, transfer.RootId);
        await using var writer = await client.GenerateForWriteAsync(UaVariant.FromInt32(17), timeout.Token);
        await writer.WriteAsync(new byte[] { 7, 8, 9 }, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await writer.CommitAsync(timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(transfer.OpenCount, Is.EqualTo(1));
        Assert.That(provider.Content, Is.EqualTo(new byte[] { 1, 2, 3, 4, 5 }));
        Assert.That(await writer.GetPositionAsync(timeout.Token), Is.EqualTo(3));
        await writer.WriteAsync(new byte[] { 10 }, timeout.Token);
        Assert.That((await writer.CommitAsync(timeout.Token)).IsNull, Is.True);
        Assert.That(provider.Content, Is.EqualTo(new byte[] { 7, 8, 9, 10 }));
        Assert.That(provider.Commits, Is.EqualTo(2));
        Assert.That(transfer.OpenCount, Is.Zero);
        await using var reader = await client.GenerateForReadAsync(cancellationToken: timeout.Token);
        var readCommit = await Assert.ThrowsAsync<UaException>(async () => await reader.CommitAsync(timeout.Token));
        Assert.That(readCommit!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(await reader.ReadAsync(4, timeout.Token), Is.EqualTo(new byte[] { 7, 8, 9, 10 }));
    }

    /// <summary>生成前预检会话/全局容量，实际写入前检查块和总字节预算，拒绝不能改变游标或正文。</summary>
    [Test]
    public async Task TemporaryBudgetsRejectBeforeGeneratorAndWriteSideEffects()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        var provider = new TemporaryFileProvider();
        var transfer = fixture.Server.CreateTemporaryFileTransfer(provider, new UaTemporaryFileTransferOptions
        {
            MaximumOpenFiles = 2,
            MaximumOpenFilesPerSession = 1,
            MaximumByteStringLength = 2,
            MaximumFileSize = 4
        });
        var client = new UaTemporaryFileTransferClient(fixture.Client, transfer.RootId, new UaTemporaryFileClientOptions { BlockSize = 2 });
        await using var first = await client.GenerateForWriteAsync(cancellationToken: timeout.Token);
        var perSession = await Assert.ThrowsAsync<UaException>(async () => await client.GenerateForWriteAsync(cancellationToken: timeout.Token));
        Assert.That(perSession!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(provider.Writes, Is.EqualTo(1));
        await using var outsider = await fixture.ConnectAsync(timeout.Token);
        var secondClient = new UaTemporaryFileTransferClient(outsider, transfer.RootId);
        await using var second = await secondClient.GenerateForWriteAsync(cancellationToken: timeout.Token);
        var full = await Assert.ThrowsAsync<UaException>(async () => await client.GenerateForReadAsync(cancellationToken: timeout.Token));
        Assert.That(full!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(provider.Reads, Is.Zero);
        var block = await fixture.CallAsync(first.FileNodeId, UaNodeIds.FileTypeWrite, timeout.Token,
            UaVariant.FromUInt32(first.FileHandle), new UaVariant(UaBuiltInType.ByteString, new byte[] { 1, 2, 3 }));
        Assert.That(block.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(await first.GetPositionAsync(timeout.Token), Is.Zero);
        await first.WriteAsync(new byte[] { 1, 2 }, timeout.Token);
        await first.WriteAsync(new byte[] { 3, 4 }, timeout.Token);
        var size = await Assert.ThrowsAsync<UaException>(async () => await first.WriteAsync(new byte[] { 5 }, timeout.Token));
        Assert.That(size!.StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfRange));
        Assert.That(await first.GetPositionAsync(timeout.Token), Is.EqualTo(4));
        await first.CommitAsync(timeout.Token);
        Assert.That(provider.Content, Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
        await second.CloseAsync(timeout.Token);
        provider.Content = new byte[5];
        var generatedSize = await Assert.ThrowsAsync<UaException>(async () => await client.GenerateForReadAsync(cancellationToken: timeout.Token));
        Assert.That(generatedSize!.StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfRange));
        Assert.That(provider.Closed, Is.EqualTo(3));
        Assert.That(transfer.OpenCount, Is.Zero);
    }

    /// <summary>失败Dispose保留配额但成功提交不能重放；后继Commit只重试实际释放。</summary>
    [TestCase(false, TestName = "TemporaryRelease_FailedCloseCanRetryWithoutCommit")]
    [TestCase(true, TestName = "TemporaryRelease_FailedCommitCloseDoesNotPublishTwice")]
    public async Task CommittedTemporaryStreamReleaseCanRetryWithoutPublishingTwice(bool commit)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        var provider = new TemporaryFileProvider { DisposeFailures = 1 };
        var transfer = fixture.Server.CreateTemporaryFileTransfer(provider);
        var client = new UaTemporaryFileTransferClient(fixture.Client, transfer.RootId);
        await using var writer = await client.GenerateForWriteAsync(cancellationToken: timeout.Token);
        await writer.WriteAsync(new byte[] { 6, 7 }, timeout.Token);
        var failure = await Assert.ThrowsAsync<UaException>(async () =>
        {
            if (commit) await writer.CommitAsync(timeout.Token);
            else await writer.CloseAsync(timeout.Token);
        });
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(provider.Commits, Is.EqualTo(commit ? 1 : 0));
        Assert.That(provider.Content, Is.EqualTo(commit ? new byte[] { 6, 7 } : new byte[] { 1, 2, 3, 4, 5 }));
        Assert.That(provider.Closed, Is.Zero);
        Assert.That(transfer.OpenCount, Is.EqualTo(1));
        Assert.That(transfer.CloseFailureCount, Is.EqualTo(1));
        if (commit) await writer.CommitAsync(timeout.Token);
        else await writer.CloseAsync(timeout.Token);
        Assert.That(provider.Commits, Is.EqualTo(commit ? 1 : 0));
        Assert.That(provider.Closed, Is.EqualTo(1));
        Assert.That(transfer.OpenCount, Is.Zero);
    }

    /// <summary>无效父对象和重复传输身份在生成之前拒绝；合法根及后继传输仍可正常读写。</summary>
    [Test]
    public async Task TemporaryInstallationRejectsInvalidParentAndDuplicateIdentityWithoutOpeningStreams()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        var provider = new TemporaryFileProvider();
        var absent = Assert.Throws<UaException>(() => fixture.Server.CreateTemporaryFileTransfer(provider,
            new UaTemporaryFileTransferOptions { ParentNodeId = new UaNodeId("missing-parent", 1) }));
        Assert.That(absent!.StatusCode, Is.EqualTo(UaStatusCodes.BadParentNodeIdInvalid));
        var variable = Assert.Throws<UaException>(() => fixture.Server.CreateTemporaryFileTransfer(provider,
            new UaTemporaryFileTransferOptions { ParentNodeId = UaNodeIds.NamespaceArray }));
        Assert.That(variable!.StatusCode, Is.EqualTo(UaStatusCodes.BadParentNodeIdInvalid));
        await using var transfer = fixture.Server.CreateTemporaryFileTransfer(provider);
        var duplicate = Assert.Throws<UaException>(() => fixture.Server.CreateTemporaryFileTransfer(provider));
        Assert.That(duplicate!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(provider.Reads + provider.Writes, Is.Zero);
        await using var file = await new UaTemporaryFileTransferClient(fixture.Client, transfer.RootId).GenerateForReadAsync(cancellationToken: timeout.Token);
        Assert.That(await file.ReadAsync(2, timeout.Token), Is.EqualTo(new byte[] { 1, 2 }));
    }
}
