using System.Security.Cryptography.X509Certificates;

namespace TGateway.OpcUa;

/// <summary>
/// 独立于应用身份的 X.509 用户证书；会话激活期间借用调用方证书及其 RSA 私钥。
/// </summary>
public sealed class UaUserCertificateIdentity
{
    /// <summary>
    /// 用于证明用户持有私钥的叶证书，不要求应用 URI 或密钥封装用途，所有权仍归调用方。
    /// </summary>
    public required X509Certificate2 Certificate { get; init; }
}
