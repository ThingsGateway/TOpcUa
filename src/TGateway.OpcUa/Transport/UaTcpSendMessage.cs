using System;

using TouchSocket.Core;

namespace TGateway.OpcUa;

/// <summary>
/// 将完整 UA 分块交给 Foundation 发送队列，调用方在发送完成前保持字节稳定。
/// </summary>
internal sealed class UaTcpSendMessage : SendMessage
{
    /// <summary>
    /// 仅借用本次发送已经固定的字节，不承担外部池归还责任。
    /// </summary>
    private ReadOnlyMemory<byte> _frame;

    /// <summary>
    /// Foundation发送池通过无参构造创建空闲载体，负载在借出后单独绑定。
    /// </summary>
    public UaTcpSendMessage()
    {
    }

    /// <summary>仅在本次独占租期内绑定稳定帧，归还时由Reset清除正文引用。</summary>
    internal void SetFrame(ReadOnlyMemory<byte> frame) => _frame = frame;

    /// <summary>
    /// Foundation 为构包预留的字节数。
    /// </summary>
    public override int MaxLength => _frame.Length;

    /// <summary>
    /// 清除负载引用，避免对象长期持有大消息。
    /// </summary>
    public override void Reset()
    {
        _frame = ReadOnlyMemory<byte>.Empty;
    }

    /// <summary>
    /// 向 Foundation 提供的最终缓冲写入，不增加协议外层封装。
    /// </summary>
    public override void Build<TWriter>(ref TWriter writer)
    {
        writer.Write(_frame.Span);
    }
}
