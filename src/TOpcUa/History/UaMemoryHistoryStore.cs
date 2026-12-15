using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 在配置的容量内按时间索引保存历史值、事件和注释。历史值逐项提交，分页读取使用稳定游标。
/// </summary>
public class UaMemoryHistoryStore : IUaHistoryStore, IUaAnnotationHistoryStore, IUaEventHistoryStore, IUaHistoryCapabilitiesProvider,
    IUaHistoryDataConfigurationProvider, IDisposable
{
    /// <summary>
    /// 内置provider的不可变能力在所有实例间共享，文件存储沿用相同的服务合同。
    /// </summary>
    private static readonly UaHistoryCapabilities SupportedCapabilities = new()
    {
        AccessHistoryData = true,
        AccessHistoryEvents = true,
        InsertData = true,
        ReplaceData = true,
        UpdateData = true,
        DeleteRaw = true,
        DeleteAtTime = true,
        InsertEvent = true,
        ReplaceEvent = true,
        UpdateEvent = true,
        DeleteEvent = true,
        InsertAnnotation = true,
        ServerTimestampSupported = true,
        AggregateFunctions = CreateAggregateFunctions()
    };

    /// <summary>
    /// 返回只读声明而不暴露存储、索引或活动游标；能力本身不表示所有节点都允许历史访问。
    /// </summary>
    public UaHistoryCapabilities Capabilities => SupportedCapabilities;

    /// <summary>
    /// 从协议模型生成的标准身份表取得历史聚合函数的只读 NodeId 清单。
    /// </summary>
    private static IReadOnlyList<UaNodeId> CreateAggregateFunctions()
    {
        var identifiers = UaStandardAggregates.Identifiers;
        var result = new UaNodeId[identifiers.Length];
        for (var index = 0; index < result.Length; index++) result[index] = new UaNodeId(identifiers[index]);
        return Array.AsReadOnly(result);
    }

    /// <summary>
    /// UA DateTime 的线格式原点，早于此时间的输入不能作为历史来源时刻。
    /// </summary>
    private static readonly DateTime MinimumTimestamp = new(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// 当前值、修改记录和容量共用提交锁，任何页快照只看到完整提交后的状态。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>
    /// 一个节点仅创建一个时间序列；读取不存在的节点不会占用节点容量。
    /// </summary>
    private readonly Dictionary<UaNodeId, UaHistorySeries> _series = new();

    /// <summary>
    /// 安装时固定的容量配置，不保留宿主后续可替换的配置入口。
    /// </summary>
    private readonly UaHistoryOptions _options;

    /// <summary>
    /// 逐节点覆盖在构造时转为独占索引和预绑定的读取选项，热读取不反复复制配置对象。
    /// </summary>
    private readonly Dictionary<UaNodeId, (UaHistoricalDataConfiguration Configuration, UaHistoryOptions Options)>? _dataConfigurations;

    /// <summary>
    /// 默认历史配置与实际provider参数相同，不使用服务器另一份可不同的选项推测。
    /// </summary>
    public UaHistoricalDataConfiguration DefaultDataConfiguration { get; }

    /// <summary>
    /// 当前归档正文累计长度；共享正文按逻辑记录分别计入，保持保守容量边界。
    /// </summary>
    private long _encodedBytes;

    /// <summary>
    /// 释放后的新操作明确失败，已经打开的独占游标仍可消费其快照。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 固定有界容量，默认使用内存提交；实际持久化派生存储在同一提交边界写入日志。
    /// </summary>
    public UaMemoryHistoryStore(UaHistoryOptions? options = null)
    {
        var source = options ?? new UaHistoryOptions();
        source.Validate();
        _options = source.DataConfigurations == null ? source : source with { DataConfigurations = null };
        DefaultDataConfiguration = new UaHistoricalDataConfiguration { Stepped = _options.Stepped, AggregateConfiguration = _options.AggregateConfiguration };
        if (source.DataConfigurations is { Count: > 0 } configurations)
        {
            if (configurations.Count > _options.MaximumNodes)
                throw new ArgumentOutOfRangeException(nameof(options), "The history configuration count exceeds the node budget.");
            _dataConfigurations = new(configurations.Count);
            foreach (var pair in configurations)
            {
                if (pair.Key.IsNull || pair.Value == null)
                    throw new ArgumentException("History configuration entries require non-null node and configuration identities.", nameof(options));
                pair.Value.Validate();
                _dataConfigurations.Add(pair.Key, (pair.Value, _options with { Stepped = pair.Value.Stepped, AggregateConfiguration = pair.Value.AggregateConfiguration }));
            }
        }
    }

    /// <summary>
    /// 只读配置无需取得归档提交锁，返回不可变记录而不借用原始配置字典。
    /// </summary>
    public UaHistoricalDataConfiguration GetDataConfiguration(UaNodeId nodeId)
        => _dataConfigurations != null && _dataConfigurations.TryGetValue(nodeId, out var item) ? item.Configuration : DefaultDataConfiguration;

    /// <summary>
    /// 处理游标使用构造时预绑定的同一合同，页间不再解析节点配置或分配选项副本。
    /// </summary>
    private UaHistoryOptions GetDataOptions(UaNodeId nodeId)
        => _dataConfigurations != null && _dataConfigurations.TryGetValue(nodeId, out var item) ? item.Options : _options;

    /// <summary>
    /// 在短锁内取得记录引用快照，正文只在实际取页时解码；不复制整个历史值图。
    /// </summary>
    public ValueTask<IUaHistoryReader> OpenReaderAsync(UaNodeId nodeId, HistoryReadDetails details, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(details);
        cancellationToken.ThrowIfCancellationRequested();
        if (details is ReadProcessedDetails processed)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _series.TryGetValue(nodeId, out var series);
                var annotations = processed.AggregateType is { Length: 1 } && processed.AggregateType[0] == UaNodeIds.AggregateFunctionAnnotationCount;
                var records = annotations ? AnnotationRecords(series) : series?.Current;
                var windowOnly = processed.AggregateType is [{ NamespaceIndex: 0 } function]
                    && (function.NumericIdentifier is UaNodeIdValues.AggregateFunctionCount or UaNodeIdValues.AggregateFunctionDelta
                        || UaAggregateCalculator.IsRawStatistic(function.NumericIdentifier));
                if (!windowOnly && records?.Count > _options.MaximumProcessedRawValues)
                    throw new UaException(UaStatusCodes.BadTooManyOperations, "The aggregate raw-value budget is exhausted.");
                var snapshot = records == null ? Array.Empty<UaHistoryRecord>()
                    : windowOnly ? SelectAggregateWindow(records, processed.StartTime, processed.EndTime, _options.MaximumProcessedRawValues) : records.ToArray();
                return ValueTask.FromResult<IUaHistoryReader>(new UaProcessedHistoryReader(snapshot,
                    processed, GetDataOptions(nodeId), cancellationToken, annotations,
                    series?.Current.Count > 0 ? series.Current[0].Timestamp : null,
                    series?.Current.Count > 0 ? series.Current[^1].Timestamp : null, preserveSourceCoverage: windowOnly));
            }
        }
        if (details is ReadAtTimeDetails atTime)
        {
            if (atTime.ReqTimes == null || atTime.ReqTimes.Length == 0 || atTime.ReqTimes.Length > 10000)
                throw new UaException(UaStatusCodes.BadHistoryOperationInvalid, "At-time history requires a bounded non-empty timestamp list.");
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _series.TryGetValue(nodeId, out var series);
                return ValueTask.FromResult<IUaHistoryReader>(new UaAtTimeHistoryReader(series?.Current,
                    atTime.ReqTimes, atTime.UseSimpleBounds, GetDataConfiguration(nodeId).Stepped, cancellationToken));
            }
        }
        if (details is not ReadRawModifiedDetails raw)
            throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "The history store does not support these read details.");
        ValidateRaw(raw);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _series.TryGetValue(nodeId, out var series);
            var records = raw.IsReadModified ? series?.Modified : series?.Current;
            var snapshot = SelectRaw(records, raw.IsReadModified ? null : series?.Modified, raw, cancellationToken);
            return ValueTask.FromResult<IUaHistoryReader>(new UaMemoryHistoryReader(snapshot, raw.IsReadModified));
        }
    }

    /// <summary>
    /// 各时间点独立验证和提交，失败值不改变现有记录，取消不撤销已经返回前提交的值。
    /// </summary>
    public ValueTask<HistoryUpdateResult> UpdateAsync(HistoryUpdateDetails details, UaHistoryUpdateContext context,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Update(details, context, cancellationToken));

    /// <summary>同步执行历史更新，文件日志重放沿用相同的校验、提交和状态码。</summary>
    internal HistoryUpdateResult Update(HistoryUpdateDetails details, UaHistoryUpdateContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(details);
        cancellationToken.ThrowIfCancellationRequested();
        if (context.ModificationTime.Kind != DateTimeKind.Utc || context.ModificationTime <= MinimumTimestamp)
            throw new ArgumentException("History modification times must be valid UTC values.", nameof(context));
        if (details is UpdateStructureDataDetails annotations) return UpdateAnnotations(annotations, context, cancellationToken);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return details switch
            {
                UpdateDataDetails update => UpdateValues(update, context, cancellationToken),
                UpdateEventDetails update => UpdateEvents(update, context, null, cancellationToken),
                DeleteAtTimeDetails delete => DeleteTimes(delete, context, cancellationToken),
                DeleteRawModifiedDetails delete => DeleteRange(delete, context, cancellationToken),
                DeleteEventDetails delete => DeleteEvents(delete, context, cancellationToken),
                _ => new HistoryUpdateResult { StatusCode = UaStatusCodes.BadHistoryOperationUnsupported }
            };
        }
    }

    /// <summary>
    /// 每个输入保持一个结果；Update 区分插入与替换，Insert/Replace 不悄悄改变指定模式。
    /// </summary>
    private HistoryUpdateResult UpdateValues(UpdateDataDetails update, UaHistoryUpdateContext context, CancellationToken cancellationToken)
    {
        if (update.PerformInsertReplace is not (PerformUpdateType.Insert or PerformUpdateType.Replace or PerformUpdateType.Update))
            return new HistoryUpdateResult { StatusCode = UaStatusCodes.BadHistoryOperationInvalid };
        var values = update.UpdateValues;
        if (values == null || values.Length == 0 || values.Length > 10000)
            return new HistoryUpdateResult { StatusCode = values?.Length > 10000 ? UaStatusCodes.BadTooManyOperations : UaStatusCodes.BadNothingToDo };
        var results = new uint[values.Length];
        UaHistoryModification? modification = null;
        for (var index = 0; index < values.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                results[index] = UpdateValue(update.NodeId, values[index], update.PerformInsertReplace, context, ref modification);
            }
            catch (UaException exception)
            {
                results[index] = exception.StatusCode;
            }
        }
        return new HistoryUpdateResult { OperationResults = results };
    }

    /// <summary>
    /// 修改前检查时间、模式和容量，持久提交成功后才替换时间索引并保存被替换的旧值。
    /// </summary>
    private uint UpdateValue(UaNodeId nodeId, UaDataValue value, PerformUpdateType mode, UaHistoryUpdateContext context,
        ref UaHistoryModification? modification)
    {
        if (nodeId.IsNull) return UaStatusCodes.BadNodeIdInvalid;
        if (value.SourceTimestamp is not { } time || time <= MinimumTimestamp || time.Kind == DateTimeKind.Local)
            return UaStatusCodes.BadInvalidTimestamp;
        _series.TryGetValue(nodeId, out var series);
        var position = series == null ? 0 : LowerBound(series.Current, time);
        var exists = series != null && position < series.Current.Count && series.Current[position].Timestamp == time;
        if (exists && mode == PerformUpdateType.Insert) return UaStatusCodes.BadEntryExists;
        if (!exists && mode == PerformUpdateType.Replace) return UaStatusCodes.BadNoEntryExists;
        if (series == null && _series.Count >= _options.MaximumNodes
            || series != null && series.Count >= _options.MaximumValuesPerNode)
            return UaStatusCodes.BadResourceUnavailable;
        var record = new UaHistoryRecord(value);
        if (record.Body.LongLength > _options.MaximumEncodedBytes - _encodedBytes)
            return UaStatusCodes.BadResourceUnavailable;
        var target = series ?? new UaHistorySeries();
        target.Current.EnsureCapacity(target.Current.Count + (exists ? 0 : 1));
        target.Modified.EnsureCapacity(target.Modified.Count + (exists ? 1 : 0));
        if (series == null) _series.EnsureCapacity(_series.Count + 1);
        var prior = exists ? new UaHistoryRecord(target.Current[position],
            modification ??= new UaHistoryModification(context, HistoryUpdateType.Replace)) : null;
        PersistValue(nodeId, mode, record.Body, context);
        if (series == null)
        {
            series = target;
            _series.Add(nodeId, series);
        }
        if (exists)
        {
            series.Modified.Insert(ModifiedPosition(series.Modified, prior!), prior!);
            series.Current[position] = record;
        }
        else series.Current.Insert(position, record);
        _encodedBytes += record.Body.Length;
        return mode == PerformUpdateType.Update ? (exists ? UaStatusCodes.GoodEntryReplaced : UaStatusCodes.GoodEntryInserted) : UaStatusCodes.Good;
    }

    /// <summary>
    /// 指定时刻删除逐项返回不存在或成功，并将被删除原始值归档为修改记录。
    /// </summary>
    private HistoryUpdateResult DeleteTimes(DeleteAtTimeDetails delete, UaHistoryUpdateContext context, CancellationToken cancellationToken)
    {
        var times = delete.ReqTimes;
        if (times == null || times.Length == 0 || times.Length > 10000)
            return new HistoryUpdateResult { StatusCode = times?.Length > 10000 ? UaStatusCodes.BadTooManyOperations : UaStatusCodes.BadNothingToDo };
        var results = new uint[times.Length];
        _series.TryGetValue(delete.NodeId, out var series);
        UaHistoryModification? modification = null;
        for (var index = 0; index < times.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var position = series == null ? 0 : LowerBound(series.Current, times[index]);
            if (times[index] <= MinimumTimestamp) results[index] = UaStatusCodes.BadInvalidTimestamp;
            else if (series == null || position == series.Current.Count || series.Current[position].Timestamp != times[index])
                results[index] = UaStatusCodes.BadNoEntryExists;
            else
            {
                try
                {
                    series.Modified.EnsureCapacity(series.Modified.Count + 1);
                    if (GetType() != typeof(UaMemoryHistoryStore))
                        Persist(new DeleteAtTimeDetails { NodeId = delete.NodeId, ReqTimes = new[] { times[index] } }, context);
                    ArchiveDelete(series, position,
                        modification ??= new UaHistoryModification(context, HistoryUpdateType.Delete));
                }
                catch (UaException exception)
                {
                    results[index] = exception.StatusCode;
                }
            }
        }
        return new HistoryUpdateResult { OperationResults = results };
    }

    /// <summary>
    /// 区间删除包含起点并排除终点，相等端点仅删除该时刻；修改档案回收预算，原始删除保留可审计旧值。
    /// </summary>
    private HistoryUpdateResult DeleteRange(DeleteRawModifiedDetails delete, UaHistoryUpdateContext context, CancellationToken cancellationToken)
    {
        if (delete.StartTime <= MinimumTimestamp || delete.EndTime <= MinimumTimestamp || delete.StartTime > delete.EndTime)
            return new HistoryUpdateResult { StatusCode = UaStatusCodes.BadHistoryOperationInvalid };
        if (!_series.TryGetValue(delete.NodeId, out var series))
            return new HistoryUpdateResult { StatusCode = UaStatusCodes.BadNoData };
        var records = delete.IsDeleteModified ? series.Modified : series.Current;
        var first = LowerBound(records, delete.StartTime);
        var last = delete.StartTime == delete.EndTime ? UpperBound(records, delete.EndTime) : LowerBound(records, delete.EndTime);
        if (first == last) return new HistoryUpdateResult { StatusCode = UaStatusCodes.BadNoData };
        cancellationToken.ThrowIfCancellationRequested();
        if (!delete.IsDeleteModified) series.Modified.EnsureCapacity(series.Modified.Count + last - first);
        if (GetType() != typeof(UaMemoryHistoryStore))
            Persist(new DeleteRawModifiedDetails
            {
                NodeId = delete.NodeId,
                IsDeleteModified = delete.IsDeleteModified,
                StartTime = delete.StartTime,
                EndTime = delete.EndTime
            }, context);
        var modification = delete.IsDeleteModified ? null : new UaHistoryModification(context, HistoryUpdateType.Delete);
        for (var index = last - 1; index >= first; index--)
        {
            if (delete.IsDeleteModified)
            {
                _encodedBytes -= records[index].Body.Length;
                records.RemoveAt(index);
            }
            else ArchiveDelete(series, index, modification!);
        }
        return new HistoryUpdateResult();
    }

    /// <summary>
    /// 原始删除不会丢失旧正文，记录总数和正文预算保持不变。
    /// </summary>
    private static void ArchiveDelete(UaHistorySeries series, int position, UaHistoryModification modification)
    {
        var prior = new UaHistoryRecord(series.Current[position], modification);
        series.Modified.Insert(ModifiedPosition(series.Modified, prior), prior);
        series.Current.RemoveAt(position);
    }

    /// <summary>
    /// 注释读取只消费独立注释流，原始范围保留来源时间与同点创建顺序；修改模式没有伪造的修改档案。
    /// </summary>
    public ValueTask<IUaHistoryReader> OpenAnnotationReaderAsync(UaNodeId nodeId, HistoryReadDetails details, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(details);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _series.TryGetValue(nodeId, out var series);
            var records = AnnotationRecords(series);
            if (details is ReadRawModifiedDetails raw)
            {
                ValidateRaw(raw);
                if (raw.IsReadModified) throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "Modified annotation history is not supported.");
                return ValueTask.FromResult<IUaHistoryReader>(new UaMemoryHistoryReader(SelectRaw(records, null, raw, cancellationToken), false));
            }
            if (details is ReadAnnotationDataDetails requested)
            {
                if (requested.ReqTimes is not { Length: > 0 and <= 10000 })
                    throw new UaException(UaStatusCodes.BadHistoryOperationInvalid, "Annotation reads require a bounded nonempty source-time list.");
                var selected = new List<UaHistoryRecord>();
                foreach (var time in requested.ReqTimes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var first = LowerBound(records, time);
                    var end = UpperBound(records, time);
                    if (first == end) selected.Add(new UaHistoryRecord(UaAggregateTimeline.NoData(time)));
                    else for (var index = first; index < end; index++) selected.Add(records[index]);
                    if (selected.Count > _options.MaximumProcessedRawValues)
                        throw new UaException(UaStatusCodes.BadTooManyOperations, "The annotation result budget is exhausted.");
                }
                return ValueTask.FromResult<IUaHistoryReader>(new UaMemoryHistoryReader(selected.ToArray(), false));
            }
            throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "The annotation stream does not support these read details.");
        }
    }

    /// <summary>
    /// 注释流只复制不可变记录引用，调用方无法借此修改归档正文。
    /// </summary>
    private static List<UaHistoryRecord> AnnotationRecords(UaHistorySeries? series)
    {
        var records = new List<UaHistoryRecord>(series?.Annotations.Count ?? 0);
        if (series != null)
            foreach (var annotation in series.Annotations) records.Add(annotation.Record);
        return records;
    }

    /// <summary>
    /// 按组合时标逐项提交注释，替换释放旧正文预算，删除不影响数据或其它同点注释。
    /// </summary>
    public ValueTask<HistoryUpdateResult> UpdateAnnotationsAsync(UpdateStructureDataDetails details, UaHistoryUpdateContext context,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(UpdateAnnotations(details, context, cancellationToken));

    /// <summary>校验注释操作及时间，再在同一锁内逐项提交有效记录。</summary>
    private HistoryUpdateResult UpdateAnnotations(UpdateStructureDataDetails details, UaHistoryUpdateContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(details);
        cancellationToken.ThrowIfCancellationRequested();
        if (context.ModificationTime.Kind != DateTimeKind.Utc || context.ModificationTime <= MinimumTimestamp)
            throw new ArgumentException("History modification times must be valid UTC values.", nameof(context));
        if (details.PerformInsertReplace is not (PerformUpdateType.Insert or PerformUpdateType.Replace or PerformUpdateType.Update or PerformUpdateType.Remove))
            return new HistoryUpdateResult { StatusCode = UaStatusCodes.BadHistoryOperationInvalid };
        if (details.UpdateValues is not { Length: > 0 and <= 10000 } values)
            return new HistoryUpdateResult { StatusCode = details.UpdateValues?.Length > 10000 ? UaStatusCodes.BadTooManyOperations : UaStatusCodes.BadNothingToDo };
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var results = new uint[values.Length];
            for (var index = 0; index < values.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { results[index] = UpdateAnnotation(details.NodeId, values[index], details.PerformInsertReplace, context); }
                catch (UaException exception) { results[index] = exception.StatusCode; }
            }
            return new HistoryUpdateResult { OperationResults = results };
        }
    }

    /// <summary>
    /// 编码后的正文是唯一提交来源，键从该独占正文读取，不再次观察调用方可变Annotation对象。
    /// </summary>
    private uint UpdateAnnotation(UaNodeId nodeId, UaDataValue value, PerformUpdateType mode, UaHistoryUpdateContext context)
    {
        if (nodeId.IsNull) return UaStatusCodes.BadNodeIdInvalid;
        if (value.SourceTimestamp is not { } time || time <= MinimumTimestamp || time.Kind == DateTimeKind.Local)
            return UaStatusCodes.BadInvalidTimestamp;
        var record = new UaHistoryRecord(value);
        var owned = record.Decode();
        if (owned.Value is not { IsArray: false, Type: UaBuiltInType.ExtensionObject } variant
            || variant.Value is not UaExtensionObject extension || UaMessageEncoding.DecodeExtension(extension) is not Annotation annotation)
            return UaStatusCodes.BadTypeMismatch;
        if (annotation.AnnotationTime <= MinimumTimestamp || annotation.AnnotationTime.Kind == DateTimeKind.Local)
            return UaStatusCodes.BadInvalidTimestamp;
        _series.TryGetValue(nodeId, out var series);
        var entries = series?.Annotations;
        var first = 0;
        var end = entries?.Count ?? 0;
        while (first < end)
        {
            var middle = first + (end - first) / 2;
            var candidate = entries![middle];
            var comparison = candidate.Record.Timestamp.CompareTo(time);
            if (comparison < 0 || comparison == 0 && candidate.AnnotationTime < annotation.AnnotationTime) first = middle + 1;
            else end = middle;
        }
        var exists = entries != null && first < entries.Count && entries[first].Record.Timestamp == time && entries[first].AnnotationTime == annotation.AnnotationTime;
        if (exists && mode == PerformUpdateType.Insert) return UaStatusCodes.BadEntryExists;
        if (!exists && mode is PerformUpdateType.Replace or PerformUpdateType.Remove) return UaStatusCodes.BadNoEntryExists;
        var oldBytes = exists ? entries![first].Record.Body.Length : 0;
        var remove = mode == PerformUpdateType.Remove;
        var delta = remove ? -oldBytes : (long)record.Body.Length - oldBytes;
        if (!exists && (series == null ? _series.Count >= _options.MaximumNodes
            : series.Count >= _options.MaximumValuesPerNode)
            || delta > _options.MaximumEncodedBytes - _encodedBytes) return UaStatusCodes.BadResourceUnavailable;
        var target = series ?? new UaHistorySeries();
        var entry = new UaHistoryAnnotation(annotation.AnnotationTime, record);
        if (!exists) target.Annotations.EnsureCapacity(target.Annotations.Count + 1);
        if (series == null) _series.EnsureCapacity(_series.Count + 1);
        Persist(new UpdateStructureDataDetails { NodeId = nodeId, PerformInsertReplace = mode, UpdateValues = new[] { owned } }, context);
        if (series == null) _series.Add(nodeId, target);
        if (remove) target.Annotations.RemoveAt(first);
        else if (exists) target.Annotations[first] = entry;
        else target.Annotations.Insert(first, entry);
        _encodedBytes += delta;
        return mode == PerformUpdateType.Update ? exists ? UaStatusCodes.GoodEntryReplaced : UaStatusCodes.GoodEntryInserted : UaStatusCodes.Good;
    }

    /// <summary>
    /// 事件时间域按读取方向排除结束点，单时刻和开放锚点仍包含；过滤与排序在快照提交锁外完成。
    /// </summary>
    public ValueTask<IUaHistoryReader> OpenEventReaderAsync(UaNodeId nodeId, ReadEventDetails details, UaAddressSpace addressSpace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(details);
        ArgumentNullException.ThrowIfNull(addressSpace);
        cancellationToken.ThrowIfCancellationRequested();
        var frozen = (ReadEventDetails)UaMessageEncoding.DecodeExtension(UaMessageEncoding.EncodeExtension(details))!;
        ValidateRaw(new ReadRawModifiedDetails { StartTime = frozen.StartTime, EndTime = frozen.EndTime, NumValuesPerNode = frozen.NumValuesPerNode });
        if (frozen.StartTime.Kind == DateTimeKind.Local || frozen.EndTime.Kind == DateTimeKind.Local)
            throw new UaException(UaStatusCodes.BadInvalidTimestamp, "Event history bounds must be UTC timestamps.");
        var hasStart = frozen.StartTime > MinimumTimestamp;
        var hasEnd = frozen.EndTime > MinimumTimestamp;
        var reverse = !hasStart || hasEnd && frozen.StartTime > frozen.EndTime;
        var excludeEnd = hasStart && hasEnd && frozen.StartTime != frozen.EndTime;
        var low = hasStart && hasEnd ? (reverse ? frozen.EndTime : frozen.StartTime) : hasStart ? frozen.StartTime : MinimumTimestamp;
        var high = hasStart && hasEnd ? (reverse ? frozen.StartTime : frozen.EndTime) : hasEnd ? frozen.EndTime : DateTime.MaxValue;
        UaHistoryEventRecord[] snapshot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _series.TryGetValue(nodeId, out var series);
            var records = frozen is ReadEventDetails2 { ReadModified: true } ? series?.ModifiedEvents : series?.Events;
            if (records == null) snapshot = Array.Empty<UaHistoryEventRecord>();
            else
            {
                var first = EventPosition(records, low, after: excludeEnd && reverse);
                var end = EventPosition(records, high, after: !excludeEnd || reverse);
                snapshot = new UaHistoryEventRecord[end - first];
                for (var index = 0; index < snapshot.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    snapshot[index] = records[reverse ? end - index - 1 : first + index];
                }
            }
        }
        return ValueTask.FromResult<IUaHistoryReader>(new UaEventHistoryReader(snapshot, frozen, addressSpace, _options.MaximumEventSortValues, cancellationToken));
    }

    /// <summary>
    /// 协议入口提供当前模型，独立宿主可经此入口得到相同的事件声明与形状检查。
    /// </summary>
    public ValueTask<HistoryUpdateResult> UpdateEventsAsync(UpdateEventDetails details, UaHistoryUpdateContext context,
        UaAddressSpace addressSpace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(details);
        ArgumentNullException.ThrowIfNull(addressSpace);
        cancellationToken.ThrowIfCancellationRequested();
        if (context.ModificationTime.Kind != DateTimeKind.Utc || context.ModificationTime <= MinimumTimestamp)
            throw new ArgumentException("History modification times must be valid UTC values.", nameof(context));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return ValueTask.FromResult(UpdateEvents(details, context, addressSpace, cancellationToken));
        }
    }

    /// <summary>
    /// 一批字段合同只解析一次，每个事件分别验证和提交；坏行不阻止其后的合法事件。
    /// </summary>
    private HistoryUpdateResult UpdateEvents(UpdateEventDetails details, UaHistoryUpdateContext context, UaAddressSpace? addressSpace,
        CancellationToken cancellationToken)
    {
        if (details.NodeId.IsNull) return new HistoryUpdateResult { StatusCode = UaStatusCodes.BadNodeIdInvalid };
        var rows = details.EventData;
        if (rows == null || rows.Length == 0 || rows.Length > 10000)
            return new HistoryUpdateResult { StatusCode = rows?.Length > 10000 ? UaStatusCodes.BadTooManyOperations : UaStatusCodes.BadNothingToDo };
        UaHistoryEventSchema schema;
        try { schema = new UaHistoryEventSchema(details.Filter, details.PerformInsertReplace, addressSpace); }
        catch (UaException exception) { return new HistoryUpdateResult { StatusCode = exception.StatusCode }; }
        var results = new uint[rows.Length];
        for (var index = 0; index < rows.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { results[index] = UpdateEvent(details.NodeId, schema, rows[index], details.PerformInsertReplace, context, addressSpace); }
            catch (UaException exception) { results[index] = exception.StatusCode; }
            catch (Exception exception) when (exception is ArgumentException or InvalidCastException)
            {
                results[index] = UaStatusCodes.BadTypeMismatch;
            }
        }
        return new HistoryUpdateResult { OperationResults = results };
    }

    /// <summary>
    /// EventId定位旧版本，允许Time变化后重新排序；持久化完整规范行成功后才改变任何索引。
    /// </summary>
    /// <remarks>纯内存实例的完整逻辑配额已在归档时验证；派生实例仍经原扩展点取得独占完整行。</remarks>
    private uint UpdateEvent(UaNodeId nodeId, UaHistoryEventSchema schema, HistoryEventFieldList row, PerformUpdateType mode,
        UaHistoryUpdateContext context, UaAddressSpace? addressSpace)
    {
        var id = schema.EventId(row, mode);
        var key = Convert.ToHexString(id);
        _series.TryGetValue(nodeId, out var series);
        UaHistoryEventRecord? previous = null;
        var exists = series != null && series.EventIds.TryGetValue(key, out previous);
        if (exists && mode == PerformUpdateType.Insert) return UaStatusCodes.BadEntryExists;
        if (!exists && mode == PerformUpdateType.Replace) return UaStatusCodes.BadNoEntryExists;
        if (series == null && _series.Count >= _options.MaximumNodes || series != null && series.Count >= _options.MaximumValuesPerNode)
            return UaStatusCodes.BadResourceUnavailable;
        var record = new UaHistoryEventRecord(nodeId, schema, row, id, key, previous, context, addressSpace);
        if (record.EncodedBytes > _options.MaximumEncodedBytes - _encodedBytes) return UaStatusCodes.BadResourceUnavailable;
        var target = series ?? new UaHistorySeries();
        target.Events.EnsureCapacity(target.Events.Count + (exists ? 0 : 1));
        target.EventIds.EnsureCapacity(target.EventIds.Count + (exists ? 0 : 1));
        target.ModifiedEvents.EnsureCapacity(target.ModifiedEvents.Count + (exists ? 1 : 0));
        if (series == null) _series.EnsureCapacity(_series.Count + 1);
        var prior = exists ? new UaHistoryEventRecord(previous!, context, HistoryUpdateType.Replace) : null;
        if (GetType() != typeof(UaMemoryHistoryStore))
        {
            var persisted = record.Decode();
            persisted.PerformInsertReplace = mode;
            Persist(persisted, context);
        }
        if (series == null) _series.Add(nodeId, target);
        if (exists)
        {
            target.Events.RemoveAt(EventPosition(target.Events, previous!.Timestamp, key));
            target.ModifiedEvents.Insert(EventPosition(target.ModifiedEvents, prior!.Timestamp, key, true), prior);
        }
        target.Events.Insert(EventPosition(target.Events, record.Timestamp, key), record);
        target.EventIds[key] = record;
        _encodedBytes += record.EncodedBytes;
        return exists ? UaStatusCodes.GoodEntryReplaced : UaStatusCodes.GoodEntryInserted;
    }

    /// <summary>
    /// 每个EventId独立删除并归档旧事件，缺失或空身份不改变其他事件，日志仍先于可见提交。
    /// </summary>
    private HistoryUpdateResult DeleteEvents(DeleteEventDetails details, UaHistoryUpdateContext context, CancellationToken cancellationToken)
    {
        var ids = details.EventIds;
        if (ids == null || ids.Length == 0 || ids.Length > 10000)
            return new HistoryUpdateResult { StatusCode = ids?.Length > 10000 ? UaStatusCodes.BadTooManyOperations : UaStatusCodes.BadNothingToDo };
        var results = new uint[ids.Length];
        _series.TryGetValue(details.NodeId, out var series);
        for (var index = 0; index < ids.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ids[index] is not { Length: > 0 } source) { results[index] = UaStatusCodes.BadInvalidArgument; continue; }
            var id = source.AsSpan().ToArray();
            var key = Convert.ToHexString(id);
            if (series == null || !series.EventIds.TryGetValue(key, out var record))
            {
                results[index] = UaStatusCodes.BadNoEntryExists;
                continue;
            }
            try
            {
                series.ModifiedEvents.EnsureCapacity(series.ModifiedEvents.Count + 1);
                var archived = new UaHistoryEventRecord(record, context, HistoryUpdateType.Delete);
                Persist(new DeleteEventDetails { NodeId = details.NodeId, EventIds = new[] { id } }, context);
                series.Events.RemoveAt(EventPosition(series.Events, record.Timestamp, key));
                series.EventIds.Remove(key);
                series.ModifiedEvents.Insert(EventPosition(series.ModifiedEvents, record.Timestamp, key, true), archived);
            }
            catch (UaException exception) { results[index] = exception.StatusCode; }
        }
        return new HistoryUpdateResult { OperationResults = results };
    }

    /// <summary>
    /// 二分查找时间及可选完整身份，范围端点定位包含同时间的全部事件，修改档案可追加相同身份旧版本。
    /// </summary>
    private static int EventPosition(List<UaHistoryEventRecord> records, DateTime time, string? key = null, bool after = false)
    {
        var first = 0;
        var end = records.Count;
        while (first < end)
        {
            var middle = first + (end - first) / 2;
            var comparison = records[middle].Timestamp.CompareTo(time);
            if (comparison == 0 && key != null) comparison = string.CompareOrdinal(records[middle].IdKey, key);
            if (comparison < 0 || after && comparison == 0) first = middle + 1;
            else end = middle;
        }
        return first;
    }

    /// <summary>
    /// 至少指定起点、终点、每页数量中的两项；修改读取拒绝边界请求，仅终点读取按反向解释。
    /// </summary>
    internal static void ValidateRaw(ReadRawModifiedDetails details)
    {
        if (details.IsReadModified && details.ReturnBounds)
            throw new UaException(UaStatusCodes.BadInvalidArgument, "Modified history does not support bounding values.");
        var count = (details.StartTime > MinimumTimestamp ? 1 : 0) + (details.EndTime > MinimumTimestamp ? 1 : 0)
            + (details.NumValuesPerNode > 0 ? 1 : 0);
        if (count < 2)
            throw new UaException(UaStatusCodes.BadHistoryOperationInvalid, "Raw history requires two of start, end and number of values.");
    }

    /// <summary>
    /// 只读原始窗口的聚合按方向截取半开区间；全库条数预算在调用前核对，覆盖时间单独交给游标。
    /// </summary>
    private static UaHistoryRecord[] SelectAggregateWindow(List<UaHistoryRecord> records, DateTime start, DateTime end, int maximumValues)
    {
        var reverse = start > end;
        var first = reverse ? UpperBound(records, end) : LowerBound(records, start);
        var last = reverse ? UpperBound(records, start) : LowerBound(records, end);
        if (last - first > maximumValues)
            throw new UaException(UaStatusCodes.BadTooManyOperations, "The aggregate raw-value budget is exhausted.");
        if (first == last) return Array.Empty<UaHistoryRecord>();
        var selected = new UaHistoryRecord[last - first];
        records.CopyTo(first, selected, 0, selected.Length);
        return selected;
    }

    /// <summary>
    /// 一次分配独占快照并按目标顺序填充；普通范围排除结束点，边界请求保留两端真实值或准确缺界品质。
    /// </summary>
    private static UaHistoryRecord[] SelectRaw(List<UaHistoryRecord>? records, List<UaHistoryRecord>? modified,
        ReadRawModifiedDetails details, CancellationToken cancellationToken)
    {
        var count = records?.Count ?? 0;
        var hasStart = details.StartTime > MinimumTimestamp;
        var hasEnd = details.EndTime > MinimumTimestamp;
        var reverse = !hasStart || hasEnd && details.StartTime > details.EndTime;
        var excludeEnd = hasStart && hasEnd && details.StartTime != details.EndTime && !details.ReturnBounds;
        var low = hasStart && hasEnd ? (reverse ? details.EndTime : details.StartTime) : (hasStart ? details.StartTime : MinimumTimestamp);
        var high = hasStart && hasEnd ? (reverse ? details.StartTime : details.EndTime) : (hasEnd ? details.EndTime : DateTime.MaxValue);
        var first = count == 0 ? 0 : excludeEnd && reverse ? UpperBound(records!, low) : LowerBound(records!, low);
        var last = count == 0 ? 0 : excludeEnd && !reverse ? LowerBound(records!, high) : UpperBound(records!, high);
        var lowerBound = details.ReturnBounds && !details.IsReadModified && low > MinimumTimestamp
            && (first == count || records![first].Timestamp != low);
        var upperBound = details.ReturnBounds && !details.IsReadModified && high < DateTime.MaxValue
            && (last == 0 || records![last - 1].Timestamp != high);
        var length = last - first + (lowerBound ? 1 : 0) + (upperBound ? 1 : 0);
        if (length == 0) return Array.Empty<UaHistoryRecord>();
        var selected = new UaHistoryRecord[length];
        var position = reverse ? length - 1 : 0;
        var step = reverse ? -1 : 1;
        if (lowerBound)
        {
            selected[position] = first > 0 ? WithExtraData(records![first - 1], modified) : MissingBound(low);
            position += step;
        }
        for (var index = first; index < last; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            selected[position] = WithExtraData(records![index], modified);
            position += step;
        }
        if (upperBound)
            selected[position] = last < count ? WithExtraData(records![last], modified) : MissingBound(high);
        return selected;
    }

    /// <summary>
    /// 同时刻存在修改档案时公布 ExtraData 信息位，不把修改值混入原始值集合。
    /// </summary>
    private static UaHistoryRecord WithExtraData(UaHistoryRecord record, List<UaHistoryRecord>? modified)
    {
        if (modified == null || modified.Count == 0) return record;
        var index = LowerBound(modified, record.Timestamp);
        return index < modified.Count && modified[index].Timestamp == record.Timestamp
            ? new UaHistoryRecord(record, UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianExtraData) : record;
    }

    /// <summary>
    /// 缺失边界保留所请求的来源时刻，客户端可以区分缺界与真正的空区间。
    /// </summary>
    private static UaHistoryRecord MissingBound(DateTime timestamp) => new(new UaDataValue(null, UaStatusCodes.BadBoundNotFound, timestamp));

    /// <summary>
    /// 二分定位第一个不早于目标时刻的记录，支持同一时刻多个修改记录。
    /// </summary>
    private static int LowerBound(List<UaHistoryRecord> records, DateTime time)
    {
        var low = 0;
        var high = records.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (records[middle].Timestamp < time) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    /// <summary>
    /// 二分定位第一个晚于目标来源时刻的记录，包含该时刻全部身份或旧版本。
    /// </summary>
    private static int UpperBound(List<UaHistoryRecord> records, DateTime time)
    {
        var low = 0;
        var high = records.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (records[middle].Timestamp <= time) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    /// <summary>
    /// 修改索引先按来源时间递增，再按修改时间递减；相同修改时间保持提交顺序，反向快照自然得到相反顺序。
    /// </summary>
    private static int ModifiedPosition(List<UaHistoryRecord> records, UaHistoryRecord value)
    {
        var modificationTime = value.Modification!.Context.ModificationTime;
        var low = 0;
        var high = records.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            var candidate = records[middle];
            var comparison = candidate.Timestamp.CompareTo(value.Timestamp);
            if (comparison == 0)
                comparison = modificationTime.CompareTo(candidate.Modification!.Context.ModificationTime);
            if (comparison <= 0) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    /// <summary>
    /// 内存提交边界不产生 I/O；持久存储覆写此方法，失败必须发生在任何内存可见变更之前。
    /// </summary>
    protected virtual void Persist(HistoryUpdateDetails details, UaHistoryUpdateContext context)
    {
    }

    /// <summary>
    /// 持久存储借用已经归档的准确正文，避免再次读取调用方数组导致日志与内存提交不一致。
    /// </summary>
    protected virtual void PersistValue(UaNodeId nodeId, PerformUpdateType mode, ReadOnlySpan<byte> body, UaHistoryUpdateContext context)
    {
    }

    /// <summary>
    /// 关闭存储并回收所有当前索引；已打开游标独占其快照，不能因此读到被复用的缓冲。
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            DisposeCore();
            _series.Clear();
            _encodedBytes = 0;
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 派生持久存储在提交锁内释放自己的句柄，不与正在进行的提交交错。
    /// </summary>
    protected virtual void DisposeCore()
    {
    }
}
