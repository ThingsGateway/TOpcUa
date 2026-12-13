using System;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Https;
using TOpcUa.Protocol;

using TouchSocket.Core;

namespace TOpcUa.HttpsServer;

/// <summary>由TouchSocket拥有TLS监听器的独立OPC UA服务器示例，Binary和JSON服务共用同一源生成运行时。</summary>
internal static class Program
{
    /// <summary>示例发布的业务值可直接由Read/Write服务访问，标准属性和类型使用生成常量。</summary>
    private static readonly UaNodeId ValueId = new("HttpsSampleValue", 1);

    /// <summary>接受显式TLS地址及PFX路径，不修改系统信任；Ctrl+C或重定向输入的一行信号均完整排空宿主和UA运行时。</summary>
    /// <remarks>各分支以具体入口类型注册插件，确保TouchSocket静态发现HTTP事件，并保留裁剪所需的类型信息。</remarks>
    private static async Task<int> Main(string[] args)
    {
        var enhanced = args.Length != 0 && args[0] is "enhanced-tls" or "enhanced-sign-tls";
        var sign = args.Length != 0 && args[0] is "sign-tls" or "enhanced-sign-tls";
        var mutualTls = args.Length != 0 && args[0] is "mutual-tls" or "enhanced-tls" or "sign-tls" or "enhanced-sign-tls";
        var sessionless = args.Length != 0 && args[0] == "webapi-sessionless";
        var webApi = args.Length != 0 && args[0] is "webapi" or "webapi-schemas" or "webapi-sessionless";
        var webSocket = args.Length != 0 && args[0] is "wss-uacp" or "wss-json" or "wss-openapi";
        var json = webApi || args.Length != 0 && args[0] is "json" or "json-certificate-user" or "json-enhanced-certificate-user" or "wss-json" or "wss-openapi";
        var certificateUser = args.Length != 0 && args[0] is "certificate-user" or "enhanced-certificate-user" or "json-certificate-user" or "json-enhanced-certificate-user";
        var trustedMode = mutualTls || certificateUser;
        var namedMode = trustedMode || json || webSocket;
        var userPolicy = args.Length != 0 && args[0] is "enhanced-certificate-user" or "json-enhanced-certificate-user"
            ? UaSecurityPolicies.ECC_nistP384_AesGcm : UaSecurityPolicies.Basic256Sha256;
        if (trustedMode ? args.Length is not (4 or 5) : namedMode ? args.Length is not (3 or 4) : args.Length is not (2 or 3))
        {
            Console.Error.WriteLine("Usage: TOpcUa.HttpsServer <https-endpoint> <tls.pfx> [pfx-password]");
            Console.Error.WriteLine("       TOpcUa.HttpsServer mutual-tls <https-endpoint> <server.pfx> <client-root.der> [pfx-password]");
            Console.Error.WriteLine("       TOpcUa.HttpsServer enhanced-tls <https-endpoint> <server.pfx> <client-root.der> [pfx-password]");
            Console.Error.WriteLine("       TOpcUa.HttpsServer sign-tls|enhanced-sign-tls <https-endpoint> <server.pfx> <client-root.der> [pfx-password]");
            Console.Error.WriteLine("       TOpcUa.HttpsServer certificate-user <https-endpoint> <server.pfx> <user-root.der> [pfx-password]");
            Console.Error.WriteLine("       TOpcUa.HttpsServer enhanced-certificate-user <https-endpoint> <server.pfx> <user-root.der> [pfx-password]");
            Console.Error.WriteLine("       TOpcUa.HttpsServer json <https-endpoint> <tls.pfx> [pfx-password]");
            Console.Error.WriteLine("       TOpcUa.HttpsServer wss-uacp|wss-json|wss-openapi <wss-endpoint> <tls.pfx> [pfx-password]");
            Console.Error.WriteLine("       TOpcUa.HttpsServer webapi <https-service-root> <tls.pfx> [pfx-password]");
            Console.Error.WriteLine("       TOpcUa.HttpsServer webapi-schemas <https-service-root> <tls.pfx> [pfx-password]");
            Console.Error.WriteLine("       TOpcUa.HttpsServer webapi-sessionless <https-service-root> <tls.pfx> [pfx-password]");
            Console.Error.WriteLine("       TOpcUa.HttpsServer json-certificate-user|json-enhanced-certificate-user <https-endpoint> <server.pfx> <user-root.der> [pfx-password]");
            return 2;
        }
        try
        {
            var endpoint = new Uri(args[namedMode ? 1 : 0], UriKind.Absolute);
            if (webSocket ? endpoint.Scheme is not ("wss" or "opc.wss") || endpoint.Port < 1 : endpoint.Scheme != Uri.UriSchemeHttps)
                throw new ArgumentException("The sample endpoint does not match the selected TLS transport.");
            if (!IPAddress.TryParse(endpoint.Host, out var address) && endpoint.Host != "localhost")
                throw new ArgumentException("The sample requires an HTTPS endpoint with localhost or an explicit IP address.");
            using var certificate = X509CertificateLoader.LoadPkcs12FromFile(args[namedMode ? 2 : 1],
                trustedMode ? args.Length == 5 ? args[4] : null : namedMode ? args.Length == 4 ? args[3] : null : args.Length == 3 ? args[2] : null);
            using var clientRoot = trustedMode ? X509CertificateLoader.LoadCertificateFromFile(args[3]) : null;
            var validator = clientRoot == null ? null : new UaCertificateValidator(new() { TrustedCertificates = new[] { clientRoot }, CheckRevocation = false });
            await using var server = new UaServer("urn:TOpcUa:HttpsSample")
            {
                Security = validator == null ? null : new()
                {
                    ApplicationCertificate = certificate,
                    CertificateValidator = validator,
                    SecurityPolicyUri = enhanced ? UaSecurityPolicies.RSA_DH_AesGcm : UaSecurityPolicies.Basic256Sha256,
                    SecurityMode = sign ? MessageSecurityMode.Sign : MessageSecurityMode.SignAndEncrypt
                },
                UserCertificateAuthentication = certificateUser ? new() { CertificateValidator = validator!, Validator = _ => true } : null
            };
            server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new(1, "Value"), new("Value"), UaNodeIds.Int32,
                new UaDataValue(UaVariant.FromInt32(42)), writable: true));
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            IAsyncDisposable transportOwner;
            Action<IPluginManager> registerPlugin;
            if (webSocket && !json)
            {
                var entry = await UaWebSocketEndpoint.CreateAsync(server, endpoint.AbsoluteUri, cancellationToken: startup.Token);
                transportOwner = entry; registerPlugin = plugins => plugins.Add(entry);
            }
            else if (webSocket)
            {
                var entry = await UaWebSocketJsonEndpoint.CreateAsync(server, endpoint.AbsoluteUri, new()
                { SubProtocol = args[0] == "wss-openapi" ? UaWebSocketProfiles.OpenApiSubProtocol : UaWebSocketProfiles.UaJsonSubProtocol },
                    cancellationToken: startup.Token);
                transportOwner = entry; registerPlugin = plugins => plugins.Add(entry);
            }
            else
            {
                var transport = await server.CreateHttpsTransportAsync(endpoint.AbsoluteUri, new()
                {
                    MessageEncoding = json ? UaServiceMessageEncoding.Json : UaServiceMessageEncoding.Binary,
                    RequireClientCertificate = mutualTls,
                    ServiceMapping = webApi ? UaHttpServiceMapping.WebApi : UaHttpServiceMapping.Message,
                    ExposeOpenApiDocument = webApi,
                    IncludeOpenApiSchemas = webApi && args[0] != "webapi",
                    Sessionless = sessionless ? new() { AllowAnonymous = true } : null,
                    WebApiServiceSet = sessionless ? UaWebApiServiceSet.Sessionless : UaWebApiServiceSet.AllServices,
                    TlsServerCertificate = enhanced ? certificate.RawDataMemory : ReadOnlyMemory<byte>.Empty,
                    UserCertificateSecurityPolicyUri = certificateUser ? userPolicy : null
                }, startup.Token);
                var entry = new UaHttpsEndpoint(transport);
                transportOwner = transport; registerPlugin = plugins => plugins.Add(entry);
            }
            using var service = new UaHttpsService(certificate, !mutualTls ? null : (_, peer, _, _) =>
            {
                if (peer == null) return true;
                using var leaf = X509CertificateLoader.LoadCertificate(peer.GetRawCertData());
                try { validator!.Validate(leaf, "urn:TOpcUa:HttpsSampleClient"); return true; }
                catch (UaException) { return false; }
            });
            var config = service.CreateConfiguration(new(new IPEndPoint(address ?? IPAddress.Loopback, endpoint.Port).ToString()))
                .ConfigurePlugins(registerPlugin);
            await service.SetupAsync(config);
            await service.StartAsync(startup.Token);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var inputStopping = new CancellationTokenSource();
            Task<string?>? input = null;
            ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; stopped.TrySetResult(); };
            Console.CancelKeyPress += onCancel;
            try
            {
                Console.WriteLine($"{(webSocket ? args[0] : webApi ? "HTTPS WebApi" : json ? "HTTPS JSON" : "HTTPS Binary")} server: {endpoint.AbsoluteUri}; Value node: {ValueId}");
                if (Console.IsInputRedirected)
                {
                    input = Console.In.ReadLineAsync(inputStopping.Token).AsTask();
                    await Task.WhenAny(stopped.Task, input);
                }
                else await stopped.Task;
            }
            finally
            {
                Console.CancelKeyPress -= onCancel;
                await inputStopping.CancelAsync();
                if (input != null)
                    try { await input; }
                    catch (OperationCanceledException) when (inputStopping.IsCancellationRequested) { }
                await transportOwner.DisposeAsync();
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var result = await service.StopAsync(cleanup.Token);
                if (!result.IsSuccess) throw new InvalidOperationException("The HTTPS service failed to stop: " + result.Message);
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"HTTPS server failed: {error}");
            return 1;
        }
    }
}
