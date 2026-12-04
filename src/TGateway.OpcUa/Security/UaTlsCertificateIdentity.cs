using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TGateway.OpcUa;

/// <summary>TLS服务器身份持有本代完整上下文，复制共享不可变链，不借用应用URI或UASC封装用途。</summary>
internal sealed class UaTlsCertificateIdentity : IDisposable
{
    /// <summary>由本代配置和真实TLS连接共同持有的叶和匹配私钥，所有引用结束后归还。</summary>
    internal X509Certificate2 Certificate => _context.Context.TargetCertificate;
    /// <summary>第一叶已核对的完整公开DER，后继复制不重复解析。</summary>
    internal byte[] Encoded { get; }
    /// <summary>连接只保留本代身份，不因后继轮换强持其它退休身份。</summary>
    internal object Epoch { get; } = new();
    /// <summary>同一代身份的不可变完整链与私钥共享明确引用计数，不持有其它代次。</summary>
    private readonly UaTlsCertificateContext _context;
    /// <summary>配置取消、停止及握手失败可能重合，原生所有权只归还一次。</summary>
    private int _disposed;

    /// <summary>先验证TLS用途和可用私钥再复制句柄，失败不接管宿主资源。</summary>
    internal UaTlsCertificateIdentity(X509Certificate2 certificate, ReadOnlyMemory<byte> chain, TimeProvider clock, string? host = null)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        UaCertificateValidator.ValidateTlsIdentity(certificate, clock.GetUtcNow(), server: true, host);
        if (!certificate.HasPrivateKey) throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The HTTPS certificate has no private key.");
        using var parsed = UaCertificateChain.Read(chain.IsEmpty ? certificate.RawDataMemory : chain);
        if (!parsed.Certificate.RawDataMemory.Span.SequenceEqual(certificate.RawDataMemory.Span))
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The HTTPS chain does not identify its private key.");
        using var key = certificate.GetRSAPrivateKey();
        using var publicKey = certificate.GetRSAPublicKey();
        var challenge = RandomNumberGenerator.GetBytes(SHA256.HashSizeInBytes);
        if (key == null || publicKey == null || !publicKey.VerifyData(challenge, key.SignData(challenge, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The HTTPS certificate private key is unusable or mismatched.");
        var issuers = new byte[parsed.Issuers.Length][];
        for (var index = 0; index < issuers.Length; index++) issuers[index] = parsed.Issuers[index].RawData;
        Encoded = UaCertificateValidator.BuildHttpsChain(certificate, issuers, clock, host);
        var pfx = certificate.Export(X509ContentType.Pkcs12);
        try
        {
            var owned = X509CertificateLoader.LoadPkcs12(pfx, null,
                (OperatingSystem.IsWindows() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet) | X509KeyStorageFlags.Exportable);
            try
            {
                _context = new(owned, parsed.Issuers);
            }
            catch { owned.Dispose(); throw; }
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    /// <summary>配置门内取得每条TLS连接的独立引用，轮换后由仍在途的连接保持原上下文。</summary>
    private UaTlsCertificateIdentity(UaTlsCertificateIdentity source)
    {
        _context = source._context; _context.Retain(); Encoded = source.Encoded; Epoch = source.Epoch;
    }

    /// <summary>复制已经验证的身份引用而不重建链、不导出私钥。</summary>
    internal UaTlsCertificateIdentity Copy() => new(this);
    /// <summary>只归还本对象的引用，不影响宿主原证书及其它连接。</summary>
    public void Dispose()
    {
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _context.Release();
    }
}
