using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>不可寻址的真实响应流，控制分块、读取屏障及写入后失败，检查配额和借用缓冲清理。</summary>
internal sealed class HttpsBinaryStream(byte[] bytes, int blockSize = int.MaxValue,
    Func<CancellationToken, Task>? beforeRead = null, bool failAfterWrite = false) : Stream
{
    /// <summary>仅在一次读取成功时推进游标，不用产品内部状态构造断言。</summary>
    private int _position;

    /// <summary>每次读取的目标视图在完成后必须清零，包括异常前已经写入的区域。</summary>
    internal List<Memory<byte>> Targets { get; } = new();

    /// <summary>用于区分长度预检拒绝和读取后拒绝，不以异常文案推断执行阶段。</summary>
    internal int Reads { get; private set; }

    /// <summary>所有退出路径均应关闭本响应流。</summary>
    internal bool Disposed { get; private set; }

    /// <summary>已释放响应不得继续读取。</summary>
    public override bool CanRead => !Disposed;

    /// <summary>不可寻址使StreamContent保持未知长度，避免自动计算掩盖累计配额分支。</summary>
    public override bool CanSeek => false;

    /// <summary>响应流只承载远端输入。</summary>
    public override bool CanWrite => false;

    /// <summary>未知长度协议不允许通过流属性猜测正文规模。</summary>
    public override long Length => throw new NotSupportedException();

    /// <summary>只读流不暴露可改变读取位置的旁路。</summary>
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>异步读取先进入本例屏障，再按目标剩余空间和对端块长写入。</summary>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        Reads++;
        Targets.Add(buffer);
        if (beforeRead != null) await beforeRead(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var count = Math.Min(Math.Min(buffer.Length, blockSize), bytes.Length - _position);
        bytes.AsMemory(_position, count).CopyTo(buffer);
        if (failAfterWrite) throw new IOException("The test response failed after writing its target.");
        _position += count;
        return count;
    }

    /// <summary>本测试对端只允许异步读取，防止同步缓冲隐藏取消边界。</summary>
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <summary>只读网络输入没有待刷出的输出。</summary>
    public override void Flush() => throw new NotSupportedException();

    /// <summary>网络响应不提供回退或跳跃读取。</summary>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <summary>响应长度归远端，消费者不能修改。</summary>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>测试流不能接受输出正文。</summary>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <summary>记录响应所有权退出，即使预检时还未调用ReadAsStreamAsync。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) Disposed = true;
        base.Dispose(disposing);
    }
}
