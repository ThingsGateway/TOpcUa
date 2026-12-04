using System.Text.Json.Serialization;

namespace TGateway.OpcUa;

/// <summary>区分固定消息端点与按标准服务路由选择具体JSON正文的HTTP映射。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<UaHttpServiceMapping>))]
public enum UaHttpServiceMapping
{
    /// <summary>Binary或UA JSON完整消息发送到同一个固定端点。</summary>
    Message,

    /// <summary>Part6 G.3的28条标准路径承载无类型信封的具体JSON请求和响应。</summary>
    WebApi
}
