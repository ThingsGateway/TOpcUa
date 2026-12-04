using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>可控供应商恢复者，计数只记录实际调用，业务屏障由各测试持有。</summary>
internal sealed class ConfigurationResetProvider : IUaServerConfigurationResetProvider
{
    /// <summary>测试指定真实恢复、失败或取消流程，不按日志文字驱动。</summary>
    private readonly Func<CancellationToken, ValueTask> _reset;
    /// <summary>并发读取计数用于检查重复请求没有重复供应商副作用。</summary>
    private int _calls;
    /// <summary>实际进入提供者的次数，方法仅被发现或被拒绝不计数。</summary>
    internal int Calls => Volatile.Read(ref _calls);
    /// <summary>缺省恢复无外部资源，测试以独立闭包观察明确的配置效果。</summary>
    internal ConfigurationResetProvider(Func<CancellationToken, ValueTask>? reset = null) => _reset = reset ?? (_ => ValueTask.CompletedTask);
    /// <summary>先登记一次真实调用，再执行可等待的供应商操作。</summary>
    public ValueTask ResetToServerDefaultsAsync(CancellationToken cancellationToken = default)
    { Interlocked.Increment(ref _calls); return _reset(cancellationToken); }
}
