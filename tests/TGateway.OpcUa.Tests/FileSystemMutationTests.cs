using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 目录直接父关系、子树互斥、外部刷新及provider故障回滚必须同时匹配真实磁盘和线上模型。
/// </summary>
public sealed class FileSystemMutationTests
{
    /// <summary>只有被调用目录直接组织的对象可变更，含打开文件的祖先不可删除、移动或复制写入中的正文。</summary>
    [Test]
    public async Task DirectoryMutationsValidateParentsSubtreesAndOpenFiles()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        var root = fixture.Mount.RootId;
        var directory = await fixture.Files.CreateDirectoryAsync(root, "tree", timeout.Token);
        var child = await fixture.Files.CreateDirectoryAsync(directory, "child", timeout.Token);
        var file = await fixture.Files.CreateFileAsync(child, "value.bin", true, timeout.Token);
        await fixture.Files.WriteFileAsync(file.FileNodeId, file.FileHandle, new byte[] { 11, 22 }, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.DeleteAsync(root, file.FileNodeId, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNotFound));
        error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.DeleteAsync(root, directory, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.MoveOrCopyAsync(root, directory, root, true, "copy", timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.MoveOrCopyAsync(root, directory, root, false, "moved", timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.MoveOrCopyAsync(root, directory, child, true, "inside", timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        await fixture.Files.CloseFileAsync(file.FileNodeId, file.FileHandle, timeout.Token);
        var reader = await fixture.Files.OpenFileAsync(file.FileNodeId, UaFileOpenMode.Read, timeout.Token);
        var copy = await fixture.Files.MoveOrCopyAsync(root, directory, root, true, "copy", timeout.Token);
        Assert.That(await fixture.Files.ReadFileAsync(file.FileNodeId, reader, 2, timeout.Token), Is.EqualTo(new byte[] { 11, 22 }));
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.DirectoryPath, "copy", "child", "value.bin"), timeout.Token), Is.EqualTo(new byte[] { 11, 22 }));
        await fixture.Files.CloseFileAsync(file.FileNodeId, reader, timeout.Token);
        await fixture.Files.DeleteAsync(root, directory, timeout.Token);
        Assert.That(fixture.Server.AddressSpace.TryGetNode(file.FileNodeId, out _), Is.False);
        var moved = await fixture.Files.MoveOrCopyAsync(root, copy, root, false, "moved", timeout.Token);
        Assert.That(moved, Is.EqualTo(await fixture.Files.FindChildAsync(root, "moved", timeout.Token)));
        Assert.That(Directory.Exists(Path.Combine(fixture.DirectoryPath, "copy")), Is.False);
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.DirectoryPath, "moved", "child", "value.bin"), timeout.Token), Is.EqualTo(new byte[] { 11, 22 }));
    }

    /// <summary>宿主显式刷新发布外部增删，保留未变化文件和已经打开的句柄身份。</summary>
    [Test]
    public async Task RefreshPublishesExternalChangesAndPreservesExistingHandles()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token,
            initialize: path => File.WriteAllBytes(Path.Combine(path, "kept.bin"), new byte[] { 1, 2 }));
        var file = await fixture.Files.FindChildAsync(fixture.Mount.RootId, "kept.bin", timeout.Token);
        var handle = await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Read, timeout.Token);
        await File.WriteAllBytesAsync(Path.Combine(fixture.DirectoryPath, "added.bin"), new byte[] { 3, 4, 5 }, timeout.Token);
        await fixture.Mount.RefreshAsync(timeout.Token);
        var added = await fixture.Files.FindChildAsync(fixture.Mount.RootId, "added.bin", timeout.Token);
        Assert.That(await fixture.Files.FindChildAsync(fixture.Mount.RootId, "kept.bin", timeout.Token), Is.EqualTo(file));
        Assert.That(await fixture.Files.ReadFileAsync(file, handle, 2, timeout.Token), Is.EqualTo(new byte[] { 1, 2 }));
        Assert.That((await fixture.PropertiesAsync(added, timeout.Token))["Size"].GetUInt64(), Is.EqualTo(3));
        File.Delete(Path.Combine(fixture.DirectoryPath, "added.bin"));
        await fixture.Mount.RefreshAsync(timeout.Token);
        Assert.That(fixture.Server.AddressSpace.TryGetNode(added, out _), Is.False);
        var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.FindChildAsync(fixture.Mount.RootId, "added.bin", timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNotFound));
        await fixture.Files.CloseFileAsync(file, handle, timeout.Token);
    }

    /// <summary>创建或复制后的模型读取失败必须移除本次实际新建目标，不能遗留不可浏览的孤儿文件。</summary>
    [TestCase(false, TestName = "FileMutationRollback_CreateMetadataFailure")]
    [TestCase(true, TestName = "FileMutationRollback_CopyMetadataFailure")]
    public async Task FailedPostMutationMetadataRollsBackTheOwnedTarget(bool copy)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token,
            initialize: path => File.WriteAllBytes(Path.Combine(path, "source.bin"), new byte[] { 8, 9 }),
            decorate: inner => new FileSystemFaultProvider(inner, copy ? "copy-metadata" : "create-metadata"));
        var source = await fixture.Files.FindChildAsync(fixture.Mount.RootId, "source.bin", timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () =>
        {
            if (copy) await fixture.Files.MoveOrCopyAsync(fixture.Mount.RootId, source, fixture.Mount.RootId, true, "failed.bin", timeout.Token);
            else await fixture.Files.CreateFileAsync(fixture.Mount.RootId, "failed.bin", cancellationToken: timeout.Token);
        });
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(File.Exists(Path.Combine(fixture.DirectoryPath, "failed.bin")), Is.False);
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.DirectoryPath, "source.bin"), timeout.Token), Is.EqualTo(new byte[] { 8, 9 }));
        var created = await fixture.Files.CreateFileAsync(fixture.Mount.RootId, "failed.bin", cancellationToken: timeout.Token);
        Assert.That(await fixture.Files.FindChildAsync(fixture.Mount.RootId, "failed.bin", timeout.Token), Is.EqualTo(created.FileNodeId));
    }

    /// <summary>provider报告失败但已删除或移动实际数据时，响应保留失败并让模型同步真实目录。</summary>
    [TestCase(false, TestName = "FileMutationRecovery_PartialDelete")]
    [TestCase(true, TestName = "FileMutationRecovery_PartialMove")]
    public async Task PartialProviderFailureResynchronizesTheVisibleModel(bool move)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token, initialize: path =>
        {
            Directory.CreateDirectory(Path.Combine(path, "tree"));
            File.WriteAllBytes(Path.Combine(path, "tree", "first.bin"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(path, "tree", "second.bin"), new byte[] { 2 });
        }, decorate: inner => new FileSystemFaultProvider(inner, move ? "move-partial" : "delete-partial"));
        var tree = await fixture.Files.FindChildAsync(fixture.Mount.RootId, "tree", timeout.Token);
        var first = await fixture.Files.FindChildAsync(tree, "first.bin", timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () =>
        {
            if (move) await fixture.Files.MoveOrCopyAsync(fixture.Mount.RootId, tree, fixture.Mount.RootId, false, "moved", timeout.Token);
            else await fixture.Files.DeleteAsync(fixture.Mount.RootId, tree, timeout.Token);
        });
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(fixture.Server.AddressSpace.TryGetNode(first, out _), Is.False);
        var directory = move ? await fixture.Files.FindChildAsync(fixture.Mount.RootId, "moved", timeout.Token) : tree;
        var second = await fixture.Files.FindChildAsync(directory, "second.bin", timeout.Token);
        var handle = await fixture.Files.OpenFileAsync(second, UaFileOpenMode.Read, timeout.Token);
        Assert.That(await fixture.Files.ReadFileAsync(second, handle, 1, timeout.Token), Is.EqualTo(new byte[] { 2 }));
        await fixture.Files.CloseFileAsync(second, handle, timeout.Token);
        Assert.That(File.Exists(Path.Combine(fixture.DirectoryPath, move ? "moved" : "tree", "second.bin")), Is.True);
        if (move) Assert.That(Directory.Exists(Path.Combine(fixture.DirectoryPath, "tree")), Is.False);
        else Assert.That(File.Exists(Path.Combine(fixture.DirectoryPath, "tree", "first.bin")), Is.False);
    }

    /// <summary>provider返回不符合写模式的流时拒绝并释放，后继正常打开仍能取得唯一配额。</summary>
    [Test]
    public async Task UnsupportedProviderStreamIsDisposedWithoutLeakingHandleCapacity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        FileSystemFaultProvider provider = null!;
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token,
            new UaFileSystemOptions { MaximumOpenFiles = 1, MaximumOpenFilesPerSession = 1 },
            initialize: path => File.WriteAllBytes(Path.Combine(path, "access.bin"), new byte[] { 4 }),
            decorate: inner => provider = new FileSystemFaultProvider(inner, "open-access"));
        var file = await fixture.Files.FindChildAsync(fixture.Mount.RootId, "access.bin", timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Write, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNotSupported));
        Assert.That(provider.ReturnedStream!.CanRead, Is.False);
        Assert.That(fixture.Mount.OpenCount, Is.Zero);
        var handle = await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Write, timeout.Token);
        await fixture.Files.WriteFileAsync(file, handle, new byte[] { 5 }, timeout.Token);
        await fixture.Files.CloseFileAsync(file, handle, timeout.Token);
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.DirectoryPath, "access.bin"), timeout.Token), Is.EqualTo(new byte[] { 5 }));
    }

    /// <summary>首次树超出预算时不安装任何挂载子节点，后继合法挂载仍可读取全部真实条目。</summary>
    [Test]
    public async Task FailedInitialScanDoesNotPublishAPartialMount()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        await File.WriteAllBytesAsync(Path.Combine(fixture.DirectoryPath, "one.bin"), new byte[] { 1 }, timeout.Token);
        await File.WriteAllBytesAsync(Path.Combine(fixture.DirectoryPath, "two.bin"), new byte[] { 2 }, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Server.MountFileSystemAsync(fixture.Provider,
            new UaFileSystemOptions { Name = "Limited", MaximumEntries = 2 }, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.FindChildAsync(UaNodeIds.FileSystem, "Limited", timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNotFound));
        await using var mount = await fixture.Server.MountFileSystemAsync(fixture.Provider, new UaFileSystemOptions { Name = "Limited" }, timeout.Token);
        var one = await fixture.Files.FindChildAsync(mount.RootId, "one.bin", timeout.Token);
        var two = await fixture.Files.FindChildAsync(mount.RootId, "two.bin", timeout.Token);
        Assert.That(one, Is.Not.EqualTo(two));
        Assert.That(Directory.EnumerateFileSystemEntries(fixture.DirectoryPath).Count(), Is.EqualTo(2));
    }
}
