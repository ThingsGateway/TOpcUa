using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 测试自己的注释provider装饰器，暂停真实快照或提交边界并记录实际资源归还。
/// </summary>
internal sealed class AnnotationHistoryProbe : IUaHistoryStore, IUaAnnotationHistoryStore
{
    /// <summary>
    /// 底层生产存储仍由测试拥有，本装饰器不接管其生命周期。
    /// </summary>
    private readonly UaMemoryHistoryStore _source;
    /// <summary>
    /// 各独立业务同步点由测试主动放行，不依赖日志或固定休眠。
    /// </summary>
    internal TaskCompletionSource ReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>
    /// 控制第一次已取得快照的注释开读何时返回。
    /// </summary>
    internal TaskCompletionSource ResumeRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>
    /// 观察真实更新进入provider的边界。
    /// </summary>
    internal TaskCompletionSource UpdateEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>
    /// 控制第一次提交前的等待，不改变提交结果或存储身份。
    /// </summary>
    internal TaskCompletionSource ResumeUpdate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>
    /// 用例按实际风险选择一个暂停点，默认所有调用直接通过。
    /// </summary>
    internal bool PauseRead { get; init; }
    /// <summary>
    /// 更新暂停发生在真实provider调用前，可检出快照绕过更新许可。
    /// </summary>
    internal bool PauseUpdate { get; init; }
    /// <summary>
    /// 自有输入工厂只替换注释页面，父变量数据仍来自真实存储。
    /// </summary>
    internal Func<HistoryReadDetails, IUaHistoryReader>? AnnotationReaderFactory { get; init; }
    /// <summary>
    /// 模拟provider已提交后丢失结果，不能让测试把未知副作用当作回滚。
    /// </summary>
    internal Action? AfterCommit { get; set; }
    /// <summary>
    /// 实际开读、归还和更新调用使用原子计数供并发断言。
    /// </summary>
    private int _opened, _released, _updates;
    /// <summary>
    /// 已取得的独占注释游标数量。
    /// </summary>
    internal int Opened => Volatile.Read(ref _opened);
    /// <summary>
    /// 已归还的不同注释游标数量。
    /// </summary>
    internal int Released => Volatile.Read(ref _released);
    /// <summary>
    /// 已实际进入provider的注释更新调用数量。
    /// </summary>
    internal int Updates => Volatile.Read(ref _updates);

    /// <summary>
    /// 固定测试自己的生产存储，不修改服务器或管理器的内部状态。
    /// </summary>
    internal AnnotationHistoryProbe(UaMemoryHistoryStore source) => _source = source;

    /// <summary>
    /// 父变量历史始终经过生产读取器，不用注释样本伪装数据存在域。
    /// </summary>
    public ValueTask<IUaHistoryReader> OpenReaderAsync(UaNodeId nodeId, HistoryReadDetails details, CancellationToken cancellationToken = default)
        => _source.OpenReaderAsync(nodeId, details, cancellationToken);

    /// <summary>
    /// 普通数据提交不取得注释暂停点，验证两种来源的独立性。
    /// </summary>
    public ValueTask<HistoryUpdateResult> UpdateAsync(HistoryUpdateDetails details, UaHistoryUpdateContext context,
        CancellationToken cancellationToken = default) => _source.UpdateAsync(details, context, cancellationToken);

    /// <summary>
    /// 在真实快照已取得后暂停，取消或抛错仍由本入口释放其独占游标。
    /// </summary>
    public async ValueTask<IUaHistoryReader> OpenAnnotationReaderAsync(UaNodeId nodeId, HistoryReadDetails details, CancellationToken cancellationToken = default)
    {
        var source = AnnotationReaderFactory?.Invoke(details) ?? await _source.OpenAnnotationReaderAsync(nodeId, details, cancellationToken);
        var number = Interlocked.Increment(ref _opened);
        var reader = new HistoryReaderProbe(source, () => Interlocked.Increment(ref _released), false);
        try
        {
            if (PauseRead && number == 1)
            {
                ReadEntered.TrySetResult();
                await ResumeRead.Task.WaitAsync(cancellationToken);
            }
            return reader;
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 有界暂停之后仍调用生产提交，故障回调发生在实际归档已改变之后。
    /// </summary>
    public async ValueTask<HistoryUpdateResult> UpdateAnnotationsAsync(UpdateStructureDataDetails details, UaHistoryUpdateContext context,
        CancellationToken cancellationToken = default)
    {
        var number = Interlocked.Increment(ref _updates);
        if (PauseUpdate && number == 1)
        {
            UpdateEntered.TrySetResult();
            await ResumeUpdate.Task.WaitAsync(cancellationToken);
        }
        var result = await _source.UpdateAnnotationsAsync(details, context, cancellationToken);
        AfterCommit?.Invoke();
        return result;
    }
}
