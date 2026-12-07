using System.Buffers;

namespace TGateway.OpcUa;

/// <summary>多块响应交给Foundation等待池的内部载体，仅完整分段正文占用此存储。</summary>
internal sealed class UaSegmentedResponse : DeviceMessage
{
    /// <summary>已经稳定独占的正文段，等待完成后由请求读取器顺序消费。</summary>
    internal ReadOnlySequence<byte> Body { get; }

    /// <summary>绑定请求等待签名并转移稳定段链，原始帧仍保持自己的公开内容。</summary>
    internal UaSegmentedResponse(int sign, ReadOnlySequence<byte> body)
    {
        Sign = sign;
        Body = body;
    }
}
