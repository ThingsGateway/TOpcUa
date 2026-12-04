using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>独立TLS叶同时覆盖机器TLS时钟与固定UA时钟，应用、用户及TLS目录均由测试明确分开。</summary>
internal sealed class HttpsCertificateGroupFixture : IDisposable
{
    /// <summary>真实TCP应用链及固定服务器时钟只属于本例。</summary>
    internal SecurityHandshakeFixture Application { get; } = new();
    /// <summary>初始TLS私钥使用原生可用密钥容器，不向系统信任库安装证书。</summary>
    internal X509Certificate2 Initial { get; }
    /// <summary>新TLS身份具有不同私钥，URI缺省证明未误用应用规则。</summary>
    internal X509Certificate2 Next { get; }
    /// <summary>第一个TLS客户端用于独立撤权，不参与UA应用证明。</summary>
    internal X509Certificate2 FirstClient { get; }
    /// <summary>第二个TLS客户端证明撤权不能关闭仍可信主体。</summary>
    internal X509Certificate2 SecondClient { get; }
    /// <summary>初始TLS目录信任仅含两个客户端，不包含应用根。</summary>
    internal UaCertificateValidator Validator { get; }

    /// <summary>分阶段创建真实叶，构造失败释放此前已完成的全部资源。</summary>
    internal HttpsCertificateGroupFixture()
    {
        try
        {
            Initial = CreateTlsCertificate();
            try
            {
                Next = CreateTlsCertificate();
                try
                {
                    FirstClient = CreateTlsCertificate(client: true);
                    try { SecondClient = CreateTlsCertificate(client: true); }
                    catch { FirstClient.Dispose(); throw; }
                }
                catch { Next.Dispose(); throw; }
            }
            catch { Initial.Dispose(); throw; }
            Validator = new(new() { TrustedCertificates = new[] { FirstClient, SecondClient }, CheckRevocation = false, TimeProvider = Application.Clock });
        }
        catch { Application.Dispose(); throw; }
    }

    /// <summary>所有服务器仍复用正式安全夹具，TLS身份只通过显式在线组启用。</summary>
    internal UaServer CreateServer(bool users = false) => new(SecurityHandshakeFixture.ServerUri, Application.Clock)
    {
        Security = Application.ServerOptions(MessageSecurityMode.SignAndEncrypt),
        UserCertificateAuthentication = !users ? null : new() { CertificateValidator = Validator, Validator = _ => true }
    };
    /// <summary>文件模式和内存模式共享准确独立组配置，用户可进一步选择是否请求客户端证书。</summary>
    internal UaServerConfigurationOptions Options(string? file = null, bool requestClient = false) => new()
    {
        CertificateFile = file,
        HttpsCertificate = new() { Certificate = Initial, CertificateValidator = Validator, RequestClientCertificate = requestClient }
    };

    /// <summary>真实TLS签名叶不带URI，私钥导入原生TLS容器后立即清零PFX暂存。</summary>
    internal X509Certificate2 CreateTlsCertificate(bool client = false)
    {
        using var certificate = Application.Certificates.CreateApplication(uri: null, host: "localhost", usage: X509KeyUsageFlags.DigitalSignature,
            client: client, server: !client, selfSigned: true, notBefore: DateTimeOffset.UtcNow.AddDays(-1), notAfter: CertificateFixture.Now.AddYears(1));
        var pfx = certificate.Export(X509ContentType.Pkcs12);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet | X509KeyStorageFlags.Exportable); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    /// <summary>真实TLS客户端可采用独立EC签名叶，证书覆盖平台及服务器时钟且不声明应用URI。</summary>
    internal X509Certificate2 CreateEllipticTlsClient(ECCurve curve)
    {
        using var key = ECDsa.Create(curve);
        var request = new CertificateRequest("CN=TLS Elliptic Client", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(UaCertificateOids.ClientAuthentication) }, false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), CertificateFixture.Now.AddYears(1));
        var pfx = certificate.Export(X509ContentType.Pkcs12);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet | X509KeyStorageFlags.Exportable); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    /// <summary>先由测试排空所有服务器及宿主，再归还测试拥有的原证书。</summary>
    public void Dispose() { SecondClient.Dispose(); FirstClient.Dispose(); Next.Dispose(); Initial.Dispose(); Application.Dispose(); }
}
