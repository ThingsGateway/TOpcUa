using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Http;

namespace TOpcUa.Https;

/// <summary>流式借用TouchSocket响应，连接许可保持至释放；未读完、取消或读取失败时丢弃连接。</summary>
internal sealed class UaTouchSocketResponseStream : Stream
{
    /// <summary>池负责连接和许可，正文包装只归还一次。</summary>
    private readonly UaHttpsConnectionPool _owner;

    /// <summary>该响应独占的连接槽，不能被后继请求提前租用。</summary>
    private readonly int _slot;

    /// <summary>实际网络连接在取消时立即关闭，解除底层不贯穿令牌的TLS或读取等待。</summary>
    private readonly UaTouchSocketHttpConnection _connection;

    /// <summary>框架响应复用内部存储，必须在归还连接前先释放并重置。</summary>
    private readonly HttpResponseResult _result;

    /// <summary>只有分块响应绕过依赖的宽松CRLF处理，仍直接借用同一TouchSocket读取管线。</summary>
    private readonly UaHttpChunkReader? _chunks;

    /// <summary>有正文的无长度响应必须读到真实连接EOF，框架的缺省零长度不能代替该边界。</summary>
    private readonly bool _closeDelimited;

    /// <summary>只在非空读取确认EOF后允许重用，零字节探测不算正文已完成。</summary>
    private bool _completed;

    /// <summary>服务器显式关闭或旧HTTP版本禁止把连接归还为空闲可重用状态。</summary>
    private readonly bool _keepAlive;

    /// <summary>重复内容、流及响应释放不能多次归还许可。</summary>
    private int _disposed;

    /// <summary>响应头到达后接管租约，调用方释放本流时才归还连接。</summary>
    internal UaTouchSocketResponseStream(UaHttpsConnectionPool owner, int slot,
        UaTouchSocketHttpConnection connection, HttpResponseResult result)
    {
        _owner = owner;
        _slot = slot;
        _connection = connection;
        _result = result;
        _chunks = result.Response.IsChunk ? connection.CreateChunkReader() : null;
        var noFraming = !connection.ResponseHasFraming;
        _closeDelimited = noFraming && result.Response.StatusCode >= 200 && result.Response.StatusCode is not (204 or 304);
        var header = result.Response.Headers.Get(HttpHeaders.Connection);
        _keepAlive = !noFraming && result.Response.ProtocolVersion == "1.1"
            && (header.IsEmpty || header.Equals("keep-alive", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>内容生命周期内允许读取，不支持写入或随机定位。</summary>
    public override bool CanRead => Volatile.Read(ref _disposed) == 0;
    /// <summary>网络正文不能随机定位。</summary>
    public override bool CanSeek => false;
    /// <summary>响应正文为只读。</summary>
    public override bool CanWrite => false;
    /// <summary>分块正文没有稳定总长度，长度由响应头另行公布。</summary>
    public override long Length => throw new NotSupportedException();
    /// <summary>网络正文不提供随机位置。</summary>
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>同步读取使用同一所有权及错误路径，正式UA传输使用异步内存入口。</summary>
    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    /// <summary>数组入口复用同一有界读取，避免额外中间数组。</summary>
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>读取取消立即断开当前租约；池停止集中关闭连接，读取前后仍检查停止状态。</summary>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (buffer.IsEmpty) return 0;
        using var cancellation = cancellationToken.Register(static value => ((UaTouchSocketHttpConnection)value!).Dispose(), _connection);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _owner.Stopping.ThrowIfCancellationRequested();
            var read = _chunks != null ? await _chunks.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)
                : _closeDelimited ? await _connection.ReadCloseDelimitedAsync(buffer, cancellationToken).ConfigureAwait(false)
                : await _result.Response.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _owner.Stopping.ThrowIfCancellationRequested();
            if (read == 0) _completed = true;
            return read;
        }
        catch (Exception error)
        {
            Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            _owner.Stopping.ThrowIfCancellationRequested();
            if (error is IOException) throw;
            throw new IOException("The TouchSocket HTTPS response body could not be read.", error);
        }
    }

    /// <summary>先重置响应再归还连接，提前释放直接关闭该连接且仍恢复池容量。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { _result.Dispose(); }
            finally { _owner.Release(_slot, _connection, _completed && _keepAlive); }
        }
        base.Dispose(disposing);
    }

    /// <summary>只读网络流没有待刷新的输出。</summary>
    public override void Flush() { }
    /// <summary>响应正文禁止随机定位。</summary>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    /// <summary>响应正文禁止修改长度。</summary>
    public override void SetLength(long value) => throw new NotSupportedException();
    /// <summary>响应正文禁止写入。</summary>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
