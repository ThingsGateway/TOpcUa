namespace TGateway.OpcUa.Https;

/// <summary>WSS UACP 入口的连接及不完整消息预算，UA 请求和 Session 配额仍由核心配置。</summary>
public sealed record UaWebSocketEndpointOptions
{
    /// <summary>包括已升级但尚未完成 HEL/OPN 的连接，不允许无界积压。</summary>
    public int MaximumConnections { get; init; } = 64;

    /// <summary>升级后握手和每条已开始消息的完整期限，单位毫秒；正常空闲不计入此期限。</summary>
    public int OperationTimeout { get; init; } = 10000;
}
