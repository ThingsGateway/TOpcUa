using System;
using System.Security.Cryptography.X509Certificates;

namespace TGateway.OpcUa;

/// <summary>None通道的用户名使用独立RSA证书加密，服务器只接受绑定当前会话挑战的密文。</summary>
public sealed class UaServerUserNameTokenSecurityOptions
{
    /// <summary>带私钥的接收证书，启动时复制并验证应用URI与监听主机。</summary>
    public required X509Certificate2 ApplicationCertificate { get; init; }
    /// <summary>可选叶到根DER链，首叶必须属于配置私钥。</summary>
    public ReadOnlyMemory<byte> ApplicationCertificateChain { get; init; }
    /// <summary>用户密码独立采用的RSA策略，默认Basic256Sha256。</summary>
    public string SecurityPolicyUri { get; init; } = UaSecurityPolicies.Basic256Sha256;
}
