using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>一次场景运行的资源边界，准备和释放不进入持续采样循环。</summary>
internal abstract class ProfileWorkload : IAsyncDisposable
{
    /// <summary>每批检查停止信号；同步负载在批内也检查，避免慢操作延迟停止。</summary>
    private const int BatchSize = 32;

    /// <summary>成功完成的逻辑操作数，热身结束后归零。</summary>
    internal long CompletedOperations { get; private protected set; }

    /// <summary>创建本库输入及协议连接，准备失败由所有者释放已创建资源。</summary>
    internal abstract ValueTask PrepareAsync(CancellationToken cancellationToken);

    /// <summary>每次操作仍调用原始负载，批处理只降低宿主循环本身的分配。</summary>
    internal abstract ValueTask ExecuteAsync(int count, CancellationToken cancellationToken);

    /// <summary>热身使用与正式采样相同的方法，结束后仅重置计数。</summary>
    internal async ValueTask WarmupAsync(CancellationToken cancellationToken)
    {
        await ExecuteAsync(BatchSize, cancellationToken).ConfigureAwait(false);
        CompletedOperations = 0;
    }

    /// <summary>固定次数精确执行余数；未指定次数时持续运行到用户停止。</summary>
    internal async Task RunAsync(long? operations, CancellationToken cancellationToken)
    {
        while (!operations.HasValue || CompletedOperations < operations.Value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = operations.HasValue ? (int)Math.Min(BatchSize, operations.Value - CompletedOperations) : BatchSize;
            await ExecuteAsync(count, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>资源释放完成后才允许切换到下一个场景。</summary>
    public abstract ValueTask DisposeAsync();
}
