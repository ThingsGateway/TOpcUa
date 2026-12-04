using System;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Https;

namespace TGateway.OpcUa.QuickStart;

/// <summary>显式根、固定应用叶和客户端私钥分别用于真实TLS与UA应用签名，不安装机器证书或修改全局信任。</summary>
internal static class SampleHttpsMutualTls
{
    /// <summary>宿主HttpClient发送同一客户端叶，托管客户端验证固定服务器应用，再执行实际读写、关闭和旧句柄拒绝。</summary>
    internal static async Task RunAsync(string endpoint, string clientPfx, string serverCertificatePath, string rootPath, string? password,
        bool enhanced, CancellationToken token, MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt)
    {
        using var application = X509CertificateLoader.LoadPkcs12FromFile(clientPfx, password);
        using var server = X509CertificateLoader.LoadCertificateFromFile(serverCertificatePath);
        using var root = X509CertificateLoader.LoadCertificateFromFile(rootPath);
        var address = new Uri(endpoint, UriKind.Absolute);
        var binding = enhanced ? new UaHttpsTlsBinding(address, server, application) : null;
        using var handler = new UaTouchSocketHttpHandler(address, new()
        {
            ClientCertificate = application, TrustedRoot = root,
            ServerCertificateValidation = binding == null ? null : binding.ValidateServerCertificate
        });
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        await SampleHttpsBinary.RunManagedSessionAsync(endpoint, http, token, new()
        {
            ApplicationUri = "urn:TGateway.OpcUa:HttpsSampleClient",
            TlsBinding = binding,
            Security = new() { ApplicationCertificate = application, ServerCertificate = server.RawDataMemory, SecurityMode = mode,
                SecurityPolicyUri = enhanced ? UaSecurityPolicies.RSA_DH_AesGcm : UaSecurityPolicies.Basic256Sha256,
                ServerApplicationUri = "urn:TGateway.OpcUa:HttpsSample",
                CertificateValidator = new(new() { TrustedCertificates = new[] { root }, CheckRevocation = false }) }
        });
        Console.WriteLine(enhanced ? "HTTPS enhanced TLS channel binding and session completed." : "HTTPS mutual TLS application proof and session completed.");
        Console.WriteLine($"HTTPS application security mode: {mode}.");
    }
}
