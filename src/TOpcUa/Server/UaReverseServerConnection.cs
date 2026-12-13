using System;
using System.Threading;
using System.Threading.Tasks;

using TUtility;

namespace TOpcUa;

/// <summary>
/// 服务器拥有的反向主动连接，RHE之后继续使用同一个UASC与服务分派状态。
/// </summary>
public sealed class UaReverseServerConnection : SafetyDestructionAsyncDisposableObject, IUaChannelHandler
{
    /// <summary>本句柄独占的主动 TCP 或原生 WSS 连接。</summary>
    public IUaChannel? Channel { get; private set; }

    /// <summary>
    /// 地址空间、安全身份和逻辑会话仍由原服务器统一拥有。
    /// </summary>
    private readonly UaServer _server;

    /// <summary>
    /// 创建反向连接时固定的公布端点，不把客户端监听地址当作业务端点。
    /// </summary>
    private readonly Uri _serverEndpoint;

    /// <summary>
    /// 一次完整反向TCP、RHE、HEL和OPN的预算，单位毫秒。
    /// </summary>
    private readonly int _operationTimeout;

    /// <summary>
    /// 首次OPN成功后完成，后继续期不替代第一次连接建立结果。
    /// </summary>
    private readonly TaskCompletionSource _established = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// 关闭信号供周期注册观察，不使用轮询服务调用探测连接。
    /// </summary>
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>通道工厂和握手退出后才允许释放其配置及实际通道。</summary>
    private readonly SemaphoreSlim _openingGate = new(1, 1);

    /// <summary>句柄释放时中断自己的拨号及首次 OPN 等待。</summary>
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>
    /// 主动TCP通道配置由本句柄释放，不属于服务器普通监听器。
    /// </summary>
    private ChannelOptions? _options;

    /// <summary>可选原生WSS通道工厂只创建一次真实承载，服务与首次OPN仍归本句柄和原服务器。</summary>
    private readonly Func<UaReverseServerConnection, IClientChannel>? _createChannel;

    /// <summary>
    /// 目标客户端监听地址，不参与服务器证书主机名匹配。
    /// </summary>
    public Uri ListenerEndpoint { get; }

    /// <summary>
    /// 仅在首次安全通道已经成功且底层仍在线时为真。
    /// </summary>
    public bool IsConnected => _established.Task.IsCompletedSuccessfully && Channel?.Online == true && !_closed.Task.IsCompleted;

    /// <summary>
    /// 目标和预算在服务器登记之前验证，构造不产生任何网络操作。
    /// </summary>
    internal UaReverseServerConnection(UaServer server, Uri serverEndpoint, Uri listenerEndpoint, int operationTimeout,
        Func<UaReverseServerConnection, IClientChannel>? createChannel = null)
    {
        if (listenerEndpoint.Port < 1 || (createChannel == null ? listenerEndpoint.Scheme != "opc.tcp"
            : listenerEndpoint.Scheme is not ("wss" or "opc.wss")))
            throw new ArgumentException("The reverse listener does not match its selected transport.", nameof(listenerEndpoint));
        ArgumentOutOfRangeException.ThrowIfLessThan(operationTimeout, 1);
        _server = server;
        _serverEndpoint = serverEndpoint;
        ListenerEndpoint = listenerEndpoint;
        _operationTimeout = operationTimeout;
        _createChannel = createChannel;
    }

    /// <summary>
    /// RHE完整发送后等待客户端HEL和首次OPN，超时或取消均由拥有者回收本次连接。
    /// </summary>
    internal async ValueTask OpenAsync(CancellationToken cancellationToken)
    {
        await _openingGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_lifetime.IsCancellationRequested, this);
            var hello = UaReverseHelloMessage.Encode(_server.ApplicationUri, _serverEndpoint.AbsoluteUri);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            budget.CancelAfter(_operationTimeout);
            IClientChannel channel;
            if (_createChannel != null) channel = _createChannel(this);
            else
            {
                _options = new ChannelOptions
                {
                    MaximumChunkLength = _server.MaximumChunkLength,
                    RemoteUrl = $"tcp://{ListenerEndpoint.Host}:{ListenerEndpoint.Port}",
                    ConnectTimeout = _operationTimeout
                };
                channel = _options.CreateClient(this);
            }
            Channel = channel;
            budget.Token.ThrowIfCancellationRequested();
            if (_options != null) await ((TcpClientChannel)channel).SetupAsync(_options.Config).ConfigureAwait(false);
            try
            {
                await channel.ConnectAsync(budget.Token).ConfigureAwait(false);
                await channel.SendFrameAsync(hello, budget.Token).ConfigureAwait(false);
                await _established.Task.WaitAsync(budget.Token).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested && !_lifetime.IsCancellationRequested && _established.Task.IsFaulted)
            {
                await _established.Task.ConfigureAwait(false);
                throw;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_lifetime.IsCancellationRequested)
            {
                throw new UaException(channel.ClosedToken.IsCancellationRequested ? UaStatusCodes.BadSecureChannelClosed : UaStatusCodes.BadTimeout,
                    "The reverse TCP connection did not establish a secure channel within its lifetime.");
            }
        }
        finally
        {
            _openingGate.Release();
        }
    }

    /// <summary>
    /// 复用服务器的实际服务状态，首次 OPN 处理完成且物理连接仍在线时才确认反向连接成功。
    /// </summary>
    private async ValueTask OnFrameAsync(IClientChannel channel, UaTcpMessage message)
    {
        if (message.Header.Type == UaTcpMessageType.Error)
        {
            var reader = new UaBinaryReader(message.Content.Span[8..]);
            var error = UaTcpProtocolCodec.ReadError(ref reader);
            reader.EnsureEnd();
            throw new UaException(error.StatusCode, error.Reason ?? "The reverse client rejected the connection.");
        }
        await _server.ReceiveConnectionFrameAsync(channel, message).ConfigureAwait(false);
        if (message.Header.Type == UaTcpMessageType.Open && message.Header.Chunk == 'F'
            && channel.Online && !channel.ClosedToken.IsCancellationRequested)
            _established.TrySetResult();
    }

    /// <summary>
    /// 关闭时立即通知连接建立者，并按普通服务器通道路径清理在途请求和UASC状态。
    /// </summary>
    private async ValueTask ChannelStoppedAsync(IClientChannel channel)
    {
        _closed.TrySetResult();
        _established.TrySetException(new UaException(UaStatusCodes.BadSecureChannelClosed, "The reverse transport was closed."));
        await _server.ConnectionStoppedAsync(channel).ConfigureAwait(false);
        channel.WaitHandlePool.CancelAll();
    }

    /// <summary>
    /// 协议故障保留原始状态供建立者观察，不用普通超时掩盖远端ERR或非法帧。
    /// </summary>
    private void OnTransportFault(Exception exception) => _established.TrySetException(exception);

    /// <summary>原生外部接收故障须先结束本次建立等待，再由通道拥有者完成真实网络关闭。</summary>
    public async ValueTask ReceiveExternalFrameAsync(IClientChannel channel, UaTcpMessage message)
    {
        try { await OnFrameAsync(channel, message).ConfigureAwait(false); }
        catch (Exception error) { OnTransportFault(error); throw; }
    }

    /// <summary>原生WSS接收退出后沿服务器路径退役通道和在途请求。</summary>
    public ValueTask ExternalChannelStoppedAsync(IClientChannel channel) => ChannelStoppedAsync(channel);

    /// <inheritdoc/>
    ValueTask IUaChannelHandler.OnFrameAsync(IClientChannel channel, UaTcpMessage message) => OnFrameAsync(channel, message);

    /// <inheritdoc/>
    ValueTask IUaChannelHandler.ChannelStoppedAsync(IClientChannel channel) => ChannelStoppedAsync(channel);

    /// <inheritdoc/>
    void IUaChannelHandler.OnTransportFault(Exception exception) => OnTransportFault(exception);

    /// <summary>
    /// 先取消并排空通道初始化，再停止物理通道及服务，最后释放配置并从服务器目录撤销句柄。
    /// </summary>
    protected override async Task SafetyDisposeAsync(bool disposing)
    {
        _lifetime.Cancel();
        await _openingGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposing && Channel != null)
                await Channel.CloseAsync("The UA device is stopping.", CancellationToken.None).ConfigureAwait(false);
            if (Channel is IClientChannel channel) await _server.ConnectionStoppedAsync(channel).ConfigureAwait(false);
            if (Channel is IDisposable disposable) disposable.Dispose();
            _options?.Dispose();
            _closed.TrySetResult();
            _server.ReleaseReverseConnection(this);
        }
        finally
        {
            _lifetime.Dispose();
            _openingGate.Release();
        }
    }
}
