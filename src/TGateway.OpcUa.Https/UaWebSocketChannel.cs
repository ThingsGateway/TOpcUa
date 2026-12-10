using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

using TUtility;

using TouchSocket.Core;
using TouchSocket.Http.WebSockets;
using TouchSocket.Sockets;

namespace TGateway.OpcUa.Https;

/// <summary>将真实 WSS 字节承载交给 Foundation 等待池和 UA 核心，继承仅用于 Foundation 设备关联合同。</summary>
internal sealed class UaWebSocketChannel : TcpClientChannel, IClientChannel, IUaExternalChannel
{
    /// <summary>正常关闭只等待有限的对端确认，防止拒绝连接长期占用接纳名额。</summary>
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(1);

    /// <summary>本连接唯一根令牌，由真实关闭、宿主停机或显式释放取消。</summary>
    private readonly CancellationTokenSource _closed = new();

    /// <summary>令牌在取消源释放后仍能被已登记的等待者观察。</summary>
    private readonly CancellationToken _closedToken;

    /// <summary>完整接收、停止通知及服务器在途服务均退出后才完成。</summary>
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>帧只交给该物理连接所属的原 UA 状态机，不经额外反序列化。</summary>
    private readonly Func<IClientChannel, UaTcpMessage, ValueTask> _receive;

    /// <summary>关闭通知负责退役原客户端 Session 或排空原服务器连接。</summary>
    private readonly Func<IClientChannel, ValueTask> _stopped;

    /// <summary>主动端独占真实拨号器；接受端借用宿主连接。</summary>
    private readonly UaWebSocketConnection? _dialer;

    /// <summary>原始 WSS 地址用于 TLS 拨号与实际路径，不创建 Foundation TCP socket。</summary>
    private readonly Uri _endpoint;

    /// <summary>完整建连与未完成消息的有界期限。</summary>
    private readonly int _operationTimeout;

    /// <summary>UA 设备在连接建立前固定的分块上限，真实 WebSocket 帧解析与核心 HEL 广告使用同一值。</summary>
    private readonly int _maximumChunkLength;

    /// <summary>真实 WebSocket 与 TLS 传输必须成对发布，关闭只使用本连接资源。</summary>
    private IWebSocket? _socket;

    /// <summary>立即关闭边界直接结束原生传输，避免接收回调反向等待自身。</summary>
    private ITransport? _byteTransport;

    /// <summary>接收任务仅启动一次，Foundation 的自动重连不能创建第二个 WSS。</summary>
    private int _started;

    /// <summary>外部根生命周期只取消本连接，注册随接收任务退出释放。</summary>
    private readonly CancellationToken _lifetime;

    /// <summary>真实关闭只执行一次，重入关闭共享同一个取消和传输结束结果。</summary>
    private readonly object _closeGate = new();

    /// <summary>接收回调及外部拥有者不能重复关闭或提前释放正在执行的取消回调。</summary>
    private Task? _closing;

    /// <summary>停止读取与结束底层传输分开，同一取消任务保证关闭帧发送前不抢先断开 TLS。</summary>
    private Task? _canceling;

    /// <summary>最终错误已进入 WS 关闭握手，原接收循环继续读取确认后再结束 TLS。</summary>
    private int _finishing;

    /// <summary>构造有界通道合同，不在构造时联网；等待池仍由 Foundation 持有。</summary>
    internal UaWebSocketChannel(Uri endpoint, int operationTimeout, Func<IClientChannel, UaTcpMessage, ValueTask> receive,
        Func<IClientChannel, ValueTask> stopped, UaWebSocketConnection? dialer = null, CancellationToken lifetime = default,
        int maximumChunkLength = UaTcpDevice.DefaultMaximumChunkLength)
        : base(new ChannelOptions { ChannelType = ChannelTypeEnum.TcpClient, MaxConcurrentCount = 128,
            RemoteUrl = endpoint.AbsoluteUri, ConnectTimeout = operationTimeout })
    {
        _endpoint = endpoint; _operationTimeout = operationTimeout; _receive = receive; _stopped = stopped; _dialer = dialer;
        _maximumChunkLength = maximumChunkLength;
        _closedToken = _closed.Token; _lifetime = lifetime;
    }

    /// <summary>在线状态必须同时来自真实 WS、TLS 与本连接生命周期。</summary>
    public override bool Online => !_closedToken.IsCancellationRequested && _socket?.Online == true && _byteTransport?.ClosedToken.IsCancellationRequested == false;

    /// <summary>与此 WebSocket 通道同寿命的关闭令牌，供等待中的 UA 请求观察连接退出。</summary>
    public new CancellationToken ClosedToken => _closedToken;

    /// <summary>完整退出供宿主在释放借用的 TLS 连接前等待。</summary>
    internal Task Completion => _completed.Task;

    /// <summary>最终 UA 错误与 WS 关闭帧按序排空，对端确认仍由唯一接收循环消费。</summary>
    async ValueTask IUaExternalChannel.CompleteSendAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _finishing, 1);
        try
        {
            await UaWebSocketFrames.CloseAsync(_socket!, _byteTransport!, WebSocketCloseStatus.NormalClosure, cancellationToken).ConfigureAwait(false);
            _closed.CancelAfter(CloseTimeout);
        }
        catch
        {
            Volatile.Write(ref _finishing, 0);
            throw;
        }
    }

    /// <summary>升级前即绑定真实 TLS，使停机可以中断尚未完成的 HTTP 101 发送。</summary>
    internal void BindAcceptedTransport(ITransport transport)
    {
        if (_dialer != null || _byteTransport != null) throw new InvalidOperationException("The accepted TLS transport was already bound.");
        _byteTransport = transport;
    }

    /// <summary>HTTP 升级未能启动接收时也发布完整退场，停止者不会遗留未完成的许可。</summary>
    internal void CompleteAcceptedUpgrade()
    {
        if (Volatile.Read(ref _started) == 0)
        {
            _closed.Dispose();
            _completed.TrySetResult();
        }
    }

    /// <summary>只由 UA 核心在所有权交接后调用，原生握手与读循环属于同一个连接。</summary>
    public override async Task ConnectAsync(CancellationToken token)
    {
        if (_dialer == null || Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("The WebSocket channel can only be connected once by its owner.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token, _closedToken);
        budget.CancelAfter(_operationTimeout);
        try
        {
            await _dialer.OpenAsync(_endpoint, budget.Token).ConfigureAwait(false);
            _socket = _dialer;
            _byteTransport = _dialer.ByteTransport;
            _ = RunAsync(server: false);
        }
        catch
        {
            await ((IUaExternalChannel)this).CloseTransportAsync("The UA WebSocket handshake failed.").ConfigureAwait(false);
            _dialer.ReleaseReceiver();
            _dialer.Dispose();
            _closed.Dispose();
            _completed.TrySetResult();
            throw;
        }
    }

    /// <summary>接受端已经通过 TLS 与 HTTP 升级，直接交付原始管线并等待完整退出。</summary>
    internal Task RunAcceptedAsync(IWebSocket socket, ITransport transport)
    {
        if (_dialer != null || Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("The accepted WebSocket channel was already started.");
        _socket = socket; _byteTransport = transport;
        return RunAsync(server: true);
    }

    /// <summary>单消息一分块；关闭帧由原生发送并先排空，再结束本物理连接，关闭所有权不交给额外调度。</summary>
    [SuppressMessage("Roslynator", "RCS1075:Avoid empty catch clause that catches System.Exception", Justification = "接收错误已转换为关闭状态，错误通知或关闭握手失败仍须继续关闭传输并通知资源退场。")]
    private async Task RunAsync(bool server)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_closedToken, _byteTransport!.ClosedToken, _lifetime);
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        opening.CancelAfter(_operationTimeout);
        var frames = new UaWebSocketFrames(_socket!, _byteTransport.Reader, server, _maximumChunkLength,
            TimeSpan.FromMilliseconds(_operationTimeout));
        var opened = false;
        var closeStatus = WebSocketCloseStatus.NormalClosure;
        try
        {
            while (true)
            {
                var bytes = await frames.ReadAsync(WSDataType.Binary, opened ? linked.Token : opening.Token).ConfigureAwait(false);
                if (bytes == null)
                {
                    if (_socket!.CloseStatus != default) closeStatus = _socket.CloseStatus;
                    break;
                }
                if (Volatile.Read(ref _finishing) != 0)
                    throw new UaException(UaStatusCodes.BadTcpMessageTypeInvalid, "The WebSocket peer sent data after the connection was rejected.");
                var header = UaTcpHeader.Read(bytes, _maximumChunkLength);
                if (header.Length != bytes.Length)
                    throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "A UACP WebSocket message must contain exactly one complete UA chunk.");
                await _receive(this, new UaTcpMessage(header, bytes)).ConfigureAwait(false);
                if (!opened && header.Type == UaTcpMessageType.Open)
                {
                    opened = true;
                    opening.CancelAfter(Timeout.InfiniteTimeSpan);
                }
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || opening.IsCancellationRequested) { }
        catch (Exception error)
        {
            closeStatus = error is UaException { StatusCode: UaStatusCodes.BadEncodingLimitsExceeded or UaStatusCodes.BadTcpMessageTooLarge }
                ? WebSocketCloseStatus.MessageTooBig : WebSocketCloseStatus.ProtocolError;
            try { await _receive(this, new UaTcpMessage { Exception = error, ErrorMessage = error.Message, OperCode = -1 }).ConfigureAwait(false); }
            catch (Exception) { }
        }
        finally
        {
            try
            {
                var finishing = Interlocked.Exchange(ref _finishing, 0) != 0;
                if (!finishing && !_byteTransport.ClosedToken.IsCancellationRequested)
                {
                    using var farewell = new CancellationTokenSource(CloseTimeout);
                    try
                    {
                        await UaWebSocketFrames.CloseAsync(_socket!, _byteTransport, closeStatus, farewell.Token).ConfigureAwait(false);
                    }
                    catch (Exception) { }
                }
                await ((IUaExternalChannel)this).CloseTransportAsync("The UA WebSocket receive loop ended.").ConfigureAwait(false);
                await _stopped(this).ConfigureAwait(false);
            }
            catch (Exception error) { _completed.TrySetException(error); }
            finally
            {
                _dialer?.ReleaseReceiver();
                _closed.Dispose();
                _completed.TrySetResult();
            }
        }
    }

    /// <summary>原 UASC 发送门保持序号与分块顺序，原生 WS 发送锁负责实际帧写入。</summary>
    public override Task SendAsync(ReadOnlyMemory<byte> memory, CancellationToken cancellationToken = default)
        => ((IUaExternalChannel)this).SendFrameAsync(memory, cancellationToken).AsTask();

    /// <summary>分段输入仅在确有多段时物化，不把多条 UACP 分块拼成一条 WS 消息。</summary>
    public override Task SendAsync(ReadOnlySequence<byte> sequence, CancellationToken cancellationToken = default)
        => SendAsync(sequence.IsSingleSegment ? sequence.First : sequence.ToArray(), cancellationToken);

    /// <summary>该通道只接收 UA 核心已构建的完整字节，拒绝旁路 Foundation 消息构包。</summary>
    public override Task SendAsync(IRequestInfo requestInfo, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("The UA WebSocket channel accepts complete UACP byte chunks only.");

    /// <summary>仅借用完整分块到发送完成，保留取消和实际断线，不创建虚假的 TCP 发送结果。</summary>
    async ValueTask IUaExternalChannel.SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Online) throw new UaException(UaStatusCodes.BadSecureChannelClosed, "The UA WebSocket is offline.");
        var header = UaTcpHeader.Read(frame.Span, _maximumChunkLength);
        if (header.Length != frame.Length) throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "The outgoing UACP chunk length is invalid.");
        var message = new WSDataFrame(frame) { Opcode = WSDataType.Binary, FIN = true };
        await _socket!.SendAsync(message, true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>先取消实际读写再结束传输；此边界从不等待当前接收任务或所属 HTTP 回调。</summary>
    ValueTask IUaExternalChannel.CloseTransportAsync(string reason)
    {
        if (Volatile.Read(ref _finishing) != 0 && !_closedToken.IsCancellationRequested)
            return ValueTask.CompletedTask;
        lock (_closeGate) return new(_closing ??= CloseCoreAsync(reason));
    }

    /// <summary>所有关闭调用共享真实取消的完成任务，不让后继释放越过仍在执行的根回调。</summary>
    private async Task CloseCoreAsync(string reason)
    {
        await CancelReceiveAsync().ConfigureAwait(false);
        WaitHandlePool.CancelAll();
        if (_byteTransport != null) await _byteTransport.CloseAsync(reason, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>所有停止者共享取消结果，取消源释放后重复关闭仍不访问已释放对象。</summary>
    private Task CancelReceiveAsync()
    {
        lock (_closeGate) return _canceling ??= _closed.CancelAsync();
    }

    /// <summary>外部拥有者先结束接收并等待原生关闭帧排空；未开始接收的升级直接中断实际 TLS。</summary>
    public override async Task<Result> CloseAsync(string msg, CancellationToken token)
    {
        await CancelReceiveAsync().ConfigureAwait(false);
        if (Volatile.Read(ref _started) != 0) await Completion.WaitAsync(token).ConfigureAwait(false);
        else await ((IUaExternalChannel)this).CloseTransportAsync(msg).ConfigureAwait(false);
        if (_dialer is { DisposedValue: false }) return await _dialer.CloseAsync(msg, token).ConfigureAwait(false);
        return Result.Success;
    }

    /// <summary>正常拥有者已等待 CloseAsync；异常释放仍立即取消本连接并回收独占拨号器及 Foundation 等待池。</summary>
    protected override void SafetyDispose(bool disposing)
    {
        if (disposing)
        {
            if (!_closedToken.IsCancellationRequested) _closed.Cancel();
            _dialer?.Dispose();
            ((ChannelOptions)ChannelOptions).Dispose();
        }
        base.SafetyDispose(disposing);
    }
}
