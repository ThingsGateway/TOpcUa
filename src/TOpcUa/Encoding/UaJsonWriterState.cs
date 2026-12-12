using System.Text.Json;

using TouchSocket.Core;

namespace TOpcUa;

/// <summary>独占词法器与正文租约；空闲时不保存业务上下文，代次使过期值句柄失效。</summary>
internal sealed class UaJsonWriterState
{
    /// <summary>词法器随状态一起复用，归还前断开正文引用。</summary>
    internal readonly Utf8JsonWriter Writer;

    /// <summary>只在有效租约期间保存独占正文，释放时先摘除再交回所属上下文。</summary>
    internal ByteBlock? Output;

    /// <summary>奇数表示租出，偶数表示释放；只有匹配本次代次的句柄可以访问状态。</summary>
    internal long Lease;

    /// <summary>首次创建按租约的格式和深度配置词法器，后续仅复用相同词法配置的状态。</summary>
    internal UaJsonWriterState(ByteBlock output, JsonWriterOptions options)
    {
        Output = output;
        Writer = new Utf8JsonWriter(output, options);
    }
}
