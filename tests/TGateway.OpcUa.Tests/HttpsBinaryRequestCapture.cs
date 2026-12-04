using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>通过HttpContent正常输出边界观察独占正文的生命周期，不使用反射读取ByteArrayContent。</summary>
internal sealed class HttpsBinaryRequestCapture : Stream
{
    /// <summary>只读保留本次HttpContent借出的正文，用于发送完成后的清理断言。</summary>
    internal ReadOnlyMemory<byte> Body { get; private set; }

    /// <summary>单个ByteArrayContent按一次输出交付，重复写入属于夹具合同错误。</summary>
    private bool _written;

    /// <summary>捕获器只消费输出，不向产品提供输入。</summary>
    public override bool CanRead => false;

    /// <summary>输出捕获不提供任意定位能力。</summary>
    public override bool CanSeek => false;

    /// <summary>只接受HttpContent的异步正文写入。</summary>
    public override bool CanWrite => true;

    /// <summary>流消费者不能用长度属性绕过实际写入。</summary>
    public override long Length => throw new NotSupportedException();

    /// <summary>捕获不暴露位置设置旁路。</summary>
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>保留传输持有的真实字节视图；最终断言仅观察，不在发送期间改写。</summary>
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_written) throw new InvalidOperationException("The request body was written more than once.");
        _written = true;
        Body = buffer;
        return ValueTask.CompletedTask;
    }

    /// <summary>数组重载统一进入同一个真实写入观察边界。</summary>
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>捕获器没有需要提交的外部资源。</summary>
    public override void Flush() { }

    /// <summary>读取不属于输出捕获合同。</summary>
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <summary>输出顺序由HttpContent控制。</summary>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <summary>正文大小不能由观察者修改。</summary>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>异步内容必须经过可保留Memory的输出入口。</summary>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
