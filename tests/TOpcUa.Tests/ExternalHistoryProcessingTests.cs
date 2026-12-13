using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>外部多页和边界源复用SDK计算，验证数值、品质、窗口复杂度及失败释放。</summary>
public sealed class ExternalHistoryProcessingTests
{
    /// <summary>所有测试使用UTC有效时刻，秒偏移仅代表测试数据。</summary>
    internal static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>简单/非简单以及阶梯/斜率与内置源在坏点、缺界、精确点和重复请求上完全一致。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task AtTimeMatchesInternalCalculator(bool simple, bool stepped)
    {
        var values = new[] { Value(0, 0), Value(5, 500) with { StatusCode = UaStatusCodes.BadNoData }, Value(10, 100) };
        var source = new ExternalHistoryDataSource(values);
        var options = new UaHistoryOptions { Stepped = stepped, PageSize = 2 };
        var details = new ReadAtTimeDetails
        {
            UseSimpleBounds = simple,
            ReqTimes = [Origin.AddSeconds(-1), Origin.AddSeconds(3), Origin.AddSeconds(7), Origin.AddSeconds(5), Origin.AddSeconds(15), Origin.AddSeconds(3)]
        };
        using var expected = new UaAtTimeHistoryReader(values.Select(static value => new UaHistoryRecord(value)).ToList(),
            details.ReqTimes, simple, stepped, default);
        using var actual = await UaHistoryProcessing.OpenAtTimeAsync(source, details, options);
        Assert.That(source.Disposed, Is.True);
        Assert.That(source.ReadValues, Is.Zero);
        Assert.That(source.BoundaryCalls, Is.LessThanOrEqualTo(details.ReqTimes.Length * 5));
        var actualValues = await ReadAll(actual);
        var expectedValues = await ReadAll(expected);
        AssertValues(actualValues, expectedValues);
    }

    /// <summary>同时间精确点取第一条，前边界采用最后一条且保持独占正文。</summary>
    [Test]
    public async Task DuplicateTimestampsAndOwnedExactBodiesStayStable()
    {
        var first = new UaDataValue(new UaVariant(UaBuiltInType.ByteString, new byte[] { 1, 2 }), SourceTimestamp: Origin);
        var source = new ExternalHistoryDataSource([first, first with { Value = new UaVariant(UaBuiltInType.ByteString, new byte[] { 8, 9 }) }]);
        using var reader = await UaHistoryProcessing.OpenAtTimeAsync(source,
            new ReadAtTimeDetails { ReqTimes = [Origin, Origin], UseSimpleBounds = true }, new UaHistoryOptions { PageSize = 1 });
        ((byte[])first.Value!.Value.Value!)[0] = 77;
        var one = await reader.ReadAsync(1);
        ((byte[])one.DataValues[0].Value!.Value.Value!)[0] = 88;
        var two = await reader.ReadAsync(1);
        Assert.That((byte[])two.DataValues[0].Value!.Value.Value!, Is.EqualTo(new byte[] { 1, 2 }));
        Assert.That(two.HasMore, Is.False);
    }

    /// <summary>四种公开聚合只消费查询窗，方向、坏品质、空区间和同时间值由SDK原算法计算。</summary>
    [TestCase(UaNodeIdValues.AggregateFunctionCount, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionCount, true)]
    [TestCase(UaNodeIdValues.AggregateFunctionMinimum, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionMinimum, true)]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximum, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximum, true)]
    [TestCase(UaNodeIdValues.AggregateFunctionAverage, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionAverage, true)]
    public async Task WindowedAggregationMatchesFullTimeline(uint function, bool reverse)
    {
        var values = new[] { Value(0, 0), Value(2, 20), Value(2, 21), Value(4, 99) with { StatusCode = UaStatusCodes.BadNoData },
            Value(7, 70), Value(12, 120), Value(1000, 1000) };
        var source = new ExternalHistoryDataSource(values, 2);
        var details = Processed(function, reverse ? 12 : 1, reverse ? 1 : 12, 2000);
        var options = new UaHistoryOptions { PageSize = 2 };
        using var expected = new UaProcessedHistoryReader(values.Select(static value => new UaHistoryRecord(value)).ToArray(), details, options, default);
        using var actual = await UaHistoryProcessing.OpenProcessedAsync(source, details, options);
        Assert.That(source.Disposed, Is.True);
        Assert.That(source.ReadersDisposed, Is.EqualTo(1));
        Assert.That(source.ReadValues, Is.EqualTo(5));
        AssertValues(await ReadAll(actual), await ReadAll(expected));
    }

    /// <summary>十万条库查询六条窗口，读取条数和保留正文不能跟全库规模增长。</summary>
    [Test]
    public async Task NarrowWindowReadsOnlyItsRawValues()
    {
        var source = new ExternalHistoryDataSource(Enumerable.Range(0, 100000).Select(static index => Value(index, index)).ToArray());
        using var reader = await UaHistoryProcessing.OpenProcessedAsync(source,
            Processed(UaNodeIdValues.AggregateFunctionCount, 50000, 50005, 0), new UaHistoryOptions { PageSize = 2 });
        Assert.That(source.ReadValues, Is.EqualTo(6));
        Assert.That(source.BoundaryCalls, Is.Zero);
        Assert.That(reader.RetainedBytes, Is.LessThan(2048));
        Assert.That((await reader.ReadAsync(10)).DataValues.Single().Value!.Value.GetInt32(), Is.EqualTo(5));
    }

    /// <summary>原始记录、区间和保留字节独立拒绝，失败后源与已打开原始游标全部释放。</summary>
    [TestCase("records")]
    [TestCase("intervals")]
    [TestCase("bytes")]
    [TestCase("unsupported")]
    public async Task BudgetsAndUnsupportedFunctionsFailWithoutTruncation(string mode)
    {
        var source = new ExternalHistoryDataSource([Value(0, 0), Value(1, 1), Value(2, 2), Value(3, 3)]);
        var options = mode switch
        {
            "records" => new UaHistoryOptions { MaximumProcessedRawValues = 2 },
            "intervals" => new UaHistoryOptions { MaximumProcessedIntervals = 2 },
            "bytes" => new UaHistoryOptions { MaximumRetainedBytesPerSession = 128 },
            _ => new UaHistoryOptions()
        };
        var details = Processed(mode == "unsupported" ? UaNodeIdValues.AggregateFunctionDelta : UaNodeIdValues.AggregateFunctionCount, 0, 4, 1000);
        var error = await Assert.ThrowsAsync<UaException>(async () => await UaHistoryProcessing.OpenProcessedAsync(source, details, options));
        Assert.That(error!.StatusCode, Is.EqualTo(mode == "bytes" ? UaStatusCodes.BadNoContinuationPoints
            : mode == "unsupported" ? UaStatusCodes.BadAggregateNotSupported : UaStatusCodes.BadTooManyOperations));
        Assert.That(source.Disposed, Is.True);
        Assert.That(source.ReadersDisposed, Is.EqualTo(mode == "records" ? 1 : 0));
    }

    /// <summary>取消和源页错误保留原异常并回收所有已接管资源，独立后继源仍可工作。</summary>
    [Test]
    public async Task CancellationAndPageFailureDisposeOwnedResources()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var source = new ExternalHistoryDataSource([Value(0, 0), Value(1, 1)]);
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await UaHistoryProcessing.OpenProcessedAsync(source,
            Processed(UaNodeIdValues.AggregateFunctionCount, 0, 2, 0), cancellationToken: cancelled.Token));
        Assert.That(source.Disposed, Is.True);
        var failure = new InvalidOperationException("source failed");
        var broken = new ExternalHistoryDataSource([Value(0, 0)]) { ReadFailure = failure };
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () => await UaHistoryProcessing.OpenProcessedAsync(broken,
            Processed(UaNodeIdValues.AggregateFunctionCount, 0, 2, 0)));
        Assert.That(thrown, Is.SameAs(failure));
        Assert.That(broken.Disposed, Is.True);
        Assert.That(broken.ReadersDisposed, Is.EqualTo(1));
        using var next = await UaHistoryProcessing.OpenProcessedAsync(new ExternalHistoryDataSource([Value(1, 3)]),
            Processed(UaNodeIdValues.AggregateFunctionCount, 0, 2, 0));
        Assert.That((await next.ReadAsync(1)).DataValues[0].Value!.Value.GetInt32(), Is.EqualTo(1));
    }

    /// <summary>共享聚合请求固定UTC边界及标准函数身份，不改生产默认能力。</summary>
    internal static ReadProcessedDetails Processed(uint function, int first, int last, double interval) => new()
    {
        StartTime = Origin.AddSeconds(first),
        EndTime = Origin.AddSeconds(last),
        ProcessingInterval = interval,
        AggregateType = [new UaNodeId(function)],
        AggregateConfiguration = new() { UseServerCapabilitiesDefaults = true }
    };
    /// <summary>普通标量原始记录保留来源和服务器同一时间，用于数值与品质断言。</summary>
    internal static UaDataValue Value(int seconds, int value) => new(UaVariant.FromInt32(value),
        SourceTimestamp: Origin.AddSeconds(seconds), ServerTimestamp: Origin.AddSeconds(seconds));
    /// <summary>收集完整公开页并检查每个响应的进展，不借用内部时间轴或字段。</summary>
    internal static async Task<UaDataValue[]> ReadAll(IUaHistoryReader reader)
    {
        var values = new List<UaDataValue>();
        for (var index = 0; index < 100; index++)
        {
            var page = await reader.ReadAsync(2);
            values.AddRange(page.DataValues);
            if (!page.HasMore) return values.ToArray();
            Assert.That(page.DataValues, Is.Not.Empty);
        }
        throw new InvalidOperationException("The test reader did not terminate.");
    }
    /// <summary>逐值比较数据、时标和品质，不只比较计数或数值摘要。</summary>
    private static void AssertValues(UaDataValue[] actual, UaDataValue[] expected)
    {
        Assert.That(actual, Has.Length.EqualTo(expected.Length));
        for (var index = 0; index < actual.Length; index++)
            Assert.That(UaValueOperations.ContentEquals(actual[index], expected[index]), Is.True, "Value index " + index);
    }
}
