using System;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Core;
using TouchSocket.Http;
using TouchSocket.Http.WebSockets;
using TouchSocket.Sockets;

namespace TOpcUa.Https;

/// <summary>一次 WSS 拨号独占的原生 TouchSocket 连接，手动接收保留应用对正文预算和所有权的控制。</summary>
internal sealed class UaWebSocketConnection : WebSocketClientBase
{
    /// <summary>接收者释放前保留 TLS 读管线，避免远端 FIN 提前回收尚待消费的数据。</summary>
    private readonly TaskCompletionSource _receiverReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>由本次拨号独占，释放时即使传输尚未就绪也能中断 TLS 握手和 HTTP 升级。</summary>
    private readonly CancellationTokenSource _opening = new();

    /// <summary>准确子协议必须由服务器在升级响应确认，不能只检查客户端请求。</summary>
    private readonly string _subProtocol;

    /// <summary>每次连接固定独立 TLS 配置，不复用其它端点的认证结果。</summary>
    private readonly UaWebSocketClientOptions _options;

    /// <summary>当前真实 TLS 传输供有界帧预检与立即关闭使用，不再建立旁路 socket。</summary>
    internal ITransport ByteTransport => Transport;

    /// <summary>协议和 TLS 选项在创建后固定；证书仍由调用方拥有。</summary>
    internal UaWebSocketConnection(string subProtocol, UaWebSocketClientOptions options)
    {
        _subProtocol = subProtocol;
        _options = options;
    }

    /// <summary>只升级一次固定路径；取消会关闭本连接，不自动重定向或重放请求。</summary>
    internal async Task OpenAsync(Uri endpoint, CancellationToken token)
    {
        if (_options.ClientCertificate is { HasPrivateKey: false })
            throw new ArgumentException("The TLS client certificate must have a private key.", nameof(_options));
        var https = new UriBuilder(endpoint) { Scheme = Uri.UriSchemeHttps, Port = endpoint.Port }.Uri;
        await SetupAsync(new TouchSocketConfig().SetRemoteIPHost(new IPHost(https.AbsoluteUri))
            .SetClientSslOption(ssl =>
            {
                ssl.TargetHost = endpoint.IdnHost;
                ssl.CheckCertificateRevocation = _options.CheckCertificateRevocation;
                ssl.CertificateValidationCallback = ValidateServerCertificate;
                if (_options.ClientCertificate is { } certificate) ssl.ClientCertificates.Add(certificate);
            })).ConfigureAwait(false);
        using var cancellation = token.Register(static state => ((UaWebSocketConnection)state!).Dispose(), this);
        try
        {
            var opening = _opening.Token;
            await ProtectedWebSocketConnectAsync(autoReceive: false, opening).ConfigureAwait(false);
            opening.ThrowIfCancellationRequested();
        }
        catch (Exception error)
        {
            ReleaseReceiver();
            if (token.IsCancellationRequested)
                throw new OperationCanceledException("The WSS upgrade was canceled.", error, token);
            if (error is AuthenticationException)
                throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The WSS TLS authentication failed.", error);
            if (error is UaException or OutOfMemoryException) throw;
            throw new UaException(UaStatusCodes.BadCommunicationError, "The WSS connection or upgrade failed.", error);
        }
        token.ThrowIfCancellationRequested();
    }

    /// <summary>写入标准子协议，不允许应用在 UA 正文中自述所选映射。</summary>
    protected override Task OnWebSocketConnecting(HttpContextEventArgs e)
    {
        e.Context.Request.Headers["Sec-WebSocket-Protocol"] = _subProtocol;
        return base.OnWebSocketConnecting(e);
    }

    /// <summary>拒绝缺失、额外或不匹配的子协议以及未经协商的扩展，防止映射混淆。</summary>
    protected override Task OnWebSocketConnected(HttpContextEventArgs e)
    {
        var selected = e.Context.Response.Headers.Get("Sec-WebSocket-Protocol");
        if (selected.Count != 1 || selected[0] != _subProtocol
            || e.Context.Response.Headers.Get("Sec-WebSocket-Extensions").Count != 0)
            throw new UaException(UaStatusCodes.BadNotSupported, "The WebSocket server did not confirm the exact UA subprotocol.");
        return base.OnWebSocketConnected(e);
    }

    /// <summary>原生连接任务等待接收者退出，网络关闭仍通过真实传输令牌中断读写。</summary>
    protected override async Task OnTcpConnected(ConnectedEventArgs e)
    {
        await base.OnTcpConnected(e).ConfigureAwait(false);
        await _receiverReleased.Task.ConfigureAwait(false);
    }

    /// <summary>发送和接收完整退出后才能解除原生 TLS 资源的生命周期屏障。</summary>
    internal void ReleaseReceiver() => _receiverReleased.TrySetResult();

    /// <summary>释放接收屏障并关闭尚未完成握手的传输，避免框架关闭操作等待握手持有的连接锁。</summary>
    protected override void SafetyDispose(bool disposing)
    {
        if (disposing)
        {
            ReleaseReceiver();
            _opening.Cancel();
            _opening.Dispose();
            if (!Online && Transport is { } transport) _ = transport.CloseAsync("The WSS connection was disposed during connection setup.");
        }
        base.SafetyDispose(disposing);
    }

    /// <summary>与 HTTP 使用同一基础验证；附加回调只能收紧实际 TLS 信任。</summary>
    private bool ValidateServerCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
        => UaTlsServerValidation.Validate(sender, certificate, chain, errors, _options.TrustedRoot,
            _options.CheckCertificateRevocation, _options.ServerCertificateValidation);
}
