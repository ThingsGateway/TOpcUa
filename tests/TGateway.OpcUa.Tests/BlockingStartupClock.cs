using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 在真实本地证书校验读取时钟时暂停启动，使用既有时间来源合同控制启动与停止交错。
/// </summary>
internal sealed class BlockingStartupClock : TimeProvider, IDisposable
{
    /// <summary>
    /// 只拦截首次校验，后继握手仍返回同一固定有效时刻。
    /// </summary>
    private int _entered;

    /// <summary>
    /// 由测试收尾释放，不持有生产对象的锁或内部状态。
    /// </summary>
    private readonly ManualResetEventSlim _resume = new(false);

    /// <summary>
    /// 首次校验到达屏障的业务信号，不通过日志或延时猜测启动位置。
    /// </summary>
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// 首次请求暂停后返回证书有效的 UTC 时刻，屏障自身有明确超时。
    /// </summary>
    public override DateTimeOffset GetUtcNow()
    {
        if (Interlocked.Exchange(ref _entered, 1) == 0)
        {
            Entered.TrySetResult();
            if (!_resume.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The startup clock barrier was not released.");
        }
        return CertificateFixture.Now;
    }

    /// <summary>
    /// 允许真实证书校验继续，不改变协议时钟。
    /// </summary>
    internal void Resume() => _resume.Set();

    /// <summary>
    /// 用例退出时唤醒所有阻塞者，随后释放仅本测试拥有的同步资源。
    /// </summary>
    public void Dispose()
    {
        _resume.Set();
        _resume.Dispose();
    }
}
