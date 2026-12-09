using System;
using System.Security.Cryptography.X509Certificates;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 服务器显式选择的安全端点身份；None 连接只提供发现服务，不能创建业务会话。
/// </summary>
public sealed class UaServerSecurityOptions
{
    /// <summary>
    /// 当前监听端点固定的标准策略身份，启动时校验后才向发现调用方公布。
    /// </summary>
    public string SecurityPolicyUri { get; init; } = UaSecurityPolicies.Basic256Sha256;

    /// <summary>
    /// 同一端点额外公布的策略；启动时复制并按主策略优先去重，空集合保留单策略行为。
    /// </summary>
    public string[] AdditionalSecurityPolicyUris { get; init; } = Array.Empty<string>();

    /// <summary>
    /// 当前监听端点公布的消息保护模式，只接受 Sign 或 SignAndEncrypt。
    /// </summary>
    public MessageSecurityMode SecurityMode { get; init; } = MessageSecurityMode.SignAndEncrypt;

    /// <summary>
    /// 带 RSA 私钥的服务器证书，启动时固定独立身份且不接管调用方对象。
    /// </summary>
    public required X509Certificate2 ApplicationCertificate { get; init; }

    /// <summary>
    /// 可选叶到根拼接 DER，公开端点和 OPN 使用相同的不可变身份快照。
    /// </summary>
    public ReadOnlyMemory<byte> ApplicationCertificateChain { get; init; }

    /// <summary>
    /// 验证每个客户端实际呈现的完整证书链，不从线上附带根建立信任。
    /// </summary>
    public required UaCertificateValidator CertificateValidator { get; init; }
}
