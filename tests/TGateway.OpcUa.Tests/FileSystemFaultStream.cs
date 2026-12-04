using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 第一次异步释放在真实关闭前失败的Stream，验证失败关闭不能提前释放写者且允许后继重试。
/// </summary>
internal sealed class FileSystemFaultStream : Stream
{
    /// <summary>本包装独占的真实流，第一次释放失败时仍保持打开。</summary>
    private readonly Stream _inner;

    /// <summary>第一次Dispose抛出后，第二次才执行真实物理释放。</summary>
    private int _attempts;

    /// <summary>包装provider实际打开的流，数据和访问能力不被故障注入更改。</summary>
    internal FileSystemFaultStream(Stream inner) => _inner = inner;

    /// <summary>保留真实读能力。</summary>
    public override bool CanRead => _inner.CanRead;
    /// <summary>保留真实定位能力。</summary>
    public override bool CanSeek => _inner.CanSeek;
    /// <summary>保留真实写能力。</summary>
    public override bool CanWrite => _inner.CanWrite;
    /// <summary>读取真实长度。</summary>
    public override long Length => _inner.Length;
    /// <summary>位置始终委托真实流。</summary>
    public override long Position { get => _inner.Position; set => _inner.Position = value; }
    /// <summary>刷新真实后端缓冲。</summary>
    public override void Flush() => _inner.Flush();
    /// <summary>同步读取保留真实正文。</summary>
    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
    /// <summary>定位保留真实文件语义。</summary>
    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
    /// <summary>截断发生于真实文件。</summary>
    public override void SetLength(long value) => _inner.SetLength(value);
    /// <summary>同步写入保留真实正文。</summary>
    public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
    /// <summary>异步读取继续走真实文件。</summary>
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
    /// <summary>异步写入继续走真实文件。</summary>
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _inner.WriteAsync(buffer, cancellationToken);

    /// <summary>首次失败发生于物理释放前，生产代码不得因此宣称句柄预算已经归还。</summary>
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Increment(ref _attempts) == 1) throw new IOException("The provider did not release the stream on its first close attempt.");
        await _inner.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>测试最终回收仍可同步关闭真实流，不能让故障包装遗留操作系统文件句柄。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }
}
