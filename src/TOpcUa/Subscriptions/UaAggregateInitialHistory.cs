using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 一次过滤器代次的历史初值读取，异步I/O不持有订阅锁，游标在成功、故障和取消时都由本次读取释放。
/// </summary>
internal sealed class UaAggregateInitialHistory
{
    /// <summary>
    /// 原订阅对象和原监控项引用共同防止删除重建后把迟到结果提交到相同数字身份。
    /// </summary>
    internal UaSubscriptionState Subscription { get; }
    /// <summary>
    /// 原监控项拥有来源节点和不可变范围，不借用请求中的可变对象。
    /// </summary>
    internal UaMonitoredItemState Item { get; }
    /// <summary>
    /// 原过滤器引用是提交代次，等价修改保留它，替换或禁用后不再接受旧历史。
    /// </summary>
    internal UaAggregateMonitoredItemState Filter { get; }
    /// <summary>
    /// 注释快照独立于父变量原始记录，读取成功后才交给同一初值代次提交。
    /// </summary>
    internal UaHistoryAnnotation[] Annotations { get; private set; } = Array.Empty<UaHistoryAnnotation>();
    /// <summary>
    /// 初次快照的UTC终点固定，provider的未来右边界不能提前进入实时采样。
    /// </summary>
    private readonly DateTime _end;
    /// <summary>
    /// 开始时固定当前网格，后继禁用或替换不能改变已经发给provider的查询。
    /// </summary>
    private readonly DateTime _start;
    /// <summary>
    /// 范围解析结果不可变，历史与实时值必须选择相同元素。
    /// </summary>
    private readonly UaNumericRange? _range;

    /// <summary>
    /// 只固定当前代次的业务引用，实际打开provider在离开状态锁后进行。
    /// </summary>
    internal UaAggregateInitialHistory(UaSubscriptionState subscription, UaMonitoredItemState item,
        UaAggregateMonitoredItemState filter, DateTime end, UaNumericRange? range)
    {
        Subscription = subscription;
        Item = item;
        Filter = filter;
        _end = end;
        _start = filter.NextStartTime;
        _range = range;
    }

    /// <summary>
    /// 原始页按实际页限读取并有界编码；空非末页、超页、倒序、缺失来源时间和预算不足均明确拒绝。
    /// 注释快照需要包含固定终点，因此将公开右开时间域推进一个时钟刻度；最大时间使用开放终点避免溢出。
    /// </summary>
    internal async ValueTask<UaHistoryRecord[]> ReadAsync(IUaHistoryStore store, int pageSize, CancellationToken cancellationToken)
    {
        var values = await ReadValuesAsync(store, pageSize, cancellationToken).ConfigureAwait(false);
        if (!Filter.IsAnnotationCount) return values;
        var annotations = store as IUaAnnotationHistoryStore
            ?? throw new UaException(UaStatusCodes.BadAggregateNotSupported, "AnnotationCount requires an annotation history provider.");
        using var reader = await annotations.OpenAnnotationReaderAsync(Item.NodeId, new ReadRawModifiedDetails
        {
            StartTime = _start,
            EndTime = _end == DateTime.MaxValue ? default : _end.AddTicks(1),
            NumValuesPerNode = (uint)pageSize
        }, cancellationToken).ConfigureAwait(false);
        long bytes = 0;
        foreach (var value in values) bytes += value.Body.LongLength + 64L;
        if (reader.RetainedBytes < 0 || reader.RetainedBytes > Filter.MaximumBytes - bytes)
            throw new UaException(UaStatusCodes.BadTooManyOperations, "The annotation snapshot exceeds the shared aggregate byte budget.");
        var records = new List<UaHistoryAnnotation>();
        long scanned = values.Length;
        (DateTime Source, DateTime Created)? previous = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await reader.ReadAsync(pageSize, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (page.Events != null || page.ModificationInfos != null || page.DataValues == null || page.DataValues.Length > pageSize
                || page.HasMore && page.DataValues.Length == 0)
                throw new UaException(UaStatusCodes.BadContinuationPointInvalid, "The initial annotation reader returned an invalid raw page.");
            foreach (var input in page.DataValues)
            {
                if (++scanned > Filter.MaximumSamples + 2L)
                    throw new UaException(UaStatusCodes.BadTooManyOperations, "Initial annotations exceeded the shared aggregate scan budget.");
                var annotation = UaHistoryAnnotation.Capture(input);
                var key = (annotation.Record.Timestamp, annotation.AnnotationTime);
                if (previous.HasValue && key.CompareTo(previous.Value) <= 0)
                    throw new UaException(UaStatusCodes.BadInvalidTimestamp, "Initial annotation identities must be strictly ordered.");
                previous = key;
                if (key.Timestamp < _start || key.Timestamp > _end) continue;
                var size = annotation.Record.Body.LongLength + 96L;
                if (values.Length + records.Count >= Filter.MaximumSamples || size > Filter.MaximumBytes - bytes)
                    throw new UaException(UaStatusCodes.BadTooManyOperations, "Initial annotations exceed the shared aggregate sample or byte budget.");
                records.Add(annotation);
                bytes += size;
            }
            if (!page.HasMore)
            {
                Annotations = records.ToArray();
                return values;
            }
        }
    }

    /// <summary>
    /// 原始数据快照与注释读取分开释放，普通函数不承担注释扫描与分配成本。
    /// </summary>
    private async ValueTask<UaHistoryRecord[]> ReadValuesAsync(IUaHistoryStore store, int pageSize, CancellationToken cancellationToken)
    {
        using var reader = await store.OpenReaderAsync(Item.NodeId, new ReadRawModifiedDetails
        {
            StartTime = _start,
            EndTime = _end,
            NumValuesPerNode = (uint)pageSize,
            ReturnBounds = true
        }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (reader.RetainedBytes < 0 || reader.RetainedBytes > Filter.MaximumBytes)
            throw new UaException(UaStatusCodes.BadTooManyOperations, "The initial aggregate history snapshot exceeds its byte budget.");
        var records = new List<UaHistoryRecord>();
        long bytes = 0;
        long scanned = 0;
        DateTime? previous = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await reader.ReadAsync(pageSize, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (page.Events != null || page.ModificationInfos != null || page.DataValues == null || page.DataValues.Length > pageSize
                || page.HasMore && page.DataValues.Length == 0)
                throw new UaException(UaStatusCodes.BadContinuationPointInvalid, "The initial aggregate history reader returned an invalid raw page.");
            foreach (var input in page.DataValues)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++scanned > Filter.MaximumSamples + 2L)
                    throw new UaException(UaStatusCodes.BadTooManyOperations, "Initial aggregate history exceeded its scan budget including boundary values.");
                if (input.Value == null && input.StatusCode == UaStatusCodes.BadBoundNotFound) continue;
                if (input.SourceTimestamp is not { } time || time.Kind == DateTimeKind.Local || time < DateTime.FromFileTimeUtc(0))
                    throw new UaException(UaStatusCodes.BadInvalidTimestamp, "Initial aggregate history requires valid source timestamps.");
                if (previous.HasValue && time <= previous.Value)
                    throw new UaException(UaStatusCodes.BadInvalidTimestamp, "Initial aggregate history must have strictly increasing source timestamps.");
                previous = time;
                if (time > _end) continue;
                var value = UaNode.ApplyRange(input, _range);
                var record = new UaHistoryRecord(value);
                var size = record.Body.LongLength + 64L;
                if (records.Count == Filter.MaximumSamples || size > Filter.MaximumBytes - bytes)
                    throw new UaException(UaStatusCodes.BadTooManyOperations, "Initial aggregate history exceeds its sample or byte budget.");
                records.Add(record);
                bytes += size;
            }
            if (!page.HasMore) return records.ToArray();
        }
    }
}
