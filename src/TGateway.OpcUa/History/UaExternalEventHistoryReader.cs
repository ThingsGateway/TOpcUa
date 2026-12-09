using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>外部事件页复用游标独占的过滤计划，按配置合并匹配结果或保留原始页边界。</summary>
internal sealed class UaExternalEventHistoryReader : IUaHistoryReader
{
    /// <summary>读取事件内固定的标准时间字段，不按每个事件重新构造限定路径。</summary>
    private static readonly string TimeKey = UaEvent.FieldKey([new UaQualifiedName(0, "Time")], UaAttributeIds.Value);
    /// <summary>UA时间零点用来区分未指定的请求端点。</summary>
    private static readonly DateTime MinimumTimestamp = DateTime.FromFileTimeUtc(0);
    /// <summary>当前类型目录校验已声明类型，网络读取中的缺失类型交给接收权限筛除。</summary>
    private readonly UaAddressSpace _space;
    /// <summary>稳定源仅交付请求半开区间内的记录，两端相等时为同一时刻。</summary>
    private readonly DateTime _low, _high;
    /// <summary>缺少起点或起点晚于终点时按反向输出，末端从范围中排除。</summary>
    private readonly bool _reverse, _excludeEnd;
    /// <summary>少数外部归档按时间升序范围定义边界，与输出方向无关。</summary>
    private readonly bool _chronologicalBounds;
    /// <summary>跨页保留已验证的最后时刻，源不得把旧事件插到后继页中。</summary>
    private DateTime? _previousTime;
    /// <summary>调用者转交的外部快照，在完成、取消、失败或释放时关闭。</summary>
    private IUaEventHistorySource? _source;
    /// <summary>当前地址空间编译的游标专属计划及其查询预算。</summary>
    private UaEventFilterPlan? _filter;
    /// <summary>剩余未消费页的独占数组，源必须将此页成本包含在固定保留预算中。</summary>
    private UaHistoryEventPage? _page;
    /// <summary>固定页长及扫描总数，调用方不能通过翻页重置预算。</summary>
    private readonly int _pageSize, _maximumEvents;
    /// <summary>修改档案必须按事件位置返回对应的修改事实。</summary>
    private readonly bool _modified;
    /// <summary>当前页位置和累计已从源取得的事件数。</summary>
    private int _offset, _consumed;
    /// <summary>源报告最后一页后不再进行I/O。</summary>
    private bool _ended;
    /// <summary>过滤计划、源和最大页的保守常驻预算。</summary>
    public long RetainedBytes { get; }

    /// <summary>保留外部源的原始页边界，筛空但已消耗原始记录的页仍允许继续。</summary>
    internal bool PreserveSourcePages { get; }

    /// <summary>网络会话在每页交付前更新当前授权上下文，可信进程内读取保留全部事件。</summary>
    internal UaAuthorizationContext? Authorization { private get; set; }

    /// <summary>验证完整请求和源预算后固定过滤器，构造失败由公开工厂释放源。</summary>
    internal UaExternalEventHistoryReader(IUaEventHistorySource source, ReadEventDetails details,
        UaAddressSpace space, UaHistoryOptions options)
    {
        if (details.Filter == null)
            throw new UaException(UaStatusCodes.BadEventFilterInvalid, "Event history requires an event filter.");
        if (details is ReadEventDetailsSorted { SortClause.Length: > 0 })
            throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "The external event stream does not support field sorting.");
        UaMemoryHistoryStore.ValidateRaw(new ReadRawModifiedDetails
        {
            StartTime = details.StartTime, EndTime = details.EndTime, NumValuesPerNode = details.NumValuesPerNode
        });
        if (details.StartTime.Kind == DateTimeKind.Local || details.EndTime.Kind == DateTimeKind.Local)
            throw new UaException(UaStatusCodes.BadInvalidTimestamp, "Event history bounds must be UTC timestamps.");
        var filter = new UaEventFilterPlan(details.Filter, space);
        if (filter.Status != UaStatusCodes.Good)
            throw new UaException(filter.Status, "The event history filter is invalid.");
        var sourceBytes = source.RetainedBytes;
        if (sourceBytes < 0 || sourceBytes > options.MaximumRetainedBytesPerSession)
            throw new UaException(UaStatusCodes.BadNoContinuationPoints, "The external event source exceeds its retained-byte budget.");
        var filterBudget = options.MaximumRetainedBytesPerSession - sourceBytes - 256;
        if (filterBudget < filter.RetainedBytes)
            throw new UaException(UaStatusCodes.BadNoContinuationPoints, "The external event source exceeds its retained-byte budget.");
        filter.LimitRetainedBytes(filterBudget);
        var hasStart = details.StartTime > MinimumTimestamp;
        var hasEnd = details.EndTime > MinimumTimestamp;
        _reverse = !hasStart || hasEnd && details.StartTime > details.EndTime;
        _excludeEnd = hasStart && hasEnd && details.StartTime != details.EndTime;
        _low = hasStart && hasEnd ? (_reverse ? details.EndTime : details.StartTime) : hasStart ? details.StartTime : MinimumTimestamp;
        _high = hasStart && hasEnd ? (_reverse ? details.StartTime : details.EndTime) : hasEnd ? details.EndTime : DateTime.MaxValue;
        _space = space;
        _source = source;
        _filter = filter;
        _pageSize = details.NumValuesPerNode == 0 ? options.PageSize : (int)Math.Min(details.NumValuesPerNode, (uint)options.PageSize);
        _maximumEvents = options.MaximumProcessedRawValues;
        _modified = details is ReadEventDetails2 { ReadModified: true };
        _chronologicalBounds = options.UseChronologicalEventBounds;
        PreserveSourcePages = options.PreserveEventSourcePages;
        RetainedBytes = filter.HasGraphWorkspace ? options.MaximumRetainedBytesPerSession
            : checked(sourceBytes + filter.RetainedBytes + 256);
    }

    /// <summary>按已固定的页合同进入独立读取状态，字段始终由结果页拥有。</summary>
    public ValueTask<UaHistoryPage> ReadAsync(int maximumValues, CancellationToken cancellationToken = default)
        => PreserveSourcePages ? ReadSourcePageAsync(maximumValues, cancellationToken) : ReadMergedPageAsync(maximumValues, cancellationToken);

    /// <summary>合并匹配事件填充结果页，取消或源错误后关闭整个游标，不能重读半页。</summary>
    private async ValueTask<UaHistoryPage> ReadMergedPageAsync(int maximumValues, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_filter == null, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumValues, 1);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var maximum = Math.Min(maximumValues, _pageSize);
            var events = new List<HistoryEventFieldList>(maximum);
            List<ModificationInfo>? changes = _modified ? new(maximum) : null;
            while (events.Count < maximum && await FindNextAsync(cancellationToken).ConfigureAwait(false))
            {
                var value = _page!.Events[_offset];
                var change = _modified ? _page.ModificationInfos![_offset] : null;
                _offset++;
                events.Add(new HistoryEventFieldList { EventFields = _filter!.Select(value) });
                if (changes != null)
                    changes.Add(new ModificationInfo
                    {
                        ModificationTime = change!.ModificationTime, UserName = change.UserName, UpdateType = change.UpdateType
                    });
            }
            cancellationToken.ThrowIfCancellationRequested();
            var more = await FindNextAsync(cancellationToken).ConfigureAwait(false);
            return new UaHistoryPage(Array.Empty<UaDataValue>(), changes?.ToArray(), more) { Events = events.ToArray() };
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>先消费一个有界原始页，再按会话授权及标准过滤投影；不提前扫描后继页。</summary>
    private async ValueTask<UaHistoryPage> ReadSourcePageAsync(int maximumValues, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_filter == null, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumValues, 1);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var any = await MoveNextAsync(Math.Min(maximumValues, _pageSize), cancellationToken).ConfigureAwait(false);
            var events = new List<HistoryEventFieldList>(any ? _page!.Events.Length : 0);
            List<ModificationInfo>? changes = _modified ? new() : null;
            if (any)
                for (; _offset < _page!.Events.Length; _offset++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var value = _page.Events[_offset];
                    if (Authorization?.CanReceiveHistoricalEvent(value) == false || !_filter!.Matches(value)) continue;
                    events.Add(new() { EventFields = _filter!.Select(value) });
                    if (changes != null)
                    {
                        var change = _page.ModificationInfos![_offset];
                        changes.Add(new ModificationInfo { ModificationTime = change.ModificationTime,
                            UserName = change.UserName, UpdateType = change.UpdateType });
                    }
                }
            cancellationToken.ThrowIfCancellationRequested();
            return new UaHistoryPage(Array.Empty<UaDataValue>(), changes?.ToArray(), !_ended) { Events = events.ToArray() };
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>探测下一条真实匹配再公布续点，过滤为空的中间页或尾部不额外产生空响应。</summary>
    private async ValueTask<bool> FindNextAsync(CancellationToken cancellationToken)
    {
        while (await MoveNextAsync(_pageSize, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = _page!.Events[_offset];
            var matches = Authorization?.CanReceiveHistoricalEvent(value) != false && _filter!.Matches(value);
            if (matches) return true;
            _offset++;
        }
        return false;
    }

    /// <summary>页长度、修改布局和累计扫描配额由SDK检查，后继空页不能制造无限续点。</summary>
    private async ValueTask<bool> MoveNextAsync(int maximum, CancellationToken cancellationToken)
    {
        if (_page != null && _offset < _page.Events.Length) return true;
        _page = null;
        _offset = 0;
        if (_ended) return false;
        var page = await _source!.ReadAsync(maximum, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (page.Events == null || page.Events.Length > maximum || page.Events.Length == 0 && page.HasMore
            || _modified != (page.ModificationInfos != null)
            || page.ModificationInfos != null && page.ModificationInfos.Length != page.Events.Length)
            throw new UaException(UaStatusCodes.BadUnexpectedError, "The external event source returned an invalid page.");
        if (page.Events.Length > _maximumEvents - _consumed)
            throw new UaException(UaStatusCodes.BadTooManyOperations, "The external event scan budget is exhausted.");
        foreach (var value in page.Events)
        {
            if (value == null || (_space.TryGetNode(value.EventType, out var type)
                ? type!.NodeClass != NodeClass.ObjectType || !_space.IsSubtypeOf(value.EventType, UaNodeIds.BaseEventType)
                : Authorization == null))
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "The external event source returned an invalid event type.");
            var time = value.Read(TimeKey).GetDateTime();
            if (time.Kind == DateTimeKind.Local || time <= MinimumTimestamp || time < _low || time > _high
                || _excludeEnd && time == (_reverse && !_chronologicalBounds ? _low : _high)
                || _previousTime.HasValue && (_reverse ? time > _previousTime : time < _previousTime))
                throw new UaException(UaStatusCodes.BadInvalidTimestamp, "The external event source returned a timestamp outside the requested range.");
            _previousTime = time;
        }
        _consumed += page.Events.Length;
        _ended = !page.HasMore;
        _page = page;
        return page.Events.Length != 0;
    }

    /// <summary>移交源的释放只发生一次，同时解除已交付页和过滤工作区引用。</summary>
    public void Dispose()
    {
        Authorization = null;
        _filter = null;
        _page = null;
        Interlocked.Exchange(ref _source, null)?.Dispose();
    }
}
