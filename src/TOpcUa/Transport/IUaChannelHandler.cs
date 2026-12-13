using System;
using System.Threading.Tasks;

namespace TOpcUa;

/// <summary>物理通道向协议拥有者交付借用帧和连接通知，回调结束前输入保持有效。</summary>
internal interface IUaChannelHandler
{
    /// <summary>消费一个完整分块；返回后通道可以复用本次输入。</summary>
    ValueTask OnFrameAsync(IClientChannel channel, UaTcpMessage message);

    /// <summary>登记新接受连接；普通主动连接没有额外的接入状态。</summary>
    ValueTask ChannelStartedAsync(IClientChannel channel) => default;

    /// <summary>接收退出后退役协议状态并取消该连接的在途等待。</summary>
    ValueTask ChannelStoppedAsync(IClientChannel channel);

    /// <summary>取消等待者前记录协议故障，服务端可由连接日志承载。</summary>
    void OnTransportFault(Exception exception) { }
}
