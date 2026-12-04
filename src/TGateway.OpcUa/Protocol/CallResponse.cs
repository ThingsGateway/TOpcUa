namespace TGateway.OpcUa.Protocol;

/// <summary>线上正文仍由协议源生成，响应后的本地副作用不会编码或传给客户端。</summary>
public partial class CallResponse
{
    /// <summary>只在明确的延后方法请求中存在，由拥有该响应的连接在发送或失败后完成。</summary>
    internal UaDeferredResponse? DeferredResponse { get; init; }
}
