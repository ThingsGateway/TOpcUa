using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Core;
using TouchSocket.Sockets;

namespace TOpcUa;

/// <summary>以接收管道完成为退出边界，远端 FIN 后仍消费已缓冲的完整协议帧。</summary>
internal sealed class UaDrainingReceiveTransport(ITransport transport) : ITransport
{
    /// <summary>主动关闭通过真实管道取消读操作，FIN 标记本身不截断缓冲内容。</summary>
    public CancellationToken ClosedToken => CancellationToken.None;

    /// <inheritdoc/>
    public PipeReader Reader => transport.Reader;

    /// <inheritdoc/>
    public SemaphoreSlim ReadLocker => transport.ReadLocker;

    /// <inheritdoc/>
    public PipeWriter Writer => transport.Writer;

    /// <inheritdoc/>
    public SemaphoreSlim WriteLocker => transport.WriteLocker;

    /// <inheritdoc/>
    public ClosedEventArgs ClosedEventArgs => transport.ClosedEventArgs;

    /// <inheritdoc/>
    public Task CompleteSendAsync(CancellationToken cancellationToken = default) => transport.CompleteSendAsync(cancellationToken);

    /// <inheritdoc/>
    public Task<Result> CloseAsync(string reason, CancellationToken cancellationToken = default) => transport.CloseAsync(reason, cancellationToken);
}
