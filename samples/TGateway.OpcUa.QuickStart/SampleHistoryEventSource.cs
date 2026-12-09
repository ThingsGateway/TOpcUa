using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.QuickStart;

/// <summary>按稳定时间顺序逐页交付不可变事件，标准过滤和字段选择由SDK执行。</summary>
internal sealed class SampleHistoryEventSource : IUaEventHistorySource
{
    /// <summary>一次只交付一条，用于展示筛空中间页后继续读取的行为。</summary>
    private const int PageSize = 1;

    /// <summary>不可变档案由宿主持有，源释放时只结束当前查询。</summary>
    private (DateTime Time, UaEvent Value)[]? _events;

    /// <summary>当前查询的闭合外界和真正排他的终点。</summary>
    private readonly DateTime _low, _high, _excluded;

    /// <summary>反向查询的方向以及是否需要排除终点时刻。</summary>
    private readonly bool _reverse, _excludeEnd;

    /// <summary>下一个尚未检查的事件位置。</summary>
    private int _position;

    /// <summary>示例固定事件仅含八个标准字段，预算保守覆盖最大一页及源状态。</summary>
    public long RetainedBytes => 4096;

    /// <summary>固定请求范围与方向，不保留之后可能被修改的协议请求。</summary>
    internal SampleHistoryEventSource((DateTime Time, UaEvent Value)[] events, DateTime start, DateTime end)
    {
        var minimum = DateTime.FromFileTimeUtc(0);
        var hasStart = start > minimum;
        var hasEnd = end > minimum;
        _reverse = !hasStart || hasEnd && start > end;
        _low = hasStart && hasEnd ? (_reverse ? end : start) : hasStart ? start : minimum;
        _high = hasStart && hasEnd ? (_reverse ? start : end) : hasEnd ? end : DateTime.MaxValue;
        _excludeEnd = hasStart && hasEnd && start != end;
        _excluded = end;
        _events = events;
        _position = _reverse ? events.Length - 1 : 0;
    }

    /// <summary>只转移新的页数组；没有后继匹配范围时直接结束，不制造空续页。</summary>
    public ValueTask<UaHistoryEventPage> ReadAsync(int maximumEvents, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_events == null, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumEvents, 1);
        cancellationToken.ThrowIfCancellationRequested();
        var position = _position;
        var item = Next(ref position);
        if (item == null)
        {
            _position = position;
            return ValueTask.FromResult(new UaHistoryEventPage(Array.Empty<UaEvent>(), false));
        }
        var probe = position;
        var hasMore = Next(ref probe) != null;
        cancellationToken.ThrowIfCancellationRequested();
        _position = position;
        return ValueTask.FromResult(new UaHistoryEventPage(new UaEvent[PageSize] { item }, hasMore));
    }

    /// <summary>结束一次借用，其他事件查询继续共享宿主不可变档案。</summary>
    public void Dispose() => _events = null;

    /// <summary>按方向遍历业务范围，过滤表达式不在提供器中重复实现。</summary>
    private UaEvent? Next(ref int position)
    {
        while (position >= 0 && position < _events!.Length)
        {
            var entry = _events[position];
            position += _reverse ? -1 : 1;
            if (entry.Time >= _low && entry.Time <= _high && (!_excludeEnd || entry.Time != _excluded)) return entry.Value;
        }
        return null;
    }
}
