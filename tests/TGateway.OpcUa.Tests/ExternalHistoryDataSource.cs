using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>真正逐页异步交付的测试快照，统计范围读取与边界访问以检查窗口成本和释放责任。</summary>
internal sealed class ExternalHistoryDataSource : IUaHistoryDataSource
{
    /// <summary>测试夹具拥有的固定数据库，查询只借用它，关闭源时解除借用。</summary>
    private UaDataValue[] _values;
    /// <summary>每次实际读取的有限页长。</summary>
    private readonly int _pageSize;
    /// <summary>首次范围读取可受控失败，验证组合层资源退场。</summary>
    internal Exception? ReadFailure { get; set; }
    /// <summary>测试在范围读取前暂停，用真实异步边界检查调用方修改请求和取消。</summary>
    internal Func<CancellationToken, ValueTask>? BeforeOpen { get; init; }
    /// <summary>测试返回非法数据库页时，组合层应拒绝而不是截断成功。</summary>
    internal Func<UaHistoryPage, UaHistoryPage>? TransformPage { get; init; }
    /// <summary>边界注入只影响外部源返回，计算器仍经过完整公开入口。</summary>
    internal Func<UaDataValue?, UaDataValue?>? TransformBoundary { get; init; }
    /// <summary>记录转移后的源是否已由SDK关闭。</summary>
    internal bool Disposed { get; private set; }
    /// <summary>记录范围游标的实际释放次数。</summary>
    internal int ReadersDisposed { get; set; }
    /// <summary>只有真正交给SDK的原始记录计入此数。</summary>
    internal int ReadValues { get; set; }
    /// <summary>每次边界查询只交付一条，查询次数独立记录。</summary>
    internal int BoundaryCalls { get; private set; }
    /// <summary>测试用固定工作区预算可以覆盖真实边界拒绝。</summary>
    public long RetainedBytes { get; init; } = 256;
    /// <summary>读取时间范围前捕获的全库最早时刻。</summary>
    public DateTime? FirstTimestamp { get; }
    /// <summary>读取时间范围前捕获的全库最晚时刻。</summary>
    public DateTime? LastTimestamp { get; }

    /// <summary>输入已经是稳定排序数据库，查询快照不复制数据库，调用方在关闭前保持输入不变。</summary>
    internal ExternalHistoryDataSource(UaDataValue[] values, int pageSize = 2)
    {
        _values = values;
        _pageSize = pageSize;
        FirstTimestamp = _values.Length == 0 ? null : _values[0].SourceTimestamp;
        LastTimestamp = _values.Length == 0 ? null : _values[^1].SourceTimestamp;
    }

    /// <summary>只为查询窗选择真实记录，异步游标输出页而不预生成所有响应。</summary>
    public async ValueTask<IUaHistoryReader> OpenRangeAsync(DateTime first, DateTime last, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        await Task.Yield();
        if (BeforeOpen != null) await BeforeOpen(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var start = LowerBound(first, false);
        return new ExternalRawHistoryReader(this, _values, start, LowerBound(last, true), _pageSize);
    }

    /// <summary>前边界采用稳定顺序最后一条，等时值不会重复占用范围页。</summary>
    public ValueTask<UaDataValue?> ReadPreviousAsync(DateTime timestamp, bool inclusive, bool nonBadOnly,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        BoundaryCalls++;
        for (var index = _values.Length - 1; index >= 0; index--)
        {
            var value = _values[index];
            if ((inclusive ? value.SourceTimestamp <= timestamp : value.SourceTimestamp < timestamp)
                && (!nonBadOnly || (value.StatusCode & UaStatusCodeMasks.BadSeverity) == 0))
            {
                UaDataValue? result = UaValueOperations.Clone(value);
                return ValueTask.FromResult(TransformBoundary == null ? result : TransformBoundary(result));
            }
        }
        return ValueTask.FromResult<UaDataValue?>(null);
    }

    /// <summary>后边界采用稳定顺序第一条，精确点和坏品质由SDK原算法决定。</summary>
    public ValueTask<UaDataValue?> ReadNextAsync(DateTime timestamp, bool inclusive, bool nonBadOnly,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        BoundaryCalls++;
        foreach (var value in _values)
            if ((inclusive ? value.SourceTimestamp >= timestamp : value.SourceTimestamp > timestamp)
                && (!nonBadOnly || (value.StatusCode & UaStatusCodeMasks.BadSeverity) == 0))
            {
                UaDataValue? result = UaValueOperations.Clone(value);
                return ValueTask.FromResult(TransformBoundary == null ? result : TransformBoundary(result));
            }
        return ValueTask.FromResult<UaDataValue?>(null);
    }

    /// <summary>源引用清除后最终计算游标仍须保有自己的窗口正文。</summary>
    public void Dispose()
    {
        Disposed = true;
        _values = Array.Empty<UaDataValue>();
    }

    /// <summary>模拟数据库的有序索引范围定位，查询窄窗时不物化全库或完整窗口数组。</summary>
    private int LowerBound(DateTime time, bool after)
    {
        var first = 0;
        var end = _values.Length;
        while (first < end)
        {
            var middle = first + (end - first) / 2;
            if (_values[middle].SourceTimestamp < time || after && _values[middle].SourceTimestamp == time) first = middle + 1;
            else end = middle;
        }
        return first;
    }
}
