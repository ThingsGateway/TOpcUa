using System;

namespace TGateway.OpcUa;

/// <summary>None通道用户名加密的接收方约束；发现证书必须经显式信任验证才能接收密码。</summary>
public sealed class UaClientUserNameTokenSecurityOptions
{
    /// <summary>预选服务器的公开链，创建会话后必须仍为同一叶证书。</summary>
    public required ReadOnlyMemory<byte> ServerCertificate { get; init; }
    /// <summary>证书SAN、端点应用及创建会话共同使用的服务器URI。</summary>
    public required string ServerApplicationUri { get; init; }
    /// <summary>执行现有信任、撤销、期限和主机验证，不从发现响应自动建立信任。</summary>
    public required UaCertificateValidator CertificateValidator { get; init; }
}
