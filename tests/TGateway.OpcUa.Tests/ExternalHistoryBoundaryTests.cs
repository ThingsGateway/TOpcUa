using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>公开组合入口的空源、外部坏页、可变请求及字节边界，不能靠成功数值样例掩盖。</summary>
public sealed class ExternalHistoryBoundaryTests
{
    /// <summary>两种读取均保留无历史语义，不能把空源补成零值。</summary>
    [Test]
    public async Task EmptySourcesAndPageLimitsRetainPublicSemantics()
    {
        using var atTime = await UaHistoryProcessing.OpenAtTimeAsync(new ExternalHistoryDataSource([]),
            new ReadAtTimeDetails { ReqTimes = [ExternalHistoryProcessingTests.Origin, ExternalHistoryProcessingTests.Origin.AddSeconds(1)] },
            new UaHistoryOptions { PageSize = 1 });
        var first = await atTime.ReadAsync(int.MaxValue);
        Assert.That(first.DataValues, Has.Length.EqualTo(1));
        Assert.That(first.DataValues[0].StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
        Assert.That(first.HasMore, Is.True);
        Assert.That((await atTime.ReadAsync(int.MaxValue)).HasMore, Is.False);
        using var processed = await UaHistoryProcessing.OpenProcessedAsync(new ExternalHistoryDataSource([]),
            ExternalHistoryProcessingTests.Processed(UaNodeIdValues.AggregateFunctionAverage, 0, 10, 0));
        Assert.That((await processed.ReadAsync(1)).DataValues[0].StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
    }

    /// <summary>请求在外部异步I/O期间被修改，已捕获的方向、区间及品质配置仍然固定。</summary>
    [Test]
    public async Task ProcessedRequestIsCapturedBeforeExternalAwait()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ExternalHistoryDataSource([ExternalHistoryProcessingTests.Value(1, 10), ExternalHistoryProcessingTests.Value(3, 30)])
        {
            BeforeOpen = async token => { entered.SetResult(); await resume.Task.WaitAsync(token); }
        };
        var details = ExternalHistoryProcessingTests.Processed(UaNodeIdValues.AggregateFunctionAverage, 0, 4, 2000);
        var opening = UaHistoryProcessing.OpenProcessedAsync(source, details).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        details.StartTime = ExternalHistoryProcessingTests.Origin.AddDays(1);
        details.ProcessingInterval = 1;
        details.AggregateType![0] = UaNodeIds.Int32;
        details.AggregateConfiguration.PercentDataGood = 100;
        resume.SetResult();
        using var reader = await opening;
        var page = await reader.ReadAsync(100);
        Assert.That(page.DataValues.Select(static value => value.Value!.Value.GetDouble()), Is.EqualTo(new[] { 10d, 30d }));
        Assert.That(page.HasMore, Is.False);
        Assert.That(source.Disposed, Is.True);
    }

    /// <summary>坏页不能当作空窗或被悄悄排序，所有异常路径都释放已打开的源和原始游标。</summary>
    [TestCase("missing-time")]
    [TestCase("descending")]
    [TestCase("outside")]
    [TestCase("empty-more")]
    [TestCase("modified")]
    public async Task InvalidExternalPagesFailWithoutPartialResults(string kind)
    {
        var source = new ExternalHistoryDataSource([ExternalHistoryProcessingTests.Value(1, 10), ExternalHistoryProcessingTests.Value(3, 30)])
        {
            TransformPage = page => kind switch
            {
                "missing-time" => page with { DataValues = [new(UaVariant.FromInt32(1))] },
                "descending" => page with { DataValues = page.DataValues.Reverse().ToArray() },
                "outside" => page with { DataValues = [ExternalHistoryProcessingTests.Value(100, 1)] },
                "empty-more" => page with { DataValues = [], HasMore = true },
                _ => page with { ModificationInfos = [new(), new()] }
            }
        };
        var error = await Assert.ThrowsAsync<UaException>(async () => await UaHistoryProcessing.OpenProcessedAsync(source,
            ExternalHistoryProcessingTests.Processed(UaNodeIdValues.AggregateFunctionCount, 0, 4, 0)));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadUnexpectedError));
        Assert.That(source.Disposed, Is.True);
        Assert.That(source.ReadersDisposed, Is.EqualTo(1));
    }

    /// <summary>单个正文也受剩余字节约束，不能先复制完整巨值再发现总预算不足。</summary>
    [Test]
    public async Task AtTimeBodyCannotExceedRemainingByteBudget()
    {
        var value = new UaDataValue(new UaVariant(UaBuiltInType.ByteString, new byte[4096]),
            SourceTimestamp: ExternalHistoryProcessingTests.Origin);
        var source = new ExternalHistoryDataSource([value]);
        var error = await Assert.ThrowsAsync<UaException>(async () => await UaHistoryProcessing.OpenAtTimeAsync(source,
            new ReadAtTimeDetails { ReqTimes = [ExternalHistoryProcessingTests.Origin] },
            new UaHistoryOptions { MaximumRetainedBytesPerSession = 2048 }));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(source.Disposed, Is.True);
    }

    /// <summary>源声明极端但合法的预算时，组合固定开销仍应明确拒绝，不能算术溢出。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task SourceBudgetAdditionCannotOverflow(bool processed)
    {
        var source = new ExternalHistoryDataSource([ExternalHistoryProcessingTests.Value(1, 1)])
        {
            RetainedBytes = long.MaxValue
        };
        var options = new UaHistoryOptions { MaximumRetainedBytesPerSession = long.MaxValue };
        var error = await Assert.ThrowsAsync<UaException>(async () =>
        {
            using var reader = processed
                ? await UaHistoryProcessing.OpenProcessedAsync(source,
                    ExternalHistoryProcessingTests.Processed(UaNodeIdValues.AggregateFunctionCount, 0, 2, 0), options)
                : await UaHistoryProcessing.OpenAtTimeAsync(source,
                    new ReadAtTimeDetails { ReqTimes = [ExternalHistoryProcessingTests.Origin] }, options);
        });
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNoContinuationPoints));
        Assert.That(source.Disposed, Is.True);
    }

    /// <summary>不支持的插值载荷在返回结果中保留失败品质，精确点仍按原类型交付。</summary>
    [Test]
    public async Task UnsupportedInterpolationDoesNotCorruptExactValues()
    {
        var origin = ExternalHistoryProcessingTests.Origin;
        var source = new ExternalHistoryDataSource([new(new UaVariant(UaBuiltInType.String, "first"), SourceTimestamp: origin),
            new(new UaVariant(UaBuiltInType.String, "last"), SourceTimestamp: origin.AddSeconds(2))]);
        using var reader = await UaHistoryProcessing.OpenAtTimeAsync(source,
            new ReadAtTimeDetails { ReqTimes = [origin, origin.AddSeconds(1)] });
        var values = (await reader.ReadAsync(2)).DataValues;
        Assert.That(values[0].Value!.Value.Value, Is.EqualTo("first"));
        Assert.That(values[0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(values[1].StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
    }

    /// <summary>尾端重复时间不构成零时间斜率，内置索引和外部边界采用相同的更早时刻。</summary>
    [Test]
    public async Task DuplicateTailTimesUseDistinctExtrapolationBounds()
    {
        var values = new[] { ExternalHistoryProcessingTests.Value(0, 0), ExternalHistoryProcessingTests.Value(10, 100),
            ExternalHistoryProcessingTests.Value(10, 200) };
        var requested = ExternalHistoryProcessingTests.Origin.AddSeconds(15);
        using var internalReader = new UaAtTimeHistoryReader(values.Select(static value => new UaHistoryRecord(value)).ToList(),
            [requested], false, false, default);
        using var externalReader = await UaHistoryProcessing.OpenAtTimeAsync(new ExternalHistoryDataSource(values),
            new ReadAtTimeDetails { ReqTimes = [requested] });
        var expected = (await internalReader.ReadAsync(1)).DataValues[0];
        var actual = (await externalReader.ReadAsync(1)).DataValues[0];
        Assert.That(UaValueOperations.ContentEquals(actual, expected), Is.True);
        Assert.That(actual.Value!.Value.GetInt32(), Is.EqualTo(300));
        Assert.That(actual.StatusCode, Is.EqualTo(UaStatusCodes.UncertainDataSubNormal
            | UaStatusCodeMasks.HistorianInterpolated | UaStatusCodeMasks.DataValueInfoType));
    }
}
