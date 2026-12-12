using System;
using System.Threading.Tasks;

using TouchSocket.Sockets;

namespace TOpcUa;

/// <summary>独立持有一次完整帧订阅的注销权限。</summary>
internal sealed class UaChannelReceiveSubscription(UaChannelReceivedEvent owner,
    Func<IClientChannel, ReceivedDataEventArgs, bool, ValueTask> handler, bool prepend) : IDisposable
{
    /// <summary>登记时固定的观察回调。</summary>
    internal Func<IClientChannel, ReceivedDataEventArgs, bool, ValueTask> Handler { get; } = handler;

    /// <summary>前置观察器在协议消费前借用输入。</summary>
    internal bool Prepend { get; } = prepend;

    /// <summary>重复注销不会移除其他登记。</summary>
    public void Dispose() => owner.Unsubscribe(this);
}
