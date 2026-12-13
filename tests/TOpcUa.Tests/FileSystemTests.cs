using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

namespace TOpcUa.Tests;

/// <summary>
/// 真实TCP贯通标准文件和目录方法，核对精确正文、所有权、模型元数据及磁盘副作用。
/// </summary>
public sealed class FileSystemTests
{
    /// <summary>全部FileType方法、标准属性及目录移动复制均必须对应真实磁盘内容。</summary>
    [Test]
    public async Task FileAndDirectoryMethodsPreserveBytesMetadataAndIdentity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        var files = fixture.Files;
        var root = fixture.Mount.RootId;
        Assert.That(await files.FindChildAsync(UaNodeIds.FileSystem, "Files", timeout.Token), Is.EqualTo(root));
        var folder = await files.CreateDirectoryAsync(root, "资料", timeout.Token);
        var created = await files.CreateFileAsync(folder, "数据.bin", true, timeout.Token);
        var bytes = Enumerable.Range(0, 4097).Select(value => (byte)(value * 37)).ToArray();
        Assert.That(created.FileHandle, Is.Not.Zero);
        await files.WriteFileAsync(created.FileNodeId, created.FileHandle, bytes, timeout.Token);
        Assert.That(await files.GetPositionAsync(created.FileNodeId, created.FileHandle, timeout.Token), Is.EqualTo((ulong)bytes.Length));
        await files.SetPositionAsync(created.FileNodeId, created.FileHandle, ulong.MaxValue, timeout.Token);
        Assert.That(await files.GetPositionAsync(created.FileNodeId, created.FileHandle, timeout.Token), Is.EqualTo((ulong)bytes.Length));
        var wrongMode = await Assert.ThrowsAsync<UaException>(async () => await files.ReadFileAsync(created.FileNodeId, created.FileHandle, 1, timeout.Token));
        Assert.That(wrongMode!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        var properties = await fixture.PropertiesAsync(created.FileNodeId, timeout.Token);
        Assert.That(properties["Size"].GetUInt64(), Is.EqualTo((ulong)bytes.Length));
        Assert.That(properties["OpenCount"].GetUInt16(), Is.EqualTo(1));
        Assert.That(properties["Writable"].GetBoolean(), Is.True);
        Assert.That(properties["UserWritable"].GetBoolean(), Is.True);
        Assert.That(properties["MaxByteStringLength"].GetUInt32(), Is.EqualTo(65536));
        Assert.That(properties["LastModifiedTime"].Value, Is.TypeOf<DateTime>());
        await files.CloseFileAsync(created.FileNodeId, created.FileHandle, timeout.Token);
        Assert.That(fixture.Mount.OpenCount, Is.Zero);
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.DirectoryPath, "资料", "数据.bin"), timeout.Token), Is.EqualTo(bytes));
        var handle = await files.OpenFileAsync(created.FileNodeId, UaFileOpenMode.Read | UaFileOpenMode.Write, timeout.Token);
        Assert.That(await files.ReadFileAsync(created.FileNodeId, handle, bytes.Length, timeout.Token), Is.EqualTo(bytes));
        Assert.That(await files.ReadFileAsync(created.FileNodeId, handle, 1, timeout.Token), Is.Empty);
        await files.SetPositionAsync(created.FileNodeId, handle, 2, timeout.Token);
        await files.WriteFileAsync(created.FileNodeId, handle, new byte[] { 99 }, timeout.Token);
        bytes[2] = 99;
        await files.CloseFileAsync(created.FileNodeId, handle, timeout.Token);
        var copy = await files.MoveOrCopyAsync(folder, created.FileNodeId, root, true, "副本.bin", timeout.Token);
        Assert.That(copy, Is.EqualTo(await files.FindChildAsync(root, "副本.bin", timeout.Token)));
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.DirectoryPath, "副本.bin"), timeout.Token), Is.EqualTo(bytes));
        var moved = await files.MoveOrCopyAsync(root, copy, folder, false, "移入.bin", timeout.Token);
        Assert.That(moved, Is.Not.EqualTo(copy));
        Assert.That(File.Exists(Path.Combine(fixture.DirectoryPath, "副本.bin")), Is.False);
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.DirectoryPath, "资料", "移入.bin"), timeout.Token), Is.EqualTo(bytes));
        await files.DeleteAsync(folder, moved, timeout.Token);
        await files.DeleteAsync(root, folder, timeout.Token);
        Assert.That(Directory.EnumerateFileSystemEntries(fixture.DirectoryPath), Is.Empty);
        Assert.That(fixture.Server.AddressSpace.TryGetNode(created.FileNodeId, out _), Is.False);
        Assert.That(fixture.Server.AddressSpace.TryGetNode(moved, out _), Is.False);
    }

    /// <summary>分块传输必须跨多个块并保留不整除尾块，输入输出流仍归调用者拥有。</summary>
    [Test]
    public async Task StreamUploadAndDownloadRoundTripMultipleBlocksAndPartialTail()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token, new UaFileSystemOptions { MaximumByteStringLength = 4096 });
        var created = await fixture.Files.CreateFileAsync(fixture.Mount.RootId, "stream.bin", cancellationToken: timeout.Token);
        Assert.That(created.FileHandle, Is.Zero);
        var data = Enumerable.Range(0, 4096 * 4 + 23).Select(value => (byte)(value ^ (value >> 7))).ToArray();
        using var input = new MemoryStream(data);
        await fixture.Files.UploadAsync(created.FileNodeId, input, timeout.Token);
        Assert.That(input.CanRead, Is.True);
        Assert.That(input.Position, Is.EqualTo(data.Length));
        using var output = new MemoryStream();
        await fixture.Files.DownloadAsync(created.FileNodeId, output, timeout.Token);
        Assert.That(output.CanWrite, Is.True);
        Assert.That(output.ToArray(), Is.EqualTo(data));
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.DirectoryPath, "stream.bin"), timeout.Token), Is.EqualTo(data));
        Assert.That(fixture.Mount.OpenCount, Is.Zero);
    }

    /// <summary>多读者共享，任意读者未关闭时写者拒绝；追加只改变初始游标而不禁止后继定位。</summary>
    [Test]
    public async Task ReaderSharingWriterExclusionAndAppendFollowStandardModes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token,
            initialize: path => File.WriteAllBytes(Path.Combine(path, "shared.bin"), new byte[] { 1, 2, 3 }));
        await using var second = await fixture.ConnectAsync(timeout.Token);
        var other = new UaFileSystemClient(second);
        var file = await fixture.Files.FindChildAsync(fixture.Mount.RootId, "shared.bin", timeout.Token);
        var firstRead = await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Read, timeout.Token);
        var secondRead = await other.OpenFileAsync(file, UaFileOpenMode.Read | UaFileOpenMode.Append, timeout.Token);
        Assert.That(await other.GetPositionAsync(file, secondRead, timeout.Token), Is.EqualTo(3));
        var blocked = await Assert.ThrowsAsync<UaException>(async () => await other.OpenFileAsync(file, UaFileOpenMode.Write, timeout.Token));
        Assert.That(blocked!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        await fixture.Files.CloseFileAsync(file, firstRead, timeout.Token);
        blocked = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Write, timeout.Token));
        Assert.That(blocked!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        await other.CloseFileAsync(file, secondRead, timeout.Token);
        var writer = await other.OpenFileAsync(file, UaFileOpenMode.Write | UaFileOpenMode.Append, timeout.Token);
        await other.WriteFileAsync(file, writer, new byte[] { 4 }, timeout.Token);
        await other.SetPositionAsync(file, writer, 0, timeout.Token);
        await other.WriteFileAsync(file, writer, new byte[] { 9 }, timeout.Token);
        await other.CloseFileAsync(file, writer, timeout.Token);
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.DirectoryPath, "shared.bin"), timeout.Token), Is.EqualTo(new byte[] { 9, 2, 3, 4 }));
        var erase = await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        Assert.That(await fixture.Files.GetPositionAsync(file, erase, timeout.Token), Is.Zero);
        await fixture.Files.CloseFileAsync(file, erase, timeout.Token);
        Assert.That(new FileInfo(Path.Combine(fixture.DirectoryPath, "shared.bin")).Length, Is.Zero);
    }

    /// <summary>跨会话和跨对象句柄均拒绝，拒绝后原所有者必须继续正常读写。</summary>
    [Test]
    public async Task HandlesRequireTheOriginalSessionAndExactFileObject()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        await using var second = await fixture.ConnectAsync(timeout.Token);
        var other = new UaFileSystemClient(second);
        var first = await fixture.Files.CreateFileAsync(fixture.Mount.RootId, "first.bin", true, timeout.Token);
        var secondFile = await fixture.Files.CreateFileAsync(fixture.Mount.RootId, "second.bin", cancellationToken: timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await other.CloseFileAsync(first.FileNodeId, first.FileHandle, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        error = await Assert.ThrowsAsync<UaException>(async () => await other.WriteFileAsync(first.FileNodeId, first.FileHandle, new byte[] { 8 }, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.SetPositionAsync(secondFile.FileNodeId, first.FileHandle, 0, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        await fixture.Files.WriteFileAsync(first.FileNodeId, first.FileHandle, new byte[] { 5, 6 }, timeout.Token);
        await fixture.Files.CloseFileAsync(first.FileNodeId, first.FileHandle, timeout.Token);
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.DirectoryPath, "first.bin"), timeout.Token), Is.EqualTo(new byte[] { 5, 6 }));
        Assert.That(new FileInfo(Path.Combine(fixture.DirectoryPath, "second.bin")).Length, Is.Zero);
        error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.GetPositionAsync(first.FileNodeId, first.FileHandle, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
    }

    /// <summary>非法模式由真实服务器拒绝，不能在校验失败前清空已有文件。</summary>
    [TestCase(0, TestName = "FileOpenMode_NoAccess")]
    [TestCase(4, TestName = "FileOpenMode_EraseWithoutWrite")]
    [TestCase(5, TestName = "FileOpenMode_ReadAndErase")]
    [TestCase(8, TestName = "FileOpenMode_AppendWithoutAccess")]
    [TestCase(16, TestName = "FileOpenMode_ReservedBit")]
    [TestCase(255, TestName = "FileOpenMode_AllReservedBits")]
    public async Task InvalidWireModesHaveNoFileSideEffect(byte mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token,
            initialize: path => File.WriteAllBytes(Path.Combine(path, "mode.bin"), new byte[] { 7, 8, 9 }));
        var file = await fixture.Files.FindChildAsync(fixture.Mount.RootId, "mode.bin", timeout.Token);
        var result = await fixture.CallAsync(file, UaNodeIds.FileTypeOpen, timeout.Token, UaVariant.FromByte(mode));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        Assert.That(fixture.Mount.OpenCount, Is.Zero);
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.DirectoryPath, "mode.bin"), timeout.Token), Is.EqualTo(new byte[] { 7, 8, 9 }));
        var valid = await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Read, timeout.Token);
        Assert.That(await fixture.Files.ReadFileAsync(file, valid, 3, timeout.Token), Is.EqualTo(new byte[] { 7, 8, 9 }));
        await fixture.Files.CloseFileAsync(file, valid, timeout.Token);
    }

    /// <summary>危险名称通过原始Call到达服务器，拒绝后正常创建仍成功，且根外没有副作用。</summary>
    [TestCase("../escape", TestName = "FileName_ParentTraversal")]
    [TestCase("/absolute", TestName = "FileName_Absolute")]
    [TestCase("nested/file", TestName = "FileName_Nested")]
    [TestCase("nested\\file", TestName = "FileName_Backslash")]
    [TestCase("C:stream", TestName = "FileName_DriveOrStream")]
    [TestCase("name.", TestName = "FileName_TrailingDot")]
    [TestCase("name ", TestName = "FileName_TrailingSpace")]
    [TestCase("NUL.txt", TestName = "FileName_DeviceAlias")]
    [TestCase("COM1", TestName = "FileName_PortAlias")]
    [TestCase("", TestName = "FileName_Empty")]
    public async Task InvalidWireNamesDoNotCreateAnyEntry(string name)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        var result = await fixture.CallAsync(fixture.Mount.RootId, UaNodeIds.FileDirectoryTypeCreateFile, timeout.Token,
            new UaVariant(UaBuiltInType.String, name), UaVariant.FromBoolean(false));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        Assert.That(Directory.EnumerateFileSystemEntries(fixture.DirectoryPath), Is.Empty);
        var valid = await fixture.Files.CreateFileAsync(fixture.Mount.RootId, "allowed.bin", cancellationToken: timeout.Token);
        Assert.That(File.Exists(Path.Combine(fixture.DirectoryPath, "allowed.bin")), Is.True);
        Assert.That(await fixture.Files.FindChildAsync(fixture.Mount.RootId, "allowed.bin", timeout.Token), Is.EqualTo(valid.FileNodeId));
    }

    /// <summary>传输、文件大小、目录数量、深度及打开配额先于实际副作用生效。</summary>
    [Test]
    public async Task QuotasRejectBeforeTruncationWritingOrCreatingNewEntries()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var options = new UaFileSystemOptions
        {
            MaximumEntries = 3,
            MaximumDepth = 1,
            MaximumOpenFiles = 1,
            MaximumOpenFilesPerSession = 1,
            MaximumByteStringLength = 8,
            MaximumFileSize = 10
        };
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token, options);
        var file = await fixture.Files.CreateFileAsync(fixture.Mount.RootId, "quota.bin", true, timeout.Token);
        await fixture.Files.WriteFileAsync(file.FileNodeId, file.FileHandle, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.WriteFileAsync(file.FileNodeId, file.FileHandle, new byte[] { 9, 9, 9 }, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfRange));
        error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.WriteFileAsync(file.FileNodeId, file.FileHandle, new byte[9], timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var missing = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.CreateFileAsync(fixture.Mount.RootId, "blocked.bin", true, timeout.Token));
        Assert.That(missing!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(File.Exists(Path.Combine(fixture.DirectoryPath, "blocked.bin")), Is.False);
        await fixture.Files.CloseFileAsync(file.FileNodeId, file.FileHandle, timeout.Token);
        var reader = await fixture.Files.OpenFileAsync(file.FileNodeId, UaFileOpenMode.Read, timeout.Token);
        error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.ReadFileAsync(file.FileNodeId, reader, 9, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var negative = await fixture.CallAsync(file.FileNodeId, UaNodeIds.FileTypeRead, timeout.Token, UaVariant.FromUInt32(reader), UaVariant.FromInt32(-1));
        Assert.That(negative.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        Assert.That(await fixture.Files.ReadFileAsync(file.FileNodeId, reader, 8, timeout.Token), Is.EqualTo(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }));
        await fixture.Files.CloseFileAsync(file.FileNodeId, reader, timeout.Token);
        var directory = await fixture.Files.CreateDirectoryAsync(fixture.Mount.RootId, "folder", timeout.Token);
        error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.CreateFileAsync(directory, "too-deep.bin", cancellationToken: timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.CreateFileAsync(fixture.Mount.RootId, "too-many.bin", cancellationToken: timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Directory.EnumerateFileSystemEntries(fixture.DirectoryPath, "*", SearchOption.AllDirectories).Count(), Is.EqualTo(2));
    }

    /// <summary>只读能力同时约束文件打开和目录变更，线上属性不能以Write改成可写。</summary>
    [Test]
    public async Task ReadOnlyProviderAllowsReadAndRejectsAllMutationPaths()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token, writable: false,
            initialize: path => File.WriteAllBytes(Path.Combine(path, "read.bin"), new byte[] { 10, 20 }));
        var file = await fixture.Files.FindChildAsync(fixture.Mount.RootId, "read.bin", timeout.Token);
        var values = await fixture.PropertiesAsync(file, timeout.Token);
        Assert.That(values["Writable"].GetBoolean(), Is.False);
        Assert.That(values["UserWritable"].GetBoolean(), Is.False);
        var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.CreateDirectoryAsync(fixture.Mount.RootId, "denied", timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        error = await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.DeleteAsync(fixture.Mount.RootId, file, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var handle = await fixture.Files.OpenFileAsync(file, UaFileOpenMode.Read, timeout.Token);
        Assert.That(await fixture.Files.ReadFileAsync(file, handle, 2, timeout.Token), Is.EqualTo(new byte[] { 10, 20 }));
        await fixture.Files.CloseFileAsync(file, handle, timeout.Token);
        Assert.That(Directory.EnumerateFileSystemEntries(fixture.DirectoryPath).Count(), Is.EqualTo(1));
    }
}
