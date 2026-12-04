using System;

namespace TGateway.OpcUa;

/// <summary>Part 6 WebSocket 映射的准确子协议与发现标识，业务编码仍由源生成模型承担。</summary>
public static class UaWebSocketProfiles
{
    /// <summary>每条二进制消息承载一条 UACP 分块，保留完整 UASC 与 Session。</summary>
    public const string UacpSubProtocol = "opcua+uacp";

    /// <summary>UA JSON 的单条文本消息映射，使用 TLS 且不创建 UASC。</summary>
    public const string UaJsonSubProtocol = "opcua+uajson";

    /// <summary>OpenAPI 文本信封的升级子协议。</summary>
    public const string OpenApiSubProtocol = "opcua+openapi";

    /// <summary>只在 TLS 升级时使用的 OpenAPI 访问令牌前缀。</summary>
    public const string OpenApiBearerPrefix = "opcua+openapi+";

    /// <summary>发现与会话绑定使用的 UASC/Binary WebSocket profile。</summary>
    public const string UacpTransport = "http://opcfoundation.org/UA-Profile/Transport/wss-uasc-uabinary";

    /// <summary>发现与会话绑定使用的 UA JSON WebSocket profile。</summary>
    public const string UaJsonTransport = "http://opcfoundation.org/UA-Profile/Transport/wss-uajson";

    /// <summary>发现与会话绑定使用的 OpenAPI WebSocket profile。</summary>
    public const string OpenApiTransport = "http://opcfoundation.org/UA-Profile/Transport/wss-uajson-openapi";

    /// <summary>验证安全 WebSocket 地址；别名缺省端口固定为 TLS 的 443，不接受 URL 凭据或片段。</summary>
    internal static Uri ParseEndpoint(string endpointUrl)
    {
        var endpoint = new Uri(endpointUrl, UriKind.Absolute);
        if (endpoint.Scheme is not ("wss" or "opc.wss") || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0)
            throw new ArgumentException("A credential-free wss or opc.wss endpoint without a fragment is required.", nameof(endpointUrl));
        if (endpoint.Port == -1) endpoint = new UriBuilder(endpoint) { Port = 443 }.Uri;
        if (endpoint.Port < 1) throw new ArgumentException("The WebSocket endpoint port must be positive.", nameof(endpointUrl));
        return endpoint;
    }
}
