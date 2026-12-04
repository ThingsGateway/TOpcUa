using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using Opc.Ua;

using OfficialCertificate = Opc.Ua.Security.Certificates.Certificate;

namespace TGateway.OpcUa.InteropReference;

/// <summary>
/// 官方公开用户证书处理器的独立验收输入与签名入口，不引用新驱动协议或密码实现。
/// </summary>
internal static class OfficialCertificateUsers
{
    /// <summary>
    /// 运行器固定本批身份维度，缺省仍执行原有匿名或用户名路径。
    /// </summary>
    internal static bool Enabled => Environment.GetEnvironmentVariable("OPCUA_INTEROP_IDENTITY") == "Certificate";

    /// <summary>
    /// 与应用身份不同的签名专用用户证书不包含应用 URI、DNS 或数据封装用途。
    /// </summary>
    internal static async Task CreateIdentityAsync(string directory, ITelemetryContext telemetry)
    {
        const int keySize = 2048;
        const string clientAuthenticationOid = "1.3.6.1.5.5.7.3.2";
        using var key = RSA.Create(keySize);
        var request = new CertificateRequest("CN=TGateway.OpcUa.Interop.User", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(clientAuthenticationOid) }, false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
        var pfx = certificate.Export(X509ContentType.Pkcs12);
        using var privateFile = new FileStream(Path.Combine(directory, "user.pfx"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        privateFile.Write(pfx);
        using var publicFile = new FileStream(Path.Combine(directory, "user.der"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        publicFile.Write(certificate.RawDataMemory.Span);
        using var identity = new OfficialCertificate(pfx, (string?)null, X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
        using var own = new DirectoryCertificateStore(telemetry);
        own.Open(Path.Combine(directory, "official-user"));
        await own.AddAsync(identity);
        using var trusted = new DirectoryCertificateStore(telemetry);
        trusted.Open(Path.Combine(directory, "official-server", "trustedUser"));
        using var leaf = new OfficialCertificate(certificate.RawData);
        await trusted.AddAsync(leaf);
    }

    /// <summary>
    /// 由调用方应用拥有的 provider 按需加载用户私钥，不在身份对象中保留独立原生证书句柄。
    /// </summary>
    internal static Task<UserIdentity> CreateAsync(string directory, ICertificateProvider provider, CancellationToken cancellationToken)
    {
        using var certificate = new OfficialCertificate(File.ReadAllBytes(Path.Combine(directory, "user.der")));
        return UserIdentity.CreateAsync(new CertificateIdentifier
        {
            StoreType = CertificateStoreType.Directory,
            StorePath = Path.Combine(directory, "official-user"),
            Thumbprint = certificate.Thumbprint
        }, new CertificatePasswordProvider(), provider, cancellationToken);
    }

    /// <summary>
    /// 官方处理器对服务器原文与当前 nonce 签名，返回同一策略的令牌与用户证明。
    /// </summary>
    internal static async Task<(ExtensionObject Token, SignatureData Signature)> EncodeAsync(UserIdentity identity, UserTokenPolicy policy,
        ByteString serverCertificate, ByteString nonce, string channelPolicyUri, CancellationToken cancellationToken)
    {
        var handler = identity.TokenHandler;
        handler.UpdatePolicy(policy);
        var signature = await handler.SignAsync(serverCertificate.Memory.ToArray().Concat(nonce.Memory.ToArray()).ToArray(),
            string.IsNullOrEmpty(policy.SecurityPolicyUri) ? channelPolicyUri : policy.SecurityPolicyUri, cancellationToken);
        Console.WriteLine("IdentityVerification: Certificate; official token signature completed.");
        return (new ExtensionObject(handler.Token), signature);
    }
}
