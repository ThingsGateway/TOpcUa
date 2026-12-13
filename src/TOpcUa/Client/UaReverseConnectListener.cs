using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

using TUtility;

namespace TOpcUa;

/// <summary>
/// 反向监听器只将匹配的RHE交给显式等待者；TCP或外部原生WSS须存活至所接纳客户端全部结束。
/// </summary>
public sealed class UaReverseConnectListener : SafetyDestructionAsyncDisposableObject, IUaChannelHandler
{
    /// <summary>当前监听器拥有的 TCP 入口，已交接客户端仍借用其接受连接。</summary>
    public IUaChannel? Channel { get; private set; }

    /// <summary>接受流的本地分块上限，交接后仍按此物理能力协商。</summary>
    public int MaximumChunkLength
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, UaTcpHeader.MinimumChunkLength);
            field = value;
        }
    } = UaTcpHeader.DefaultMaximumChunkLength;

    /// <summary>
    /// 等待者、尚未发送RHE的连接和停止接纳共用冷路径锁，不在锁内等待网络。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>
    /// 监听建立与释放不能交错，停机取消可中断尚未完成的启动。
    /// </summary>
    private readonly SemaphoreSlim _listenerGate = new(1, 1);

    /// <summary>
    /// 只保留已登记的有界等待者，不缓存无消费者的反向服务器连接。
    /// </summary>
    private readonly List<UaReverseConnectWaiter> _waiters = new();

    /// <summary>
    /// 等待首次RHE的物理连接及其单调建连时刻，交接后不再由握手期限回收。
    /// </summary>
    private readonly Dictionary<IClientChannel, long> _pending = new();

    /// <summary>
    /// 监听服务先于接受会话回调消费帧，交接后路由至实际客户端。
    /// </summary>
    private readonly ConcurrentDictionary<IClientChannel, UaClient> _clients = new();

    /// <summary>
    /// 停机令牌仅属于本监听器及其维护任务。
    /// </summary>
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>
    /// 显式监听配置和真实TCP服务由本实例拥有。
    /// </summary>
    private ChannelOptions? _options;

    /// <summary>
    /// 已交接的连接仍由该TCP服务承载，监听器释放会关闭这些连接。
    /// </summary>
    private TcpServiceChannel<TcpSessionClientChannel>? _listener;

    /// <summary>外部WSS入口的实际拥有者，根停机必须连同尚未收到RHE的升级一起排空。</summary>
    private IAsyncDisposable? _external;

    /// <summary>
    /// 单个非重入任务清理未发送RHE的连接，不为每个连接分配定时器。
    /// </summary>
    private TimerX? _timer;

    /// <summary>
    /// 开始关闭后不能登记等待者或交接新的客户端。
    /// </summary>
    private bool _stopping;

    /// <summary>
    /// 物理连接及同时登记等待者各自的容量上限。
    /// </summary>
    public int MaximumConnections { get; init; } = 256;

    /// <summary>
    /// 接受TCP后等待RHE的预算，单位毫秒，后续HEL/OPN由客户端操作预算约束。
    /// </summary>
    public int HandshakeTimeout { get; init; } = 10000;

    /// <summary>
    /// 握手期限使用单调时钟，默认与普通客户端相同。
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// 当前显式监听地址，启动失败或释放后为空。
    /// </summary>
    public Uri? Endpoint { get; private set; }

    /// <summary>外部原生入口借用根取消令牌，不能让握手越过本监听器的停机边界。</summary>
    public CancellationToken ShutdownToken => _shutdown.Token;

    /// <summary>
    /// 先固定容量及地址，再启动有界监听；重复启动和已停止实例明确拒绝。
    /// </summary>
    /// <remarks>重复启动保留已有监听；启动失败释放本次资源，允许在故障解除后重试。</remarks>
    public async ValueTask StartAsync(string listenerUrl, CancellationToken cancellationToken = default)
    {
        var endpoint = new Uri(listenerUrl, UriKind.Absolute);
        if (endpoint.Scheme != "opc.tcp" || endpoint.Port < 1)
            throw new ArgumentException("Expected an opc.tcp listener with a port.", nameof(listenerUrl));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumConnections, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(HandshakeTimeout, 1);
        ArgumentNullException.ThrowIfNull(TimeProvider);
        await _listenerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_stopping, this);
                if (_options != null || _external != null) throw new InvalidOperationException("The reverse listener already owns a transport.");
            }
            try
            {
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
                _options = new ChannelOptions
                {
                    MaximumChunkLength = MaximumChunkLength,
                    BindUrl = $"tcp://{endpoint.Host}:{endpoint.Port}",
                    MaxClientCount = MaximumConnections
                };
                _listener = _options.CreateListener(this);
                Channel = _listener;
                await _listener.SetupAsync(_options.Config).ConfigureAwait(false);
                await _listener.StartAsync(startup.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    startup.Token.ThrowIfCancellationRequested();
                    Endpoint = endpoint;
                    _timer = new TimerX(SweepAsync, null, Math.Min(HandshakeTimeout, 1000), Math.Min(HandshakeTimeout, 1000));
                }
            }
            catch
            {
                _listener?.Dispose();
                _listener = null;
                _options?.Dispose();
                _options = null;
                Endpoint = null;
                throw;
            }
        }
        finally { _listenerGate.Release(); }
    }

    /// <summary>安装实际WSS入口而不创建第二个TCP监听；原生连接自带首消息期限，等待者仍复用同一精确配对目录。</summary>
    public async ValueTask StartExternalAsync(Uri endpoint, IAsyncDisposable listener, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumConnections, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(HandshakeTimeout, 1);
        ArgumentNullException.ThrowIfNull(TimeProvider);
        await _listenerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_stopping, this);
                if (_options != null || _external != null) throw new InvalidOperationException("The reverse listener already owns a transport.");
                _external = listener; Endpoint = endpoint;
            }
        }
        finally { _listenerGate.Release(); }
    }

    /// <summary>完整升级之前登记真实连接，首帧只能是RHE，不能直接以普通HEL占用客户端。</summary>
    public void AcceptExternalChannel(IClientChannel channel)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            _pending.Add(channel, TimeProvider.GetTimestamp());
        }
    }

    /// <summary>原生WSS只改变字节承载，RHE配对和交接后的帧都复用原监听及客户端状态机。</summary>
    public ValueTask ReceiveExternalFrameAsync(IClientChannel channel, UaTcpMessage message) => OnFrameAsync(channel, message);

    /// <summary>外部通道接收退出时，在撤销路由前通知实际客户端退役认证。</summary>
    public async ValueTask ExternalChannelStoppedAsync(IClientChannel channel)
    {
        if (_clients.TryGetValue(channel, out var client)) await client.ExternalChannelStoppedAsync(channel).ConfigureAwait(false);
        ChannelStopped(channel);
    }

    /// <summary>
    /// 网络等待在锁外执行，取消与交接竞争时客户端负责回收已经取得的通道。
    /// </summary>
    internal async ValueTask<IClientChannel> WaitAsync(UaClient client, string serverUri, Uri endpoint, CancellationToken cancellationToken)
    {
        var waiter = new UaReverseConnectWaiter(client, serverUri, endpoint);
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (Endpoint == null) throw new InvalidOperationException("The reverse listener is not started.");
            if (_waiters.Count >= MaximumConnections)
                throw new UaException(UaStatusCodes.BadTcpServerTooBusy, "The reverse listener wait capacity has been reached.");
            _waiters.Add(waiter);
        }
        try { return await waiter.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false); }
        finally
        {
            lock (_gate) _waiters.Remove(waiter);
        }
    }

    /// <summary>
    /// 首次TCP接入只记录期限，不将未验证RHE的连接交给业务客户端。
    /// </summary>
    ValueTask IUaChannelHandler.ChannelStartedAsync(IClientChannel channel)
    {
        lock (_gate)
            if (!_stopping) _pending[channel] = TimeProvider.GetTimestamp();
        return default;
    }

    /// <summary>
    /// RHE只按精确配置配对；后续证书、HEL/OPN和Session均由原客户端生产路径完成。
    /// </summary>
    private async ValueTask OnFrameAsync(IClientChannel channel, UaTcpMessage message)
    {
        if (_clients.TryGetValue(channel, out var owner))
        {
            await owner.ReceiveReverseFrameAsync(channel, message).ConfigureAwait(false);
            return;
        }
        try
        {
            var hello = UaReverseHelloMessage.Decode(message);
            var endpoint = new Uri(hello.EndpointUrl!, UriKind.Absolute);
            if (endpoint.Scheme is "wss" or "opc.wss") endpoint = UaWebSocketProfiles.ParseEndpoint(hello.EndpointUrl!);
            lock (_gate)
            {
                if (_stopping || !_pending.Remove(channel))
                    throw new UaException(UaStatusCodes.BadTcpMessageTypeInvalid, "The reverse connection is not awaiting its first hello.");
                var index = _waiters.FindIndex(waiter => waiter.ServerUri == hello.ServerUri && waiter.Endpoint == endpoint);
                if (index < 0)
                    throw new UaException(UaStatusCodes.BadTcpEndpointUrlInvalid, "No client is waiting for the advertised reverse endpoint.");
                var waiter = _waiters[index];
                _waiters.RemoveAt(index);
                try { waiter.Client.AttachReverseChannel(channel); }
                catch (Exception exception) { waiter.Completion.TrySetException(exception); throw; }
                _clients.TryAdd(channel, waiter.Client);
                waiter.Completion.TrySetResult(channel);
            }
        }
        catch (UaException exception)
        {
            await RejectAsync(channel, exception.StatusCode, exception.Message).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 错误响应与关闭都有有限预算，坏连接不能占住维护任务或其它接纳请求。
    /// </summary>
    private async ValueTask RejectAsync(IClientChannel channel, uint code, string reason)
    {
        lock (_gate) _pending.Remove(channel);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Min(HandshakeTimeout, 1000)));
            await channel.SendFrameAsync(UaReverseHelloMessage.Error(code, reason), timeout.Token).ConfigureAwait(false);
            if (channel is TcpSessionClientChannel accepted)
                await accepted.CompleteSendAsync(timeout.Token).ConfigureAwait(false);
            else if (channel is IUaExternalChannel external)
                await external.CompleteSendAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception) when (channel.ClosedToken.IsCancellationRequested || _shutdown.IsCancellationRequested) { }
        finally { await channel.CloseTransportAsync("UA reverse connection was rejected.").ConfigureAwait(false); }
    }

    /// <summary>
    /// 只扫描尚未完成RHE的连接，已交接的长会话不受初始握手预算影响。
    /// </summary>
    [SuppressMessage("Roslynator", "RCS1075:Avoid empty catch clause that catches System.Exception", Justification = "拒绝的连接均会尝试关闭，单个坏连接不能中断其他过期握手的回收。")]
    private async Task SweepAsync(object? state)
    {
        List<IClientChannel>? expired = null;
        lock (_gate)
        {
            if (_stopping) return;
            var now = TimeProvider.GetTimestamp();
            foreach (var pair in _pending)
                if (TimeProvider.GetElapsedTime(pair.Value, now).TotalMilliseconds >= HandshakeTimeout)
                    (expired ??= new()).Add(pair.Key);
            if (expired != null)
                foreach (var channel in expired) _pending.Remove(channel);
        }
        if (expired != null)
            foreach (var channel in expired)
                try { await RejectAsync(channel, UaStatusCodes.BadTimeout, "The reverse hello deadline expired.").ConfigureAwait(false); }
                catch (Exception) { }
    }

    /// <summary>
    /// 正常断线移除尚未完成握手的记录，已交接客户端自行处理其认证退役。
    /// </summary>
    private void ChannelStopped(IClientChannel channel)
    {
        lock (_gate)
        {
            _pending.Remove(channel);
            _clients.TryRemove(channel, out _);
        }
        channel.WaitHandlePool.CancelAll();
    }

    /// <inheritdoc/>
    ValueTask IUaChannelHandler.OnFrameAsync(IClientChannel channel, UaTcpMessage message) => OnFrameAsync(channel, message);

    /// <inheritdoc/>
    ValueTask IUaChannelHandler.ChannelStoppedAsync(IClientChannel channel)
    {
        ChannelStopped(channel);
        return default;
    }

    /// <summary>
    /// 先停止接纳并唤醒等待者，再关闭监听及其所有接受连接，最后释放配置。
    /// </summary>
    protected override async Task SafetyDisposeAsync(bool disposing)
    {
        lock (_gate)
        {
            _stopping = true;
            _timer?.Dispose();
            _timer = null;
            foreach (var waiter in _waiters) waiter.Completion.TrySetException(new ObjectDisposedException(nameof(UaReverseConnectListener)));
            _waiters.Clear();
            _pending.Clear();
        }
        _shutdown.Cancel();
        await _listenerGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_external != null) await _external.DisposeAsync().ConfigureAwait(false);
            if (disposing && _listener != null)
                await _listener.CloseAsync("The UA device is stopping.", CancellationToken.None).ConfigureAwait(false);
            _listener?.Dispose();
            _options?.Dispose();
            Endpoint = null;
            _clients.Clear();
        }
        finally { _listenerGate.Release(); }
    }
}

/// <summary>
/// 单次接纳的精确目标与完成信号，调用方取消后从监听器目录移除。
/// </summary>
internal sealed record UaReverseConnectWaiter(UaClient Client, string ServerUri, Uri Endpoint)
{
    /// <summary>
    /// 交接不在接收锁内同步执行客户端握手延续。
    /// </summary>
    internal TaskCompletionSource<IClientChannel> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
