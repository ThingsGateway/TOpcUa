using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>把外部稳定原始页和边界接入SDK计算器，返回游标直接交给现有历史会话管理。</summary>
public static class UaHistoryProcessing
{
    /// <summary>输入与输出共用保守引用预算，固定开销覆盖组合游标与临时索引头。</summary>
    private const int FixedRetainedBytes = 384, RecordRetainedBytes = 80, MaximumAtTimeValues = 10000;
    /// <summary>外部记录采用UA可表示的有效来源时间。</summary>
    private static readonly DateTime MinimumTimestamp = DateTime.FromFileTimeUtc(0);

    /// <summary>接管事件页源并编译一次过滤计划；含图遍历的过滤器预留配置的整个会话字节额度，调用方按现有会话规则释放游标。</summary>
    public static IUaHistoryReader OpenEvents(IUaEventHistorySource source, ReadEventDetails details,
        UaAddressSpace addressSpace, UaHistoryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        try
        {
            ArgumentNullException.ThrowIfNull(details);
            ArgumentNullException.ThrowIfNull(addressSpace);
            options ??= new UaHistoryOptions();
            options.Validate();
            return new UaExternalEventHistoryReader(source, details, addressSpace, options);
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    /// <summary>接管并在返回前释放外部快照，按请求顺序只取得实际插值边界；结果保有独立正文。</summary>
    public static async ValueTask<IUaHistoryReader> OpenAtTimeAsync(IUaHistoryDataSource source,
        ReadAtTimeDetails details, UaHistoryOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        try
        {
            ArgumentNullException.ThrowIfNull(details);
            options ??= new UaHistoryOptions();
            options.Validate();
            var sourceBytes = ValidateSource(source, options);
            var times = details.ReqTimes;
            if (times == null || times.Length == 0 || times.Length > MaximumAtTimeValues)
                throw new UaException(UaStatusCodes.BadHistoryOperationInvalid, "At-time history requires a bounded non-empty timestamp list.");
            var requested = (DateTime[])times.Clone();
            foreach (var time in requested) ValidateTime(time);
            var simple = details.UseSimpleBounds;
            var samples = new UaAtTimeSample[requested.Length];
            var bytes = sourceBytes;
            Reserve(ref bytes, (long)samples.Length * 64 + (long)requested.Length * sizeof(long) + FixedRetainedBytes, options);
            var consumed = 0;
            for (var index = 0; index < requested.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var time = requested[index];
                var workingBytes = bytes;
                var rawNext = Capture(await source.ReadNextAsync(time, true, false, cancellationToken).ConfigureAwait(false),
                    time, false, true, false, ref consumed, ref workingBytes, options);
                if (rawNext?.Timestamp == time)
                    samples[index] = new UaAtTimeSample(time, rawNext, null, true, false);
                else
                {
                    var rawPrevious = Capture(await source.ReadPreviousAsync(time, false, false, cancellationToken).ConfigureAwait(false),
                        time, true, false, false, ref consumed, ref workingBytes, options);
                    var before = rawPrevious;
                    var after = rawNext;
                    UaHistoryRecord? prior = null;
                    if (!simple)
                    {
                        if (before != null && (before.StatusCode & UaStatusCodeMasks.BadSeverity) != 0)
                            before = Capture(await source.ReadPreviousAsync(time, false, true, cancellationToken).ConfigureAwait(false),
                                time, true, false, true, ref consumed, ref workingBytes, options);
                        if (after != null && (after.StatusCode & UaStatusCodeMasks.BadSeverity) != 0)
                            after = Capture(await source.ReadNextAsync(time, false, true, cancellationToken).ConfigureAwait(false),
                                time, false, false, true, ref consumed, ref workingBytes, options);
                        if (!options.Stepped && after == null && before != null)
                            prior = Capture(await source.ReadPreviousAsync(before.Timestamp, false, true, cancellationToken).ConfigureAwait(false),
                                before.Timestamp, true, false, true, ref consumed, ref workingBytes, options);
                    }
                    samples[index] = UaAtTimeHistoryReader.Plan(time, simple, options.Stepped, rawPrevious, rawNext, before, after, prior);
                }
                Reserve(ref bytes, (samples[index].Before == null ? 0 : samples[index].Before!.Body.LongLength + RecordRetainedBytes)
                    + (samples[index].After == null ? 0 : samples[index].After!.Body.LongLength + RecordRetainedBytes), options);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var result = new UaBoundedHistoryReader(new UaAtTimeHistoryReader(samples, options.Stepped),
                options.AtTimePageSize > 0 ? options.AtTimePageSize : options.PageSize);
            CheckBudget(result.RetainedBytes, options);
            return result;
        }
        finally
        {
            source.Dispose();
        }
    }

    /// <summary>接管外部快照并只读取请求窗口，复用SDK的Count、Minimum、Maximum和Average；首末覆盖来自同一源快照。</summary>
    public static async ValueTask<IUaHistoryReader> OpenProcessedAsync(IUaHistoryDataSource source,
        ReadProcessedDetails details, UaHistoryOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        try
        {
            ArgumentNullException.ThrowIfNull(details);
            options ??= new UaHistoryOptions();
            options.Validate();
            var sourceBytes = ValidateSource(source, options);
            if (details.AggregateType is not { Length: 1 })
                throw new UaException(UaStatusCodes.BadAggregateListMismatch, "An external data read requires exactly one aggregate function.");
            var function = details.AggregateType[0];
            if (function != UaNodeIds.AggregateFunctionCount && function != UaNodeIds.AggregateFunctionMinimum
                && function != UaNodeIds.AggregateFunctionMaximum && function != UaNodeIds.AggregateFunctionAverage)
                throw new UaException(UaStatusCodes.BadAggregateNotSupported, "This external data reader supports Count, Minimum, Maximum and Average.");
            var request = new ReadProcessedDetails
            {
                StartTime = details.StartTime,
                EndTime = details.EndTime,
                ProcessingInterval = details.ProcessingInterval,
                AggregateType = [function],
                AggregateConfiguration = Copy(details.AggregateConfiguration, options.UseHistorianAggregateConfiguration)
            };
            using (var validation = new UaProcessedHistoryReader(Array.Empty<UaHistoryRecord>(), request, options, cancellationToken)) { }
            var first = request.StartTime < request.EndTime ? request.StartTime : request.EndTime;
            var last = request.StartTime > request.EndTime ? request.StartTime : request.EndTime;
            var firstTime = source.FirstTimestamp;
            var lastTime = source.LastTimestamp;
            using var raw = await source.OpenRangeAsync(first, last, cancellationToken).ConfigureAwait(false);
            var rawBytes = raw.RetainedBytes;
            if (rawBytes < 0) throw InvalidSource();
            var bytes = sourceBytes;
            Reserve(ref bytes, rawBytes, options);
            Reserve(ref bytes, FixedRetainedBytes, options);
            var records = new List<UaHistoryRecord>();
            var consumed = 0;
            long retainedRecordBytes = 0;
            DateTime? prior = null;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = await raw.ReadAsync(options.PageSize, cancellationToken).ConfigureAwait(false);
                if (page.DataValues == null || page.DataValues.Length > options.PageSize || page.Events != null
                    || page.ModificationInfos != null || page.DataValues.Length == 0 && page.HasMore)
                    throw InvalidSource();
                foreach (var value in page.DataValues)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var record = Capture(value, first, false, true, false, ref consumed, ref bytes, options)!;
                    if (record.Timestamp > last || prior > record.Timestamp || firstTime == null || lastTime == null
                        || record.Timestamp < firstTime || record.Timestamp > lastTime) throw InvalidSource();
                    prior = record.Timestamp;
                    Reserve(ref bytes, IntPtr.Size * 4 + sizeof(int) * 2, options);
                    retainedRecordBytes = checked(retainedRecordBytes + record.Body.LongLength + RecordRetainedBytes
                        + IntPtr.Size + sizeof(int));
                    records.Add(record);
                }
                if (!page.HasMore) break;
            }
            var inner = new UaProcessedHistoryReader(records.ToArray(), request, options, cancellationToken,
                firstDataTime: firstTime, lastDataTime: lastTime, preserveSourceCoverage: true);
            var result = new UaBoundedHistoryReader(inner, options.PageSize, checked(retainedRecordBytes + FixedRetainedBytes));
            CheckBudget(result.RetainedBytes, options);
            return result;
        }
        finally
        {
            source.Dispose();
        }
    }

    /// <summary>同步编码取得正文所有权，并核对边界方向、非坏约束和累计记录数。</summary>
    private static UaHistoryRecord? Capture(UaDataValue? value, DateTime target, bool before, bool inclusive,
        bool nonBad, ref int count, ref long bytes, UaHistoryOptions options)
    {
        if (!value.HasValue) return null;
        var data = value.Value;
        if (data.SourceTimestamp is not { } time) throw InvalidSource();
        ValidateTime(time);
        if ((before ? time > target || !inclusive && time == target : time < target || !inclusive && time == target)
            || nonBad && (data.StatusCode & UaStatusCodeMasks.BadSeverity) != 0) throw InvalidSource();
        if (++count > options.MaximumProcessedRawValues)
            throw new UaException(UaStatusCodes.BadTooManyOperations, "The external history raw-value budget is exhausted.");
        var remaining = options.MaximumRetainedBytesPerSession - bytes - RecordRetainedBytes;
        var maximum = (int)Math.Min(UaEncodingLimits.Default.MaxMessageLength, remaining);
        if (maximum < UaEncodingLimits.MinimumMessageLength)
            throw new UaException(UaStatusCodes.BadNoContinuationPoints, "The external history snapshot exceeds its retained-byte budget.");
        var record = new UaHistoryRecord(data, new UaEncodingLimits(maximum,
            Math.Min(maximum, UaEncodingLimits.Default.MaxByteStringLength), UaEncodingLimits.Default.MaxArrayLength));
        Reserve(ref bytes, record.Body.LongLength + RecordRetainedBytes, options);
        return record;
    }

    /// <summary>只捕获计算器消费的品质字段，调用方后续修改协议配置不会改变已打开请求。</summary>
    private static AggregateConfiguration Copy(AggregateConfiguration value, bool useHistorianConfiguration)
    {
        if (value == null)
        {
            if (useHistorianConfiguration) return new AggregateConfiguration { UseServerCapabilitiesDefaults = true };
            throw new UaException(UaStatusCodes.BadAggregateConfigurationRejected, "Aggregate quality configuration is required.");
        }
        return new AggregateConfiguration
        {
            UseServerCapabilitiesDefaults = value.UseServerCapabilitiesDefaults,
            TreatUncertainAsBad = value.TreatUncertainAsBad,
            PercentDataBad = value.PercentDataBad,
            PercentDataGood = value.PercentDataGood,
            UseSlopedExtrapolation = value.UseSlopedExtrapolation
        };
    }

    /// <summary>保留元数据必须来自同一有限快照，预算不足在读取任何页之前失败。</summary>
    private static long ValidateSource(IUaHistoryDataSource source, UaHistoryOptions options)
    {
        var first = source.FirstTimestamp;
        var last = source.LastTimestamp;
        if (first.HasValue != last.HasValue || first > last || source.RetainedBytes < 0) throw InvalidSource();
        if (first.HasValue) { ValidateTime(first.Value); ValidateTime(last!.Value); }
        CheckBudget(source.RetainedBytes, options);
        return source.RetainedBytes;
    }

    /// <summary>统一拒绝无法按UA时间编码的外部来源时刻，不进行本地时区转换。</summary>
    private static void ValidateTime(DateTime time)
    {
        if (time <= MinimumTimestamp || time.Kind == DateTimeKind.Local)
            throw new UaException(UaStatusCodes.BadInvalidTimestamp, "External history timestamps must be valid UTC values.");
    }

    /// <summary>构造期间和最终游标同样遵守保留上限，超预算不能返回部分成功。</summary>
    private static void CheckBudget(long bytes, UaHistoryOptions options)
    {
        if (bytes > options.MaximumRetainedBytesPerSession)
            throw new UaException(UaStatusCodes.BadNoContinuationPoints, "The external history snapshot exceeds its retained-byte budget.");
    }

    /// <summary>先检查剩余额度再累计，极端源预算同样返回协议错误而不是算术溢出。</summary>
    private static void Reserve(ref long bytes, long additional, UaHistoryOptions options)
    {
        if (additional < 0 || additional > options.MaximumRetainedBytesPerSession - bytes)
            throw new UaException(UaStatusCodes.BadNoContinuationPoints, "The external history snapshot exceeds its retained-byte budget.");
        bytes += additional;
    }

    /// <summary>非法源页面或边界是明确的提供器错误，不伪装成无历史数据。</summary>
    private static UaException InvalidSource() => new(UaStatusCodes.BadUnexpectedError, "The external history source returned invalid data.");
}
