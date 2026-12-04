using System;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Https;

namespace TGateway.OpcUa.QuickStart;

/// <summary>通过现代Compact JSON连接独立TouchSocket例子，显式固定其真实URI目录和宿主TLS信任。</summary>
internal static class SampleHttpsJson
{
    /// <summary>例子地址空间按标准URI和服务器应用URI排列；生产调用方使用实际NamespaceArray及ServerArray快照。</summary>
    private static readonly UaTextEncodingContext Context = new(new[] { UaBinarySchema.UaNamespaceUri, "urn:TGateway.OpcUa:HttpsSample" });

    /// <summary>发现、显式Session或托管Session共用源生成JSON；不修改机器信任或将未知服务器目录猜作例子目录。</summary>
    internal static async Task RunAsync(string endpoint, string? trustRootPath, CancellationToken token, bool session, bool managed,
        UaHttpServiceMapping mapping = UaHttpServiceMapping.Message)
    {
        using var root = trustRootPath == null ? null : X509CertificateLoader.LoadCertificateFromFile(trustRootPath);
        using var handler = new UaTouchSocketHttpHandler(new(endpoint, UriKind.Absolute), new() { TrustedRoot = root, ServiceMapping = mapping });
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var options = new UaHttpsTransportOptions { MessageEncoding = UaServiceMessageEncoding.Json, JsonContext = Context,
            Limits = new(1024 * 1024, 256 * 1024), ServiceMapping = mapping };
        if (managed)
        {
            await SampleHttpsBinary.RunManagedSessionAsync(endpoint, http, token, new() { Transport = options });
            return;
        }
        await using var transport = new UaHttpsTransport(new(endpoint, UriKind.Absolute), http, options);
        var discovered = await transport.GetEndpointsAsync(new() { EndpointUrl = endpoint,
            ProfileUris = new[] { mapping == UaHttpServiceMapping.WebApi ? UaWebApiCatalog.ProfileUri : UaHttpsServerTransport.JsonTransportProfileUri } }, token);
        if (discovered.Endpoints is not { Length: > 0 }) throw new InvalidOperationException("The server did not publish an HTTPS JSON endpoint.");
        foreach (var item in discovered.Endpoints)
            Console.WriteLine($"HTTPS {(mapping == UaHttpServiceMapping.WebApi ? "WebApi" : "JSON")} discovered: {item.EndpointUrl}; {item.SecurityMode}; {item.TransportProfileUri}");
        if (session) await SampleHttpsBinary.RunSessionAsync(transport, endpoint, discovered.Endpoints, token, UaServiceMessageEncoding.Json, mapping);
    }
}
