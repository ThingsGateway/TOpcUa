using System;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Sockets;

namespace TOpcUa;

/// <summary>以稳定快照交付借用帧，订阅的注销不会改变正在执行的分发。</summary>
public sealed class UaChannelReceivedEvent
{
    /// <summary>只串行处理订阅变更，执行异步回调时不持锁。</summary>
    private readonly object _gate = new();

    /// <summary>已发布数组只读，前置观察器先于协议处理器执行。</summary>
    private UaChannelReceiveSubscription[] _subscriptions = [];

    /// <summary>登记完整帧观察器，返回值只撤销本次登记。</summary>
    public IDisposable Subscribe(Func<IClientChannel, ReceivedDataEventArgs, bool, ValueTask> handler, bool prepend = false)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var subscription = new UaChannelReceiveSubscription(this, handler, prepend);
        lock (_gate)
        {
            var current = _subscriptions;
            var updated = new UaChannelReceiveSubscription[current.Length + 1];
            Array.Copy(current, 0, updated, prepend ? 1 : 0, current.Length);
            updated[prepend ? 0 : current.Length] = subscription;
            Volatile.Write(ref _subscriptions, updated);
        }
        return subscription;
    }

    /// <summary>按登记身份注销，相同委托的其他订阅保持有效。</summary>
    internal void Unsubscribe(UaChannelReceiveSubscription subscription)
    {
        lock (_gate)
        {
            var current = _subscriptions;
            var index = Array.IndexOf(current, subscription);
            if (index < 0) return;
            var updated = new UaChannelReceiveSubscription[current.Length - 1];
            Array.Copy(current, 0, updated, 0, index);
            Array.Copy(current, index + 1, updated, index, current.Length - index - 1);
            Volatile.Write(ref _subscriptions, updated);
        }
    }

    /// <summary>前后观察器和协议消费共用一次快照，协议故障先通知拥有者再关闭所属连接。</summary>
    internal async ValueTask DispatchAsync(IUaChannelHandler handler, IClientChannel channel, ReceivedDataEventArgs args)
    {
        var subscriptions = Volatile.Read(ref _subscriptions);
        foreach (var subscription in subscriptions)
            if (subscription.Prepend)
            {
                await subscription.Handler(channel, args, false).ConfigureAwait(false);
                if (args.Handled) return;
            }
        if (args.RequestInfo is UaTcpMessage message)
        {
            args.Handled = true;
            try
            {
                if (message.Exception != null) throw message.Exception;
                await handler.OnFrameAsync(channel, message).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                handler.OnTransportFault(exception);
                channel.WaitHandlePool.CancelAll();
                await channel.CloseTransportAsync(exception.Message).ConfigureAwait(false);
            }
        }
        if (args.Handled) return;
        for (var index = 0; index < subscriptions.Length; index++)
            if (!subscriptions[index].Prepend)
            {
                await subscriptions[index].Handler(channel, args, index == subscriptions.Length - 1).ConfigureAwait(false);
                if (args.Handled) return;
            }
    }
}
