using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>应用发现元数据独立于服务器构建信息，供宿主保留自己的应用身份。</summary>
public sealed class UaServerDiscoveryOptions
{
    /// <summary>发现响应中的应用显示名称及其语言。</summary>
    public required UaLocalizedText ApplicationName { get; init; }
    /// <summary>应用产品标识允许缺省，不影响BuildInfo的产品信息。</summary>
    public string? ProductUri { get; init; }
    /// <summary>端点内应用描述只公布当前请求的实际监听；默认及FindServers公布全部监听。</summary>
    public bool UseRequestEndpoint { get; init; }
}
