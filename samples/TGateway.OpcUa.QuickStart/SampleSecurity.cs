using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.QuickStart;

/// <summary>
/// 示例宿主从显式目录借用应用私钥和对端信任，连接结束后统一释放原始证书句柄。
/// </summary>
internal sealed class SampleSecurity : IDisposable
{
    /// <summary>
    /// 客户端证书的 SAN URI 必须与会话应用描述一致。
    /// </summary>
    internal const string ClientApplicationUri = "urn:TGateway.OpcUa:SecureClient";

    /// <summary>
    /// 服务端证书的 SAN URI 同时绑定端点和会话身份。
    /// </summary>
    internal const string ServerApplicationUri = "urn:TGateway.OpcUa:SecureServer";

    /// <summary>
    /// 示例应用身份采用已实现 RSA 策略支持的位数，不从证书名称推定强度。
    /// </summary>
    private const int ApplicationKeySize = 2048;

    /// <summary>
    /// 标准 TLS 服务端增强用途标识，UA 应用证书同时声明双方向用途。
    /// </summary>
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";

    /// <summary>
    /// 标准 TLS 客户端增强用途标识，不以本地化的友好名称解析安全用途。
    /// </summary>
    private const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";

    /// <summary>
    /// 当前宿主独占的带私钥身份，不安装到用户或系统证书存储。
    /// </summary>
    private readonly X509Certificate2 _local;

    /// <summary>
    /// 精确选定的对端公开证书，发现结果本身不授予信任。
    /// </summary>
    private readonly X509Certificate2 _peer;

    /// <summary>
    /// 当前示例使用独立验证器，默认固定信任，显式选择时才接纳完整有效的陌生链。
    /// </summary>
    private readonly UaCertificateValidator _validator;

    /// <summary>
    /// 当前示例的保护模式，未知命令行输入不能降级为 None。
    /// </summary>
    private readonly MessageSecurityMode _mode;

    /// <summary>
    /// 由显式策略名称映射到源生成 URI，未知输入在加载身份或联网前拒绝。
    /// </summary>
    private readonly string _policyUri;

    /// <summary>
    /// 加载当前角色的 PFX 和对端 DER；样例身份为自签应用叶证书，仍验证用途及 SAN。
    /// </summary>
    internal SampleSecurity(string directory, string mode, bool server, string policyName = "Basic256Sha256", bool acceptUntrusted = false)
    {
        _policyUri = PolicyUri(policyName);
        _mode = mode switch
        {
            "Sign" => MessageSecurityMode.Sign,
            "SignAndEncrypt" => MessageSecurityMode.SignAndEncrypt,
            _ => throw new ArgumentException("Expected Sign or SignAndEncrypt.", nameof(mode))
        };
        _local = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(directory, server ? "server.pfx" : "client.pfx"), null,
            X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
        try
        {
            _peer = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(directory, server ? "client.der" : "server.der"));
            try
            {
                _validator = new UaCertificateValidator(new UaCertificateValidationOptions
                {
                    TrustedCertificates = acceptUntrusted ? Array.Empty<X509Certificate2>() : new[] { _peer },
                    AcceptUntrustedCertificates = acceptUntrusted
                });
            }
            catch
            {
                _peer.Dispose();
                throw;
            }
        }
        catch
        {
            _local.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 创建身份与启动连接共享同一显式策略集合，未知名称在生成文件或联网之前拒绝。
    /// </summary>
    private static string PolicyUri(string policyName) => policyName switch
    {
        "Basic256Sha256" => UaSecurityPolicies.Basic256Sha256,
        "Aes128_Sha256_RsaOaep" => UaSecurityPolicies.Aes128_Sha256_RsaOaep,
        "Aes256_Sha256_RsaPss" => UaSecurityPolicies.Aes256_Sha256_RsaPss,
        "Basic128Rsa15" => UaSecurityPolicies.Basic128Rsa15,
        "Basic256" => UaSecurityPolicies.Basic256,
        "ECC_nistP256" => UaSecurityPolicies.ECC_nistP256,
        "ECC_nistP384" => UaSecurityPolicies.ECC_nistP384,
        "ECC_brainpoolP256r1" => UaSecurityPolicies.ECC_brainpoolP256r1,
        "ECC_brainpoolP384r1" => UaSecurityPolicies.ECC_brainpoolP384r1,
        "ECC_nistP256_AesGcm" => UaSecurityPolicies.ECC_nistP256_AesGcm,
        "ECC_nistP384_AesGcm" => UaSecurityPolicies.ECC_nistP384_AesGcm,
        "ECC_brainpoolP256r1_AesGcm" => UaSecurityPolicies.ECC_brainpoolP256r1_AesGcm,
        "ECC_brainpoolP384r1_AesGcm" => UaSecurityPolicies.ECC_brainpoolP384r1_AesGcm,
        "ECC_nistP256_ChaChaPoly" => UaSecurityPolicies.ECC_nistP256_ChaChaPoly,
        "ECC_nistP384_ChaChaPoly" => UaSecurityPolicies.ECC_nistP384_ChaChaPoly,
        "ECC_brainpoolP256r1_ChaChaPoly" => UaSecurityPolicies.ECC_brainpoolP256r1_ChaChaPoly,
        "ECC_brainpoolP384r1_ChaChaPoly" => UaSecurityPolicies.ECC_brainpoolP384r1_ChaChaPoly,
        "RSA_DH_AesGcm" => UaSecurityPolicies.RSA_DH_AesGcm,
        "RSA_DH_ChaChaPoly" => UaSecurityPolicies.RSA_DH_ChaChaPoly,
        _ => throw new ArgumentException("Expected an implemented security policy name.", nameof(policyName))
    };

    /// <summary>
    /// 两类示例身份共同选择显式曲线，RSA返回空曲线，未知策略由共享名称校验拒绝。
    /// </summary>
    internal static ECCurve? Curve(string policyName)
    {
        _ = PolicyUri(policyName);
        return policyName switch
        {
            "ECC_nistP256" or "ECC_nistP256_AesGcm" or "ECC_nistP256_ChaChaPoly" => ECCurve.NamedCurves.nistP256,
            "ECC_nistP384" or "ECC_nistP384_AesGcm" or "ECC_nistP384_ChaChaPoly" => ECCurve.NamedCurves.nistP384,
            "ECC_brainpoolP256r1" or "ECC_brainpoolP256r1_AesGcm" or "ECC_brainpoolP256r1_ChaChaPoly" => ECCurve.NamedCurves.brainpoolP256r1,
            "ECC_brainpoolP384r1" or "ECC_brainpoolP384r1_AesGcm" or "ECC_brainpoolP384r1_ChaChaPoly" => ECCurve.NamedCurves.brainpoolP384r1,
            _ => null
        };
    }

    /// <summary>
    /// 调用方先释放客户端，再释放当前证书所有者；安全配置校验失败不会创建 None 连接。
    /// </summary>
    internal UaClient CreateClient(UaUserNameIdentity? userIdentity = null, UaUserCertificateIdentity? certificateIdentity = null)
    {
        return new UaClient
        {
            ApplicationUri = ClientApplicationUri,
            ApplicationName = "OPC UA QuickStart",
            ProductUri = "urn:TGateway.OpcUa:QuickStart",
            SessionName = "Secure sample",
            RequestedSessionTimeout = 60000,
            UserIdentity = userIdentity,
            CertificateIdentity = certificateIdentity,
            Security = new UaClientSecurityOptions
            {
                SecurityMode = _mode,
                SecurityPolicyUri = _policyUri,
                ApplicationCertificate = _local,
                ServerCertificate = _peer.RawDataMemory,
                ServerApplicationUri = ServerApplicationUri,
                CertificateValidator = _validator
            }
        };
    }

    /// <summary>
    /// 安全监听器仅允许所选模式创建会话，None 通道继续只用于标准端点发现；显式历史归档由调用方拥有并释放。
    /// </summary>
    internal UaServer CreateServer(UaUserNameValidator? userNameValidator = null, UaUserCertificateAuthentication? certificateAuthentication = null,
        UaAuthorizationOptions? authorization = null, UaDurableSubscriptionOptions? durableSubscriptions = null, bool auditing = false,
        UaTcpSessionlessOptions? sessionless = null, IUaHistoryStore? historyStore = null,
        string[]? additionalSecurityPolicyUris = null, bool allowAnonymous = true)
    {
        return new UaServer(ServerApplicationUri)
        {
            Authorization = authorization,
            Sessionless = sessionless,
            HistoryStore = historyStore,
            Auditing = auditing,
            DurableSubscriptions = durableSubscriptions,
            UserNameValidator = userNameValidator,
            AllowAnonymous = allowAnonymous,
            UserCertificateAuthentication = certificateAuthentication,
            Security = new UaServerSecurityOptions
            {
                SecurityMode = _mode,
                SecurityPolicyUri = _policyUri,
                AdditionalSecurityPolicyUris = additionalSecurityPolicyUris ?? Array.Empty<string>(),
                ApplicationCertificate = _local,
                CertificateValidator = _validator
            }
        };
    }

    /// <summary>
    /// 只在全新目录生成本机示例的双自签身份；正式部署由宿主提供自己的私钥、信任链及撤销来源。
    /// </summary>
    internal static void CreateIdentities(string directory, string policyName = "Basic256Sha256")
    {
        var curve = Curve(policyName);
        if (Directory.Exists(directory))
        {
            throw new IOException("The sample identity directory already exists; select a new directory.");
        }
        Directory.CreateDirectory(directory);
        foreach (var server in new[] { false, true })
        {
            var role = server ? "server" : "client";
            using var key = curve.HasValue ? null : RSA.Create(ApplicationKeySize);
            using var elliptic = curve.HasValue ? ECDsa.Create(curve.Value) : null;
            var request = elliptic != null
                ? new CertificateRequest("CN=TGateway.OpcUa.Sample." + role, elliptic, elliptic.KeySize == 384 ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256)
                : new CertificateRequest("CN=TGateway.OpcUa.Sample." + role, key!, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(elliptic != null ? X509KeyUsageFlags.DigitalSignature
                : X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.DataEncipherment, true));
            var usages = new OidCollection { new Oid(ServerAuthenticationOid), new Oid(ClientAuthenticationOid) };
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, false));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            var san = new SubjectAlternativeNameBuilder();
            san.AddUri(new Uri(server ? ServerApplicationUri : ClientApplicationUri));
            san.AddDnsName("localhost");
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
            using var privateFile = new FileStream(Path.Combine(directory, role + ".pfx"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            privateFile.Write(certificate.Export(X509ContentType.Pkcs12));
            using var publicFile = new FileStream(Path.Combine(directory, role + ".der"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            publicFile.Write(certificate.RawDataMemory.Span);
        }
    }

    /// <summary>
    /// 连接已排空后回收样例宿主原始句柄，不修改目录内证书或其他进程的信任配置。
    /// </summary>
    public void Dispose()
    {
        _peer.Dispose();
        _local.Dispose();
    }
}
