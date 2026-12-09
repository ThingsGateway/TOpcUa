using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 显式选择客户端愿意使用的策略、模式及身份；不改变现有 UaClient 的默认连接行为。
/// </summary>
public sealed class UaEndpointSelectionOptions
{
    /// <summary>
    /// 按先后顺序选择通道策略，默认提供三种现代 RSA；None 必须由调用方显式加入。
    /// </summary>
    public string[] SecurityPolicies { get; init; } = new[]
    {
        UaSecurityPolicies.Aes256_Sha256_RsaPss, UaSecurityPolicies.Aes128_Sha256_RsaOaep, UaSecurityPolicies.Basic256Sha256
    };

    /// <summary>
    /// 同一策略内的模式优先级，默认只接受 SignAndEncrypt，不因没有匹配项自动降低保护。
    /// </summary>
    public MessageSecurityMode[] SecurityModes { get; init; } = new[] { MessageSecurityMode.SignAndEncrypt };

    /// <summary>
    /// 实际准备创建的用户身份类型，只支持当前客户端的匿名、用户名和证书身份。
    /// </summary>
    public UserTokenType UserTokenType { get; init; } = UserTokenType.Anonymous;

    /// <summary>
    /// 显式允许选择 None 通道上的 None 用户名策略，默认关闭；建立会话的客户端须使用同样选择。
    /// </summary>
    public bool AllowUnsecuredUserName { get; init; }

    /// <summary>允许选择None通道的RSA加密用户名；建立会话仍必须提供接收证书的显式信任约束。</summary>
    public bool AllowEncryptedUserName { get; init; }

    /// <summary>
    /// 可选服务器应用 URI 约束，匹配只用于选择，不能替代证书信任验证。
    /// </summary>
    public string? ServerApplicationUri { get; init; }

    /// <summary>
    /// 显式用发现地址主机替换广告主机，保留广告端口和路径；默认保留完整广告地址。
    /// </summary>
    public bool UseDiscoveryHost { get; init; }

    /// <summary>
    /// GetEndpoints 请求的本地化偏好，开始发现时复制，不能被后继调用方修改。
    /// </summary>
    public string[] LocaleIds { get; init; } = Array.Empty<string>();

    /// <summary>
    /// 每个发现地址的完整握手及服务总预算，单位毫秒。
    /// </summary>
    public int OperationTimeout { get; init; } = 10000;

    /// <summary>
    /// 可选的发现通道安全配置；不自动信任广告证书，调用方须保持私钥可用直到发现完成。
    /// </summary>
    public UaClientSecurityOptions? DiscoverySecurity { get; init; }

    /// <summary>
    /// 发现客户端的应用 URI，安全配置时必须与本地证书身份一致。
    /// </summary>
    public string ApplicationUri { get; init; } = "urn:TGateway.OpcUa:Client";

    /// <summary>
    /// 发现握手证书期限及 Token 时间来源，默认使用系统单调时钟。
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}
