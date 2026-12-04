using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Core;
using TouchSocket.Http;

using HttpStatusCode = System.Net.HttpStatusCode;

namespace TGateway.OpcUa.Https;

/// <summary>TouchSocket 原生 UAJSON 或 OpenAPI WSS 入口，升级认证与所有实际业务都服从同一根生命周期。</summary>
public sealed class UaWebSocketJsonEndpoint : PluginBase, IHttpPlugin, IAsyncDisposable
{
    /// <summary>逻辑服务器拥有原 Session、地址空间与时钟，插件不释放调用方 TLS 宿主。</summary>
    private readonly UaServer _server;

    /// <summary>固定原始 WSS 地址和子协议，不能从 Host 或媒体头切换服务入口。</summary>
    private readonly Uri _endpoint;

    /// <summary>构造时验证的不可变连接和消息预算。</summary>
    private readonly UaWebSocketJsonEndpointOptions _options;

    /// <summary>可信宿主可为普通 OpenAPI 升级提供真实上游证明，不能直接采用客户端自述用户或角色。</summary>
    private readonly UaHttpsIdentityProvider? _identityProvider;

    /// <summary>服务器取消源释放后到达的请求仍能准确观察原停止状态。</summary>
    private readonly CancellationToken _serverStopping;

    /// <summary>准入和停止共享同一目录锁，集合包含认证和原生升级中连接。</summary>
    private readonly object _gate = new();

    /// <summary>连接本身即准入许可，退出后完整回调释放资源再撤销登记。</summary>
    private readonly HashSet<UaWebSocketJsonConnection> _connections = new();

    /// <summary>插件独立停机不停止共用原生宿主或其它 UA 服务器。</summary>
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>已释放取消源的后继 HTTP 请求仍能拒绝而不抛对象释放异常。</summary>
    private readonly CancellationToken _stopping;

    /// <summary>原服务器初始化的真实消息入口，仅在 CreateAsync 完成后向调用方发布。</summary>
    private UaHttpsServerTransport? _messages;

    /// <summary>停止后不再登记新升级，所有重复停止等待同一次完整排空。</summary>
    private Task? _disposal;

    /// <summary>已登记 HTTP 回调全部退出后完成，不能只等其中的 WS 接收循环。</summary>
    private TaskCompletionSource? _drained;

    /// <summary>构造只捕获根所有权，实际消息运行时由服务器在同一启动门内安装。</summary>
    private UaWebSocketJsonEndpoint(UaServer server, Uri endpoint, UaWebSocketJsonEndpointOptions options, UaHttpsIdentityProvider? identityProvider)
    {
        _server = server; _endpoint = endpoint; _options = options; _identityProvider = identityProvider;
        _serverStopping = server.ShutdownToken; _stopping = _shutdown.Token;
    }

    /// <summary>初始化准确 WSS JSON profile，不创建 TCP 监听；返回后将插件安装到实际 UaHttpsService。</summary>
    public static async ValueTask<UaWebSocketJsonEndpoint> CreateAsync(UaServer server, string endpointUrl,
        UaWebSocketJsonEndpointOptions? options = null, UaHttpsIdentityProvider? identityProvider = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        options ??= new();
        ArgumentNullException.ThrowIfNull(options.Transport);
        ArgumentNullException.ThrowIfNull(options.Transport.Limits);
        if (options.SubProtocol is not (UaWebSocketProfiles.UaJsonSubProtocol or UaWebSocketProfiles.OpenApiSubProtocol)
            || options.SubProtocol == UaWebSocketProfiles.UaJsonSubProtocol && (options.BearerValidator != null || identityProvider != null))
            throw new ArgumentException("Upgrade identity providers require the OpenAPI WebSocket subprotocol.", nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaximumConnections, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaximumPendingMessages, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.OperationTimeout, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaximumRetainedMessageBytes, options.Transport.Limits.MaxMessageLength);
        var endpoint = UaWebSocketProfiles.ParseEndpoint(endpointUrl);
        var listener = new UaWebSocketJsonEndpoint(server, endpoint, options, identityProvider);
        try
        {
            var profile = options.SubProtocol == UaWebSocketProfiles.OpenApiSubProtocol ? UaWebSocketProfiles.OpenApiTransport : UaWebSocketProfiles.UaJsonTransport;
            listener._messages = await server.CreateWebSocketJsonTransportAsync(endpoint.AbsoluteUri, profile, options.Transport, listener, cancellationToken).ConfigureAwait(false);
            return listener;
        }
        catch { await listener.DisposeAsync().ConfigureAwait(false); throw; }
    }

    /// <summary>正文之前验证 TLS、路径、准确映射和升级证明，连接登记覆盖完整认证及原生握手。</summary>
    public async Task OnHttpRequest(IHttpSessionClient client, HttpContextEventArgs e)
    {
        if (client is not UaHttpsSessionClient { UseSsl: true } session)
        { await UaWebSocketUpgrade.RejectAsync(client, e, HttpStatusCode.BadRequest).ConfigureAwait(false); return; }
        if (e.Context.Request.URL != Uri.UnescapeDataString(_endpoint.PathAndQuery))
        { await UaWebSocketUpgrade.RejectAsync(client, e, HttpStatusCode.NotFound).ConfigureAwait(false); return; }
        var selected = UaWebSocketUpgrade.SelectProtocol(e.Context.Request, _options.SubProtocol, _options.SubProtocol == UaWebSocketProfiles.OpenApiSubProtocol);
        if (selected == null)
        { await UaWebSocketUpgrade.RejectAsync(client, e, HttpStatusCode.BadRequest).ConfigureAwait(false); return; }
        UaWebSocketJsonConnection? connection = null;
        lock (_gate)
        {
            if (_disposal == null && !_stopping.IsCancellationRequested && !_serverStopping.IsCancellationRequested && _messages != null
                && _connections.Count < _options.MaximumConnections)
            {
                connection = new(_messages, session, _options, _server.TimeProvider);
                _connections.Add(connection);
            }
        }
        if (connection == null)
        { await UaWebSocketUpgrade.RejectAsync(client, e, HttpStatusCode.ServiceUnavailable).ConfigureAwait(false); return; }
        e.Handled = true;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stopping, _serverStopping, connection.Stopping);
        try
        {
            UaSessionlessIdentity? identity;
            using (var authentication = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, client.ClosedToken))
            {
                authentication.CancelAfter(_options.OperationTimeout);
                try
                {
                    var bearer = selected.StartsWith(UaWebSocketProfiles.OpenApiBearerPrefix, StringComparison.Ordinal);
                    if (bearer)
                    {
                        identity = _options.BearerValidator == null ? null
                            : await _options.BearerValidator(selected[UaWebSocketProfiles.OpenApiBearerPrefix.Length..], authentication.Token).ConfigureAwait(false);
                        if (identity == null) throw new UaException(UaStatusCodes.BadIdentityTokenRejected, "The OpenAPI WebSocket bearer was rejected.");
                    }
                    else identity = _identityProvider == null ? null : await _identityProvider(session, e.Context, authentication.Token).ConfigureAwait(false);
                    authentication.Token.ThrowIfCancellationRequested();
                    if (identity != null && _server.TimeProvider.GetUtcNow() >= identity.ExpiresAt)
                        throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The OpenAPI WebSocket credentials have expired.");
                }
                catch (UaException)
                { await UaWebSocketUpgrade.RejectAsync(client, e, HttpStatusCode.Unauthorized).ConfigureAwait(false); return; }
                catch (OperationCanceledException) when (!lifetime.IsCancellationRequested && !client.ClosedToken.IsCancellationRequested)
                { await UaWebSocketUpgrade.RejectAsync(client, e, HttpStatusCode.GatewayTimeout).ConfigureAwait(false); return; }
                catch (Exception) when (!authentication.IsCancellationRequested)
                { await UaWebSocketUpgrade.RejectAsync(client, e, HttpStatusCode.InternalServerError).ConfigureAwait(false); return; }
            }
            lifetime.Token.ThrowIfCancellationRequested();
            e.Context.Response.Headers["Sec-WebSocket-Protocol"] = selected;
            var upgraded = await session.SwitchProtocolToWebSocketAsync(autoReceive: false).ConfigureAwait(false);
            if (!upgraded.IsSuccess) throw new UaException(UaStatusCodes.BadConnectionClosed, "The JSON WebSocket upgrade failed.");
            await connection.RunAsync(session.WebSocket, identity, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested || client.ClosedToken.IsCancellationRequested) { }
        finally
        {
            try { await connection.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                lock (_gate)
                {
                    _connections.Remove(connection);
                    if (_connections.Count == 0) _drained?.TrySetResult();
                }
            }
        }
    }

    /// <summary>停止准入并排空所属升级、接收及业务；共用 TLS 宿主和调用方证书保持原所有权。</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_disposal ??= StopAsync());
    }

    /// <summary>取消认证后逐个结束真实连接，完整 HTTP 回调退出后才释放根取消源。</summary>
    private async Task StopAsync()
    {
        UaWebSocketJsonConnection[] connections;
        Task drain;
        lock (_gate)
        {
            connections = new UaWebSocketJsonConnection[_connections.Count]; _connections.CopyTo(connections);
            drain = connections.Length == 0 ? Task.CompletedTask : (_drained = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        await _shutdown.CancelAsync().ConfigureAwait(false);
        var stops = new Task[connections.Length];
        for (var index = 0; index < stops.Length; index++) stops[index] = connections[index].DisposeAsync().AsTask();
        try { await Task.WhenAll(stops).ConfigureAwait(false); await drain.ConfigureAwait(false); }
        finally { _shutdown.Dispose(); }
    }
}
