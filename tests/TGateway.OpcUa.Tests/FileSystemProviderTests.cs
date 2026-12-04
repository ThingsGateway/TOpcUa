using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 直接物理provider的独立合同验证，覆盖协议层以外的路径、链接、预算和不覆盖目标保证。
/// </summary>
public sealed class FileSystemProviderTests
{
    /// <summary>每例只拥有任务根下的唯一目录，其中provider根与外部哨兵分开。</summary>
    private string _directory = null!;

    /// <summary>所有物理provider路径相对于这一受管根解释。</summary>
    private string _root = null!;

    /// <summary>使用执行包装器的明确任务根，不能退回系统临时目录或用户文件夹。</summary>
    [SetUp]
    public void CreateOwnedDirectory()
    {
        var artifacts = Environment.GetEnvironmentVariable("OPCUA_ARTIFACTS") ?? throw new InvalidOperationException("Run provider tests with eng/run_dotnet.py.");
        _directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(artifacts))!, "file-provider-tests", Guid.NewGuid().ToString("N"));
        _root = Path.Combine(_directory, "root");
        Directory.CreateDirectory(_root);
    }

    /// <summary>测试内链接已先移除，最终只删除本例创建的精确目录。</summary>
    [TearDown]
    public void RemoveOwnedDirectory()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    /// <summary>直接API也校验打开模式，失败不得清空文件；标准只读追加及读写组合正常工作。</summary>
    [Test]
    public async Task ProviderValidatesModesAndRetainsSeekableFileSemantics()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await File.WriteAllBytesAsync(Path.Combine(_root, "file.bin"), new byte[] { 1, 2, 3 }, timeout.Token);
        var provider = new UaPhysicalFileSystemProvider(_root, true);
        var error = await Assert.ThrowsAsync<UaException>(async () => await provider.OpenAsync("file.bin", UaFileOpenMode.Read | UaFileOpenMode.EraseExisting, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(_root, "file.bin"), timeout.Token), Is.EqualTo(new byte[] { 1, 2, 3 }));
        await using (var appended = await provider.OpenAsync("file.bin", UaFileOpenMode.Read | UaFileOpenMode.Append, timeout.Token))
        {
            Assert.That(appended.Position, Is.EqualTo(3));
            appended.Position = 0;
            var bytes = new byte[3];
            Assert.That(await appended.ReadAsync(bytes, timeout.Token), Is.EqualTo(3));
            Assert.That(bytes, Is.EqualTo(new byte[] { 1, 2, 3 }));
        }
        await using (var both = await provider.OpenAsync("file.bin", UaFileOpenMode.Read | UaFileOpenMode.Write, timeout.Token))
        {
            both.Position = 1;
            await both.WriteAsync(new byte[] { 9 }, timeout.Token);
            both.Position = 0;
            var bytes = new byte[3];
            Assert.That(await both.ReadAsync(bytes, timeout.Token), Is.EqualTo(3));
            Assert.That(bytes, Is.EqualTo(new byte[] { 1, 9, 3 }));
        }
        Assert.That((await provider.GetEntryAsync("/", timeout.Token)).Path, Is.Empty);
        Assert.That((await provider.GetEntryAsync("", timeout.Token)).IsDirectory, Is.True);
    }

    /// <summary>直接provider入口拒绝非规范相对路径，根外哨兵及根内已有文件均保持原样。</summary>
    [TestCase("../sentinel.bin", TestName = "FileProviderPath_Parent")]
    [TestCase("/sentinel.bin", TestName = "FileProviderPath_Absolute")]
    [TestCase("folder//child", TestName = "FileProviderPath_EmptySegment")]
    [TestCase("folder/./child", TestName = "FileProviderPath_DotSegment")]
    [TestCase("folder\\child", TestName = "FileProviderPath_Backslash")]
    [TestCase("file.bin:extra", TestName = "FileProviderPath_AlternateStream")]
    [TestCase("aux.data", TestName = "FileProviderPath_ReservedDevice")]
    public async Task ProviderRejectsUnsafeRelativePathsWithoutExternalSideEffects(string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sentinel = Path.Combine(_directory, "sentinel.bin");
        await File.WriteAllBytesAsync(sentinel, new byte[] { 9, 8, 7 }, timeout.Token);
        var provider = new UaPhysicalFileSystemProvider(_root, true);
        await Assert.ThrowsAsync<ArgumentException>(async () => await provider.CreateFileAsync(path, timeout.Token));
        Assert.That(Directory.EnumerateFileSystemEntries(_root), Is.Empty);
        Assert.That(await File.ReadAllBytesAsync(sentinel, timeout.Token), Is.EqualTo(new byte[] { 9, 8, 7 }));
        await provider.CreateFileAsync("legal.bin", timeout.Token);
        Assert.That((await provider.GetEntryAsync("legal.bin", timeout.Token)).Size, Is.Zero);
    }

    /// <summary>复制或移动已有目标必须失败且不覆盖其正文，删除或移动根也必须无副作用。</summary>
    [Test]
    public async Task ExistingTargetsAndTheRootCannotBeOverwrittenOrRemoved()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var provider = new UaPhysicalFileSystemProvider(_root, true);
        await File.WriteAllBytesAsync(Path.Combine(_root, "source.bin"), new byte[] { 1 }, timeout.Token);
        await File.WriteAllBytesAsync(Path.Combine(_root, "target.bin"), new byte[] { 2 }, timeout.Token);
        await Assert.ThrowsAsync<IOException>(async () => await provider.MoveOrCopyAsync("source.bin", "target.bin", true, timeout.Token));
        await Assert.ThrowsAsync<IOException>(async () => await provider.MoveOrCopyAsync("source.bin", "target.bin", false, timeout.Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await provider.DeleteAsync("", true, timeout.Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await provider.MoveOrCopyAsync("", "new", false, timeout.Token));
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(_root, "source.bin"), timeout.Token), Is.EqualTo(new byte[] { 1 }));
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(_root, "target.bin"), timeout.Token), Is.EqualTo(new byte[] { 2 }));
    }

    /// <summary>整树预算在首次删除、移动或复制之前校验，超额子树保留全部原文件且没有新目标。</summary>
    [TestCase(false, TestName = "FileProviderTreeLimit_Entries")]
    [TestCase(true, TestName = "FileProviderTreeLimit_Depth")]
    public async Task RecursiveOperationsPrevalidateTreeLimitsBeforeMutation(bool depth)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Directory.CreateDirectory(Path.Combine(_root, "tree", "nested", "deep"));
        await File.WriteAllBytesAsync(Path.Combine(_root, "tree", "first.bin"), new byte[] { 3 }, timeout.Token);
        await File.WriteAllBytesAsync(Path.Combine(_root, "tree", "nested", "deep", "last.bin"), new byte[] { 4 }, timeout.Token);
        var provider = new UaPhysicalFileSystemProvider(_root, true, depth ? 100 : 2, depth ? 1 : 64);
        var error = await Assert.ThrowsAsync<UaException>(async () => await provider.DeleteAsync("tree", true, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        error = await Assert.ThrowsAsync<UaException>(async () => await provider.MoveOrCopyAsync("tree", "copy", true, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        error = await Assert.ThrowsAsync<UaException>(async () => await provider.MoveOrCopyAsync("tree", "moved", false, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(_root, "tree", "first.bin"), timeout.Token), Is.EqualTo(new byte[] { 3 }));
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(_root, "tree", "nested", "deep", "last.bin"), timeout.Token), Is.EqualTo(new byte[] { 4 }));
        Assert.That(Directory.Exists(Path.Combine(_root, "copy")), Is.False);
        Assert.That(Directory.Exists(Path.Combine(_root, "moved")), Is.False);
    }

    /// <summary>子树里较晚遇到链接也必须在第一次删除前拒绝，根外哨兵不能被跟随或修改。</summary>
    [Test]
    public async Task ReparseSubtreeIsRejectedBeforeDeletingAnyOrdinaryFile()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Directory.CreateDirectory(Path.Combine(_root, "tree"));
        var outside = Path.Combine(_directory, "outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllBytesAsync(Path.Combine(_root, "tree", "first.bin"), new byte[] { 1 }, timeout.Token);
        await File.WriteAllBytesAsync(Path.Combine(outside, "sentinel.bin"), new byte[] { 8, 9 }, timeout.Token);
        var link = Path.Combine(_root, "tree", "link");
        await CreateDirectoryLinkAsync(link, outside, timeout.Token);
        try
        {
            var provider = new UaPhysicalFileSystemProvider(_root, true);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await provider.DeleteAsync("tree", true, timeout.Token));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await provider.MoveOrCopyAsync("tree", "copy", true, timeout.Token));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await provider.GetEntryAsync("tree/link/sentinel.bin", timeout.Token));
            Assert.That(await File.ReadAllBytesAsync(Path.Combine(_root, "tree", "first.bin"), timeout.Token), Is.EqualTo(new byte[] { 1 }));
            Assert.That(await File.ReadAllBytesAsync(Path.Combine(outside, "sentinel.bin"), timeout.Token), Is.EqualTo(new byte[] { 8, 9 }));
            Assert.That(Directory.Exists(Path.Combine(_root, "copy")), Is.False);
        }
        finally { Directory.Delete(link); }
    }

    /// <summary>Windows使用无需提升权限的目录联接，其他平台创建真实符号链接；二者均产生ReparsePoint合同。</summary>
    private static async ValueTask CreateDirectoryLinkAsync(string link, string target, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The directory-link helper did not start.");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        Assert.That(process.ExitCode, Is.Zero, await output + await error);
        Assert.That((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, Is.True);
    }
}
