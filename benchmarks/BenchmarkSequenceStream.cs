using System;
using System.Buffers;
using System.IO;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>为官方解码器提供同一分段输入，包装对象与读取成本均属于每次解码操作。</summary>
internal sealed class BenchmarkSequenceStream : Stream
{
    /// <summary>输入在整个解码期间保持有效，流只推进自身位置。</summary>
    private readonly ReadOnlySequence<byte> _input;

    /// <summary>已消费字节数，始终位于原始输入范围内。</summary>
    private long _position;

    /// <summary>借用准备阶段固定的输入，不预先拼接数组。</summary>
    internal BenchmarkSequenceStream(ReadOnlySequence<byte> input) => _input = input;

    /// <summary>允许官方读取器同步消费正文。</summary>
    public override bool CanRead => true;

    /// <summary>提供准确位置以避免前向流的位置跟踪包装。</summary>
    public override bool CanSeek => true;

    /// <summary>输入仅供读取。</summary>
    public override bool CanWrite => false;

    /// <summary>原始输入的总字节数。</summary>
    public override long Length => _input.Length;

    /// <summary>定位不允许越过输入边界。</summary>
    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, Length);
            _position = value;
        }
    }

    /// <summary>直接填充调用方最终缓冲，保留跨段输入的实际复制成本。</summary>
    public override int Read(Span<byte> buffer)
    {
        var length = (int)Math.Min(buffer.Length, Length - _position);
        _input.Slice(_position, length).CopyTo(buffer);
        _position += length;
        return length;
    }

    /// <summary>数组读取复用同一位置及边界合同。</summary>
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <summary>相对和绝对偏移最终都经过位置边界校验。</summary>
    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        return Position;
    }

    /// <summary>只读流没有待提交数据。</summary>
    public override void Flush() { }

    /// <summary>拒绝修改输入长度。</summary>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>拒绝改写准备阶段的输入。</summary>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
