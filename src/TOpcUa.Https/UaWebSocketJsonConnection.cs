using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

using TouchSocket.Http.WebSockets;
using TouchSocket.Sockets;

namespace TOpcUa.Https;

/// <summary>一条接受端 JSON WebSocket 的认证、完整消息并发及在途退场，服务仍进入原生成分派。</summary>
internal sealed class UaWebSocketJsonConnection : IAsyncDisposable
{
    /// <summary>RFC 6455 暂时资源不足状态，不能用正常关闭隐藏并发或累计字节限额。</summary>
    private const WebSocketCloseStatus TryAgainLater = (WebSocketCloseStatus)1013;

    /// <summary>原服务入口同时拥有真实 Session、授权和标准 Cancel 的请求目录。</summary>
    private readonly UaHttpsServerTransport _messages;

    /// <summary>实际 TLS 会话提供公共客户端叶与网络地址，不相信请求正文自述的传输身份。</summary>
    private readonly UaHttpsSessionClient _session;

    /// <summary>独占同一原生管线，预检和真正 WS 读取不会分别消费不同连接。</summary>
    private readonly ITransport _transport;

    /// <summary>固定连接与消息预算，不从客户端请求头选择并发上限。</summary>
    private readonly UaWebSocketJsonEndpointOptions _options;

    /// <summary>准确凭据时钟沿用服务器，不修改系统时间。</summary>
    private readonly TimeProvider _clock;

    /// <summary>本连接停止和升级前中断共用一个根令牌。</summary>
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>取消源释放后迟到停止仍观察原令牌状态。</summary>
    private readonly CancellationToken _stopping;

    /// <summary>真实接收和全部已准入服务退出后才发布完成。</summary>
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>重复取消与释放共享结果，不与升级切换交错释放根令牌。</summary>
    private readonly object _gate = new();

    /// <summary>取消和释放分别保存同一次完成结果。</summary>
    private Task? _canceling, _disposal;

    /// <summary>只允许唯一接收者；未开始的升级连接由停止直接中断 TLS。</summary>
    private bool _started;

    /// <summary>原始请求和等待发送的响应共同占用同一字节预算，完成清零后立即归还。</summary>
    private int _retained;

    /// <summary>并行业务在响应准入时超额也须让唯一接收者发送准确的资源不足关闭状态。</summary>
    private bool _capacityExceeded;

    /// <summary>升级前登记真实 TLS，认证阻塞时也能从根停止撤销本连接。</summary>
    internal UaWebSocketJsonConnection(UaHttpsServerTransport messages, UaHttpsSessionClient session,
        UaWebSocketJsonEndpointOptions options, TimeProvider clock)
    {
        _messages = messages; _session = session; _transport = session.WebSocketTransport; _options = options; _clock = clock;
        _stopping = _shutdown.Token;
    }

    /// <summary>升级认证与真实收发均绑定此连接的根生命周期。</summary>
    internal CancellationToken Stopping => _stopping;

    /// <summary>OpenAPI 并发分派完整消息，UAJSON 顺序处理；所有原始正文及在途任务都有固定预算和退出所有者。</summary>
    [SuppressMessage("Roslynator", "RCS1075:Avoid empty catch clause that catches System.Exception", Justification = "退出阶段必须排空在途请求并关闭传输，请求失败或关闭帧发送失败不能中断资源释放。")]
    internal async Task RunAsync(IWebSocket socket, UaSessionlessIdentity? identity, CancellationToken lifetime)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            if (_started) throw new InvalidOperationException("The JSON WebSocket receiver was already started.");
            _started = true;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stopping, lifetime, _transport.ClosedToken);
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        opening.CancelAfter(_options.OperationTimeout);
        var watch = identity == null ? Task.CompletedTask : WatchExpiryAsync(identity, linked.Token);
        var requests = new List<UaWebSocketJsonWork>();
        var frames = new UaWebSocketFrames(socket, _transport.Reader, true, _options.Transport.Limits.MaxMessageLength,
            TimeSpan.FromMilliseconds(_options.OperationTimeout));
        var status = WebSocketCloseStatus.NormalClosure;
        var opened = false;
        try
        {
            while (true)
            {
                var bytes = await frames.ReadAsync(WSDataType.Text, opened ? linked.Token : opening.Token).ConfigureAwait(false);
                if (bytes == null) { if (socket.CloseStatus != default) status = socket.CloseStatus; break; }
                opened = true; opening.CancelAfter(Timeout.InfiniteTimeSpan);
                var admitted = false;
                try
                {
                    for (var index = requests.Count - 1; index >= 0; index--)
                        if (requests[index].Task.IsCompleted)
                        {
                            await requests[index].Task.ConfigureAwait(false);
                            requests.RemoveAt(index);
                        }
                    if (identity != null && _clock.GetUtcNow() >= identity.ExpiresAt)
                    { status = WebSocketCloseStatus.PolicyViolation; break; }
                    if (requests.Count >= _options.MaximumPendingMessages)
                    { status = TryAgainLater; break; }
                    var handle = _messages.ReadJsonRequestHandle(bytes);
                    foreach (var pending in requests)
                        if (pending.Handle == handle)
                            throw new UaException(UaStatusCodes.BadInvalidArgument, "A JSON WebSocket wire handle is already pending.");
                    if (!TryRetain(bytes.Length)) { status = TryAgainLater; break; }
                    var work = ProcessAsync(bytes, socket, identity, linked.Token);
                    admitted = true;
                    if (_options.SubProtocol == UaWebSocketProfiles.UaJsonSubProtocol) await work.ConfigureAwait(false);
                    else requests.Add(new(handle, work));
                }
                finally { if (!admitted) bytes.AsSpan().Clear(); }
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || opening.IsCancellationRequested)
        { if (identity != null && _clock.GetUtcNow() >= identity.ExpiresAt) status = WebSocketCloseStatus.PolicyViolation; }
        catch (Exception error)
        {
            status = error is UaException { StatusCode: UaStatusCodes.BadEncodingLimitsExceeded }
                ? WebSocketCloseStatus.MessageTooBig : WebSocketCloseStatus.ProtocolError;
        }
        finally
        {
            try
            {
                await CancelAsync().ConfigureAwait(false);
                try
                {
                    var pending = new Task[requests.Count];
                    for (var index = 0; index < pending.Length; index++) pending[index] = requests[index].Task;
                    await Task.WhenAll(pending).ConfigureAwait(false);
                }
                catch (Exception) { }
                await watch.ConfigureAwait(false);
                lock (_gate) if (_capacityExceeded) status = TryAgainLater;
                if (!_transport.ClosedToken.IsCancellationRequested)
                {
                    using var farewell = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    try { await UaWebSocketFrames.CloseAsync(socket, _transport, status, farewell.Token).ConfigureAwait(false); }
                    catch (Exception) { }
                    await _transport.CloseAsync("The WSS JSON receiver ended.", CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally { _completed.TrySetResult(); }
        }
    }

    /// <summary>只借用本消息正文到服务与发送全部完成；错误仍以准确生成 ServiceFault 返回原线句柄。</summary>
    private async Task ProcessAsync(byte[] bytes, IWebSocket socket, UaSessionlessIdentity? identity, CancellationToken token)
    {
        try
        {
            try
            {
                await _messages.ProcessMessageAsync(bytes,
                    (response, cancellation) => SendResponseAsync(socket, response, cancellation),
                    _session.TlsClientCertificate, token,
                    new(_session.IP, identity == null ? null : _ => ValueTask.FromResult<UaSessionlessIdentity?>(identity))
                    { TlsServerCertificate = _session.TlsServerCertificate }).ConfigureAwait(false);
            }
            catch (UaException error) when (!token.IsCancellationRequested)
            {
                var fault = new ServiceFault
                {
                    ResponseHeader = new()
                    {
                        RequestHandle = _messages.ReadJsonRequestHandle(bytes),
                        Timestamp = _clock.GetUtcNow().UtcDateTime,
                        ServiceResult = error.StatusCode
                    }
                };
                var response = _messages.EncodeResponse(fault, _options.Transport.Limits);
                try { await SendResponseAsync(socket, response, token).ConfigureAwait(false); }
                finally { response.AsSpan().Clear(); }
            }
        }
        finally { bytes.AsSpan().Clear(); Release(bytes.Length); }
    }

    /// <summary>完整编码响应在交给原生发送前取得累计许可，超额中止本连接全部在途业务且不累积等待队列。</summary>
    private async ValueTask SendResponseAsync(IWebSocket socket, ReadOnlyMemory<byte> response, CancellationToken token)
    {
        if (!TryRetain(response.Length))
        {
            await CancelAsync().ConfigureAwait(false);
            throw new UaException(UaStatusCodes.BadServerTooBusy, "The WSS JSON retained response budget has been reached.");
        }
        try { await socket.SendAsync(new WSDataFrame(response) { Opcode = WSDataType.Text, FIN = true }, true, token).ConfigureAwait(false); }
        finally { Release(response.Length); }
    }

    /// <summary>实际正文共用连接短锁，响应任务和唯一接收者不能各自计算出互相遗漏的剩余预算。</summary>
    private bool TryRetain(int length)
    {
        lock (_gate)
        {
            if (length > _options.MaximumRetainedMessageBytes - _retained) { _capacityExceeded = true; return false; }
            _retained += length; return true;
        }
    }

    /// <summary>只归还本消息已经取得的字节许可，原始请求和独占响应分别拥有自己的释放边界。</summary>
    private void Release(int length)
    {
        lock (_gate) _retained -= length;
    }

    /// <summary>连接凭据期限是实际接收的超时竞争；普通异步等待使用同一时钟，并在连接退出时取消及等待。</summary>
    private async Task WatchExpiryAsync(UaSessionlessIdentity identity, CancellationToken token)
    {
        try
        {
            while (true)
            {
                var remaining = identity.ExpiresAt - _clock.GetUtcNow();
                if (remaining <= TimeSpan.Zero) break;
                await Task.Delay(remaining < TimeSpan.FromMilliseconds(int.MaxValue) ? remaining : TimeSpan.FromMilliseconds(int.MaxValue), _clock, token).ConfigureAwait(false);
            }
            await CancelAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    /// <summary>取消结果共享到所有停止者，不让根令牌释放越过在途取消回调。</summary>
    private Task CancelAsync()
    {
        lock (_gate) return _canceling ??= _shutdown.CancelAsync();
    }

    /// <summary>唯一停止者等待真实接收退出；升级前停止直接结束 TLS 以解除原生 101 写入。</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_disposal ??= StopAsync());
    }

    /// <summary>根取消源晚于全部业务退出释放，重复释放只观察已保存的完成任务。</summary>
    private async Task StopAsync()
    {
        await CancelAsync().ConfigureAwait(false);
        bool started;
        lock (_gate) started = _started;
        try
        {
            if (started) await _completed.Task.ConfigureAwait(false);
            else await _transport.CloseAsync("The JSON WebSocket upgrade was stopped.", CancellationToken.None).ConfigureAwait(false);
        }
        finally { _shutdown.Dispose(); }
    }
}

/// <summary>一个在途消息的原句柄、保留字节与完成任务，仅由唯一接收者维护。</summary>
/// <param name="Handle">该物理连接内尚未退休的线句柄。</param>
/// <param name="Task">服务、响应和正文清零的全部完成结果。</param>
internal readonly record struct UaWebSocketJsonWork(uint Handle, Task Task);
