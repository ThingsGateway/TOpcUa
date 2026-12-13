using System;
using System.Collections.Generic;
using System.Threading;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 单监控项的有界原始时间轴，按修订网格复用历史聚合算法，区间输出仍进入普通通知及重传队列。
/// </summary>
internal sealed class UaAggregateMonitoredItemState
{
    /// <summary>
    /// 不可变原始正文和必要边界属于本项，不借出给客户端或其它过滤器。
    /// </summary>
    private readonly List<UaHistoryRecord> _samples = new();
    /// <summary>
    /// 注释只保留独立组合身份，计数不保留消息正文，也不借用父变量普通数据点。
    /// </summary>
    private readonly SortedSet<(long Source, long Created)>? _annotations;
    /// <summary>Annotation 类型节点自身承载实时注释流，不从普通数值推导注释数量。</summary>
    private readonly bool _annotationStream;
    /// <summary>
    /// 组合键和树节点按保守字节收费，不能绕过原始聚合正文预算。
    /// </summary>
    private const long AnnotationKeyBytes = 96;
    /// <summary>
    /// 已解析的函数、品质、插值与资源预算在整个过滤器代次内保持固定。
    /// </summary>
    private readonly UaNodeId _function;
    /// <summary>
    /// 协议可变配置在安装时转换成不可变值快照。
    /// </summary>
    private readonly UaAggregateOptions _configuration;
    /// <summary>
    /// 原请求起点参与等价判断，队列或句柄修改不能重置同一过滤器的未完成区间。
    /// </summary>
    private readonly DateTime _requestedStart;
    /// <summary>
    /// 区间采用完整UTC刻度推进，避免浮点反复加法偏移半开边界。
    /// </summary>
    private readonly long _interval;
    /// <summary>
    /// 每项正文和样本预算限制稀疏、超前或异常来源时间造成的保留增长。
    /// </summary>
    private readonly int _maximumSamples;
    /// <summary>
    /// 原始正文与轻量索引均计入保留预算。
    /// </summary>
    private readonly long _maximumBytes;
    /// <summary>
    /// 时间加权函数与指定时刻函数共用此插值模式。
    /// </summary>
    private readonly bool _stepped;
    /// <summary>
    /// 已完成的独占值由所在监控项接收，不能直接绕过发布队列。
    /// </summary>
    private readonly Action<UaDataValue> _receive;
    /// <summary>
    /// 当前正文保留量及下一未完成区间起点，不受发布确认进度影响。
    /// </summary>
    private long _bytes, _nextStart;
    /// <summary>
    /// 调度跨过大量区间时只计算队列能保存的输出，丢失仍通过标准Overflow位报告。
    /// </summary>
    private int _queueSize;
    /// <summary>
    /// 队列方向与通知项的当前合同一致。
    /// </summary>
    private bool _discardOldest;
    /// <summary>
    /// 输入超限在当前区间明确失败，不能丢掉原始点后返回看似正常的计算结果。
    /// </summary>
    private uint _inputFailure;
    /// <summary>
    /// 注释身份丢失或归档提交结果不确定后保持明确故障，重建过滤器才能重新取得权威快照。
    /// </summary>
    private uint _annotationFailure;
    /// <summary>
    /// 历史读取期间只保留有界实时样本，初值合并完成前不发布缺少历史的区间。
    /// </summary>
    private bool _initialHistoryPending;
    /// <summary>
    /// 同一过滤器代次仅开读一次，等价参数修改不能重扫旧时间窗。
    /// </summary>
    private bool _initialHistoryAttempted;

    /// <summary>
    /// 首次修订后的网格起点，只通过标准AggregateFilterResult公开。
    /// </summary>
    internal DateTime StartTime { get; private set; }
    /// <summary>
    /// 对外间隔使用与实际计算相同的整数刻度，单位毫秒。
    /// </summary>
    internal double ProcessingInterval => (double)_interval / TimeSpan.TicksPerMillisecond;
    /// <summary>
    /// 历史页和实时缓冲共享单项样本上限，合并后不能把两份预算相加。
    /// </summary>
    internal int MaximumSamples => _maximumSamples;
    /// <summary>
    /// 历史读取器必须先验证快照成本，再接纳原始编码正文。
    /// </summary>
    internal long MaximumBytes => _maximumBytes;
    /// <summary>
    /// 只有仍在等待初值的同代过滤器可以接收迟到快照。
    /// </summary>
    internal bool InitialHistoryPending => _initialHistoryPending;
    /// <summary>
    /// 独立注释函数使用专用输入，普通Value采样只提供其数据存在域。
    /// </summary>
    internal bool IsAnnotationCount => _annotations != null;
    /// <summary>实时 Annotation 节点只使用当前读权限，不借用历史提供器或历史读授权。</summary>
    internal bool IsAnnotationStream => _annotationStream;
    /// <summary>
    /// 当前未完成网格起点供初值请求固定，重新启用后不再读取禁用期间的旧区间。
    /// </summary>
    internal DateTime NextStartTime => new(_nextStart, DateTimeKind.Utc);

    /// <summary>
    /// 先完成参数、UTC及容量验证再创建过滤器，调用方尚未提交监控项状态。
    /// </summary>
    internal UaAggregateMonitoredItemState(AggregateFilter filter, double samplingInterval, int queueSize, bool discardOldest,
        UaSubscriptionOptions options, DateTime now, Action<UaDataValue> receive, UaHistoricalDataConfiguration? historyConfiguration = null,
        bool annotationAvailable = false, bool annotationStream = false)
    {
        var annotations = filter.AggregateType == UaNodeIds.AggregateFunctionAnnotationCount;
        if (!(annotations && (annotationAvailable || annotationStream)) && !UaAggregateCalculator.Supports(filter.AggregateType))
            throw new UaException(UaStatusCodes.BadAggregateNotSupported, "The requested monitored aggregate is not supported.");
        if (filter.StartTime.Kind == DateTimeKind.Local || filter.StartTime != DateTime.MinValue && filter.StartTime < DateTime.FromFileTimeUtc(0))
            throw new UaException(UaStatusCodes.BadInvalidTimestamp, "An aggregate start time must be a valid UTC timestamp.");
        var requested = double.IsFinite(filter.ProcessingInterval) && filter.ProcessingInterval > 0 ? filter.ProcessingInterval : 0;
        var interval = Math.Max(requested, Math.Max(samplingInterval * 2, options.MinimumProcessingInterval));
        var ticks = interval * TimeSpan.TicksPerMillisecond;
        if (!double.IsFinite(ticks) || ticks < 1 || ticks >= DateTime.MaxValue.Ticks)
            throw new UaException(UaStatusCodes.BadAggregateInvalidInputs, "The monitored aggregate interval exceeds the UTC timestamp domain.");
        _interval = (long)ticks;
        if (Math.Ceiling(interval / samplingInterval) + 4 > options.MaximumAggregateSamplesPerItem)
            throw new UaException(UaStatusCodes.BadAggregateInvalidInputs, "The processing interval requires more raw samples than the monitored aggregate budget.");
        _function = filter.AggregateType;
        if (annotations) _annotations = new SortedSet<(long Source, long Created)>();
        _annotationStream = annotations && annotationStream;
        _configuration = UaAggregateOptions.Capture(filter.AggregateConfiguration, historyConfiguration?.AggregateConfiguration ?? options.AggregateConfiguration);
        _requestedStart = filter.StartTime;
        _maximumSamples = options.MaximumAggregateSamplesPerItem;
        _maximumBytes = options.MaximumAggregateBytesPerItem;
        _stepped = historyConfiguration?.Stepped ?? options.AggregateStepped;
        _receive = receive;
        SetQueue(queueSize, discardOldest);
        var window = (double)(queueSize - 1) * _interval;
        var earliest = window >= now.Ticks ? 0 : now.Ticks - (long)window;
        var start = filter.StartTime.Ticks;
        if (start < earliest)
            start = start == 0 ? earliest : start + (earliest - start) / _interval * _interval;
        StartTime = new DateTime(start, DateTimeKind.Utc);
        _nextStart = start;
    }

    /// <summary>
    /// 等价请求复用未完成时间轴，客户端传入对象的后继修改不参与内部配置。
    /// </summary>
    internal bool Equivalent(UaAggregateMonitoredItemState other) => _function == other._function && _interval == other._interval
        && _requestedStart == other._requestedStart && _configuration == other._configuration && _stepped == other._stepped
        && _annotationStream == other._annotationStream;

    /// <summary>
    /// 队列大小或丢弃方向可独立改变，不能因此丢掉尚未计算的样本。
    /// </summary>
    internal void SetQueue(int queueSize, bool discardOldest)
    {
        _queueSize = queueSize;
        _discardOldest = discardOldest;
    }

    /// <summary>
    /// 每次返回新的标准正文，调用方修改诊断数组不能污染后继修改响应。
    /// </summary>
    internal UaExtensionObject CreateResult() => UaMessageEncoding.EncodeExtension(new AggregateFilterResult
    {
        RevisedStartTime = StartTime,
        RevisedProcessingInterval = ProcessingInterval,
        RevisedAggregateConfiguration = new AggregateConfiguration
        {
            TreatUncertainAsBad = _configuration.TreatUncertainAsBad,
            PercentDataBad = _configuration.PercentDataBad,
            PercentDataGood = _configuration.PercentDataGood,
            UseSlopedExtrapolation = _configuration.UseSlopedExtrapolation
        }
    });

    /// <summary>
    /// 持久化定义使用实际品质配置，重启后服务器默认值改变不会悄悄替换原过滤器的计算规则。
    /// </summary>
    internal AggregateFilter CreateFilter() => new()
    {
        AggregateType = _function,
        StartTime = _requestedStart,
        ProcessingInterval = ProcessingInterval,
        AggregateConfiguration = new AggregateConfiguration
        {
            TreatUncertainAsBad = _configuration.TreatUncertainAsBad,
            PercentDataBad = _configuration.PercentDataBad,
            PercentDataGood = _configuration.PercentDataGood,
            UseSlopedExtrapolation = _configuration.UseSlopedExtrapolation
        }
    };

    /// <summary>
    /// 保存网格、原始输入和注释身份，不序列化回调、provider或在途历史读取器。
    /// </summary>
    internal void WriteCheckpoint(ref UaBinaryWriter writer)
    {
        writer.WriteDateTime(StartTime);
        writer.WriteDateTime(NextStartTime);
        writer.WriteBoolean(_stepped);
        writer.WriteUInt32(_inputFailure);
        writer.WriteUInt32(_annotationFailure);
        writer.WriteBoolean(_initialHistoryPending);
        writer.WriteBoolean(_initialHistoryAttempted);
        writer.WriteInt32(_samples.Count);
        foreach (var sample in _samples) writer.WriteRaw(sample.Body);
        writer.WriteInt32(_annotations?.Count ?? 0);
        if (_annotations != null)
            foreach (var annotation in _annotations)
            {
                writer.WriteDateTime(new DateTime(annotation.Source, DateTimeKind.Utc));
                writer.WriteDateTime(new DateTime(annotation.Created, DateTimeKind.Utc));
            }
    }

    /// <summary>
    /// 严格核对时间网格、输入顺序和合并预算；断电期间未采集或未完成的历史输入明确标记数据丢失。
    /// </summary>
    internal void ReadCheckpoint(ref UaBinaryReader reader, double downtime)
    {
        var start = reader.ReadDateTime();
        var next = reader.ReadDateTime();
        if (next < start || (next.Ticks - start.Ticks) % _interval != 0 || reader.ReadBoolean() != _stepped)
            throw UaSubscriptionSnapshot.Invalid();
        StartTime = start;
        _nextStart = next.Ticks;
        _inputFailure = reader.ReadUInt32();
        _annotationFailure = reader.ReadUInt32();
        var pending = reader.ReadBoolean();
        _initialHistoryAttempted = reader.ReadBoolean();
        if (pending && !_initialHistoryAttempted) throw UaSubscriptionSnapshot.Invalid();
        var samples = UaSubscriptionSnapshot.ReadCount(ref reader, _maximumSamples);
        for (var index = 0; index < samples; index++)
        {
            var value = reader.ReadDataValue();
            if (value.SourceTimestamp is not { } time || time < DateTime.FromFileTimeUtc(0)
                || index != 0 && time <= _samples[^1].Timestamp) throw UaSubscriptionSnapshot.Invalid();
            var sample = new UaHistoryRecord(value);
            var bytes = sample.Body.LongLength + 64L;
            if (bytes > _maximumBytes - _bytes) throw UaSubscriptionSnapshot.Invalid();
            _samples.Add(sample);
            _bytes += bytes;
        }
        var annotations = UaSubscriptionSnapshot.ReadCount(ref reader, _maximumSamples - samples);
        if (annotations != 0 && _annotations == null || annotations * AnnotationKeyBytes > _maximumBytes - _bytes)
            throw UaSubscriptionSnapshot.Invalid();
        for (var index = 0; index < annotations; index++)
        {
            var source = reader.ReadDateTime().Ticks;
            var created = reader.ReadDateTime().Ticks;
            if (source < _nextStart || !_annotations!.Add((source, created))) throw UaSubscriptionSnapshot.Invalid();
        }
        if ((pending || downtime > 0) && _inputFailure == UaStatusCodes.Good) _inputFailure = UaStatusCodes.BadDataLost;
        if (IsAnnotationCount && (pending || downtime > 0) && _annotationFailure == UaStatusCodes.Good)
            _annotationFailure = UaStatusCodes.BadDataLost;
    }

    /// <summary>
    /// 只接纳严格递增来源时间，缺省来源时刻使用实际采样UTC；相同原始时刻不会被重复计数。
    /// </summary>
    internal bool Sample(UaDataValue value, DateTime now)
    {
        if (IsAnnotationCount && value.StatusCode is UaStatusCodes.BadNodeIdUnknown or UaStatusCodes.BadUserAccessDenied or UaStatusCodes.BadNotReadable)
            _inputFailure = value.StatusCode;
        var time = value.SourceTimestamp is { } source && source != DateTime.MinValue ? source : now;
        if (time.Kind == DateTimeKind.Local || time < DateTime.FromFileTimeUtc(0))
            _inputFailure = UaStatusCodes.BadInvalidTimestamp;
        else if (_samples.Count == 0 || time > _samples[^1].Timestamp)
        {
            try
            {
                if (_annotationStream) SampleAnnotations(value, time);
                var record = new UaHistoryRecord(value with { SourceTimestamp = time, ServerTimestamp = now });
                var bytes = record.Body.LongLength + 64L;
                if (_samples.Count + (_annotations?.Count ?? 0) >= _maximumSamples
                    || bytes > _maximumBytes - _bytes - (_annotations?.Count ?? 0) * AnnotationKeyBytes)
                    _inputFailure = UaStatusCodes.BadTooManyOperations;
                else
                {
                    _samples.Add(record);
                    _bytes += bytes;
                }
            }
            catch (UaException exception) { _inputFailure = exception.StatusCode; }
        }
        return !_initialHistoryPending && Flush(now);
    }

    /// <summary>实时属性只接受真正的 Annotation 正文，以来源和创建时间组合去重并共享原缓冲预算。</summary>
    private void SampleAnnotations(UaDataValue value, DateTime source)
    {
        if (value.Value is not { Type: UaBuiltInType.ExtensionObject } variant)
            throw new UaException(UaStatusCodes.BadTypeMismatch, "The annotation stream requires Annotation values.");
        if (variant.IsArray && variant.Value is UaExtensionObject[] entries)
            foreach (var entry in entries) AddAnnotation(entry, source);
        else if (!variant.IsArray && variant.Value is UaExtensionObject entry) AddAnnotation(entry, source);
        else throw new UaException(UaStatusCodes.BadTypeMismatch, "The annotation stream has an invalid value shape.");
    }

    /// <summary>仅保存已验证的轻量身份；普通数据值、无效时间和超额输入都保留明确失败品质。</summary>
    private void AddAnnotation(UaExtensionObject extension, DateTime source)
    {
        if (UaMessageEncoding.DecodeExtension(extension) is not Annotation annotation)
            throw new UaException(UaStatusCodes.BadTypeMismatch, "The annotation stream contains a non-Annotation body.");
        if (annotation.AnnotationTime <= DateTime.FromFileTimeUtc(0) || annotation.AnnotationTime.Kind == DateTimeKind.Local)
            throw new UaException(UaStatusCodes.BadInvalidTimestamp, "An annotation requires a valid UTC creation timestamp.");
        var key = (Source: source.Ticks, Created: annotation.AnnotationTime.Ticks);
        if (key.Source < _nextStart || _annotations!.Contains(key)) return;
        if (_samples.Count + _annotations.Count >= _maximumSamples
            || AnnotationKeyBytes > _maximumBytes - _bytes - _annotations.Count * AnnotationKeyBytes)
            throw new UaException(UaStatusCodes.BadTooManyOperations, "The annotation stream exceeds its aggregate budget.");
        _annotations.Add(key);
    }

    /// <summary>
    /// provider可能已经部分提交时不能报告旧计数成功，直到过滤器重建后重新读取归档。
    /// </summary>
    internal void InvalidateAnnotations(uint status) => _annotationFailure = status;

    /// <summary>
    /// 已提交注释按组合身份增改删，关闭区间不重放；失败品质进入下个区间而不改变归档结果。
    /// </summary>
    internal void UpdateAnnotations(ReadOnlySpan<UaHistoryAnnotation> annotations, bool remove)
    {
        if (_annotations == null) return;
        foreach (var annotation in annotations)
        {
            var key = (annotation.Record.Timestamp.Ticks, annotation.AnnotationTime.Ticks);
            if (key.Item1 < _nextStart) continue;
            if (remove) _annotations.Remove(key);
            else if (!_annotations.Contains(key))
            {
                if (_samples.Count + _annotations.Count >= _maximumSamples
                    || AnnotationKeyBytes > _maximumBytes - _bytes - _annotations.Count * AnnotationKeyBytes)
                    _annotationFailure = UaStatusCodes.BadTooManyOperations;
                else _annotations.Add(key);
            }
        }
    }

    /// <summary>
    /// 没有等待历史时才能推进网格，所有完成区间继续走既有有界队列与溢出合同。
    /// </summary>
    private bool Flush(DateTime now)
    {
        var due = (now.Ticks - _nextStart) / _interval;
        if (now.Ticks < _nextStart || due < 1) return false;
        var skipped = due > _queueSize;
        if (skipped && _discardOldest) _nextStart += (due - _queueSize) * _interval;
        var timeline = new UaAggregateTimeline(_samples.ToArray(), CancellationToken.None);
        var count = (int)Math.Min(due, _queueSize);
        for (var index = 0; index < count; index++)
            Emit(timeline, skipped && _discardOldest && index == 0);
        if (skipped && !_discardOldest)
        {
            _nextStart += (due - count - 1) * _interval;
            Emit(timeline, true);
        }
        _inputFailure = UaStatusCodes.Good;
        Trim();
        return true;
    }

    /// <summary>
    /// 历史开读前标记等待，保证并行调度不能先发布不完整初始区间。
    /// </summary>
    internal bool BeginInitialHistory(DateTime now)
    {
        if (_annotationStream || _initialHistoryAttempted || (IsAnnotationCount ? now.Ticks < _nextStart : now.Ticks <= _nextStart)) return false;
        _initialHistoryAttempted = _initialHistoryPending = true;
        return true;
    }

    /// <summary>
    /// 合并有序历史与实时样本，同来源时刻优先保留归档值；容量或读取失败不能静默裁剪为正常品质。
    /// </summary>
    internal void CompleteInitialHistory(UaHistoryRecord[] history, uint failure, DateTime now, UaHistoryAnnotation[]? annotations = null)
    {
        if (!_initialHistoryPending) return;
        _initialHistoryPending = false;
        if (failure == UaStatusCodes.Good && _inputFailure == UaStatusCodes.Good)
        {
            var merged = new List<UaHistoryRecord>((int)Math.Min(_maximumSamples, (long)history.Length + _samples.Count));
            var archived = 0;
            var live = 0;
            long bytes = 0;
            while (archived < history.Length || live < _samples.Count)
            {
                UaHistoryRecord next;
                if (archived < history.Length && (live == _samples.Count || history[archived].Timestamp <= _samples[live].Timestamp))
                {
                    next = history[archived++];
                    if (live < _samples.Count && next.Timestamp == _samples[live].Timestamp) live++;
                }
                else next = _samples[live++];
                var size = next.Body.LongLength + 64L;
                if (merged.Count + (_annotations?.Count ?? 0) >= _maximumSamples
                    || size > _maximumBytes - bytes - (_annotations?.Count ?? 0) * AnnotationKeyBytes)
                {
                    failure = UaStatusCodes.BadTooManyOperations;
                    break;
                }
                merged.Add(next);
                bytes += size;
            }
            if (failure == UaStatusCodes.Good)
            {
                _samples.Clear();
                _samples.AddRange(merged);
                _bytes = bytes;
            }
        }
        if (failure == UaStatusCodes.Good && annotations != null)
        {
            _annotationFailure = UaStatusCodes.Good;
            UpdateAnnotations(annotations, false);
        }
        if (failure != UaStatusCodes.Good) _inputFailure = failure;
        if (!Flush(now) && _inputFailure != UaStatusCodes.Good)
            _receive(new UaDataValue(null, _inputFailure, SourceTimestamp: new DateTime(_nextStart, DateTimeKind.Utc), ServerTimestamp: now));
    }

    /// <summary>
    /// 独立区间的数学或输入失败变成该值的品质，不能终止整个服务器的采样调度。
    /// </summary>
    private void Emit(UaAggregateTimeline timeline, bool overflow)
    {
        var early = new DateTime(_nextStart, DateTimeKind.Utc);
        var late = new DateTime(_nextStart + _interval, DateTimeKind.Utc);
        UaDataValue result;
        try
        {
            var failure = _annotationFailure == UaStatusCodes.Good ? _inputFailure : _annotationFailure;
            result = failure == UaStatusCodes.Good
                ? _annotations != null ? CountAnnotations(timeline, early, late)
                    : UaAggregateCalculator.Compute(_function.NumericIdentifier, timeline, early, late, false, _stepped, _configuration, CancellationToken.None)
                : new UaDataValue(null, failure, SourceTimestamp: early);
        }
        catch (UaException exception) { result = new UaDataValue(null, exception.StatusCode, SourceTimestamp: early); }
        catch (ArithmeticException) { result = new UaDataValue(null, UaStatusCodes.BadTypeMismatch, SourceTimestamp: early); }
        if (_function.NumericIdentifier is not (UaNodeIdValues.AggregateFunctionAverage or UaNodeIdValues.AggregateFunctionInterpolative)
            && _annotations == null && (timeline.FirstTime > early && timeline.FirstTime < late
                || timeline.LastTime >= early && timeline.LastTime < late && !UaAggregateCalculator.UsesExtrapolation(_function.NumericIdentifier, timeline, late)))
            result = result with { StatusCode = result.StatusCode | UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianPartial };
        if (overflow && _queueSize > 1)
            result = result with { StatusCode = result.StatusCode | UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.Overflow };
        _nextStart += _interval;
        _receive(result with { ServerTimestamp = late });
    }

    /// <summary>
    /// 注释与数据共同界定存在域，存在域内空注释为零；区间半开，多个创建时刻分别计数。
    /// </summary>
    private UaDataValue CountAnnotations(UaAggregateTimeline timeline, DateTime early, DateTime late)
    {
        var first = timeline.FirstTime?.Ticks;
        var last = timeline.LastTime?.Ticks;
        if (_annotations!.Count != 0)
        {
            first = first.HasValue ? Math.Min(first.Value, _annotations.Min.Source) : _annotations.Min.Source;
            last = last.HasValue ? Math.Max(last.Value, _annotations.Max.Source) : _annotations.Max.Source;
        }
        if (!first.HasValue || late.Ticks <= first.Value || early.Ticks > last)
            return UaAggregateTimeline.NoData(early);
        var count = _annotations.GetViewBetween((early.Ticks, 0), (late.Ticks - 1, DateTime.MaxValue.Ticks)).Count;
        var status = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated;
        if (first > early.Ticks && first < late.Ticks || last >= early.Ticks && last < late.Ticks)
            status |= UaStatusCodeMasks.HistorianPartial;
        return new UaDataValue(UaVariant.FromInt32(count), status, SourceTimestamp: early);
    }

    /// <summary>
    /// 已完成区间仅保留最后原始点及两个非坏斜率边界，其余正文立即解除引用。
    /// </summary>
    private void Trim()
    {
        if (_annotations != null)
            while (_annotations.Count != 0 && _annotations.Min.Source < _nextStart) _annotations.Remove(_annotations.Min);
        var before = 0;
        while (before < _samples.Count && _samples[before].Timestamp.Ticks < _nextStart) before++;
        var keep = Math.Max(0, before - 1);
        var usable = 0;
        for (var index = before - 1; index >= 0 && usable < 2; index--)
            if ((_samples[index].StatusCode & UaStatusCodeMasks.BadSeverity) == 0)
            {
                keep = index;
                usable++;
            }
        for (var index = 0; index < keep; index++) _bytes -= _samples[index].Body.LongLength + 64L;
        if (keep != 0) _samples.RemoveRange(0, keep);
    }

    /// <summary>
    /// 停用期间不积累伪历史，重新启用时从当前网格区间开始，旧正文与输入失败同时清空。
    /// </summary>
    internal void Reset(DateTime now)
    {
        _samples.Clear();
        _annotations?.Clear();
        _bytes = 0;
        _inputFailure = UaStatusCodes.Good;
        _annotationFailure = UaStatusCodes.Good;
        _initialHistoryPending = false;
        _initialHistoryAttempted = false;
        if (now.Ticks > _nextStart) _nextStart += (now.Ticks - _nextStart) / _interval * _interval;
    }
}
