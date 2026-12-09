using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>同步负载直接保存强类型返回值，避免结果消费额外装箱或逐次任务分配。</summary>
internal sealed class SyncMicroWorkload<TFixture, TResult>(TFixture fixture, Func<TFixture, ValueTask> prepare,
    Func<TFixture, ValueTask> cleanup, Func<TFixture, TResult> invoke) : ProfileWorkload where TFixture : class
{
    /// <summary>只保留最后一次结果，与原基准消费者拥有相同的返回值生命周期。</summary>
    private TResult _result = default!;

    /// <summary>准备只创建本库输入，异常交给宿主显示。</summary>
    internal override async ValueTask PrepareAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await prepare(fixture).ConfigureAwait(false);
    }

    /// <summary>同步调用不经过 Task.Run 或反射分派，取消在每次完整操作之间生效。</summary>
    internal override ValueTask ExecuteAsync(int count, CancellationToken cancellationToken)
    {
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _result = invoke(fixture);
            CompletedOperations++;
        }
        GC.KeepAlive(this);
        return ValueTask.CompletedTask;
    }

    /// <summary>最后结果保留到清理边界，清理完成后释放其引用。</summary>
    public override async ValueTask DisposeAsync()
    {
        await cleanup(fixture).ConfigureAwait(false);
        _result = default!;
    }
}
