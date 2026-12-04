using System;

namespace TGateway.OpcUa;

/// <summary>None/TLS端点的独立证书用户策略和固定服务器信任，不持有客户端应用私钥或要求TLS客户端证书。</summary>
public sealed record UaHttpsCertificateUserSecurityOptions
{
    /// <summary>证书用户签名使用的源生成密码计划，独立于None端点及服务器应用证书算法。</summary>
    public string SecurityPolicyUri { get; init; } = UaSecurityPolicies.Basic256Sha256;

    /// <summary>验证服务器应用证书的实际算法策略，服务器RSA证书可以搭配ECC用户签名。</summary>
    public string ServerSecurityPolicyUri { get; init; } = UaSecurityPolicies.Basic256Sha256;

    /// <summary>预先固定的服务器完整公共链，构造复制，发现和创建响应不能替换信任目标。</summary>
    public required ReadOnlyMemory<byte> ServerCertificate { get; init; }

    /// <summary>服务器实际应用URI，必须同时匹配广告和固定应用证书的SAN。</summary>
    public required string ServerApplicationUri { get; init; }

    /// <summary>显式离线服务器应用信任，与宿主TLS信任及服务器的用户账户信任分别管理。</summary>
    public required UaCertificateValidator CertificateValidator { get; init; }
}
