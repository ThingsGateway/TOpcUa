using System;

using TouchSocket.Core;

namespace TOpcUa;

/// <summary>
/// 将完整 UA 分块交给真实发送队列，调用方在发送完成前保持字节稳定。
/// </summary>
internal sealed class UaTcpSendMessage : IRequestInfo
{
    /// <summary>
    /// 仅借用本次发送已经固定的字节，不承担外部池归还责任。
    /// </summary>
    private ReadOnlyMemory<byte> _frame;

    /// <summary>
    /// 发送池创建空闲载体，负载在借出后单独绑定。
    /// </summary>
    public UaTcpSendMessage()
    {
    }

    /// <summary>仅在本次独占租期内绑定稳定帧，归还时由Reset清除正文引用。</summary>
    internal void SetFrame(ReadOnlyMemory<byte> frame) => _frame = frame;

    /// <summary>
    /// 最终缓冲需要预留的分块字节数。
    /// </summary>
    public int MaxLength => _frame.Length;

    /// <summary>
    /// 清除负载引用，避免对象长期持有大消息。
    /// </summary>
    public void Reset()
    {
        _frame = ReadOnlyMemory<byte>.Empty;
    }

    /// <summary>
    /// 向最终发送缓冲写入完整分块。
    /// </summary>
    public void Build<TWriter>(ref TWriter writer) where TWriter : IBytesWriter
    {
        writer.Write(_frame.Span);
    }
}
