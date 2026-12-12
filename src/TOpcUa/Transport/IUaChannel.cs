using System;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Core;

namespace TOpcUa;

/// <summary>UA 设备拥有的连接或监听入口，关闭时等待所属接收任务退出。</summary>
public interface IUaChannel : IDisposable
{
    /// <summary>真实连接或监听正在运行时为真。</summary>
    bool Online { get; }

    /// <summary>真实连接退出或监听停止时取消，释放后仍可观察。</summary>
    CancellationToken ClosedToken { get; }

    /// <summary>完整帧的借用观察入口，回调结束前保持输入有效。</summary>
    UaChannelReceivedEvent ChannelReceived { get; }

    /// <summary>结束实际传输并等待接收与断线通知完成。</summary>
    Task<Result> CloseAsync(string reason, CancellationToken cancellationToken);
}
