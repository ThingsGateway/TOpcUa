using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>可选整请求验证只检查跨度，节点失败继续由正常provider调用按节点报告。</summary>
internal sealed class ValidatingHistoryStore : IUaHistoryStore, IUaHistoryRequestValidator
{
    /// <summary>使用真实SDK内置归档验证分页及释放。</summary>
    private readonly IUaHistoryStore _inner;
    /// <summary>指定节点模拟独立的数据源读取失败。</summary>
    internal UaNodeId Denied { get; set; }
    /// <summary>请求校验次数与节点打开次数分别计量。</summary>
    internal int Validations { get; private set; }
    /// <summary>确定整请求拒绝发生在任何新游标创建之前。</summary>
    internal int Opened { get; private set; }
    /// <summary>可控异步校验用来证明取消不泄漏新游标。</summary>
    internal TaskCompletionSource? ValidationStarted { get; init; }
    /// <summary>只在用例需要时进入等待取消的校验阶段。</summary>
    internal bool WaitForCancellation { get; init; }
    /// <summary>错误扩展忽略取消返回成功时，SDK仍必须阻止后继节点打开。</summary>
    internal bool SuppressCancellation { get; init; }

    /// <summary>包装现有provider而不修改其归档算法。</summary>
    internal ValidatingHistoryStore(IUaHistoryStore inner) => _inner = inner;

    /// <summary>整体无效跨度返回服务故障，取消由相同请求令牌控制。</summary>
    public async ValueTask ValidateReadAsync(HistoryReadDetails details, CancellationToken cancellationToken = default)
    {
        Validations++;
        if (WaitForCancellation)
        {
            ValidationStarted!.SetResult();
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            catch (OperationCanceledException) when (SuppressCancellation) { return; }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (details is ReadRawModifiedDetails raw && raw.EndTime - raw.StartTime > TimeSpan.FromSeconds(20))
            throw new UaException(UaStatusCodes.BadHistoryOperationInvalid, "The requested historical range is too large.");
    }

    /// <summary>节点拒绝仍使用普通UaException，SDK必须保持单项错误语义。</summary>
    public ValueTask<IUaHistoryReader> OpenReaderAsync(UaNodeId nodeId, HistoryReadDetails details,
        CancellationToken cancellationToken = default)
    {
        Opened++;
        if (nodeId == Denied) throw new UaException(UaStatusCodes.BadNotReadable, "The node cannot be read from this source.");
        return _inner.OpenReaderAsync(nodeId, details, cancellationToken);
    }

    /// <summary>修改直接交给已有provider，不把读取的整体校验施加到其他服务。</summary>
    public ValueTask<HistoryUpdateResult> UpdateAsync(HistoryUpdateDetails details, UaHistoryUpdateContext context,
        CancellationToken cancellationToken = default) => _inner.UpdateAsync(details, context, cancellationToken);
}
