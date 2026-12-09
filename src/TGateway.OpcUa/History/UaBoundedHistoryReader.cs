using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>把外部组合计算的输出页限制在配置容量内，并独占内部计算游标的释放。</summary>
internal sealed class UaBoundedHistoryReader : IUaHistoryReader
{
    /// <summary>完成或释放后清除内部计算器，避免继续使用旧快照。</summary>
    private IUaHistoryReader? _reader;
    /// <summary>构造时固定的输出上限，不受调用方后续请求大小影响。</summary>
    private readonly int _pageSize;
    /// <summary>内部快照和本层引用的保守保留字节数。</summary>
    public long RetainedBytes { get; }

    /// <summary>只接管已经验证的内部游标，不复制其结果或历史正文。</summary>
    internal UaBoundedHistoryReader(IUaHistoryReader reader, int pageSize, long retainedBytes = 0)
    {
        _reader = reader;
        _pageSize = pageSize;
        RetainedBytes = Math.Max(checked(reader.RetainedBytes + 256), retainedBytes);
    }

    /// <summary>下游仍收到正页长，取消和独占值语义由原计算器保留。</summary>
    public ValueTask<UaHistoryPage> ReadAsync(int maximumValues, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_reader == null, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumValues, 1);
        return _reader!.ReadAsync(Math.Min(maximumValues, _pageSize), cancellationToken);
    }

    /// <summary>多次释放只交付一次内部游标的结束责任。</summary>
    public void Dispose() => Interlocked.Exchange(ref _reader, null)?.Dispose();
}
