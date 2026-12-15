using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Core;
using TouchSocket.Sockets;

using TUtility;

namespace TOpcUa;

/// <summary>UA 主动 TCP 连接，物理关闭与接收任务退出分别完成。</summary>
internal class TcpClientChannel(ChannelOptions options) : TcpClient, IClientChannel
{
    /// <summary>连接建立前配置和建立后的传输使用同一实例。</summary>
    public override TouchSocketConfig Config => base.Config ?? options.Config;

    /// <summary>当前主动连接的地址和预算。</summary>
    internal ChannelOptions ChannelOptions => options;

    /// <summary>协议状态所属设备，反向连接交接时固定到实际客户端。</summary>
    internal IUaChannelHandler? Handler { get; set; }

    /// <summary>接收回调发起的物理关闭只执行一次，断线通知等待其完成。</summary>
    private TaskCompletionSource<Result>? _receiveClose;

    /// <inheritdoc/>
    public UaChannelReceivedEvent ChannelReceived { get; } = new();

    /// <inheritdoc/>
    public TUtility.AsyncWaitPool<UaTcpMessage> WaitHandlePool { get; } = new(1, ushort.MaxValue - 1);

    /// <summary>在物理拨号预算内建立连接，不自动重连协议会话。</summary>
    public override async Task ConnectAsync(CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(options.ConnectTimeout);
        await base.ConnectAsync(budget.Token).ConfigureAwait(false);
    }

    /// <summary>连接上安装的解析器仅服务于这一条物理流。</summary>
    internal void SetDataHandlingAdapter(DataHandlingAdapter adapter) => SetAdapter((SingleStreamDataHandlingAdapter)adapter);

    /// <summary>外部先释放通道后，设备退出不再访问底层已释放的关闭门闩。</summary>
    public override Task<Result> CloseAsync(string reason, CancellationToken cancellationToken)
        => DisposedValue ? Task.FromResult(Result.Success) : base.CloseAsync(reason, cancellationToken);

    /// <summary>接收任务内只关闭底层传输，断线通知在接收退出后发布。</summary>
    internal async Task<Result> CloseTransportAsync(string reason, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Interlocked.CompareExchange(ref _receiveClose, completion, null);
        if (pending != null) return await pending.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await OnTcpClosing(new ClosingEventArgs(reason)).ConfigureAwait(false);
            completion.TrySetResult(await Transport.CloseAsync(reason, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception error) { completion.TrySetResult(Result.FromException(error)); }
        return await completion.Task.ConfigureAwait(false);
    }

    /// <summary>关闭前给已入队分块最多五秒的交付预算，连接已关闭时仍继续资源退场。</summary>
    protected override async Task OnTcpClosing(ClosingEventArgs e)
    {
        await base.OnTcpClosing(e).ConfigureAwait(false);
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(Transport.ClosedToken);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            await Transport.CompleteSendAsync(budget.Token).ConfigureAwait(false);
        }
        catch (Exception error) { Logger?.LogWarning(error, "Failed to complete UA TCP send queue."); }
    }

    /// <summary>接收已排空时停止等待发送许可，无需等待正在构包的发送方释放底层锁。</summary>
    internal CancellationToken RequestClosedToken { get; private set; }

    /// <summary>远端 FIN 后先交付已缓冲的完整帧，再通知排队请求退出，主动关闭仍由传输令牌唤醒。</summary>
    protected override async Task ReceiveLoopAsync(ITransport transport)
    {
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(transport.ClosedToken);
        RequestClosedToken = closed.Token;
        try
        {
            await base.ReceiveLoopAsync(transport).ConfigureAwait(false);
        }
        finally
        {
            await closed.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>底层读写和接收关闭均完成后，取消等待并退役协议状态。</summary>
    protected override async Task OnTcpClosed(ClosedEventArgs e)
    {
        if (Volatile.Read(ref _receiveClose) is { } completion) await completion.Task.ConfigureAwait(false);
        if (Handler != null) await Handler.ChannelStoppedAsync(this).ConfigureAwait(false);
        await base.OnTcpClosed(e).ConfigureAwait(false);
    }

    /// <summary>前置观察器及协议处理完成后，适配器才可回收本次借用输入。</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    protected override async ValueTask OnTcpReceived(ReceivedDataEventArgs e)
    {
        await base.OnTcpReceived(e).ConfigureAwait(false);
        if (!e.Handled && Handler != null) await ChannelReceived.DispatchAsync(Handler, this, e).ConfigureAwait(false);
    }

    /// <summary>物理流释放后不再保留响应等待源。</summary>
    protected override void SafetyDispose(bool disposing)
    {
        WaitHandlePool.Dispose();
        base.SafetyDispose(disposing);
    }
}
