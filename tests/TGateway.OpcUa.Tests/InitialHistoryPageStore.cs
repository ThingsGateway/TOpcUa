using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 以生产provider接口返回协议错误页面，测试边界只控制外部输入和实际资源计数。
/// </summary>
internal sealed class InitialHistoryPageStore : IUaHistoryStore
{
    /// <summary>
    /// 固定的异常页面分区，不改变被测管理器或过滤器状态。
    /// </summary>
    private readonly string _partition;
    /// <summary>
    /// 原始时间网格由用例提供，倒序和重复时刻独立于系统时间。
    /// </summary>
    private readonly DateTime _origin;
    /// <summary>
    /// 原子计数用于证明拒绝发生在实际开读、分页或释放阶段。
    /// </summary>
    private int _opened, _released, _reads;
    /// <summary>
    /// 当前用例已经取得的实际读取器数。
    /// </summary>
    internal int Opened => Volatile.Read(ref _opened);
    /// <summary>
    /// 当前用例已经结束的不同读取器数。
    /// </summary>
    internal int Released => Volatile.Read(ref _released);
    /// <summary>
    /// 读取器调用总数检出持续未来页面造成的无界扫描。
    /// </summary>
    internal int Reads => Volatile.Read(ref _reads);

    /// <summary>
    /// 只选择输入分区，所有断言保留在测试方法中。
    /// </summary>
    internal InitialHistoryPageStore(string partition, DateTime origin)
    {
        _partition = partition;
        _origin = origin;
    }

    /// <summary>
    /// 每次开读创建独占页状态，并使用实际请求终点产生未来右界。
    /// </summary>
    public ValueTask<IUaHistoryReader> OpenReaderAsync(UaNodeId nodeId, HistoryReadDetails details, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _opened);
        return ValueTask.FromResult<IUaHistoryReader>(new InitialHistoryPageReader(this, _partition, _origin, ((ReadRawModifiedDetails)details).EndTime));
    }

    /// <summary>
    /// 当前装饰器只提供初值读取，不伪造历史写入成功。
    /// </summary>
    public ValueTask<HistoryUpdateResult> UpdateAsync(HistoryUpdateDetails details, UaHistoryUpdateContext context, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This owned test provider only supplies initial raw pages.");

    /// <summary>
    /// 由实际读取器在返回页前报告，不通过日志文本安排测试时序。
    /// </summary>
    internal void ReadPage() => Interlocked.Increment(ref _reads);

    /// <summary>
    /// 仅由读取器的第一次释放报告，重复Dispose不能伪造多次归还。
    /// </summary>
    internal void ReleaseReader() => Interlocked.Increment(ref _released);
}
