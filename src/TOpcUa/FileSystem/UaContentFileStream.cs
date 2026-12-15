using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa;

/// <summary>
/// 内容文件的独占流，读者借用不可变快照，写者在Close成功提交后才归还所有权和缓冲。
/// </summary>
internal sealed class UaContentFileStream : Stream
{
    /// <summary>后端拥有发布的不可变正文，当前流拥有可变缓冲和自己的读/写许可。</summary>
    private readonly UaContentFileProvider _owner;

    /// <summary>读快照不公开底层数组，写缓冲不超过provider字节上限。</summary>
    private readonly MemoryStream _buffer;

    /// <summary>流能力依据请求模式，不能因MemoryStream可读就让仅写句柄读取正文。</summary>
    private readonly UaFileOpenMode _mode;

    /// <summary>并发Dispose共享一次提交，失败后再次Dispose可重试相同正文。</summary>
    private readonly object _closeGate = new();

    /// <summary>首次关闭永久停止普通I/O准入，不能在失败重试之间改变待提交的正文。</summary>
    private Task? _closing;

    /// <summary>第一次关闭时取得的独占最终正文，失败重试不反复复制同一缓冲。</summary>
    private byte[]? _pending;

    /// <summary>只有提交与物理流释放均完成才归还provider许可。</summary>
    private bool _released;

    /// <summary>调用方已在provider短锁内保留准入，构造失败不会改变provider读者/写者计数。</summary>
    internal UaContentFileStream(UaContentFileProvider owner, byte[] snapshot, UaFileOpenMode mode)
    {
        _owner = owner;
        _mode = mode;
        if ((mode & UaFileOpenMode.Write) == 0) _buffer = new MemoryStream(snapshot, writable: false);
        else
        {
            var erase = (mode & UaFileOpenMode.EraseExisting) != 0;
            _buffer = new MemoryStream(erase ? 0 : snapshot.Length);
            if (!erase) _buffer.Write(snapshot);
        }
        _buffer.Position = (mode & UaFileOpenMode.Append) != 0 ? _buffer.Length : 0;
    }

    /// <summary>关闭发起后立即停止读准入，不能等待提交结果才改变可用状态。</summary>
    public override bool CanRead => Volatile.Read(ref _closing) == null && (_mode & UaFileOpenMode.Read) != 0;

    /// <summary>关闭发起后不再允许定位，包括提交回调仍未完成时。</summary>
    public override bool CanSeek => Volatile.Read(ref _closing) == null;

    /// <summary>真实请求具有Write位且尚未发起关闭才可写。</summary>
    public override bool CanWrite => Volatile.Read(ref _closing) == null && (_mode & UaFileOpenMode.Write) != 0;

    /// <summary>长度来自本句柄的快照或待提交内容，不读取后继版本正文。</summary>
    public override long Length { get { Require(default); return _buffer.Length; } }

    /// <summary>允许定位到有界范围；UA线上SetPosition另按标准夹到EOF。</summary>
    public override long Position
    {
        get { Require(default); return _buffer.Position; }
        set { Require(default); CheckLength(value); _buffer.Position = value; }
    }

    /// <summary>刷新不提交，FileType写入由Close完整提交，避免Flush导致后继Close重复提交。</summary>
    public override void Flush() => Require(default);

    /// <summary>异步刷新保留取消语义，不创建无实际I/O的后台任务。</summary>
    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Flush();
        return Task.CompletedTask;
    }

    /// <summary>数组读取沿相同权限与快照入口，先验证调用者缓冲范围。</summary>
    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    /// <summary>直接读取独占游标，无额外中间数组或逐字节循环。</summary>
    public override int Read(Span<byte> buffer) { Require(UaFileOpenMode.Read); return _buffer.Read(buffer); }

    /// <summary>内存读取同步完成但仍检查取消，协议句柄负责跨调用串行化。</summary>
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Read(buffer.Span));
    }

    /// <summary>数组异步合同直接使用相同内存入口，不交给基类线程池包装同步读取。</summary>
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <summary>数组写入保留同一增长预算和访问位。</summary>
    public override void Write(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        Write(buffer.AsSpan(offset, count));
    }

    /// <summary>第一次变更前验证最终位置，拒绝不能部分修改内容或游标。</summary>
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Require(UaFileOpenMode.Write);
        CheckLength(_buffer.Position + buffer.Length);
        ReserveLength(_buffer.Position + buffer.Length);
        _buffer.Write(buffer);
    }

    /// <summary>有界内存写入直接完成，不为每块分配异步状态机。</summary>
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    /// <summary>数组异步写入也使用相同预算入口。</summary>
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <summary>所有定位方式先算出有界位置，失败不改变原有游标。</summary>
    public override long Seek(long offset, SeekOrigin origin)
    {
        Require(default);
        var start = origin switch
        {
            SeekOrigin.Begin => 0L,
            SeekOrigin.Current => _buffer.Position,
            SeekOrigin.End => _buffer.Length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (offset < -start || offset > _owner.MaximumBytes - start)
            throw new UaException(UaStatusCodes.BadOutOfRange, "The content file position exceeds its byte limit.");
        return _buffer.Position = start + offset;
    }

    /// <summary>截断或扩展只对写者开放，超额在分配或清零前拒绝。</summary>
    public override void SetLength(long value) { Require(UaFileOpenMode.Write); CheckLength(value); ReserveLength(value); _buffer.SetLength(value); }

    /// <summary>异步关闭共享一次提交，失败后保留流与写者，重试提交相同最终正文。</summary>
    public override ValueTask DisposeAsync()
    {
        lock (_closeGate)
        {
            if (_closing == null || _closing.IsCompleted && !_released) _closing = CloseCoreAsync();
            return new ValueTask(_closing);
        }
    }

    /// <summary>同步 Stream 调用直接归还只读流，写入流等待宿主完成正文提交。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            var closing = DisposeAsync();
            if (!closing.IsCompletedSuccessfully)
                closing.AsTask().GetAwaiter().GetResult();
        }
        base.Dispose(disposing);
    }

    /// <summary>只读流在调用内归还许可，写入流先发布关闭任务再脱离调用方上下文执行宿主回调。</summary>
    /// <remarks>关闭后禁止普通写入；容量恰好等于有效长度时移交底层数组，其余情况保留裁切后的独占正文。</remarks>
    private async Task CloseCoreAsync()
    {
        if ((_mode & UaFileOpenMode.Write) != 0)
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            _pending ??= _buffer.TryGetBuffer(out var buffer) && buffer.Offset == 0 && buffer.Count == buffer.Array!.Length
                ? buffer.Array! : _buffer.ToArray();
            await _owner.CommitAsync(_pending).ConfigureAwait(false);
        }
        _buffer.Dispose();
        _owner.Release(_mode);
        lock (_closeGate) _released = true;
        _pending = null;
        GC.SuppressFinalize(this);
    }

    /// <summary>直接provider流也执行请求模式，不能借内部MemoryStream具有的能力绕过只读或仅写。</summary>
    private void Require(UaFileOpenMode mode)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closing) != null, this);
        if ((_mode & mode) != mode) throw new NotSupportedException("The content stream does not support this access mode.");
    }

    /// <summary>内存增长受实际provider字节上限保护，不只依赖协议层请求长度限制。</summary>
    private void CheckLength(long length)
    {
        if (length < 0 || length > _owner.MaximumBytes)
            throw new UaException(UaStatusCodes.BadOutOfRange, "The content file exceeds its byte limit.");
    }

    /// <summary>限制MemoryStream倍增容量，接近上限的扩展不能因内部倍增分配超过配置预算的缓冲。</summary>
    private void ReserveLength(long length)
    {
        if (length > _buffer.Capacity)
            _buffer.Capacity = (int)Math.Min(_owner.MaximumBytes, Math.Max(length, Math.Max(256L, (long)_buffer.Capacity * 2)));
    }
}
