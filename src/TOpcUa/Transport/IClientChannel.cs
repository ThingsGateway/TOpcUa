using System;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Core;

namespace TOpcUa;

/// <summary>单条 UA 物理连接的发送、响应等待和关闭边界。</summary>
public interface IClientChannel : IUaChannel
{
    /// <summary>每条连接独占响应签名和等待租期。</summary>
    TUtility.AsyncWaitPool<UaTcpMessage> WaitHandlePool { get; }

    /// <summary>在调用方预算内建立一次物理连接。</summary>
    Task ConnectAsync(CancellationToken cancellationToken);

    /// <summary>通过流适配器构包，输入保持有效直到发送完成。</summary>
    Task SendAsync(IRequestInfo request, CancellationToken cancellationToken);
}
