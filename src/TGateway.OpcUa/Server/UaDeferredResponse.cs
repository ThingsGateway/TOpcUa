using System;
using System.Collections.Generic;
using System.Threading;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>只为具有响应后副作用的Call分配，原逐项结果、完整响应发送和单次完成共同决定提交。</summary>
internal sealed class UaDeferredResponse
{
    /// <summary>登记只发生在顺序方法分派内，完成发生在整个请求退出后。</summary>
    private readonly List<(CallMethodResult Result, Action<bool> Complete)> _actions = new();
    /// <summary>发送失败、请求取消及正常发送共用一次完成边界，不能重复触发恢复。</summary>
    private int _completed;

    /// <summary>保留原结果对象，后继授权校验替换结果时即使新状态相似也不执行原副作用。</summary>
    internal void Register(CallMethodResult result, Action<bool> complete) => _actions.Add((result, complete));

    /// <summary>只有最终结果仍为原成功项且完整消息已提交才准许副作用，其余路径释放保留操作。</summary>
    internal void Complete(CallMethodResult[]? results, bool sent)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0) return;
        foreach (var action in _actions)
        {
            var accepted = false;
            if (sent && results != null)
                foreach (var result in results)
                    if (ReferenceEquals(action.Result, result) && result.StatusCode == UaStatusCodes.Good) { accepted = true; break; }
            action.Complete(accepted);
        }
        _actions.Clear();
    }
}
