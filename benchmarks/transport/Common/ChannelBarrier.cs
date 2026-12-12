using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.TransportBenchmarks;

/// <summary>业务屏障让真实请求跨越令牌续期，协议和令牌仍由各自传输实现处理。</summary>
internal sealed class ChannelBarrier
{
    /// <summary>每个操作独占屏障，等待先于进入时也能配对。</summary>
    private readonly ConcurrentDictionary<int, ChannelBarrierEntry> _entries = new();

    /// <summary>统一业务方法名，多个客户端使用各自后缀。</summary>
    internal const string MethodName = "Calculator.ChannelBarrier";

    /// <summary>零提交副作用并挂起，一确认进入，二释放并移除，三查询已提交结果；断线不撤销已提交副作用。</summary>
    internal async ValueTask<int> InvokeAsync(int operation, int iteration, CancellationToken cancellationToken)
    {
        if (operation is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(operation));
        var entry = _entries.GetOrAdd(iteration, static _ => new ChannelBarrierEntry());
        if (operation == 0)
        {
            if (!entry.Entered.TrySetResult()) throw new InvalidOperationException("The channel barrier was entered twice.");
            await entry.Released.Task.WaitAsync(cancellationToken);
        }
        else if (operation == 1) await entry.Entered.Task.WaitAsync(cancellationToken);
        else if (operation == 2)
        {
            entry.Released.TrySetResult();
            _entries.TryRemove(iteration, out _);
        }
        else return entry.Entered.Task.IsCompletedSuccessfully ? iteration : ~iteration;
        return iteration;
    }
}

/// <summary>一组请求的进入和释放状态，不保存任何协议对象。</summary>
internal sealed class ChannelBarrierEntry
{
    /// <summary>异步唤醒避免控制请求内联执行挂起请求的续体。</summary>
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>只有真实续期成功后的控制请求才能释放业务请求。</summary>
    internal TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
