using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Https;

/// <summary>服务器主动WSS只反转物理拨号方向，UA服务、安全通道和持续重试仍由原服务器拥有。</summary>
public static class UaWebSocketServerExtensions
{
    /// <summary>以原生TLS和opcua+uacp连接客户端监听器，发送真实RHE并等待首次OPN完成。</summary>
    public static ValueTask<UaReverseServerConnection> ConnectReverseWebSocketAsync(this UaServer server, string listenerUrl,
        UaWebSocketClientOptions? tls = null, int operationTimeout = 10000, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        var endpoint = UaWebSocketProfiles.ParseEndpoint(listenerUrl);
        tls ??= new();
        return server.ConnectReverseAsync(endpoint.AbsoluteUri,
            owner => new UaWebSocketChannel(endpoint, operationTimeout, owner.ReceiveExternalFrameAsync,
                owner.ExternalChannelStoppedAsync, new(UaWebSocketProfiles.UacpSubProtocol, tls),
                maximumChunkLength: server.MaximumChunkLength), operationTimeout, cancellationToken);
    }

    /// <summary>持续WSS目标复用原非重入TimerX、封顶退避及根排空；每次失败都销毁本次真实连接。</summary>
    public static UaReverseConnectRegistration AddReverseWebSocketConnection(this UaServer server, UaReverseConnectOptions options,
        UaWebSocketClientOptions? tls = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(options);
        _ = UaWebSocketProfiles.ParseEndpoint(options.ListenerUrl);
        return server.AddReverseConnection(options,
            (url, timeout, token) => server.ConnectReverseWebSocketAsync(url, tls, timeout, token));
    }
}
