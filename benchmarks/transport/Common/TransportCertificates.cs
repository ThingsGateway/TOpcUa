using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TOpcUa.TransportBenchmarks;

/// <summary>在计量前生成双方共用的应用身份，各轮复制到独占目录以隔离信任库写入。</summary>
internal static class TransportCertificates
{
    /// <summary>每个进程只导入一次夹具私钥；独立连接获得可单独释放的系统证书句柄。</summary>
    private static readonly Dictionary<string, X509Certificate2> PrivateCertificates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>复制已导入的私钥句柄，避免五百个独立客户端重复执行同一 PFX 的密码派生。</summary>
    internal static X509Certificate2 LoadPrivateCertificate(string path)
    {
        lock (PrivateCertificates)
        {
            if (!PrivateCertificates.TryGetValue(path, out var certificate))
            {
                certificate = X509CertificateLoader.LoadPkcs12FromFile(path, null,
                    X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
                PrivateCertificates.Add(path, certificate);
            }
            return new X509Certificate2(certificate);
        }
    }

    /// <summary>全部客户端或服务器退出后释放进程持有的夹具私钥，关闭快照不保留这些句柄。</summary>
    internal static void ReleasePrivateCertificates()
    {
        lock (PrivateCertificates)
        {
            foreach (var certificate in PrivateCertificates.Values) certificate.Dispose();
            PrivateCertificates.Clear();
        }
    }

    /// <summary>所有 RSA 策略使用同样的密钥长度，避免密钥尺寸改变比较成本。</summary>
    private const int RsaKeyBits = 2048;

    /// <summary>证书扩展按标准 OID 明确声明服务器和客户端认证用途。</summary>
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1", ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";

    /// <summary>证书主题与角色库中的查询条件来自同一名称。</summary>
    internal static string Subject(bool server) => "CN=TransportBenchmark" + (server ? "Server" : "Client") + ", DC=localhost";

    /// <summary>证书目录仅允许新建，防止覆盖仍由其他基准进程持有的私钥。</summary>
    internal static void Create(string directory)
    {
        if (Directory.Exists(directory)) throw new IOException("The benchmark certificate directory already exists.");
        Directory.CreateDirectory(directory);
        foreach (var role in new[] { "client", "server", "untrusted" })
        {
            var server = role == "server";
            using var key = RSA.Create(RsaKeyBits);
            var request = new CertificateRequest(Subject(server), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation
                | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.DataEncipherment, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
                { new(ServerAuthenticationOid), new(ClientAuthenticationOid) }, false));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            var san = new SubjectAlternativeNameBuilder();
            san.AddUri(new Uri(server ? TransportContract.ServerUri : TransportContract.ClientUri));
            san.AddDnsName("localhost");
            san.AddDnsName(Environment.MachineName);
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
            File.WriteAllBytes(Path.Combine(directory, role + ".pfx"), certificate.Export(X509ContentType.Pkcs12));
            File.WriteAllBytes(Path.Combine(directory, role + ".der"), certificate.RawData);
        }
        using var userKey = RSA.Create(RsaKeyBits);
        var userRequest = new CertificateRequest("CN=TransportBenchmarkUser", userKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        userRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        userRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        userRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(ClientAuthenticationOid) }, false));
        userRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(userRequest.PublicKey, false));
        using var user = userRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
        File.WriteAllBytes(Path.Combine(directory, "user.pfx"), user.Export(X509ContentType.Pkcs12));
        File.WriteAllBytes(Path.Combine(directory, "user.der"), user.RawData);
    }
}
