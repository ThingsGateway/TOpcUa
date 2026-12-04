using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>TCP无会话请求的独立双层配额，只有实际准入才登记通道，最后一个请求退出即删除键。</summary>
internal sealed class UaTcpSessionlessRuntime
{
    /// <summary>容量与停止共用短锁，认证回调、异步等待和发送均在锁外。</summary>
    private readonly object _gate = new();
    /// <summary>仅保存仍在途的真实通道身份，不能按客户端传入字段拆分容量。</summary>
    private readonly Dictionary<UaServerConnection, int> _channels = new();
    /// <summary>只计成功准入且尚未完整退场的请求。</summary>
    private int _active;
    /// <summary>停机先关闭准入，原请求依旧逐项释放自己的配额。</summary>
    private bool _stopped;
    /// <summary>初始化后不变的有界选项，不在业务中切换验证后端或安全策略。</summary>
    internal UaTcpSessionlessOptions Options { get; }

    /// <summary>服务器只在显式启用TCP无会话功能时创建本运行时。</summary>
    internal UaTcpSessionlessRuntime(UaTcpSessionlessOptions options) => Options = options;

    /// <summary>验证凭据之前原子取得两层预算，超额直接拒绝且不调用身份后端。</summary>
    internal void Enter(UaServerConnection connection)
    {
        lock (_gate)
        {
            if (_stopped) throw new UaException(UaStatusCodes.BadConnectionClosed, "The TCP sessionless runtime is stopping.");
            _channels.TryGetValue(connection, out var count);
            if (_active >= Options.MaximumPendingRequests || count >= Options.MaximumPendingRequestsPerChannel)
                throw new UaException(UaStatusCodes.BadServerTooBusy, "The TCP sessionless request capacity has been reached.");
            _channels[connection] = count + 1; _active++;
        }
    }

    /// <summary>调用方只归还原成功准入请求，失败、期限和停机不会遗留通道键。</summary>
    internal void Exit(UaServerConnection connection)
    {
        lock (_gate)
        {
            var count = _channels[connection];
            if (count == 1) _channels.Remove(connection); else _channels[connection] = count - 1;
            _active--;
        }
    }

    /// <summary>停止不抢先清空活动计数，真实请求退出后自然归零。</summary>
    internal void Stop() { lock (_gate) _stopped = true; }
}
