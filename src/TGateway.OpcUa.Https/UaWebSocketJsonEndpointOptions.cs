using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Https;

/// <summary>固定 WSS JSON 映射、升级认证及有界并发，真实 TLS 和 UA 业务分别归原生宿主及原服务器。</summary>
public sealed record UaWebSocketJsonEndpointOptions
{
    /// <summary>仅允许 opcua+uajson 或 opcua+openapi，每个逻辑入口只公布实际可执行的一种 profile。</summary>
    public string SubProtocol { get; init; } = UaWebSocketProfiles.UaJsonSubProtocol;

    /// <summary>原生成服务及 Session 的完整预算与身份配置；必须固定 JSON 消息映射及 None 应用模式。</summary>
    public UaHttpsServerTransportOptions Transport { get; init; } = new() { MessageEncoding = UaServiceMessageEncoding.Json };

    /// <summary>包括认证中及尚未发送首条请求的升级连接，满额立即拒绝。</summary>
    public int MaximumConnections { get; init; } = 64;

    /// <summary>OpenAPI 单连接在途请求上限，包含等待发送的响应，挂起 Publish 不阻塞其它可准入服务。</summary>
    public int MaximumPendingMessages { get; init; } = 32;

    /// <summary>单连接原始请求及等待发送响应的累计字节上限；编码中间缓冲和原生TLS管线仍受各自消息及并发预算约束。</summary>
    public int MaximumRetainedMessageBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>升级认证、首条请求和已开始消息的完整期限；正常空闲连接无此超时，单位毫秒。</summary>
    public int OperationTimeout { get; init; } = 10000;

    /// <summary>OpenAPI bearer 必须经宿主验证后返回不可变主体及准确到期时间，缺省拒绝 bearer 升级。</summary>
    public Func<string, CancellationToken, ValueTask<UaSessionlessIdentity?>>? BearerValidator { get; init; }
}
