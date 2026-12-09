using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 有界处理历史游标，只计算当前页区间，原始时间轴和请求配置在打开时固定。
/// </summary>
internal sealed class UaProcessedHistoryReader : IUaHistoryReader
{
    /// <summary>
    /// UA 时间零点不能用作处理历史的有效请求边界。
    /// </summary>
    private static readonly DateTime MinimumTimestamp = DateTime.FromFileTimeUtc(0);

    /// <summary>
    /// 释放后解除全部归档正文引用；并发存储修改不会改变活动时间轴。
    /// </summary>
    private UaAggregateTimeline? _timeline;

    /// <summary>
    /// 函数数值来自源生成身份，打开后不再读取调用方的可变数组。
    /// </summary>
    private readonly uint _function;

    /// <summary>
    /// 请求起点、终点及固定处理刻度，后继页不能改变区间分组。
    /// </summary>
    private readonly long _start, _end, _interval;

    /// <summary>
    /// 请求方向只影响区间交付顺序、端点包含关系和结果时标。
    /// </summary>
    private readonly bool _reverse, _stepped;

    /// <summary>
    /// 打开时捕获的不可变品质策略，不持有标准请求的可变配置对象。
    /// </summary>
    private readonly UaAggregateOptions _configuration;

    /// <summary>
    /// 处理区间总数经过上限验证，取页不会导致无限输出。
    /// </summary>
    private readonly int _count;

    /// <summary>
    /// 注释计数以原始数据与注释的联合覆盖范围判定无数据和部分区间，不能把没有注释误判为没有历史。
    /// </summary>
    private readonly DateTime? _firstTime, _lastTime;

    /// <summary>
    /// 只在整页成功后推进，取消或失败不会悄悄跳过尚未交付的区间。
    /// </summary>
    private int _offset;

    /// <summary>
    /// 原始索引与正文的保守保留长度，不将延迟解码误报为零内存。
    /// </summary>
    public long RetainedBytes { get; }

    /// <summary>
    /// 验证函数、配置、时间、刻度及总区间数，再接管同一提交边界的记录快照。
    /// </summary>
    internal UaProcessedHistoryReader(UaHistoryRecord[] records, ReadProcessedDetails details, UaHistoryOptions options,
        CancellationToken cancellationToken, bool annotations = false, DateTime? firstDataTime = null, DateTime? lastDataTime = null,
        bool preserveSourceCoverage = false)
    {
        if (details.AggregateType is not { Length: 1 })
            throw new UaException(UaStatusCodes.BadAggregateListMismatch, "A history provider read requires exactly one aggregate function.");
        if (!UaAggregateCalculator.Supports(details.AggregateType[0])
            && !(annotations && details.AggregateType[0] == UaNodeIds.AggregateFunctionAnnotationCount))
            throw new UaException(UaStatusCodes.BadAggregateNotSupported, "The requested data aggregate is not supported.");
        if (details.StartTime <= MinimumTimestamp || details.EndTime <= MinimumTimestamp || details.StartTime == details.EndTime
            || details.StartTime.Kind == DateTimeKind.Local || details.EndTime.Kind == DateTimeKind.Local
            || !double.IsFinite(details.ProcessingInterval) || details.ProcessingInterval < 0)
            throw new UaException(UaStatusCodes.BadAggregateInvalidInputs, "Processed history requires valid different UTC endpoints and a nonnegative interval.");
        _start = details.StartTime.Ticks;
        _end = details.EndTime.Ticks;
        _reverse = _start > _end;
        var span = Math.Abs(_end - _start);
        var ticks = details.ProcessingInterval == 0 ? span : details.ProcessingInterval * TimeSpan.TicksPerMillisecond;
        if (ticks < 1 || ticks > DateTime.MaxValue.Ticks)
            throw new UaException(UaStatusCodes.BadAggregateInvalidInputs, "The processing interval does not advance a representable timestamp.");
        _interval = checked((long)ticks);
        var count = span / _interval + (span % _interval == 0 ? 0 : 1);
        if (count > options.MaximumProcessedIntervals || records.Length > options.MaximumProcessedRawValues)
            throw new UaException(UaStatusCodes.BadTooManyOperations, "The processed history request exceeds its interval or raw-value budget.");
        _count = (int)count;
        _function = details.AggregateType[0].NumericIdentifier;
        _stepped = options.Stepped;
        var configuration = details.AggregateConfiguration;
        if (options.UseHistorianAggregateConfiguration)
        {
            var useDefaults = configuration == null || configuration.UseServerCapabilitiesDefaults
                || configuration.PercentDataBad == 0 && configuration.PercentDataGood == 0
                    && !configuration.TreatUncertainAsBad && !configuration.UseSlopedExtrapolation;
            var bad = useDefaults ? options.AggregateConfiguration.PercentDataBad : configuration!.PercentDataBad;
            var good = useDefaults ? options.AggregateConfiguration.PercentDataGood : configuration!.PercentDataGood;
            if (bad > 100 || good > 100 || good + bad < 100)
                throw new UaException(UaStatusCodes.BadAggregateInvalidInputs, "Historical aggregate quality percentages must each be at most one hundred and sum to at least one hundred.");
            _configuration = useDefaults ? options.AggregateConfiguration
                : UaAggregateOptions.Capture(configuration!, options.AggregateConfiguration);
        }
        else _configuration = UaAggregateOptions.Capture(configuration, options.AggregateConfiguration);
        _timeline = _function == UaNodeIdValues.AggregateFunctionCount || preserveSourceCoverage
            ? new UaAggregateTimeline(records, cancellationToken, firstDataTime, lastDataTime)
            : new UaAggregateTimeline(records, cancellationToken);
        _firstTime = _timeline.FirstTime;
        _lastTime = _timeline.LastTime;
        if (annotations)
        {
            if (firstDataTime != null && (_firstTime == null || firstDataTime < _firstTime)) _firstTime = firstDataTime;
            if (lastDataTime != null && (_lastTime == null || lastDataTime > _lastTime)) _lastTime = lastDataTime;
        }
        RetainedBytes = _timeline.RetainedBytes;
    }

    /// <summary>
    /// 每页只计算其实际区间；全部数学异常转换为该区间的明确失败品质，取消仍由调用方处理。
    /// </summary>
    public ValueTask<UaHistoryPage> ReadAsync(int maximumValues, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_timeline == null, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumValues, 1);
        cancellationToken.ThrowIfCancellationRequested();
        var timeline = _timeline!;
        var count = Math.Min(maximumValues, _count - _offset);
        var values = new UaDataValue[count];
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var offset = checked((long)(_offset + index) * _interval);
            var current = _reverse ? _start - offset : _start + offset;
            var length = Math.Min(_interval, Math.Abs(_end - current));
            var next = _reverse ? current - length : current + length;
            var early = new DateTime(Math.Min(current, next), DateTimeKind.Utc);
            var late = new DateTime(Math.Max(current, next), DateTimeKind.Utc);
            var stamp = _reverse ? late : early;
            if (_function == UaNodeIdValues.AggregateFunctionAnnotationCount
                && (_firstTime == null || (_reverse ? late < _firstTime || early >= _lastTime : late <= _firstTime || early > _lastTime)))
            {
                values[index] = UaAggregateTimeline.NoData(stamp);
                continue;
            }
            UaDataValue value;
            try
            {
                value = UaAggregateCalculator.Compute(_function, timeline, early, late, _reverse, _stepped, _configuration, cancellationToken);
            }
            catch (UaException exception)
            {
                value = new UaDataValue { StatusCode = exception.StatusCode, SourceTimestamp = stamp, ServerTimestamp = stamp };
            }
            catch (Exception exception) when (exception is OverflowException or ArithmeticException)
            {
                value = new UaDataValue { StatusCode = UaStatusCodes.BadTypeMismatch, SourceTimestamp = stamp, ServerTimestamp = stamp };
            }
            if (_function is not (UaNodeIdValues.AggregateFunctionAverage or UaNodeIdValues.AggregateFunctionInterpolative)
                && (_firstTime > early && _firstTime < late
                    || _lastTime >= early && _lastTime < late && !UaAggregateCalculator.UsesExtrapolation(_function, timeline, late)))
                value = value with { StatusCode = value.StatusCode | UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianPartial };
            values[index] = value;
        }
        _offset += count;
        return ValueTask.FromResult(new UaHistoryPage(values, null, _offset < _count));
    }

    /// <summary>
    /// 解除本游标的归档索引，不影响存储或其它已打开的历史读取。
    /// </summary>
    public void Dispose() => _timeline = null;
}
