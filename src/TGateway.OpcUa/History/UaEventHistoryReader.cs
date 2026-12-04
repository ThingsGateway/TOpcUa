using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 事件游标独占不可变记录索引与过滤工作区，逐页懒解码并跳过未匹配事件，空尾不制造无进展续点。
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
    /// 所有候选正文、索引和过滤输入均计入保守保留长度，不以懒解码宣称零内存。
    /// </summary>
    public long RetainedBytes { get; }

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
            bytes = checked(bytes + record.EncodedBytes + RecordIndexBytes);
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
    /// 检查到下一条真实匹配事件才返回HasMore；尾部全不匹配时，最后一个非空页直接结束。
    /// </summary>
    public ValueTask<UaHistoryPage> ReadAsync(int maximumValues, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_records == null, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumValues, 1);
        cancellationToken.ThrowIfCancellationRequested();
        var records = _records!;
        var values = new List<HistoryEventFieldList>(Math.Min(maximumValues, records.Length - _offset));
        var changes = _modified ? new List<ModificationInfo>(values.Capacity) : null;
        var next = _offset;
        for (; next < records.Length; next++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var record = records[next];
            var value = record.ToEvent();
            if (!_filter!.Matches(value)) continue;
            if (values.Count == maximumValues) break;
            values.Add(new HistoryEventFieldList { EventFields = _filter.Select(value) });
            if (changes != null)
            {
                var context = record.Modification!.Value;
                changes.Add(new ModificationInfo { ModificationTime = context.ModificationTime, UserName = context.UserName,
                    UpdateType = record.UpdateType });
            }
        }
        _offset = next;
        return ValueTask.FromResult(new UaHistoryPage(Array.Empty<UaDataValue>(), changes?.ToArray(), next < records.Length) { Events = values.ToArray() });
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
        _records = null;
        _filter = null;
    }
}

/// <summary>
/// 排序构造阶段的临时字段快照，排序结束后不由长期游标保留。
/// </summary>
internal readonly record struct UaHistoryEventSortEntry(UaHistoryEventRecord Record, UaVariant[] Fields, int Position);
