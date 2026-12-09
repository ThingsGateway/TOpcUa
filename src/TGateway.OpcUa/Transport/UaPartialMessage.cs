using System;
using System.Buffers;

namespace TGateway.OpcUa;

/// <summary>
/// 一个尚未完成的安全消息重组状态，仅由所属连接接收流程访问。
/// </summary>
internal sealed class UaPartialMessage : IDisposable
{
    /// <summary>
    /// 独占租赁的中间正文，空前缀不占池容量，完成或中止后清空归还。
    /// </summary>
    private byte[]? _buffer;

    /// <summary>无保护消息可保留已有独占帧，避免再次复制整个正文。</summary>
    private UaMessageSegment? _first, _last;

    /// <summary>同一请求固定其重组策略，跨块不得切换存储方式。</summary>
    internal bool RetainsSegments { get; }

    /// <summary>同步接收解码可以直接接管池化正文，完整响应不再复制为普通数组。</summary>
    internal bool BorrowsCompletion { get; }

    /// <summary>
    /// 首块固定的消息种类，后续分块不得切换。
    /// </summary>
    internal UaTcpMessageType Type { get; }

    /// <summary>
    /// 已保存的有效前缀长度，不包含池容量或尚未复制的最终块。
    /// </summary>
    internal int Length { get; private set; }

    /// <summary>
    /// 已经接收的分块数，防止零长度块无限占用连接。
    /// </summary>
    internal int Chunks { get; set; }

    /// <summary>
    /// 固定当前消息种类。
    /// </summary>
    internal UaPartialMessage(UaTcpMessageType type, bool retainsSegments = false, bool borrowsCompletion = false)
    {
        Type = type;
        RetainsSegments = retainsSegments;
        BorrowsCompletion = borrowsCompletion;
    }

    /// <summary>
    /// 仅保存中间块，容量不足时租用新空间并只复制有效前缀，旧租约清空后归还。
    /// </summary>
    internal void Append(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty) return;
        var required = checked(Length + payload.Length);
        if (_buffer == null || required > _buffer.Length)
        {
            var next = UaChunkReassembler.RentBody(required);
            _buffer.AsSpan(0, Length).CopyTo(next);
            var previous = _buffer;
            _buffer = next;
            if (previous != null) UaChunkReassembler.ReturnBody(previous);
        }
        payload.CopyTo(_buffer.AsSpan(Length));
        Length = required;
    }

    /// <summary>保留已经独占的非空正文切片，帧数量继续由重组器的分块配额限制。</summary>
    internal void AppendSegment(ReadOnlyMemory<byte> payload)
    {
        if (payload.IsEmpty) return;
        if (_first == null)
            _first = _last = new UaMessageSegment(payload, 0);
        else
            _last = _last!.Append(payload);
        Length = checked(Length + payload.Length);
    }

    /// <summary>封闭稳定段链并转移给响应；清理重组状态不会清零或复用这些独占帧。</summary>
    internal ReadOnlySequence<byte> CompleteSegments(ReadOnlyMemory<byte> payload)
    {
        var prefixLength = Length;
        AppendSegment(payload);
        Length = prefixLength;
        return _first == null ? ReadOnlySequence<byte>.Empty : new(_first, 0, _last!, _last!.Memory.Length);
    }

    /// <summary>
    /// 最终块直接进入精确大小的自有数组，结果不会引用输入或待归还的池前缀。
    /// </summary>
    internal byte[] Complete(ReadOnlySpan<byte> payload)
    {
        var length = checked(Length + payload.Length);
        if (length == 0) return Array.Empty<byte>();
        var completed = new byte[length];
        _buffer.AsSpan(0, Length).CopyTo(completed);
        payload.CopyTo(completed.AsSpan(Length));
        return completed;
    }

    /// <summary>最终块写入现有租赁空间后交接唯一归还责任，重组配额仍只统计原有前缀。</summary>
    internal ReadOnlyMemory<byte> CompleteBorrowed(ReadOnlySpan<byte> payload, out byte[]? buffer)
    {
        var prefixLength = Length;
        Append(payload);
        var length = Length;
        Length = prefixLength;
        buffer = _buffer;
        _buffer = null;
        return buffer == null ? ReadOnlyMemory<byte>.Empty : buffer.AsMemory(0, length);
    }

    /// <summary>
    /// 释放前清除全部租赁容量，重复释放不影响其它消息或已交付的独占正文。
    /// </summary>
    public void Dispose()
    {
        var buffer = _buffer;
        _buffer = null;
        _first = _last = null;
        Length = 0;
        if (buffer != null) UaChunkReassembler.ReturnBody(buffer);
    }
}
