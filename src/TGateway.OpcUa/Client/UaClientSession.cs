namespace TGateway.OpcUa;

/// <summary>一次客户端会话拥有认证身份和有界文本表，退役后既有响应仍可独立解码。</summary>
internal sealed record UaClientSession(UaNodeId AuthenticationToken)
{
    /// <summary>保存创建响应的实际闲置期限，恢复时沿用原会话的修订值。</summary>
    internal double Timeout { get; init; }

    /// <summary>并行响应共用一个有界表，缓存只保存不可变文本，不持有输入帧或客户端。</summary>
    internal UaDecodedTextCache Texts { get; } = new(concurrent: true);

    /// <summary>同一会话的历史页和事件通知可复用私有正文，退役与文本作用域同步。</summary>
    internal UaResponseBodyCache Bodies { get; } = new();
}
