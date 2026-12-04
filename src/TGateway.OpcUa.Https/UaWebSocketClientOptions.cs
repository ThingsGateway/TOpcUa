using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace TGateway.OpcUa.Https;

/// <summary>单连接 WSS 的 TLS 信任，应用 UASC 身份仍由 UaClient.Security 独立配置。</summary>
public sealed record UaWebSocketClientOptions
{
    /// <summary>可选离线根仅替换链信任，继续校验用途、有效期和实际服务器主机名。</summary>
    public X509Certificate2? TrustedRoot { get; init; }

    /// <summary>可选 TLS 客户端身份由调用方拥有，其私钥生命周期必须覆盖连接。</summary>
    public X509Certificate2? ClientCertificate { get; init; }

    /// <summary>通过基础 TLS 验证后进一步收紧，不允许覆盖失败的链或主机名结果。</summary>
    public RemoteCertificateValidationCallback? ServerCertificateValidation { get; init; }

    /// <summary>显式启用在线撤销检查，默认离线运行不访问证书安装接口。</summary>
    public bool CheckCertificateRevocation { get; init; }
}
