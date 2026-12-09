using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Https;

/// <summary>JSON 单次连接与 OpenAPI 多路复用共用真实拨号所有权；失败调用不重放，后继调用可建立新物理连接。</summary>
internal sealed class UaWebSocketJsonExchange : IAsyncDisposable
{
    /// <summary>连接目录和停止共享短锁，网络与接收排空均在锁外执行。</summary>
    private readonly object _gate = new();

    /// <summary>多个 OpenAPI 首请求只建立一条实际连接，等待仍受各自总期限约束。</summary>
    private readonly SemaphoreSlim _opening = new(1, 1);

    /// <summary>全部已登记物理连接包括正在握手的实例，停止不能遗漏取消中的新连接。</summary>
    private readonly HashSet<UaWebSocketJsonPeer> _peers = new();

    /// <summary>保持原始地址及固定传输配置，子协议只由构造时选择。</summary>
    private readonly Uri _endpoint;

    /// <summary>TLS 证书继续由宿主拥有，连接仅借用固定配置。</summary>
    private readonly UaWebSocketClientOptions _tls;

    /// <summary>消息预算和编码目录在所有认证代次保持一致。</summary>
    private readonly UaHttpsTransportOptions _options;

    /// <summary>OpenAPI bearer 只进入真实升级头，不写日志或业务正文。</summary>
    private readonly string _protocol;

    /// <summary>UAJSON 每请求新连接，OpenAPI 的一个接收者按独占线句柄多路复用。</summary>
    private readonly bool _multiplex;

    /// <summary>全客户端递增且不回绕的线句柄，管理与各 Session 共用同一来源。</summary>
    private long _handle;

    /// <summary>只持有当前 OpenAPI 物理连接；退场实例从目录回收。</summary>
    private UaWebSocketJsonPeer? _current;

    /// <summary>停止后不能再登记、拨号或发送新请求。</summary>
    private bool _stopped;

    /// <summary>所有重复释放观察同一次完整连接排空。</summary>
    private Task? _disposal;

    /// <summary>验证准确映射和可选 bearer，传输编码及 Session 仍由原消息运行时负责。</summary>
    internal UaWebSocketJsonExchange(Uri endpoint, UaHttpsTransportOptions options, UaWebSocketClientOptions? tls, string protocol, string? bearerToken)
    {
        if (protocol is not (UaWebSocketProfiles.UaJsonSubProtocol or UaWebSocketProfiles.OpenApiSubProtocol)
            || bearerToken != null && (protocol != UaWebSocketProfiles.OpenApiSubProtocol || !UaWebSocketUpgrade.ValidToken(bearerToken)))
            throw new ArgumentException("The JSON WebSocket subprotocol or bearer token is invalid.", nameof(protocol));
        _endpoint = endpoint; _options = options; _tls = tls ?? new(); _multiplex = protocol == UaWebSocketProfiles.OpenApiSubProtocol;
        _protocol = bearerToken == null ? protocol : UaWebSocketProfiles.OpenApiBearerPrefix + bearerToken;
    }

    /// <summary>准确 profile 用于发现和 Session 激活，不能以 HTTPS profile 代替 WSS。</summary>
    internal string Profile => _multiplex ? UaWebSocketProfiles.OpenApiTransport : UaWebSocketProfiles.UaJsonTransport;

    /// <summary>线句柄不因认证代次或物理重连而复用，耗尽后明确拒绝而不发生 ABA 关联。</summary>
    internal uint NextHandle()
    {
        var value = Interlocked.Increment(ref _handle);
        if (value > uint.MaxValue) throw new UaException(UaStatusCodes.BadTooManyOperations, "The WSS wire handle space is exhausted.");
        return (uint)value;
    }

    /// <summary>认证代次只改变请求头，各消息传输借用同一原生交换及全客户端句柄来源。</summary>
    internal UaHttpsTransport CreateTransport(UaNodeId authentication, UaHttpsTransportOptions options)
        => new(_endpoint, ExchangeAsync, NextHandle, options with { AuthenticationToken = authentication });

    /// <summary>单次 UAJSON 拥有独立连接，多路复用只重建已终止连接，不重发正在失败的请求。</summary>
    private async ValueTask<byte[]> ExchangeAsync(ReadOnlyMemory<byte> body, RequestHeader header, bool cancelable, CancellationToken token)
    {
        UaWebSocketJsonPeer peer;
        if (_multiplex)
        {
            await _opening.WaitAsync(token).ConfigureAwait(false);
            try
            {
                lock (_gate) ObjectDisposedException.ThrowIf(_stopped, this);
                if (_current is { Online: false } prior)
                {
                    await prior.DisposeAsync().ConfigureAwait(false);
                    lock (_gate) _peers.Remove(prior);
                    _current = null;
                }
                if (_current == null)
                {
                    peer = RegisterPeer();
                    try { await peer.OpenAsync(token).ConfigureAwait(false); _current = peer; }
                    catch { await RemovePeerAsync(peer).ConfigureAwait(false); throw; }
                }
                else peer = _current;
            }
            finally { _opening.Release(); }
            try { return await peer.ExchangeAsync(body, header.RequestHandle, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (cancelable && !header.AuthenticationToken.IsNull && peer.Online)
                    await CancelSubmittedAsync(peer, header).ConfigureAwait(false);
                throw;
            }
        }
        peer = RegisterPeer();
        try
        {
            await peer.OpenAsync(token).ConfigureAwait(false);
            return await peer.ExchangeAsync(body, header.RequestHandle, token).ConfigureAwait(false);
        }
        finally { await RemovePeerAsync(peer).ConfigureAwait(false); }
    }

    /// <summary>OpenAPI 完整提交后的本地取消尝试标准 Cancel，固定原认证和物理连接；失败不覆盖原取消或重放业务。</summary>
    [SuppressMessage("Roslynator", "RCS1075:Avoid empty catch clause that catches System.Exception", Justification = "标准 Cancel 是有时限的尽力操作，发送失败不能覆盖调用方原有的取消结果。")]
    private async ValueTask CancelSubmittedAsync(UaWebSocketJsonPeer peer, RequestHeader original)
    {
        var timeout = _options.OperationTimeout < TimeSpan.FromSeconds(1) ? _options.OperationTimeout : TimeSpan.FromSeconds(1);
        using var deadline = new CancellationTokenSource(timeout, _options.TimeProvider);
        await using var messages = new UaHttpsTransport(_endpoint,
            (body, header, _, token) => peer.ExchangeAsync(body, header.RequestHandle, token), NextHandle,
            _options with { AuthenticationToken = original.AuthenticationToken, OperationTimeout = timeout });
        try { await messages.CancelAsync(new() { RequestHandle = original.RequestHandle }, deadline.Token).ConfigureAwait(false); }
        catch (Exception) { }
    }

    /// <summary>登记早于握手，停止和新连接争用同一状态边界。</summary>
    private UaWebSocketJsonPeer RegisterPeer()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            var peer = new UaWebSocketJsonPeer(_endpoint, _protocol, _tls, _options);
            _peers.Add(peer); return peer;
        }
    }

    /// <summary>握手失败和单请求完成都先排空真实连接，再撤销拥有者登记。</summary>
    private async ValueTask RemovePeerAsync(UaWebSocketJsonPeer peer)
    {
        try { await peer.DisposeAsync().ConfigureAwait(false); }
        finally { lock (_gate) _peers.Remove(peer); }
    }

    /// <summary>停止先关闭准入；调用方先排空消息运行时，再释放本独占网络拥有者。</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _stopped = true;
            return new(_disposal ??= StopAsync());
        }
    }

    /// <summary>每条连接独立取消和排空，失败也等待其余连接完成，不遗留原生接收任务。</summary>
    private async Task StopAsync()
    {
        UaWebSocketJsonPeer[] peers;
        lock (_gate) { peers = new UaWebSocketJsonPeer[_peers.Count]; _peers.CopyTo(peers); }
        var stops = new Task[peers.Length];
        for (var index = 0; index < peers.Length; index++) stops[index] = peers[index].DisposeAsync().AsTask();
        try { await Task.WhenAll(stops).ConfigureAwait(false); }
        finally { lock (_gate) _peers.Clear(); _opening.Dispose(); }
    }
}
