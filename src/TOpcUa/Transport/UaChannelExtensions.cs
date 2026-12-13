using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa;

/// <summary>完整分块的发送租期及接收回调内的传输关闭规则。</summary>
internal static class UaChannelExtensions
{
    /// <summary>载体租期只覆盖一次已经等待完成的发送，归还前解除帧引用。</summary>
    private static readonly UaTcpSendPool FrameMessages = new();

    /// <summary>真实发送完成前保持借用缓冲有效，保留取消及发送错误。</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask SendFrameAsync(this IClientChannel client, ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        if (client is IUaExternalChannel external)
        {
            await external.SendFrameAsync(frame, cancellationToken).ConfigureAwait(false);
            return;
        }
        var send = FrameMessages.Get();
        send.SetFrame(frame);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await client.SendAsync(send, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (error is OperationCanceledException) throw;
            cancellationToken.ThrowIfCancellationRequested();
            throw new UaException(UaStatusCodes.BadSecureChannelClosed, error.Message, error);
        }
        finally { FrameMessages.Return(send); }
    }

    /// <summary>接收回调内关闭传输，不反向等待包含自身的接收任务。</summary>
    internal static async ValueTask CloseTransportAsync(this IClientChannel client, string reason)
    {
        if (client is IUaExternalChannel external)
            await external.CloseTransportAsync(reason).ConfigureAwait(false);
        else if (client is TcpClientChannel active)
            await active.CloseTransportAsync(reason, CancellationToken.None).ConfigureAwait(false);
        else if (client is TcpSessionClientChannel accepted)
            await accepted.CloseTransportAsync(reason, CancellationToken.None).ConfigureAwait(false);
        else
            await client.CloseAsync(reason, CancellationToken.None).ConfigureAwait(false);
    }
}
