namespace TOpcUa;

/// <summary>应用发现元数据独立于服务器构建信息，供宿主保留自己的应用身份。</summary>
public sealed class UaServerDiscoveryOptions
{
    /// <summary>发现响应中的应用显示名称及其语言。</summary>
    public required UaLocalizedText ApplicationName { get; init; }
    /// <summary>应用产品标识允许缺省，不影响BuildInfo的产品信息。</summary>
    public string? ProductUri { get; init; }
    /// <summary>发现和创建会话时优先返回本次连接匹配的端点，其应用描述只列该地址。FindServers 仍列出全部监听。</summary>
    public bool UseRequestEndpoint { get; init; }
}
