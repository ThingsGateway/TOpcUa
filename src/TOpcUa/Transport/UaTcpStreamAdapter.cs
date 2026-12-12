using System;
using System.Buffers;

using TouchSocket.Core;

namespace TOpcUa;

/// <summary>UA 完整分块的流适配器发送边界，接收格式由具体解析器确定。</summary>
internal abstract class UaTcpStreamAdapter : CustomDataHandlingAdapter<UaTcpMessage>
{
    /// <summary>允许发送已经固定内容的完整 UA 分块。</summary>
    public override bool CanSendRequestInfo => true;

    /// <summary>将已构建分块直接写入真实发送缓冲，调用方等待写入完成后才能复用输入。</summary>
    public override void SendInput<TWriter>(ref TWriter writer, IRequestInfo requestInfo)
    {
        if (requestInfo is not UaTcpSendMessage message)
            throw new ArgumentException("The UA stream adapter requires a complete UA chunk.", nameof(requestInfo));
        message.Build(ref writer);
    }

    /// <summary>按原顺序写入全部字节段。</summary>
    public override void SendInput<TWriter>(ref TWriter writer, in ReadOnlySequence<byte> sequence)
    {
        foreach (var memory in sequence) writer.Write(memory.Span);
    }
}
