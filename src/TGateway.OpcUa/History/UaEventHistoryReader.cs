using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 事件游标独占不可变记录索引与过滤工作区，逐页读取事件快照并跳过未匹配事件，空尾不制造无进展续点。
/// </summary>
internal sealed class UaEventHistoryReader : IUaHistoryReader
{
    /// <summary>
    /// 记录、字段和解码工作区的保守索引预算，最终会话准入仍受总保留字节限制。
    /// </summary>
    private const int RecordIndexBytes = 128, FieldPlanBytes = 256;

    /// <summary>
    /// 释放后解除全部旧事件引用，存储后继替换不会改变活动页。
    /// </summary>
    private UaHistoryEventRecord[]? _records;

    /// <summary>
    /// 每个游标拥有独立的可复用过滤工作区，不在不同会话之间共享可变计划。
    /// </summary>
    private UaEventFilterPlan? _filter;

    /// <summary>
    /// 修改档案使用HistoryModifiedEvent，空结果仍保留请求所选正文类型。
    /// </summary>
    private readonly bool _modified;

    /// <summary>
    /// 只在整页完成后推进，取消或编码错误不会跳过尚未交付的事件。
    /// </summary>
    private int _offset;

    /// <summary>
    /// 所有候选正文、事件快照、索引和过滤输入均计入保守保留长度。
    /// </summary>
    public long RetainedBytes { get; }

    /// <summary>网络会话在每页交付前提供当前授权上下文，可信进程内读取不设置此值。</summary>
    internal UaAuthorizationContext? Authorization { private get; set; }

    /// <summary>
    /// 构造时固定选择与条件，必要时按独立排序字段一次排序；标准范围定位由存储在同一提交边界完成。
    /// </summary>
    internal UaEventHistoryReader(UaHistoryEventRecord[] records, ReadEventDetails details, UaAddressSpace space, int maximumSortValues,
        CancellationToken cancellationToken)
    {
        if (details.Filter == null)
            throw new UaException(UaStatusCodes.BadEventFilterInvalid, "Event history requires an event filter.");
        var filter = new UaEventFilterPlan(details.Filter, space);
        if (filter.Status != UaStatusCodes.Good)
            throw new UaException(filter.Status, "The event history filter is invalid.");
        _modified = details is ReadEventDetails2 { ReadModified: true };
        long bytes = UaMessageEncoding.EncodeExtension(details.Filter).Body!.LongLength * 2
            + (long)(details.Filter.SelectClauses?.Length ?? 0) * FieldPlanBytes;
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bytes = checked(bytes + record.RetainedBytes + RecordIndexBytes);
        }
        if (details is ReadEventDetailsSorted { SortClause: { Length: > 0 } sorting })
        {
            if (sorting.Length > UaEvent.MaximumFields)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The event history sort field limit was exceeded.");
            if ((long)records.Length * sorting.Length > maximumSortValues)
                throw new UaException(UaStatusCodes.BadTooManyOperations, "The event history sort key budget was exceeded.");
            var fields = new SimpleAttributeOperand[sorting.Length];
            var orders = new SortOrderType[sorting.Length];
            for (var index = 0; index < sorting.Length; index++)
            {
                var rule = sorting[index];
                if (rule == null || rule.SortOrder is not (SortOrderType.Ascending or SortOrderType.Descending))
                    throw new UaException(UaStatusCodes.BadInvalidArgument, "The event history sort order is invalid.");
                fields[index] = rule.EventField;
                orders[index] = rule.SortOrder;
            }
            var sortingPlan = new UaEventFilterPlan(new EventFilter { SelectClauses = fields }, space);
            if (sortingPlan.Status != UaStatusCodes.Good)
                throw new UaException(UaStatusCodes.BadEventFilterInvalid, "The event history sort fields are invalid.");
            foreach (var status in sortingPlan.Result.SelectClauseResults ?? Array.Empty<uint>())
                if (status != UaStatusCodes.Good)
                    throw new UaException(UaStatusCodes.BadEventFilterInvalid, "An event history sort field is invalid.");
            var entries = new UaHistoryEventSortEntry[records.Length];
            for (var index = 0; index < entries.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                entries[index] = new UaHistoryEventSortEntry(records[index], sortingPlan.Select(records[index].ToEvent()), index);
            }
            try { Array.Sort(entries, (left, right) => Compare(left, right, orders, cancellationToken)); }
            catch (InvalidOperationException exception) when (exception.InnerException is UaException or OperationCanceledException)
            {
                ExceptionDispatchInfo.Throw(exception.InnerException!);
            }
            for (var index = 0; index < entries.Length; index++) records[index] = entries[index].Record;
        }
        _records = records;
        _filter = filter;
        RetainedBytes = bytes;
    }

    /// <summary>
    /// 公开页拥有全部字段副本，筛选完成后按准确数量分配，成功交付前不推进游标。
    /// </summary>
    public ValueTask<UaHistoryPage> ReadAsync(int maximumValues, CancellationToken cancellationToken = default)
    {
        var (indices, count, next) = SelectPage(maximumValues, cancellationToken);
        var records = _records!;
        var values = new HistoryEventFieldList[count];
        var changes = _modified ? new ModificationInfo[count] : null;
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var record = records[indices[index]];
            values[index] = new HistoryEventFieldList { EventFields = _filter!.Select(record.ToEvent()) };
            if (changes != null)
            {
                changes[index] = new ModificationInfo();
                SetModification(changes[index], record);
            }
        }
        var page = new UaHistoryPage(Array.Empty<UaDataValue>(), changes, next < records.Length) { Events = values };
        cancellationToken.ThrowIfCancellationRequested();
        _offset = next;
        return ValueTask.FromResult(page);
    }

    /// <summary>
    /// 网络响应按源生成的字段顺序同步编码；回调只复用当前行，最终正文独占，取消或编码失败均保留原游标。
    /// </summary>
    internal (UaExtensionObject Body, int Count, bool HasMore) ReadEncoded(int maximumValues, CancellationToken cancellationToken = default)
    {
        var (indices, count, next) = SelectPage(maximumValues, cancellationToken);
        var records = _records!;
        var filter = _filter!;
        var fields = new UaVariant[filter.SelectedFieldCount];
        var row = new HistoryEventFieldList { EventFields = fields };
        var state = (Records: records, Indices: indices, Filter: filter, Row: row, Cancellation: cancellationToken,
            Change: _modified ? new ModificationInfo() : null);
        var buffer = UaMessageEncoding.RentEncodingBuffer();
        try
        {
            var writer = new UaBinaryWriter(buffer);
            if (_modified)
            {
                UaProtocolCodec.WriteHistoryModifiedEventSequence(ref writer, state, count, static (state, index) =>
                {
                    state.Cancellation.ThrowIfCancellationRequested();
                    state.Filter.SelectBorrowed(state.Records[state.Indices[index]].ToEvent(), state.Row.EventFields!);
                    return state.Row;
                }, count, static (state, index) =>
                {
                    state.Cancellation.ThrowIfCancellationRequested();
                    SetModification(state.Change!, state.Records[state.Indices[index]]);
                    return state.Change!;
                });
            }
            else
                UaProtocolCodec.WriteHistoryEventSequence(ref writer, state, count, static (state, index) =>
                {
                    state.Cancellation.ThrowIfCancellationRequested();
                    state.Filter.SelectBorrowed(state.Records[state.Indices[index]].ToEvent(), state.Row.EventFields!);
                    return state.Row;
                });
            var body = UaMessageEncoding.CopyExtensionBody(
                _modified ? UaBinaryEncodingIds.HistoryModifiedEvent : UaBinaryEncodingIds.HistoryEvent, buffer.Span);
            cancellationToken.ThrowIfCancellationRequested();
            _offset = next;
            return (body, count, next < records.Length);
        }
        finally
        {
            UaMessageEncoding.ReturnEncodingBuffer(buffer);
        }
    }

    /// <summary>
    /// 两种交付方式共用一次筛选和下一条匹配探测；只保存记录下标，不复制事件或修改游标。
    /// </summary>
    private (int[] Indices, int Count, int Next) SelectPage(int maximumValues, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_records == null, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumValues, 1);
        cancellationToken.ThrowIfCancellationRequested();
        var records = _records!;
        var indices = new int[Math.Min(maximumValues, records.Length - _offset)];
        var count = 0;
        var next = _offset;
        for (; next < records.Length; next++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = records[next].ToEvent();
            if (Authorization?.CanReceiveHistoricalEvent(value) == false || !_filter!.Matches(value)) continue;
            if (count == maximumValues) break;
            indices[count++] = next;
        }
        return (indices, count, next);
    }

    /// <summary>
    /// 修改档案的作者、时间和操作类型来自同一记录，独占页与同步编码共用这组映射。
    /// </summary>
    private static void SetModification(ModificationInfo target, UaHistoryEventRecord record)
    {
        var context = record.Modification!.Value;
        target.ModificationTime = context.ModificationTime;
        target.UserName = context.UserName;
        target.UpdateType = record.UpdateType;
    }

    /// <summary>
    /// 各排序字段按请求方向比较，null有固定位置，完全并列时保留原时间与身份顺序。
    /// </summary>
    private static int Compare(UaHistoryEventSortEntry left, UaHistoryEventSortEntry right, SortOrderType[] orders, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        for (var index = 0; index < orders.Length; index++)
        {
            var a = left.Fields[index];
            var b = right.Fields[index];
            var firstNull = UaFilterOperations.IsNull(a);
            var secondNull = UaFilterOperations.IsNull(b);
            var comparison = firstNull || secondNull ? firstNull == secondNull ? 0 : firstNull ? -1 : 1
                : UaFilterOperations.Compare(a, b) ?? throw new UaException(UaStatusCodes.BadTypeMismatch, "Event sort values are not comparable.");
            if (comparison != 0) return orders[index] == SortOrderType.Descending ? -Math.Sign(comparison) : Math.Sign(comparison);
        }
        return left.Position.CompareTo(right.Position);
    }

    /// <summary>
    /// 同时解除旧正文和模型计划引用，不影响存储或其他游标。
    /// </summary>
    public void Dispose()
    {
        Authorization = null;
        _records = null;
        _filter = null;
    }
}

/// <summary>
/// 排序构造阶段的临时字段快照，排序结束后不由长期游标保留。
/// </summary>
internal readonly record struct UaHistoryEventSortEntry(UaHistoryEventRecord Record, UaVariant[] Fields, int Position);
