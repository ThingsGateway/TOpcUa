using System;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Http;

namespace TGateway.OpcUa.Https;

/// <summary>将TouchSocket的流式正文直接借给UA有界读取器，不调用整包缓存或接管底层连接。</summary>
internal sealed class UaHttpRequestStream(HttpRequest request, PipeReader reader) : Stream
{
    /// <summary>分块正文由严格增量读取器直接借用网络管线，框架未消费状态因此要求本次响应关闭连接。</summary>
    private readonly UaHttpChunkReader? _chunks = request.IsChunk ? new(reader) : null;

    /// <summary>仅实际读到正文结束才允许框架重用HTTP连接，超限或异常提前返回必须关闭。</summary>
    internal bool Completed { get; private set; }

    /// <summary>请求正文仅提供异步顺序读取，不能随机定位或写入。</summary>
    public override bool CanRead => true;

    /// <summary>HTTP正文没有可重放的定位游标。</summary>
    public override bool CanSeek => false;

    /// <summary>响应独立写入，不允许修改接收正文。</summary>
    public override bool CanWrite => false;

    /// <summary>分块正文的总长度不能提前推断。</summary>
    public override long Length => throw new NotSupportedException("The HTTP request stream has no seekable length.");

    /// <summary>HTTP流不暴露可以设置的游标。</summary>
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>请求完成状态只在非空读取收到EOF后提交，空目标缓冲不能伪造正文结束。</summary>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = _chunks == null ? await request.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)
            : await _chunks.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (read == 0 && !buffer.IsEmpty)
        {
            if (request.ContentStatus == ContentCompletionStatus.Incomplete)
                throw new IOException("The HTTPS request body ended before its framing completed.");
            Completed = true;
        }
        return read;
    }

    /// <summary>避免同步阻塞TouchSocket的连接接收任务。</summary>
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use asynchronous HTTP request reading.");

    /// <summary>只读正文没有需要刷新的输出。</summary>
    public override void Flush() { }

    /// <summary>HTTP正文不支持随机定位。</summary>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <summary>借用流不能修改网络正文长度。</summary>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>正文入口不承载响应写入。</summary>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
