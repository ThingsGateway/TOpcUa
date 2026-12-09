using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Http.WebSockets;

namespace TGateway.OpcUa.Https;

/// <summary>一条真实 TouchSocket JSON WebSocket 的独占接收与有界关联目录，迟到响应不能接管后继请求。</summary>
internal sealed class UaWebSocketJsonPeer : IAsyncDisposable
{
    /// <summary>所有关联项、打开任务与停止状态共享短锁，锁内不执行网络操作。</summary>
    private readonly object _gate = new();

    /// <summary>真实原生拨号器，升级、TLS、掩码及帧写入全部由其处理。</summary>
    private readonly UaWebSocketConnection _socket;

    /// <summary>物理连接所属的原始地址，保留路径、查询及主机校验。</summary>
    private readonly Uri _endpoint;

    /// <summary>固定消息预算和 URI 目录供响应关联头扫描复用。</summary>
    private readonly UaHttpsTransportOptions _options;

    /// <summary>只包含仍由本连接等待的独占句柄，不保留历史或已取消请求。</summary>
    private readonly Dictionary<uint, TaskCompletionSource<byte[]>> _pending = new();

    /// <summary>关闭只取消本连接的握手、读取与等待，不影响其它 UA JSON 请求连接。</summary>
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>已释放取消源的后继请求仍可读取停止状态。</summary>
    private readonly CancellationToken _stopping;

    /// <summary>仅一个打开流程及一个接收者，停止时观察二者实际退出。</summary>
    private Task? _opening, _receiving, _disposal;

    /// <summary>致命接收错误同时结束全部原请求，不自动重放结果未知的服务。</summary>
    private Exception? _failure;

    /// <summary>创建时不联网，认证子协议只写入该独占 TLS 连接。</summary>
    internal UaWebSocketJsonPeer(Uri endpoint, string protocol, UaWebSocketClientOptions tls, UaHttpsTransportOptions options)
    {
        _endpoint = endpoint; _options = options; _socket = new(protocol, tls); _stopping = _shutdown.Token;
    }

    /// <summary>只接受实际已打开且接收者未退场的物理连接。</summary>
    internal bool Online => !_stopping.IsCancellationRequested && _socket.Online && _receiving is { IsCompleted: false };

    /// <summary>在首次实际服务期限内完成原生升级，多个等待者不会重复打开同一对象。</summary>
    internal Task OpenAsync(CancellationToken token)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            return _opening ??= OpenCoreAsync(token);
        }
    }

    /// <summary>接收任务在升级成功后立即发布，失败释放原生接收屏障并保存准确原因。</summary>
    private async Task OpenCoreAsync(CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
        try
        {
            await _socket.OpenAsync(_endpoint, linked.Token).ConfigureAwait(false);
            _receiving = ReceiveAsync();
        }
        catch (Exception error)
        {
            lock (_gate) _failure = error;
            _socket.ReleaseReceiver(); _socket.Dispose();
            throw;
        }
    }

    /// <summary>登记发生在发送之前，完整提交后的取消只退休本句柄；发送中断则关闭可能含半帧的连接。</summary>
    internal async ValueTask<byte[]> ExchangeAsync(ReadOnlyMemory<byte> body, uint handle, CancellationToken token)
    {
        TaskCompletionSource<byte[]> waiter;
        lock (_gate)
        {
            if (_failure != null) throw new UaException(UaStatusCodes.BadConnectionClosed, "The WSS JSON receive loop has ended.", _failure);
            if (!Online) throw new UaException(UaStatusCodes.BadConnectionClosed, "The WSS JSON connection is offline.");
            if (_pending.Count >= _options.MaximumPendingRequests)
                throw new UaException(UaStatusCodes.BadTooManyOperations, "The WSS JSON pending request capacity has been reached.");
            waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_pending.TryAdd(handle, waiter)) throw new UaException(UaStatusCodes.BadInvalidArgument, "The WSS wire handle is already active.");
        }
        var submitted = false;
        var delivered = false;
        try
        {
            await _socket.SendAsync(new WSDataFrame(body) { Opcode = WSDataType.Text, FIN = true }, true, token).ConfigureAwait(false);
            submitted = true;
            var bytes = await waiter.Task.WaitAsync(token).ConfigureAwait(false);
            delivered = true;
            return bytes;
        }
        catch (Exception error) when (error is not (UaException or OperationCanceledException or OutOfMemoryException))
        { throw new UaException(UaStatusCodes.BadCommunicationError, "The WSS JSON request could not complete its send.", error); }
        finally
        {
            lock (_gate)
            {
                _pending.Remove(handle);
                if (!delivered && waiter.Task.IsCompletedSuccessfully) waiter.Task.Result.AsSpan().Clear();
            }
            if (!submitted) await _shutdown.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>一个原生接收者分派完整响应，普通 Read 不会排在挂起 Publish 的响应等待之后。</summary>
    [SuppressMessage("Roslynator", "RCS1075:Avoid empty catch clause that catches System.Exception", Justification = "接收错误已交给所有在途请求，关闭握手失败仍须关闭传输并释放接收者。")]
    private async Task ReceiveAsync()
    {
        var transport = _socket.ByteTransport;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stopping, transport.ClosedToken);
        var frames = new UaWebSocketFrames(_socket, transport.Reader, false, _options.Limits.MaxMessageLength, _options.OperationTimeout);
        var status = WebSocketCloseStatus.NormalClosure;
        Exception failure = new UaException(UaStatusCodes.BadConnectionClosed, "The WSS JSON peer closed the connection.");
        try
        {
            while (await frames.ReadAsync(WSDataType.Text, linked.Token).ConfigureAwait(false) is { } bytes)
            {
                var transferred = false;
                try
                {
                    var handle = ReadHandle(bytes);
                    lock (_gate)
                        if (_pending.TryGetValue(handle, out var waiter)) transferred = waiter.TrySetResult(bytes);
                }
                finally { if (!transferred) bytes.AsSpan().Clear(); }
            }
            if (_socket.CloseStatus != default) status = _socket.CloseStatus;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (Exception error)
        {
            failure = error;
            status = error is UaException { StatusCode: UaStatusCodes.BadEncodingLimitsExceeded }
                ? WebSocketCloseStatus.MessageTooBig : WebSocketCloseStatus.ProtocolError;
        }
        finally
        {
            lock (_gate)
            {
                _failure = failure;
                foreach (var waiter in _pending.Values) waiter.TrySetException(failure);
            }
            try
            {
                if (!transport.ClosedToken.IsCancellationRequested)
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    try { await UaWebSocketFrames.CloseAsync(_socket, transport, status, deadline.Token).ConfigureAwait(false); }
                    catch (Exception) { }
                    await transport.CloseAsync("The WSS JSON receive loop ended.", CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally { _socket.ReleaseReceiver(); }
        }
    }

    /// <summary>只扫描公共响应头进行路由，完整标准类型、重复字段、尾随字节和业务状态由原生成解码器随后验证。</summary>
    private uint ReadHandle(ReadOnlySpan<byte> bytes)
    {
        var reader = new UaJsonReader(bytes, _options.JsonContext, _options.Limits);
        reader.StartObject();
        while (reader.HasProperty)
        {
            if (!reader.PropertyEquals("ResponseHeader"u8)) { reader.SkipProperty(); continue; }
            reader.ReadPropertyValue(); reader.StartObject();
            uint handle = 0;
            ulong seen = 0;
            while (reader.HasProperty)
            {
                if (!reader.PropertyEquals("RequestHandle"u8)) { reader.SkipProperty(); continue; }
                UaJsonReader.MarkField(ref seen, 0); reader.ReadPropertyValue(); handle = reader.ReadUInt32();
            }
            reader.EndObject();
            if (handle != 0) return handle;
            break;
        }
        throw new UaException(UaStatusCodes.BadDecodingError, "The WSS JSON response has no valid wire handle.");
    }

    /// <summary>重复释放等待同一次真实连接退出，不能在握手或接收尚未退出时释放取消源。</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_disposal ??= StopAsync());
    }

    /// <summary>先取消本连接再观察打开和接收任务，最后释放原生资源，原请求错误仍由各自等待项报告。</summary>
    [SuppressMessage("Roslynator", "RCS1075:Avoid empty catch clause that catches System.Exception", Justification = "握手失败由原打开任务报告，停止仍须排空接收任务并释放连接和取消源。")]
    private async Task StopAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        try { if (_opening != null) await _opening.ConfigureAwait(false); }
        catch (Exception) { }
        try { if (_receiving != null) await _receiving.ConfigureAwait(false); }
        finally
        {
            _socket.ReleaseReceiver();
            try { if (!_socket.DisposedValue) await _socket.CloseAsync("The WSS JSON owner is stopping.", CancellationToken.None).ConfigureAwait(false); }
            finally { _socket.Dispose(); _shutdown.Dispose(); }
        }
    }
}
