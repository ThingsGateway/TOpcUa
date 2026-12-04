using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 真实provider的一次性故障包装，分别验证打开资源、创建回滚和已有部分磁盘副作用后的模型恢复。
/// </summary>
internal sealed class FileSystemFaultProvider : IUaFileSystemProvider
{
    /// <summary>原始物理后端执行全部真实副作用，不用伪造结果替代磁盘验证。</summary>
    private readonly IUaFileSystemProvider _inner;

    /// <summary>明确的业务故障阶段，不与日志文案或生产私有状态关联。</summary>
    private readonly string _fault;

    /// <summary>一次性故障只消费一次，后继合法操作必须继续成功。</summary>
    private int _armed = 1;

    /// <summary>只在本次成功复制后使目标元数据读取失败，初始扫描不受影响。</summary>
    private string? _metadataPath;

    /// <summary>已交付给生产句柄的错误能力流，用公开Stream合同核对其是否被释放。</summary>
    internal Stream? ReturnedStream { get; private set; }

    /// <summary>每例包装独占的真实后端与故障选择。</summary>
    internal FileSystemFaultProvider(IUaFileSystemProvider inner, string fault) { _inner = inner; _fault = fault; }

    /// <summary>写能力仍由物理后端决定。</summary>
    public bool Writable => _inner.Writable;
    /// <summary>路径别名规则不能因故障包装改变。</summary>
    public string GetIdentity(string path) => _inner.GetIdentity(path);

    /// <summary>创建或复制后的单次元数据失败，用来检出孤儿文件及模型半提交。</summary>
    public ValueTask<UaFileSystemEntry> GetEntryAsync(string path, CancellationToken cancellationToken = default)
    {
        if ((_fault == "create-metadata" && path == "failed.bin" || _fault == "copy-metadata" && path == _metadataPath)
            && Interlocked.Exchange(ref _armed, 0) != 0) throw new IOException("The provider rejected the post-mutation metadata read.");
        return _inner.GetEntryAsync(path, cancellationToken);
    }

    /// <summary>初始和恢复扫描都使用真实目录列举。</summary>
    public IAsyncEnumerable<UaFileSystemEntry> EnumerateAsync(string directory, CancellationToken cancellationToken = default) => _inner.EnumerateAsync(directory, cancellationToken);

    /// <summary>首个写打开故意返回只读流，生产代码须拒绝并释放它，不能消耗永久句柄预算。</summary>
    public async ValueTask<Stream> OpenAsync(string path, UaFileOpenMode mode, CancellationToken cancellationToken = default)
    {
        if (_fault == "open-access" && Interlocked.Exchange(ref _armed, 0) != 0)
        {
            ReturnedStream = new MemoryStream(new byte[] { 1 }, false);
            return ReturnedStream;
        }
        var stream = await _inner.OpenAsync(path, mode, cancellationToken);
        if (_fault == "close" && Interlocked.Exchange(ref _armed, 0) != 0)
        {
            ReturnedStream = new FileSystemFaultStream(stream);
            return ReturnedStream;
        }
        return stream;
    }

    /// <summary>目录创建仍保留实际不存在检查和路径边界。</summary>
    public ValueTask CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => _inner.CreateDirectoryAsync(path, cancellationToken);
    /// <summary>文件创建是真实CreateNew，后继元数据故障必须回滚这个实际文件。</summary>
    public ValueTask CreateFileAsync(string path, CancellationToken cancellationToken = default) => _inner.CreateFileAsync(path, cancellationToken);

    /// <summary>删除首个真实子文件后失败，模型不能继续宣称这个文件存在。</summary>
    public async ValueTask DeleteAsync(string path, bool recursive, CancellationToken cancellationToken = default)
    {
        if (_fault == "delete-partial" && path == "tree" && Interlocked.Exchange(ref _armed, 0) != 0)
        {
            await _inner.DeleteAsync("tree/first.bin", false, cancellationToken);
            throw new IOException("The provider failed after deleting the first child.");
        }
        await _inner.DeleteAsync(path, recursive, cancellationToken);
    }

    /// <summary>可在真实移动后失败，或在成功复制后的模型读回阶段失败，分别检出状态漂移和回滚缺失。</summary>
    public async ValueTask MoveOrCopyAsync(string source, string target, bool copy, CancellationToken cancellationToken = default)
    {
        await _inner.MoveOrCopyAsync(source, target, copy, cancellationToken);
        if (_fault == "move-partial" && Interlocked.Exchange(ref _armed, 0) != 0)
            throw new IOException("The provider failed after moving the source.");
        if (_fault == "copy-metadata") _metadataPath = target;
    }
}
