using System;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Https;
using TOpcUa.Protocol;

using TouchSocket.Core;

namespace TOpcUa.QuickStart;

/// <summary>两个独立原生TLS入口运行真实反向WSS，断线后重新接纳并恢复原会话和已写值。</summary>
internal static class SampleWebSocketReverse
{
    /// <summary>仅供本例使用的业务身份，不混入标准节点数字常量。</summary>
    private static readonly UaNodeId ValueId = new("WebSocketReverseValue", 1);

    /// <summary>显式证书和根只影响本例，调用方需提供两个空闲回环WSS端口。</summary>
    internal static async Task RunAsync(string serverUrl, string listenerUrl, string pfxPath, string rootPath, string? password, CancellationToken token)
    {
        var serverAddress = ParseLocal(serverUrl); var listenerAddress = ParseLocal(listenerUrl);
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password);
        using var root = X509CertificateLoader.LoadCertificateFromFile(rootPath);
        await using var server = new UaServer("urn:TOpcUa:WebSocketReverseSample");
        server.AddressSpace.AddNode(new(ValueId, NodeClass.Variable, new(1, "Value"), default, UaNodeIds.Int32,
            new(UaVariant.FromInt32(42)), writable: true));
        await using var listener = new UaReverseConnectListener();
        await using var entry = await UaWebSocketEndpoint.CreateAsync(server, serverUrl, cancellationToken: token);
        await using var reverseEntry = await UaWebSocketEndpoint.CreateReverseAsync(listener, listenerUrl, cancellationToken: token);
        using var serverService = new UaHttpsService(certificate);
        using var reverseService = new UaHttpsService(certificate);
        try
        {
            await serverService.SetupAsync(serverService.CreateConfiguration(new(serverAddress.ToString())).ConfigurePlugins(plugins => plugins.Add(entry)));
            await reverseService.SetupAsync(reverseService.CreateConfiguration(new(listenerAddress.ToString())).ConfigurePlugins(plugins => plugins.Add(reverseEntry)));
            await serverService.StartAsync(token); await reverseService.StartAsync(token);
            await using var first = new UaClient();
            var accepting = first.ConnectReverseAsync(listener, serverUrl, server.ApplicationUri, token).AsTask();
            await using var outgoing = await server.ConnectReverseWebSocketAsync(listenerUrl, new() { TrustedRoot = root }, cancellationToken: token);
            await accepting; await first.OpenSessionAsync(token);
            var written = await first.WriteAsync(new()
            {
                NodesToWrite = new[] { new WriteValue { NodeId = ValueId,
                AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(43)) } }
            }, token);
            if (written.Results is not { Length: 1 } || written.Results[0] != UaStatusCodes.Good)
                throw new InvalidOperationException("The reverse WSS write failed.");
            using var recovery = first.CaptureSessionRecovery(); var original = first.AuthenticationToken;
            await first.DisposeAsync(); await outgoing.DisposeAsync();
            await using var next = new UaClient();
            var nextAccepting = next.ConnectReverseAsync(listener, serverUrl, server.ApplicationUri, token).AsTask();
            await using var nextOutgoing = await server.ConnectReverseWebSocketAsync(listenerUrl, new() { TrustedRoot = root }, cancellationToken: token);
            await nextAccepting; await next.RecoverSessionAsync(recovery, token);
            var read = await next.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } } }, token);
            if (next.AuthenticationToken != original || read.Results is not { Length: 1 } || read.Results[0].StatusCode != UaStatusCodes.Good
                || read.Results[0].Value!.Value.GetInt32() != 43)
                throw new InvalidOperationException("The reverse WSS recovery lost the original session or value.");
            Console.WriteLine("PASS: reverse native TouchSocket WSS preserved the UA roles, original session and value 43.");
        }
        finally
        {
            await listener.DisposeAsync(); await server.DisposeAsync();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var reverseStop = await reverseService.StopAsync(cleanup.Token);
            var serverStop = await serverService.StopAsync(cleanup.Token);
            if (!reverseStop.IsSuccess || !serverStop.IsSuccess) throw new InvalidOperationException("The reverse WSS sample could not stop both TLS hosts.");
        }
    }

    /// <summary>本机例子只绑定明确回环地址与端口，不把任意DNS地址静默映射到另一台机器。</summary>
    private static IPEndPoint ParseLocal(string url)
    {
        var endpoint = new Uri(url, UriKind.Absolute);
        if (endpoint.Scheme is not ("wss" or "opc.wss") || endpoint.Port < 1
            || !IPAddress.TryParse(endpoint.Host, out var address) && endpoint.Host != "localhost"
            || address != null && !IPAddress.IsLoopback(address))
            throw new ArgumentException("The reverse WSS sample requires an explicit loopback endpoint and port.", nameof(url));
        return new(address ?? IPAddress.Loopback, endpoint.Port);
    }
}
