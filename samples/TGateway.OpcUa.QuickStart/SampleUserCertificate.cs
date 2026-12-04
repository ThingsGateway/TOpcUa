using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TGateway.OpcUa.QuickStart;

/// <summary>
/// 独立示例用户证书所有者；服务器只加载公开叶，客户端才在进程内借用用户私钥。
/// </summary>
internal sealed class SampleUserCertificate : IDisposable
{
    /// <summary>
    /// 当前三种 RSA 用户签名策略都支持的示例密钥尺寸。
    /// </summary>
    private const int KeySize = 2048;

    /// <summary>
    /// 用户身份不带应用 SAN，只标记客户端身份用途。
    /// </summary>
    private const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";

    /// <summary>
    /// 当前实例独占句柄，必须晚于借用它的客户端或服务器释放。
    /// </summary>
    internal X509Certificate2 Certificate { get; }

    /// <summary>
    /// 显式信任用户叶的快照，不复用应用通道验证器的信任集合。
    /// </summary>
    internal UaCertificateValidator Validator { get; }

    /// <summary>
    /// 按角色加载当前隔离目录内的身份，失败时立即回收已经取得的句柄。
    /// </summary>
    internal SampleUserCertificate(string directory, bool signing = true)
    {
        Certificate = signing
            ? X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(directory, "user.pfx"), null,
                X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable)
            : X509CertificateLoader.LoadCertificateFromFile(Path.Combine(directory, "user.der"));
        try
        {
            Validator = new UaCertificateValidator(new UaCertificateValidationOptions { TrustedCertificates = new[] { Certificate } });
        }
        catch
        {
            Certificate.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 示例只接受当前显式用户叶，合法证明之后仍执行账户身份的精确匹配。
    /// </summary>
    internal UaUserCertificateAuthentication Authentication()
    {
        return new UaUserCertificateAuthentication
        {
            CertificateValidator = Validator,
            Validator = leaf => leaf.RawDataMemory.Span.SequenceEqual(Certificate.RawDataMemory.Span)
        };
    }

    /// <summary>
    /// 在已有应用证书目录中创建独立用户身份，使用新文件语义避免覆盖任何现有私钥。
    /// </summary>
    internal static void CreateIdentity(string directory, string policyName = "Basic256Sha256")
    {
        var curve = SampleSecurity.Curve(policyName);
        using var key = curve.HasValue ? null : RSA.Create(KeySize);
        using var elliptic = curve.HasValue ? ECDsa.Create(curve.Value) : null;
        var request = elliptic != null
            ? new CertificateRequest("CN=TGateway.OpcUa.Sample.User", elliptic, elliptic.KeySize == 384 ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256)
            : new CertificateRequest("CN=TGateway.OpcUa.Sample.User", key!, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(ClientAuthenticationOid) }, false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
        using var privateFile = new FileStream(Path.Combine(directory, "user.pfx"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        privateFile.Write(certificate.Export(X509ContentType.Pkcs12));
        using var publicFile = new FileStream(Path.Combine(directory, "user.der"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        publicFile.Write(certificate.RawDataMemory.Span);
    }

    /// <summary>
    /// 调用方已排空所有会话后回收当前原生句柄，不移除磁盘身份或改变任何信任库。
    /// </summary>
    public void Dispose()
    {
        Certificate.Dispose();
    }
}
