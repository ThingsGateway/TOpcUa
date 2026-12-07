using System;
using System.Buffers;

namespace TGateway.OpcUa;

/// <summary>正文拥有者构建的稳定字节段，完成后由响应序列保持引用，不返回共享池。</summary>
internal sealed class UaMessageSegment : ReadOnlySequenceSegment<byte>
{
    /// <summary>记录当前正文及其在完整消息中的起点，下一段只在所属序列构建期间追加。</summary>
    internal UaMessageSegment(ReadOnlyMemory<byte> memory, long runningIndex)
    {
        Memory = memory;
        RunningIndex = runningIndex;
    }

    /// <summary>仅序列所有者可追加后继段，已完成响应的链不会再修改。</summary>
    internal UaMessageSegment Append(ReadOnlyMemory<byte> memory)
    {
        var next = new UaMessageSegment(memory, RunningIndex + Memory.Length);
        Next = next;
        return next;
    }
}
