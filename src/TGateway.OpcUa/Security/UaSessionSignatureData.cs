using System;
using System.Security.Cryptography;

namespace TGateway.OpcUa;

/// <summary>
/// 会话签名的前缀和末尾挑战，经典合同借用原输入，增强合同另行固定通道与两端身份。
/// </summary>
/// <param name="Prefix">签名前缀的稳定字节，不能在签验期间修改。</param>
/// <param name="Nonce">最后一个会话挑战，仍受策略的随机数预算校验。</param>
internal readonly record struct UaSessionSignatureData(ReadOnlyMemory<byte> Prefix, ReadOnlyMemory<byte> Nonce)
{
    /// <summary>
    /// 按增强会话角色构造精确字节；用户证明额外包含客户端会话证书摘要。
    /// </summary>
    internal static UaSessionSignatureData Create(UaSecurityPolicy policy, bool server, bool user,
        ReadOnlyMemory<byte> channelThumbprint, ReadOnlyMemory<byte> clientCertificate, ReadOnlyMemory<byte> serverCertificate,
        ReadOnlyMemory<byte> clientNonce, ReadOnlyMemory<byte> serverNonce)
    {
        if (policy.AuthenticatedEncryption && channelThumbprint.IsEmpty)
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The enhanced session has no authenticated channel binding.");
        return CreateCore(policy, server, user, channelThumbprint, clientCertificate, serverCertificate,
            clientCertificate, serverCertificate, clientNonce, serverNonce);
    }

    /// <summary>HTTPS没有UASC摘要，增强证明固定真实TLS双叶；应用叶和通道叶允许使用不同证书及算法。</summary>
    internal static UaSessionSignatureData CreateHttps(UaSecurityPolicy policy, bool server, bool user,
        ReadOnlyMemory<byte> tlsClientCertificate, ReadOnlyMemory<byte> tlsServerCertificate,
        ReadOnlyMemory<byte> clientCertificate, ReadOnlyMemory<byte> serverCertificate,
        ReadOnlyMemory<byte> clientNonce, ReadOnlyMemory<byte> serverNonce)
        => CreateCore(policy, server, user, ReadOnlyMemory<byte>.Empty, tlsClientCertificate, tlsServerCertificate,
            clientCertificate, serverCertificate, clientNonce, serverNonce);

    /// <summary>None端点按独立用户策略签名，经典绑定服务器首叶和挑战，增强绑定服务器挑战、首叶哈希及原客户端挑战。</summary>
    internal static UaSessionSignatureData CreateUnsecuredUser(UaSecurityPolicy policy, ReadOnlyMemory<byte> serverCertificate,
        ReadOnlyMemory<byte> clientNonce, ReadOnlyMemory<byte> serverNonce)
    {
        policy.ValidateSessionNonce(serverNonce.Span);
        using var certificate = UaCertificateChain.Read(serverCertificate);
        if (!policy.AuthenticatedEncryption)
            return new(certificate.Certificate.RawDataMemory.ToArray(), serverNonce);
        policy.ValidateSessionNonce(clientNonce.Span);
        var prefix = new byte[checked(serverNonce.Length + policy.DigestLength)];
        serverNonce.Span.CopyTo(prefix);
        HashCertificate(certificate.Certificate.RawDataMemory.Span, prefix.AsSpan(serverNonce.Length), policy);
        return new(prefix, clientNonce);
    }

    /// <summary>按角色精确拼接两端通道叶和所需应用叶摘要，经典合同仍直接借用原线上链及挑战。</summary>
    private static UaSessionSignatureData CreateCore(UaSecurityPolicy policy, bool server, bool user,
        ReadOnlyMemory<byte> channelThumbprint, ReadOnlyMemory<byte> channelClientCertificate, ReadOnlyMemory<byte> channelServerCertificate,
        ReadOnlyMemory<byte> clientCertificate, ReadOnlyMemory<byte> serverCertificate,
        ReadOnlyMemory<byte> clientNonce, ReadOnlyMemory<byte> serverNonce)
    {
        if (!policy.AuthenticatedEncryption)
            return new UaSessionSignatureData(server ? clientCertificate : serverCertificate, server ? clientNonce : serverNonce);
        policy.ValidateSessionNonce(clientNonce.Span);
        policy.ValidateSessionNonce(serverNonce.Span);
        using var channelClient = UaCertificateChain.Read(channelClientCertificate);
        using var channelServer = UaCertificateChain.Read(channelServerCertificate);
        var digestLength = policy.DigestLength;
        var nonce = server ? clientNonce : serverNonce;
        var hashCount = server ? 2 : user ? 4 : 3;
        var prefix = new byte[checked(channelThumbprint.Length + nonce.Length + hashCount * digestLength)];
        channelThumbprint.Span.CopyTo(prefix);
        nonce.Span.CopyTo(prefix.AsSpan(channelThumbprint.Length));
        var offset = channelThumbprint.Length + nonce.Length;
        if (!server)
        {
            using var remoteServer = channelServerCertificate.Equals(serverCertificate) ? null : UaCertificateChain.Read(serverCertificate);
            HashCertificate((remoteServer ?? channelServer).Certificate.RawDataMemory.Span, prefix.AsSpan(offset, digestLength), policy);
            offset += digestLength;
        }
        HashCertificate(channelServer.Certificate.RawDataMemory.Span, prefix.AsSpan(offset, digestLength), policy);
        offset += digestLength;
        if (user)
        {
            using var client = channelClientCertificate.Equals(clientCertificate) ? null : UaCertificateChain.Read(clientCertificate);
            HashCertificate((client ?? channelClient).Certificate.RawDataMemory.Span, prefix.AsSpan(offset, digestLength), policy);
            offset += digestLength;
        }
        HashCertificate(channelClient.Certificate.RawDataMemory.Span, prefix.AsSpan(offset, digestLength), policy);
        return new UaSessionSignatureData(prefix, server ? serverNonce : clientNonce);
    }

    /// <summary>
    /// 策略选定SHA256或SHA384，不复用固定SHA1的UASC接收方指纹。
    /// </summary>
    private static void HashCertificate(ReadOnlySpan<byte> certificate, Span<byte> destination, UaSecurityPolicy policy)
    {
        if (policy.SignatureHash == HashAlgorithmName.SHA384)
            SHA384.HashData(certificate, destination);
        else
            SHA256.HashData(certificate, destination);
    }
}
