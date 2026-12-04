namespace TGateway.OpcUa;

/// <summary>
/// 显式用户证书信任和授权配置，与应用通道证书的信任集合分别管理。
/// </summary>
public sealed class UaUserCertificateAuthentication
{
    /// <summary>
    /// 验证用户证书的独立离线信任、签发者与撤销快照，不从应用证书信任隐式授予用户权限。
    /// </summary>
    public required UaCertificateValidator CertificateValidator { get; init; }

    /// <summary>
    /// 证书及签名验证通过后决定是否接受此用户；拒绝不得改变当前会话或消费挑战。
    /// </summary>
    public required UaUserCertificateValidator Validator { get; init; }
}
