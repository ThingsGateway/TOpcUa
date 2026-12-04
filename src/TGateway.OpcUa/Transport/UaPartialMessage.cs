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
    internal UaPartialMessage(UaTcpMessageType type)
    {
        Type = type;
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
            var next = ArrayPool<byte>.Shared.Rent(required);
            _buffer.AsSpan(0, Length).CopyTo(next);
            var previous = _buffer;
            _buffer = next;
            if (previous != null) ArrayPool<byte>.Shared.Return(previous, clearArray: true);
        }
        payload.CopyTo(_buffer.AsSpan(Length));
        Length = required;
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

    /// <summary>
    /// 释放前清除全部租赁容量，重复释放不影响其它消息或已交付的独占正文。
    /// </summary>
    public void Dispose()
    {
        var buffer = _buffer;
        _buffer = null;
        Length = 0;
        if (buffer != null) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
    }
}
