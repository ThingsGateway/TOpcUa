using System;
using System.Security.Cryptography.X509Certificates;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 客户端和服务器共同使用的本地身份快照，不导出私钥，也不持有调用方证书句柄。
/// </summary>
internal sealed class UaApplicationIdentity : IDisposable
{
    /// <summary>
    /// 独立证书及关联私钥句柄，在所属客户端或监听器排空后释放。
    /// </summary>
    internal X509Certificate2 Certificate { get; }

    /// <summary>
    /// 已核对第一叶身份的完整公共链，发送者不能在连接建立后替换它。
    /// </summary>
    internal byte[] Encoded { get; }

    /// <summary>
    /// 身份建立时完成私钥能力验证的策略，所有连接和会话沿用同一计划。
    /// </summary>
    internal UaSecurityPolicy Policy { get; }

    /// <summary>同一生效证书的连接快照共享代次，轮换后用于识别必须关闭的旧通道。</summary>
    internal object Epoch { get; } = new();

    /// <summary>复制独立私钥句柄而复用不可变公共链，不重新解析或重复执行本地证书验证。</summary>
    internal UaApplicationIdentity Copy() => new(this);

    /// <summary>为同一证书的另一策略验证私钥能力，独占新句柄并保留共同证书代次。</summary>
    internal UaApplicationIdentity ForPolicy(UaSecurityPolicy policy, string applicationUri, string? hostName, TimeProvider timeProvider)
        => new(this, policy, applicationUri, hostName, timeProvider);

    /// <summary>仅在发布策略组前转换身份，公共链和代次不会因策略选择而改变。</summary>
    private UaApplicationIdentity(UaApplicationIdentity source, UaSecurityPolicy policy, string applicationUri, string? hostName, TimeProvider timeProvider)
    {
        UaCertificateValidator.ValidateLocalIdentity(source.Certificate, applicationUri, hostName, timeProvider, policy);
        using var certificate = X509CertificateLoader.LoadCertificate(source.Certificate.RawDataMemory.Span);
        Certificate = policy.CreateIdentity(source.Certificate, certificate);
        Policy = policy;
        Encoded = source.Encoded;
        Epoch = source.Epoch;
    }

    /// <summary>仅服务器生命周期门内复制已验证身份，旧句柄在复制完成前不能被轮换释放。</summary>
    private UaApplicationIdentity(UaApplicationIdentity source)
    {
        Policy = source.Policy;
        Certificate = new X509Certificate2(source.Certificate);
        Encoded = source.Encoded;
        Epoch = source.Epoch;
    }

    /// <summary>
    /// 在网络连接前检查模式、本地用途、私钥和完整链的编码一致性。
    /// </summary>
    internal UaApplicationIdentity(MessageSecurityMode mode, X509Certificate2 certificate, ReadOnlyMemory<byte> chain,
        string applicationUri, string? hostName, TimeProvider timeProvider, UaSecurityPolicy? policy = null)
    {
        if (mode is not (MessageSecurityMode.Sign or MessageSecurityMode.SignAndEncrypt))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), "The security policy requires Sign or SignAndEncrypt.");
        }
        ArgumentNullException.ThrowIfNull(certificate);
        Policy = policy ?? UaRsaSecurityPolicies.Basic256Sha256;
        UaCertificateValidator.ValidateLocalIdentity(certificate, applicationUri, hostName, timeProvider, Policy);
        using var parsed = UaCertificateChain.Read(chain.IsEmpty ? certificate.RawDataMemory : chain);
        if (!parsed.Certificate.RawDataMemory.Span.SequenceEqual(certificate.RawDataMemory.Span))
        {
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The local certificate chain does not identify the configured private key.");
        }
        Certificate = Policy.CreateIdentity(certificate, parsed.Certificate);
        Encoded = parsed.Encoded.ToArray();
    }

    /// <summary>
    /// 释放独占身份，不影响配置方继续使用其证书和私钥。
    /// </summary>
    public void Dispose()
    {
        Certificate.Dispose();
    }
}
