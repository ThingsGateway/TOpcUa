using System;
using System.Security.Cryptography.X509Certificates;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 客户端显式选择的RSA策略身份与受信服务器；配置失败时不会降级为None。
/// </summary>
public sealed class UaClientSecurityOptions
{
    /// <summary>
    /// 连接固定的标准策略身份，必须对应已生成且实现的RSA计划。
    /// </summary>
    public string SecurityPolicyUri { get; init; } = UaSecurityPolicies.Basic256Sha256;

    /// <summary>
    /// 同一连接固定的消息保护模式，只接受 Sign 或 SignAndEncrypt。
    /// </summary>
    public MessageSecurityMode SecurityMode { get; init; } = MessageSecurityMode.SignAndEncrypt;

    /// <summary>
    /// 带 RSA 私钥的本地应用证书，连接建立时获取独立句柄，所有权仍归调用方。
    /// </summary>
    public required X509Certificate2 ApplicationCertificate { get; init; }

    /// <summary>
    /// 可选叶到根拼接 DER；首证书必须与本地私钥证书一致，空值只发送叶证书。
    /// </summary>
    public ReadOnlyMemory<byte> ApplicationCertificateChain { get; init; }

    /// <summary>
    /// 预选服务器的完整线上证书链，不以发现结果自动授予信任。
    /// </summary>
    public required ReadOnlyMemory<byte> ServerCertificate { get; init; }

    /// <summary>
    /// 必须与服务器证书 SAN 和会话端点一致的应用 URI。
    /// </summary>
    public required string ServerApplicationUri { get; init; }

    /// <summary>
    /// 显式信任、离线撤销及时间策略的验证器，可由多个连接共享不可变快照。
    /// </summary>
    public required UaCertificateValidator CertificateValidator { get; init; }
}
