using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 真实FileStream的业务屏障包装，保留位置、访问位及磁盘正文，独立记录实际释放时刻。
/// </summary>
internal sealed class FileSystemBlockingStream : Stream
{
    /// <summary>流归本包装独占，只有真实Dispose完成后才归还所有权证据。</summary>
    private readonly Stream _inner;

    /// <summary>当前用例拥有的屏障与计数目录。</summary>
    private readonly FileSystemBlockingProvider _owner;

    /// <summary>异步和同步关闭共享一次释放，避免重复计数掩盖泄漏。</summary>
    private int _disposed;

    /// <summary>只包装provider实际打开的流，不额外创建模拟数据缓冲。</summary>
    internal FileSystemBlockingStream(Stream inner, FileSystemBlockingProvider owner) { _inner = inner; _owner = owner; }

    /// <summary>保持原始读能力。</summary>
    public override bool CanRead => _inner.CanRead;
    /// <summary>保持真实流定位能力。</summary>
    public override bool CanSeek => _inner.CanSeek;
    /// <summary>保持原始写能力。</summary>
    public override bool CanWrite => _inner.CanWrite;
    /// <summary>直接读取真实文件长度。</summary>
    public override long Length => _inner.Length;
    /// <summary>游标由生产句柄的I/O门串行拥有。</summary>
    public override long Position { get => _inner.Position; set => _inner.Position = value; }
    /// <summary>同步刷新仍操作原始文件。</summary>
    public override void Flush() => _inner.Flush();
    /// <summary>保留同步Stream合同，生产读取走异步屏障入口。</summary>
    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
    /// <summary>定位不经过额外缓存。</summary>
    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
    /// <summary>文件截断仍发生于真实后端。</summary>
    public override void SetLength(long value) => _inner.SetLength(value);
    /// <summary>同步写入保留原始文件语义。</summary>
    public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

    /// <summary>已进入的读操作可以在收到取消后继续停留，验证生产代码不能提前释放许可。</summary>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_owner.Stage == "read") await _owner.PauseAsync(cancellationToken);
        return await _inner.ReadAsync(buffer, _owner.Stage == "read" ? CancellationToken.None : cancellationToken);
    }

    /// <summary>写入不复制正文，真实文件仍按生产句柄规定的顺序更新。</summary>
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _inner.WriteAsync(buffer, cancellationToken);

    /// <summary>关闭可停在真实Dispose之前，尚未释放的物理流必须继续占用写者与容量。</summary>
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_owner.Stage == "dispose") await _owner.PauseAsync(CancellationToken.None);
        await _inner.DisposeAsync();
        _owner.RecordClose();
        GC.SuppressFinalize(this);
    }

    /// <summary>同步释放也只记录一次真实退场，不借Dispose方法重复计数。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0) { _inner.Dispose(); _owner.RecordClose(); }
        base.Dispose(disposing);
    }
}
