using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TUtility;

using TouchSocket.Core;
using TouchSocket.Http;

using HttpStatusCode = System.Net.HttpStatusCode;

namespace TGateway.OpcUa.Https;

/// <summary>TouchSocket 原生 TLS 宿主的固定 UACP WebSocket 入口，升级后复用原服务器连接与服务状态机。</summary>
public sealed class UaWebSocketEndpoint : PluginBase, IHttpPlugin, IAsyncDisposable
{
    /// <summary>帧只交给原服务器或反向监听目录，所选UA角色在构造后固定。</summary>
    private readonly Func<IClientChannel, UaTcpMessage, ValueTask> _receive;

    /// <summary>真正断线时通知原UA拥有者，原生通道不伪造Foundation TCP事件。</summary>
    private readonly Func<IClientChannel, ValueTask> _connectionStopped;

    /// <summary>反向模式借用原监听器，只增加真实WSS通道登记，不创建另一套配对目录。</summary>
    private readonly UaReverseConnectListener? _reverse;

    /// <summary>固定地址与路径，Host 请求头不能选择其它 UA 入口。</summary>
    private readonly Uri _endpoint;

    /// <summary>启动前固定严格连接和消息预算。</summary>
    private readonly UaWebSocketEndpointOptions _options;

    /// <summary>物理 WebSocket 接收上限从实际 UA 拥有者固定，不能继续使用另一个默认尺寸。</summary>
    private readonly int _maximumChunkLength;

    /// <summary>创建时捕获UA拥有者根令牌，根释放取消源后到达的请求仍可准确拒绝。</summary>
    private readonly CancellationToken _serverStopping;

    /// <summary>准入和停机共享同一短锁，集合包含尚在升级的连接。</summary>
    private readonly object _gate = new();

    /// <summary>每个元素同时代表一个成功取得的连接许可，不另维护易失真的计数。</summary>
    private readonly HashSet<UaWebSocketChannel> _channels = new();

    /// <summary>插件释放只取消所属网络接收，不影响共享 TLS 宿主的其它入口。</summary>
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>取消源释放后仍用于拒绝迟到请求，读取令牌不触发已释放对象异常。</summary>
    private readonly CancellationToken _stoppingToken;

    /// <summary>禁止在停止之后再登记或升级新连接。</summary>
    private bool _disposed;

    /// <summary>重复释放等待同一完整排空，不能在第一次停止仍有连接时提前返回。</summary>
    private Task? _disposeTask;

    /// <summary>停止时等待已登记 HTTP 回调完成连接释放，而不只等待其接收循环结束。</summary>
    private TaskCompletionSource? _drained;

    /// <summary>固定当前准确 WSS 地址，服务器初始化完成后才安装插件。</summary>
    private UaWebSocketEndpoint(UaServer server, Uri endpoint, UaWebSocketEndpointOptions options)
    {
        _endpoint = endpoint; _options = options;
        _maximumChunkLength = server.MaximumChunkLength;
        _receive = server.ReceiveConnectionFrameAsync; _connectionStopped = server.ConnectionStoppedAsync;
        _serverStopping = server.ShutdownToken; _stoppingToken = _stopping.Token;
    }

    /// <summary>反向接入保持TLS服务角色，收到RHE后交接给原UA客户端，后续HEL/OPN仍走同一原生连接。</summary>
    private UaWebSocketEndpoint(UaReverseConnectListener listener, Uri endpoint, UaWebSocketEndpointOptions options)
    {
        _reverse = listener; _endpoint = endpoint; _options = options;
        _maximumChunkLength = listener.MaximumChunkLength;
        _receive = listener.ReceiveExternalFrameAsync; _connectionStopped = listener.ExternalChannelStoppedAsync;
        _serverStopping = listener.ShutdownToken; _stoppingToken = _stopping.Token;
    }

    /// <summary>初始化原 UA 运行时但不创建网络监听，返回后把插件安装到实际 UaHttpsService。</summary>
    public static async ValueTask<UaWebSocketEndpoint> CreateAsync(UaServer server, string endpointUrl,
        UaWebSocketEndpointOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        options ??= new();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaximumConnections, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.OperationTimeout, 1);
        var endpoint = UaWebSocketProfiles.ParseEndpoint(endpointUrl);
        var listener = new UaWebSocketEndpoint(server, endpoint, options);
        try
        {
            await server.StartWebSocketAsync(endpoint.AbsoluteUri, listener, cancellationToken).ConfigureAwait(false);
            return listener;
        }
        catch { await listener.DisposeAsync().ConfigureAwait(false); throw; }
    }

    /// <summary>在原反向监听器安装TouchSocket原生WSS入口；宿主与TLS证书继续由调用方拥有。</summary>
    public static async ValueTask<UaWebSocketEndpoint> CreateReverseAsync(UaReverseConnectListener listener, string endpointUrl,
        UaWebSocketEndpointOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(listener);
        options ??= new();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaximumConnections, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.OperationTimeout, 1);
        options = options with { MaximumConnections = Math.Min(options.MaximumConnections, listener.MaximumConnections),
            OperationTimeout = Math.Min(options.OperationTimeout, listener.HandshakeTimeout) };
        var endpoint = UaWebSocketProfiles.ParseEndpoint(endpointUrl);
        var entry = new UaWebSocketEndpoint(listener, endpoint, options);
        try { await listener.StartExternalAsync(endpoint, entry, cancellationToken).ConfigureAwait(false); return entry; }
        catch { await entry.DisposeAsync().ConfigureAwait(false); throw; }
    }

    /// <summary>只接受固定路径、准确子协议及无正文的合法 TLS 升级，拒绝后不触发 UA 业务。</summary>
    public async Task OnHttpRequest(IHttpSessionClient client, HttpContextEventArgs e)
    {
        var request = e.Context.Request;
        var response = e.Context.Response;
        if (client is not UaHttpsSessionClient { UseSsl: true } session)
        { await RejectAsync(client, e, HttpStatusCode.BadRequest).ConfigureAwait(false); return; }
        if (request.URL != Uri.UnescapeDataString(_endpoint.PathAndQuery))
        { await RejectAsync(client, e, HttpStatusCode.NotFound).ConfigureAwait(false); return; }
        var selected = UaWebSocketUpgrade.SelectProtocol(request, UaWebSocketProfiles.UacpSubProtocol);
        if (selected == null)
        { await RejectAsync(client, e, HttpStatusCode.BadRequest).ConfigureAwait(false); return; }
        UaWebSocketChannel? channel = null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stoppingToken, _serverStopping);
        lock (_gate)
        {
            if (!_disposed && !lifetime.IsCancellationRequested && _channels.Count < _options.MaximumConnections)
            {
                channel = new(_endpoint, _options.OperationTimeout, _receive, _connectionStopped, lifetime: lifetime.Token,
                    maximumChunkLength: _maximumChunkLength);
                channel.BindAcceptedTransport(session.WebSocketTransport);
                _channels.Add(channel);
            }
        }
        if (channel == null)
        { await RejectAsync(client, e, HttpStatusCode.ServiceUnavailable).ConfigureAwait(false); return; }
        e.Handled = true;
        try
        {
            _reverse?.AcceptExternalChannel(channel);
            response.Headers["Sec-WebSocket-Protocol"] = selected;
            var result = await session.SwitchProtocolToWebSocketAsync(autoReceive: false).ConfigureAwait(false);
            if (!result.IsSuccess) throw new UaException(UaStatusCodes.BadConnectionClosed, "The UA WebSocket upgrade failed.");
            await channel.RunAcceptedAsync(session.WebSocket, session.WebSocketTransport).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                try { await channel.CloseAsync("The UA WebSocket endpoint connection ended.", CancellationToken.None).ConfigureAwait(false); }
                finally { channel.CompleteAcceptedUpgrade(); channel.Dispose(); }
            }
            finally
            {
                lock (_gate)
                {
                    _channels.Remove(channel);
                    if (_channels.Count == 0) _drained?.TrySetResult();
                }
            }
        }
    }

    /// <summary>拒绝完整升级前返回准确 HTTP 状态并关闭，不让坏正文被框架继续排空。</summary>
    private static Task RejectAsync(IHttpSessionClient client, HttpContextEventArgs e, HttpStatusCode status)
        => UaWebSocketUpgrade.RejectAsync(client, e, status);

    /// <summary>先关闭准入再取消所有所属连接；完整 HTTP 回调仍由实际 TouchSocket 宿主排空。</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_disposeTask ??= StopAsync());
    }

    /// <summary>登记的全部 HTTP 升级及接收回调退出后才释放插件根取消源。</summary>
    private async Task StopAsync()
    {
        UaWebSocketChannel[] channels;
        Task drain;
        lock (_gate)
        {
            _disposed = true;
            channels = new UaWebSocketChannel[_channels.Count];
            _channels.CopyTo(channels);
            drain = channels.Length == 0 ? Task.CompletedTask
                : (_drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        await _stopping.CancelAsync().ConfigureAwait(false);
        foreach (var channel in channels)
            await channel.CloseAsync("The UA WebSocket endpoint is stopping.", CancellationToken.None).ConfigureAwait(false);
        foreach (var channel in channels) await channel.Completion.ConfigureAwait(false);
        await drain.ConfigureAwait(false);
        _stopping.Dispose();
    }
}
