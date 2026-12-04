using System;

namespace TGateway.OpcUa;

/// <summary>
/// 向显式选择的发现服务器注册本实例；空配置不产生外部网络请求。
/// </summary>
public sealed class UaDiscoveryRegistrationOptions
{
    /// <summary>
    /// 发现服务器的 opc.tcp 地址，注册仅建立安全通道而不创建会话。
    /// </summary>
    public required string EndpointUrl { get; init; }

    /// <summary>
    /// 可选的发现服务器信任和应用私钥；启动时取得独占身份，失败不降级为 None。
    /// </summary>
    public UaClientSecurityOptions? Security { get; init; }

    /// <summary>
    /// 成功注册后的续租间隔，单位毫秒，默认十分钟。
    /// </summary>
    public int RegistrationInterval { get; init; } = 600000;

    /// <summary>
    /// 连续失败的首次重试延迟，单位毫秒，随后按二倍退避。
    /// </summary>
    public int InitialRetryDelay { get; init; } = 1000;

    /// <summary>
    /// 失败退避的上限，单位毫秒，必须不小于首次延迟。
    /// </summary>
    public int MaximumRetryDelay { get; init; } = 60000;

    /// <summary>
    /// 一次完整连接和注册的总预算，单位毫秒；停机注销另用同样大小的独立预算。
    /// </summary>
    public int OperationTimeout { get; init; } = 10000;

    /// <summary>
    /// 可选的本地化服务器名称；空值采用服务器默认名称，显式数组在启动时复制。
    /// </summary>
    public UaLocalizedText[]? ServerNames { get; init; }

    /// <summary>
    /// 可选的 mDNS 实例名，UTF-8 长度不超过一个 DNS 标签；空值不请求 mDNS 配置。
    /// </summary>
    public string? MdnsServerName { get; init; }

    /// <summary>
    /// 随 mDNS 名称提交的能力标记，数组在启动时复制，不自动推断宿主功能。
    /// </summary>
    public string[] ServerCapabilities { get; init; } = Array.Empty<string>();
}
