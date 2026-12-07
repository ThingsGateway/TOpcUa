using System;
using System.IO;

using TouchSocket.Core;

namespace TGateway.OpcUa;

/// <summary>
/// 顺序写入受限的模型正文；临时容量在释放时归还，每次导出的数组由调用方独占。
/// </summary>
internal sealed class UaModelExportStream : Stream
{
    /// <summary>实际写出的字节预算，包含 XML 转义和声明带来的增长。</summary>
    private readonly int _maximumLength;

    /// <summary>当前导出独占的租赁缓冲，释放后清空引用以阻止继续写入。</summary>
    private ByteBlock? _buffer;

    /// <summary>所有消费者都只顺序追加正文，不保留跨导出操作的可写视图。</summary>
    internal UaModelExportStream(int maximumLength)
    {
        _maximumLength = maximumLength;
        _buffer = UaMessageEncoding.RentEncodingBuffer();
    }

    /// <summary>正文只通过独占快照读取，流本身没有读取游标。</summary>
    public override bool CanRead => false;

    /// <summary>顺序输出不允许回退覆盖已经计入配额的字节。</summary>
    public override bool CanSeek => false;

    /// <summary>资源仍归当前导出所有时允许同步追加。</summary>
    public override bool CanWrite => _buffer != null;

    /// <summary>已经写出的实际正文长度，不返回租赁容量。</summary>
    public override long Length => Buffer.Length;

    /// <summary>写入位置始终在正文尾部，不支持外部调整。</summary>
    public override long Position
    {
        get => Length;
        set => throw new NotSupportedException("Model output is append-only.");
    }

    /// <summary>释放后的调用不得重新取得已经归还的缓冲。</summary>
    private ByteBlock Buffer => _buffer ?? throw new ObjectDisposedException(nameof(UaModelExportStream));

    /// <summary>内存写入立即可见，刷新只核对资源仍由当前导出持有。</summary>
    public override void Flush() => _ = Buffer;

    /// <summary>XML 词法器的数组分块与 Span 写入共用一处字节预算和追加实现。</summary>
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    /// <summary>先检查实际追加长度，再扩展临时容量，超限写入不修改已完成的正文。</summary>
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        var output = Buffer;
        CheckLength(buffer.Length, output.Length);
        buffer.CopyTo(output.GetSpan(buffer.Length));
        output.Advance(buffer.Length);
    }

    /// <summary>单字节追加沿用相同上限，不通过基类临时数组中转。</summary>
    public override void WriteByte(byte value)
    {
        var output = Buffer;
        CheckLength(1, output.Length);
        output.GetSpan(1)[0] = value;
        output.Advance(1);
    }

    /// <summary>调用方可继续持有或修改快照，后续追加与池复用不能覆盖其内容。</summary>
    internal byte[] ToArray() => Buffer.Span.ToArray();

    /// <summary>消费者从独占快照读取，不能借用流的临时容量。</summary>
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Model output cannot be read as a stream.");

    /// <summary>顺序输出不具备随机访问语义。</summary>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException("Model output is append-only.");

    /// <summary>正文长度仅由成功写入推进，不能跳过配额校验直接扩张。</summary>
    public override void SetLength(long value) => throw new NotSupportedException("Model output length is controlled by writes.");

    /// <summary>以剩余预算作差避免长度加法溢出，失败不提交当前写入。</summary>
    private void CheckLength(int count, int length)
    {
        if (count > _maximumLength - length)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The UA XML output exceeds its byte limit.");
    }

    /// <summary>所有成功与失败出口都归还独占租约，重复释放不会再次归还同一缓冲。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            var buffer = _buffer;
            _buffer = null;
            UaMessageEncoding.ReturnEncodingBuffer(buffer);
        }
        base.Dispose(disposing);
    }
}
