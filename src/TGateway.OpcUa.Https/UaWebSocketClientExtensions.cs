using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Https;

/// <summary>为独立 UA 客户端选择 TouchSocket WSS UACP 承载，所有服务继续使用同一源生成 API。</summary>
public static class UaWebSocketClientExtensions
{
    /// <summary>建立 TLS、准确子协议、HEL 和 UASC，不自动创建 Session 或重放失败调用。</summary>
    public static async ValueTask ConnectWebSocketAsync(this UaClient client, string endpointUrl,
        UaWebSocketClientOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        var endpoint = UaWebSocketProfiles.ParseEndpoint(endpointUrl);
        ArgumentOutOfRangeException.ThrowIfLessThan(client.OperationTimeout, 1);
        options ??= new();
        var dialer = new UaWebSocketConnection(UaWebSocketProfiles.UacpSubProtocol, options);
        var channel = new UaWebSocketChannel(endpoint, client.OperationTimeout, client.ReceiveReverseFrameAsync,
            async current => { await client.ExternalChannelStoppedAsync(current).ConfigureAwait(false); }, dialer,
            maximumChunkLength: client.MaximumChunkLength);
        try
        {
            await client.ConnectWebSocketAsync(endpoint, channel,
                (next, address, token) => next.ConnectWebSocketAsync(address.AbsoluteUri, options, token), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (!ReferenceEquals(client.Channel, channel))
            {
                await channel.CloseAsync("UA WebSocket ownership was not transferred.", CancellationToken.None).ConfigureAwait(false);
                channel.Dispose();
            }
            throw;
        }
    }
}
