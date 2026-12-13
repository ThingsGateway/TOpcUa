using System;
using System.Threading.Tasks;

using TOpcUa.Https;

namespace TOpcUa.Tests;

/// <summary>反向UA客户端的真实TouchSocket TLS宿主，业务服务器、证书和客户端继续由外层夹具拥有。</summary>
internal sealed class WebSocketReverseFixture : IAsyncDisposable
{
    /// <summary>绑定零端口的原生HTTPS宿主，只承载本监听器的UACP升级。</summary>
    private readonly HttpsTlsHost _host;

    /// <summary>应用身份和实际测试期限由原业务夹具提供。</summary>
    private readonly WebSocketFixture _fixture;

    /// <summary>入口安装后才发布；根监听器负责排空它的全部升级和通道。</summary>
    private UaWebSocketEndpoint? _entry;

    /// <summary>与TCP相同的生产配对、等待容量和停机目录。</summary>
    internal UaReverseConnectListener Listener { get; }

    /// <summary>反向服务器实际拨号地址，不能用公布的业务端点代替。</summary>
    internal Uri Endpoint => Listener.Endpoint!;

    /// <summary>只借用外层TLS证书，容量和首消息期限通过正式选项配置。</summary>
    internal WebSocketReverseFixture(WebSocketFixture fixture, int maximumConnections = 64, int handshakeTimeout = 10000,
        int maximumChunkLength = UaTcpHeader.DefaultMaximumChunkLength)
    {
        _fixture = fixture;
        Listener = new()
        {
            MaximumConnections = maximumConnections,
            HandshakeTimeout = handshakeTimeout,
            MaximumChunkLength = maximumChunkLength
        };
        _host = new(fixture.TlsCertificate);
        _host.Run((session, context) => _entry!.OnHttpRequest(session, new(context)));
    }

    /// <summary>由原生监听真实分配端口，再安装不创建额外TCP服务的反向入口。</summary>
    internal async Task StartAsync(string scheme = "wss")
    {
        await _host.StartAsync(_fixture.Token);
        var endpoint = new UriBuilder(_host.Address) { Scheme = scheme, Path = "/ua/reverse", Query = "tenant=reverse" }.Uri;
        _entry = await UaWebSocketEndpoint.CreateReverseAsync(Listener, endpoint.AbsoluteUri, cancellationToken: _fixture.Token);
    }

    /// <summary>先等待UA监听根及完整HTTP回调退场，再释放实际TLS宿主；借用证书不在此处释放。</summary>
    public async ValueTask DisposeAsync()
    {
        try { await Listener.DisposeAsync(); }
        finally
        {
            try { if (_entry != null) await _entry.DisposeAsync(); }
            finally { await _host.DisposeAsync(); }
        }
    }
}
