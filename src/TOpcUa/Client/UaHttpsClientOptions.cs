using System;

namespace TOpcUa;

/// <summary>HTTPS 客户端会话的固定配置，TLS、证书及原生连接池继续归宿主所有。</summary>
public sealed record UaHttpsClientOptions
{
    /// <summary>创建Session时发送的应用URI，不把None/TLS端点上的自述当作客户端应用证明。</summary>
    public string ApplicationUri { get; init; } = "urn:TOpcUa:HttpsClient";

    /// <summary>可选会话显示名称，缺省采用应用URI。</summary>
    public string? SessionName { get; init; }

    /// <summary>向服务器申请的闲置期限，单位毫秒，实际值由服务器响应修订。</summary>
    public double RequestedSessionTimeout { get; init; } = 60000;

    /// <summary>激活的语言优先级，构造时复制，之后不借用调用方数组。</summary>
    public string[] PreferredLocales { get; init; } = Array.Empty<string>();

    /// <summary>可选用户名身份；构造时复制密码，客户端释放时清零，不接管调用方缓冲。</summary>
    public UaUserNameIdentity? UserIdentity { get; init; }

    /// <summary>显式 mTLS 应用身份与固定服务器信任；宿主连接池必须在实际 TLS 握手中提供同一客户端叶。</summary>
    public UaClientSecurityOptions? Security { get; init; }

    /// <summary>真实 TLS 通道双叶，用于 None/TLS 客户端证书准入及增强策略证明；宿主必须将验证回调接入同一连接池。</summary>
    public UaHttpsTlsBinding? TlsBinding { get; init; }

    /// <summary>独立X.509用户身份，与用户名互斥；构造固定自有私钥句柄，释放不影响调用方证书。</summary>
    public UaUserCertificateIdentity? CertificateIdentity { get; init; }

    /// <summary>None/TLS端点显式固定独立证书用户策略及服务器信任；与mTLS应用Security互斥，须同时提供CertificateIdentity。</summary>
    public UaHttpsCertificateUserSecurityOptions? CertificateUserSecurity { get; init; }

    /// <summary>服务预算和HTTPS策略头；显式Security固定mTLS策略，认证令牌由本客户端拥有。</summary>
    public UaHttpsTransportOptions Transport { get; init; } = new();
}
