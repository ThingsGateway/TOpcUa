using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Core;
using TouchSocket.Sockets;

namespace TOpcUa;

/// <summary>UA TCP 监听器，所有接受连接进入同一协议拥有者。</summary>
internal sealed class TcpServiceChannel<TClient> : TcpService<TClient>, IUaChannel
    where TClient : TcpSessionClientChannel, new()
{
    /// <summary>监听地址与容量在启动前固定。</summary>
    private readonly ChannelOptions _options;

    /// <summary>停止信号由监听器拥有，所有消费者借用同一令牌。</summary>
    private readonly CancellationTokenSource _closed = new();

    /// <summary>令牌在监听器释放后仍可读取。</summary>
    public CancellationToken ClosedToken { get; }

    /// <summary>固定配置和停止令牌，构造阶段不建立监听。</summary>
    internal TcpServiceChannel(ChannelOptions options)
    {
        _options = options;
        ClosedToken = _closed.Token;
    }

    /// <summary>监听开始前和运行时使用同一配置。</summary>
    public override TouchSocketConfig Config => base.Config ?? _options.Config;

    /// <summary>监听所属协议设备负责连接和服务状态。</summary>
    internal IUaChannelHandler? Handler { get; set; }

    /// <inheritdoc/>
    public bool Online => ServerState == ServerState.Running;

    /// <inheritdoc/>
    public UaChannelReceivedEvent ChannelReceived { get; } = new();

    /// <summary>已释放的监听器关闭直接成功，上层清理不会再次访问底层资源。</summary>
    public Task<Result> CloseAsync(string reason, CancellationToken cancellationToken)
        => DisposedValue ? Task.FromResult(Result.Success) : StopAsync(cancellationToken);

    /// <summary>停止接受连接并等待真实会话退出后发布监听终止。</summary>
    public override async Task<Result> StopAsync(CancellationToken token)
    {
        var result = await base.StopAsync(token).ConfigureAwait(false);
        await _closed.CancelAsync().ConfigureAwait(false);
        return result;
    }

    /// <summary>释放监听器时结束停止信号，已取得的令牌保持可观察。</summary>
    protected override void SafetyDispose(bool disposing)
    {
        _closed.Cancel();
        base.SafetyDispose(disposing);
        _closed.Dispose();
    }

    /// <summary>每条接受连接创建独立的等待池，物理会话之间不复用请求租期。</summary>
    protected override TClient NewClient() => new();

    /// <summary>真实连接建立后登记初始握手期限。</summary>
    protected override async Task OnTcpConnected(TClient client, ConnectedEventArgs e)
    {
        await base.OnTcpConnected(client, e).ConfigureAwait(false);
        if (Handler != null) await Handler.ChannelStartedAsync(client).ConfigureAwait(false);
    }

    /// <summary>物理接收退出后移除服务器连接和未完成握手。</summary>
    protected override async Task OnTcpClosed(TClient client, ClosedEventArgs e)
    {
        if (Handler != null) await Handler.ChannelStoppedAsync(client).ConfigureAwait(false);
        await base.OnTcpClosed(client, e).ConfigureAwait(false);
    }

    /// <summary>观察器和协议分派共用已经完成校验的稳定帧。</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    protected override async ValueTask OnTcpReceived(TClient client, ReceivedDataEventArgs e)
    {
        await base.OnTcpReceived(client, e).ConfigureAwait(false);
        if (!e.Handled && Handler != null) await ChannelReceived.DispatchAsync(Handler, client, e).ConfigureAwait(false);
    }
}
