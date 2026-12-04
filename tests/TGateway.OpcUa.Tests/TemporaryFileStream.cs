using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>真实内存暂存流，只有底层退出后才记录关闭；失败释放可由后继Close重试。</summary>
internal sealed class TemporaryFileStream : MemoryStream
{
    /// <summary>计数及屏障由测试后端拥有。</summary>
    private readonly TemporaryFileProvider _owner;

    /// <summary>重复成功Dispose不能重复计数。</summary>
    private bool _closed;

    /// <summary>初始化真实暂存正文，不使用固定容量数组限制后继写入。</summary>
    internal TemporaryFileStream(TemporaryFileProvider owner, byte[]? content = null)
    {
        _owner = owner;
        if (content != null) Write(content);
        Position = 0;
    }

    /// <summary>故障和屏障均先于底层释放，确保容量断言对应仍存活的资源。</summary>
    public override async ValueTask DisposeAsync()
    {
        if (_closed) return;
        if (_owner.BeforeDispose != null) await _owner.BeforeDispose();
        if (Interlocked.Decrement(ref _owner.DisposeFailures) >= 0) throw new IOException("The temporary stream could not be released.");
        Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>同步和异步关闭共享同一实际退出计数。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closed)
        {
            base.Dispose(true);
            _closed = true;
            Interlocked.Increment(ref _owner.Closed);
        }
    }
}
