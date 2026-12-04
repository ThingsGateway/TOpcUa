using System;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Https;

namespace TGateway.OpcUa.QuickStart;

/// <summary>None/TLS端点的独立用户证书例子，TLS服务器与UA服务器分别受信，不提供客户端应用或TLS证书。</summary>
internal static class SampleHttpsCertificateUser
{
    /// <summary>RSA服务器搭配经典RSA或增强P384用户，原会话的读取、再激活、写回、关闭及旧句柄拒绝均复用正式客户端。</summary>
    internal static async Task RunAsync(string endpoint, string userPfx, string serverPath, string rootPath,
        string? password, bool enhanced, CancellationToken token, UaServiceMessageEncoding encoding = UaServiceMessageEncoding.Binary)
    {
        using var user = X509CertificateLoader.LoadPkcs12FromFile(userPfx, password);
        using var server = X509CertificateLoader.LoadCertificateFromFile(serverPath);
        using var root = X509CertificateLoader.LoadCertificateFromFile(rootPath);
        using var handler = new UaTouchSocketHttpHandler(new(endpoint, UriKind.Absolute), new() { TrustedRoot = root });
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        await SampleHttpsBinary.RunManagedSessionAsync(endpoint, http, token, new()
        {
            ApplicationUri = "urn:TGateway.OpcUa:HttpsSampleClient",
            Transport = new() { MessageEncoding = encoding, JsonContext = encoding == UaServiceMessageEncoding.Json
                ? new(new[] { UaBinarySchema.UaNamespaceUri, "urn:TGateway.OpcUa:HttpsSample" }) : null },
            CertificateIdentity = new() { Certificate = user },
            CertificateUserSecurity = new()
            {
                SecurityPolicyUri = enhanced ? UaSecurityPolicies.ECC_nistP384_AesGcm : UaSecurityPolicies.Basic256Sha256,
                ServerSecurityPolicyUri = UaSecurityPolicies.Basic256Sha256,
                ServerCertificate = server.RawDataMemory, ServerApplicationUri = "urn:TGateway.OpcUa:HttpsSample",
                CertificateValidator = new(new() { TrustedCertificates = new[] { root }, CheckRevocation = false })
            }
        });
        Console.WriteLine(enhanced ? "HTTPS independent P384 user on a None/TLS endpoint completed."
            : "HTTPS independent RSA user on a None/TLS endpoint completed.");
    }
}
