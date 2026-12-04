using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>生命周期测试自身拥有的异步资源，用独立屏障观察启动、关闭与释放，不修改生产私有状态。</summary>
internal sealed class HostingProbe : IAsyncDisposable
{
    /// <summary>并发动作通过原子计数观察，重复释放不能被测试替身自行忽略。</summary>
    internal int Starts, Closes, Releases;
    /// <summary>启动已到达测试动作的明确通知，不依赖日志或延时。</summary>
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>观察停止是否真正取消在途启动，回调不执行协议或清理。</summary>
    internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>允许测试保持一个不立即服从取消的外部初始化，验证先排空后释放。</summary>
    internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>清理失败通过资源自己的合同触发，不在生产库新增测试分支。</summary>
    internal Exception? ReleaseFailure { get; init; }

    /// <summary>每次调用都计数，向测试暴露重复Dispose和错误被吞没的行为。</summary>
    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref Releases);
        return ReleaseFailure == null ? ValueTask.CompletedTask : ValueTask.FromException(ReleaseFailure);
    }
}
