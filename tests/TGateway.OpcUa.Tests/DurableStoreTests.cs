using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 独立检查点存储必须保留前次原子提交，取消、损坏和第二写者不能被当作空档案或成功保存。
/// </summary>
public sealed class DurableStoreTests
{
    /// <summary>
    /// 每个文件用例只拥有任务根中的唯一目录，避免污染源码或其它验证实例。
    /// </summary>
    private string _directory = null!;
    /// <summary>
    /// 本例明确拥有的正文路径与单写者租约。
    /// </summary>
    private string _path = null!;
    /// <summary>
    /// 文件实现拥有异步释放合同，内存实现不需要人为添加空生命周期。
    /// </summary>
    private UaFileDurableSubscriptionStore? _file;

    /// <summary>
    /// 只有通过仓库隔离包装器执行，临时文件才进入本任务的明确根目录。
    /// </summary>
    [SetUp]
    public void CreateDirectory()
    {
        var artifacts = Environment.GetEnvironmentVariable("OPCUA_ARTIFACTS")
            ?? throw new InvalidOperationException("Run durable store tests with eng/run_dotnet.py.");
        _directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(artifacts))!, "durable-store-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "subscriptions.bin");
        _file = null;
    }

    /// <summary>
    /// 清理前释放本例租约，只删除已解析的唯一任务目录。
    /// </summary>
    [TearDown]
    public async Task DeleteDirectory()
    {
        if (_file != null) await _file.DisposeAsync();
        if (_path != null && File.Exists(_path)) File.SetAttributes(_path, FileAttributes.Normal);
        if (_directory != null && Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    /// <summary>
    /// 保存接管正文，读取结果也独占；后续修改调用方缓冲不能污染存储或另一读取结果。
    /// </summary>
    [TestCase(false, TestName = "DurableStoreOwnership_Memory")]
    [TestCase(true, TestName = "DurableStoreOwnership_File")]
    public async Task StorageAndEachLoadOwnTheirBytesIndependently(bool file)
    {
        var store = Store(file);
        Assert.That((await store.LoadAsync()).IsEmpty, Is.True);
        var input = Enumerable.Range(0, 64).Select(value => (byte)value).ToArray();
        await store.SaveAsync(input);
        input[0] = 255;
        var first = await store.LoadAsync();
        Assert.That(first.Span[0], Is.Zero);
        MemoryMarshal.AsMemory(first).Span[1] = 255;
        var second = await store.LoadAsync();
        Assert.That(second.Span[1], Is.EqualTo(1));
        Assert.That(second.Length, Is.EqualTo(64));
        await store.SaveAsync(new byte[] { 9, 8, 7 });
        Assert.That((await store.LoadAsync()).ToArray(), Is.EqualTo(new byte[] { 9, 8, 7 }));
    }

    /// <summary>
    /// 精确容量允许提交，超额、空正文和已取消操作保持旧内容，后继合法保存继续成功。
    /// </summary>
    [TestCase(false, TestName = "DurableStoreCapacityAndCancellation_Memory")]
    [TestCase(true, TestName = "DurableStoreCapacityAndCancellation_File")]
    public async Task CapacityAndCancellationPreserveThePreviousCheckpoint(bool file)
    {
        var store = Store(file, maximum: 64);
        var accepted = Enumerable.Repeat((byte)13, 64).ToArray();
        await store.SaveAsync(accepted);
        var large = await Assert.ThrowsAsync<UaException>(async () => await store.SaveAsync(new byte[65]));
        var empty = await Assert.ThrowsAsync<UaException>(async () => await store.SaveAsync(ReadOnlyMemory<byte>.Empty));
        Assert.That(large!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(empty!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await store.SaveAsync(new byte[] { 99 }, cancellation.Token));
        await Assert.CatchAsync<OperationCanceledException>(async () => await store.LoadAsync(cancellation.Token));
        Assert.That((await store.LoadAsync()).ToArray(), Is.EqualTo(accepted));
        await store.SaveAsync(new byte[] { 2 });
        Assert.That((await store.LoadAsync()).ToArray(), Is.EqualTo(new byte[] { 2 }));
        Assert.That(Directory.GetFiles(_directory, "*.pending-*"), Is.Empty);
    }

    /// <summary>
    /// 第二写者必须在读写前拒绝；释放租约后新实例可接管并恢复原字节，旧实例不能再次读写。
    /// </summary>
    [Test]
    public async Task FileLeaseExcludesAnotherWriterAndReleasesForTheNextOwner()
    {
        _file = new UaFileDurableSubscriptionStore(_path);
        await _file.SaveAsync(new byte[] { 1, 2, 3 });
        Assert.Throws<IOException>(() => new UaFileDurableSubscriptionStore(_path));
        await _file.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await _file.LoadAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await _file.SaveAsync(new byte[] { 4 }));
        await using var next = new UaFileDurableSubscriptionStore(_path);
        Assert.That((await next.LoadAsync()).ToArray(), Is.EqualTo(new byte[] { 1, 2, 3 }));
        await next.SaveAsync(new byte[] { 5, 6 });
        Assert.That((await next.LoadAsync()).ToArray(), Is.EqualTo(new byte[] { 5, 6 }));
    }

    /// <summary>
    /// 精确文件长度、头部身份和校验和分别拒绝损坏，不把有缺陷的已存在文件当成空存储。
    /// </summary>
    [TestCase("header", TestName = "DurableStoreCorruption_Header")]
    [TestCase("checksum", TestName = "DurableStoreCorruption_Checksum")]
    [TestCase("truncated", TestName = "DurableStoreCorruption_Truncated")]
    [TestCase("trailing", TestName = "DurableStoreCorruption_Trailing")]
    [TestCase("budget", TestName = "DurableStoreCorruption_Budget")]
    public async Task CorruptExistingFilesFailWithoutRepairingOrOverwritingTheEvidence(string fault)
    {
        _file = new UaFileDurableSubscriptionStore(_path);
        await _file.SaveAsync(Enumerable.Repeat((byte)17, 65).ToArray());
        await _file.DisposeAsync();
        var original = await File.ReadAllBytesAsync(_path);
        var damaged = original.ToArray();
        if (fault == "header") damaged[0] ^= 1;
        if (fault == "checksum") damaged[^1] ^= 1;
        if (fault == "truncated") damaged = damaged[..^1];
        if (fault == "trailing") damaged = damaged.Concat(new byte[] { 1 }).ToArray();
        await File.WriteAllBytesAsync(_path, damaged);
        _file = new UaFileDurableSubscriptionStore(_path, fault == "budget" ? 64 : 1024);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await _file.LoadAsync());
        Assert.That(await File.ReadAllBytesAsync(_path), Is.EqualTo(damaged));
    }

    /// <summary>
    /// 目标禁止替换时真实I/O失败必须保留前次文件并清除本次临时文件，解除限制后可继续提交。
    /// </summary>
    [Test]
    public async Task FailedAtomicReplacementKeepsThePreviousFileAndCleansOnlyItsTemporaryFile()
    {
        _file = new UaFileDurableSubscriptionStore(_path);
        await _file.SaveAsync(new byte[] { 3, 4 });
        File.SetAttributes(_path, FileAttributes.ReadOnly);
        try { await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await _file.SaveAsync(new byte[] { 9, 9, 9 })); }
        finally { File.SetAttributes(_path, FileAttributes.Normal); }
        Assert.That((await _file.LoadAsync()).ToArray(), Is.EqualTo(new byte[] { 3, 4 }));
        Assert.That(Directory.GetFiles(_directory, "*.pending-*"), Is.Empty);
        await _file.SaveAsync(new byte[] { 5 });
        Assert.That((await _file.LoadAsync()).ToArray(), Is.EqualTo(new byte[] { 5 }));
    }

    /// <summary>
    /// 路径被目录占用属于读取错误，不可被File.Exists的否定结果掩盖为空检查点。
    /// </summary>
    [Test]
    public async Task ExistingUnreadableTargetIsAnErrorRatherThanAnEmptyCheckpoint()
    {
        Directory.CreateDirectory(_path);
        _file = new UaFileDurableSubscriptionStore(_path);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await _file.LoadAsync());
    }

    /// <summary>
    /// 相同存储合同分别由真实内存与文件实现承担，文件句柄保持明确单实例所有权。
    /// </summary>
    private IUaDurableSubscriptionStore Store(bool file, int maximum = 1024)
        => file ? _file = new UaFileDurableSubscriptionStore(_path, maximum) : new UaMemoryDurableSubscriptionStore(maximum);
}
