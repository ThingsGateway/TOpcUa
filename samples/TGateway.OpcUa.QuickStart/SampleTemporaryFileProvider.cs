using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.QuickStart;

/// <summary>独立示例临时后端；暂存使用真实磁盘且关闭删除，业务内容只有显式Commit才发布。</summary>
internal sealed class SampleTemporaryFileProvider : IUaTemporaryFileProvider
{
    /// <summary>父目录归本例拥有，不接受协议输入作为系统路径。</summary>
    private readonly string _directory;

    /// <summary>发布后的正文只读，读生成取得稳定引用，后继提交替换而不原地修改。</summary>
    private byte[] _content = Array.Empty<byte>();

    /// <summary>实际业务提交次数，放弃和Session关闭不增加此计数。</summary>
    private int _commits;

    /// <summary>示例核对显式提交与普通Close的不同副作用。</summary>
    internal int CommitCount => Volatile.Read(ref _commits);

    /// <summary>仅绑定已由示例建立的独占目录，provider不删除宿主父目录。</summary>
    internal SampleTemporaryFileProvider(string directory) => _directory = directory;

    /// <summary>生成独立磁盘读快照；生成失败在所有权交付前关闭并删除本次暂存。</summary>
    public async ValueTask<Stream> GenerateForReadAsync(UaVariant options, CancellationToken cancellationToken)
    {
        var stream = CreateStaging();
        try
        {
            await stream.WriteAsync(Volatile.Read(ref _content), cancellationToken);
            stream.Position = 0;
            return stream;
        }
        catch { await stream.DisposeAsync(); throw; }
    }

    /// <summary>写入空暂存不会改变业务内容，释放它即可放弃未提交数据。</summary>
    public ValueTask<Stream> GenerateForWriteAsync(UaVariant options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<Stream>(CreateStaging());
    }

    /// <summary>传输已将游标归零；复制完成后一次发布正文，示例总大小另受传输预算限制。</summary>
    public async ValueTask CommitAsync(Stream content, UaVariant options, CancellationToken cancellationToken)
    {
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, cancellationToken);
        Volatile.Write(ref _content, copy.ToArray());
        Interlocked.Increment(ref _commits);
    }

    /// <summary>唯一磁盘暂存通过CreateNew防覆盖，实际流关闭后由操作系统删除。</summary>
    private FileStream CreateStaging() => new(Path.Combine(_directory, "transfer-" + Guid.NewGuid().ToString("N") + ".tmp"),
        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
}
