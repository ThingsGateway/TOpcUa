using System;
using System.Security.Cryptography.X509Certificates;

namespace TGateway.OpcUa;

/// <summary>显式启用独立TLS证书组，服务器叶不要求应用URI，客户端信任不与应用或用户认证共用。</summary>
public sealed record UaHttpsCertificateOptions
{
    /// <summary>借用宿主初始TLS叶和私钥，启用时复制自有句柄；宿主仍负责释放原证书。</summary>
    public required X509Certificate2 Certificate { get; init; }
    /// <summary>可选叶到根拼接DER，第一项必须对应私钥；空值只包含初始叶。</summary>
    public ReadOnlyMemory<byte> CertificateChain { get; init; }
    /// <summary>只验证实际TLS客户端证书的独立初始信任，在线更新不会修改此借用实例。</summary>
    public required UaCertificateValidator CertificateValidator { get; init; }
    /// <summary>显式要求握手请求客户端证书；未出示时仍可发现，业务准入由原UA传输合同检查。</summary>
    public bool RequestClientCertificate { get; init; }
}
