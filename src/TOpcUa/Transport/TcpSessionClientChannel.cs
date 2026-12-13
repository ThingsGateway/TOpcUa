using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Core;
using TouchSocket.Sockets;

namespace TOpcUa;

/// <summary>监听器接受的单条 UA TCP 连接，等待池与物理会话同寿命。</summary>
internal class TcpSessionClientChannel : TcpSessionClient, IClientChannel
{
    /// <summary>反向连接交接后所属的客户端，普通服务器连接由监听器分派。</summary>
    internal IUaChannelHandler? Handler { get; set; }

    /// <inheritdoc/>
    public UaChannelReceivedEvent ChannelReceived { get; } = new();

    /// <inheritdoc/>
    public TUtility.AsyncWaitPool<UaTcpMessage> WaitHandlePool { get; } = new(1, ushort.MaxValue - 1);

    /// <summary>接受连接已经完成物理建立，调用方只负责后续 UA 握手。</summary>
    public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>连接上的解析器只服务于这一条接受流。</summary>
    internal void SetDataHandlingAdapter(DataHandlingAdapter adapter) => SetAdapter((SingleStreamDataHandlingAdapter)adapter);

    /// <summary>错误响应排空后再关闭，避免拒绝正文随连接退出丢失。</summary>
    internal Task CompleteSendAsync(CancellationToken cancellationToken) => Transport.CompleteSendAsync(cancellationToken);

    /// <summary>接收回调只结束真实传输，不等待包含自身的接收任务。</summary>
    internal async Task<Result> CloseTransportAsync(string reason, CancellationToken cancellationToken)
    {
        await OnTcpClosing(new ClosingEventArgs(reason)).ConfigureAwait(false);
        return await Transport.CloseAsync(reason, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>远端 FIN 后继续交付管道内已经收到的完整帧。</summary>
    protected override Task ReceiveLoopAsync(ITransport transport) => base.ReceiveLoopAsync(new UaDrainingReceiveTransport(transport));

    /// <summary>停止通知前等待传输退出，避免回收仍被接收任务使用的资源。</summary>
    protected override async Task OnTcpClosed(ClosedEventArgs e)
    {
        await Transport.CloseAsync(e.Message, CancellationToken.None).ConfigureAwait(false);
        WaitHandlePool.CancelAll();
        if (Handler != null) await Handler.ChannelStoppedAsync(this).ConfigureAwait(false);
        await base.OnTcpClosed(e).ConfigureAwait(false);
    }

    /// <summary>服务端优先处理帧，反向交接后的客户端仅接收尚未消费的输入。</summary>
    protected override async Task OnTcpReceived(ReceivedDataEventArgs e)
    {
        await base.OnTcpReceived(e).ConfigureAwait(false);
        if (!e.Handled && Handler != null) await ChannelReceived.DispatchAsync(Handler, this, e).ConfigureAwait(false);
    }

    /// <summary>会话释放后结束其全部等待租约。</summary>
    protected override void SafetyDispose(bool disposing)
    {
        WaitHandlePool.Dispose();
        base.SafetyDispose(disposing);
    }
}
