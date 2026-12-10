using System;
using System.Buffers;

namespace TGateway.OpcUa.Tests;

/// <summary>为扩展体解码测试构造逐字节分段的正文。</summary>
internal static class SegmentedExtensionBody
{
    /// <summary>保留编码身份及底层字节，使每个多字节字段跨越分段边界。</summary>
    internal static UaExtensionObject Split(UaExtensionObject value)
    {
        var body = value.Body!;
        if (body.Length == 0) return value;
        var first = new UaMessageSegment(body.AsMemory(0, 1), 0);
        var last = first;
        for (var index = 1; index < body.Length; index++)
            last = last.Append(body.AsMemory(index, 1));
        return UaExtensionObject.FromOwnedBody(value.EncodingId, value.Encoding,
            new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length));
    }
}
