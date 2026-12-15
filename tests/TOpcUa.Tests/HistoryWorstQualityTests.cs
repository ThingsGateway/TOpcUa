using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>最坏品质聚合保留严重级别顺序、边界计算和取消快照，不解码无关正文。</summary>
public sealed class HistoryWorstQualityTests
{
    /// <summary>同严重级别返回先遇到的子码，多值标志按最坏级别样本数量计算。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task WorstSeverityKeepsFirstSubcodeAndMultipleFlag(bool second, bool reverse)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            Value(0, UaStatusCodes.Good), Value(1, UaStatusCodes.Uncertain),
            Value(3, UaStatusCodes.BadNoData | UaStatusCodeMasks.HistorianPartial),
            Value(5, UaStatusCodes.BadTypeMismatch), Value(7, UaStatusCodes.Uncertain), Value(10, UaStatusCodes.Good));
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, Details(second, reverse));
        var page = await reader.ReadAsync(1);
        Assert.That(page.HasMore, Is.False);
        Assert.That(page.DataValues, Has.Length.EqualTo(1));
        var result = page.DataValues[0];
        Assert.That(result.Value!.Value.GetStatusCode(), Is.EqualTo(UaStatusCodes.BadNoData));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated | UaStatusCodeMasks.HistorianMultipleValues));
        Assert.That(result.SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin.AddSeconds(reverse ? 10 : 0)));
        Assert.That(result.ServerTimestamp, Is.EqualTo(result.SourceTimestamp));
    }

    /// <summary>空窗第一版无数据，第二版仍消费实际简单边界的品质。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task EmptyIntervalPreservesVersionedBoundSemantics(bool second)
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions { Stepped = true });
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, Value(0, UaStatusCodes.Good), Value(10, UaStatusCodes.Good));
        var details = Details(second, false);
        details.StartTime = HistoryStoreTests.Origin.AddSeconds(2);
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(8);
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var result = (await reader.ReadAsync(1)).DataValues.Single();
        if (second)
        {
            Assert.That(result.Value!.Value.GetStatusCode(), Is.EqualTo(UaStatusCodes.Good));
            Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated));
        }
        else
        {
            Assert.That(result.Value, Is.Null);
            Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
        }
        Assert.That(result.SourceTimestamp, Is.EqualTo(details.StartTime));
    }

    /// <summary>第二版非步进字节串的早边界仍报告类型失败，不能以元数据捷径跳过边界合同。</summary>
    [Test]
    public async Task InterpolatedByteStringBoundStillFailsWithTypeMismatch()
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, Value(0, UaStatusCodes.Good),
            Value(5, UaStatusCodes.Good), Value(10, UaStatusCodes.Good));
        var details = Details(true, false);
        details.StartTime = HistoryStoreTests.Origin.AddSeconds(2);
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(8);
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var result = (await reader.ReadAsync(1)).DataValues.Single();
        Assert.That(result.Value, Is.Null);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
    }

    /// <summary>非空窗口已取消时先停止计算，不能让后续边界的类型错误覆盖取消异常。</summary>
    [Test]
    public void CancellationPrecedesInvalidBoundForNonemptyWindow()
    {
        var timeline = new UaAggregateTimeline(new[]
        {
            new UaHistoryRecord(Value(0, UaStatusCodes.Good)),
            new UaHistoryRecord(Value(5, UaStatusCodes.Good)),
            new UaHistoryRecord(Value(10, UaStatusCodes.Good))
        }, CancellationToken.None);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => UaAggregateCalculator.Compute(UaNodeIdValues.AggregateFunctionWorstQuality2,
            timeline, HistoryStoreTests.Origin.AddSeconds(2), HistoryStoreTests.Origin.AddSeconds(8),
            false, false, new UaAggregateOptions(), canceled.Token));
    }

    /// <summary>取消不推进页，后继存储替换不改变已经捕获的品质快照。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CancellationAndReplacementPreserveTheCurrentSnapshot(bool second)
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions { Stepped = true });
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, Value(0, UaStatusCodes.Good),
            Value(5, UaStatusCodes.BadNoData), Value(10, UaStatusCodes.Good));
        var details = Details(second, false);
        details.ProcessingInterval = 5000;
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var first = await reader.ReadAsync(1);
        Assert.That(first.DataValues[0].Value!.Value.GetStatusCode(), Is.EqualTo(UaStatusCodes.Good));
        await HistoryStoreTests.Update(store, PerformUpdateType.Replace, Value(5, UaStatusCodes.Good));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await reader.ReadAsync(1, canceled.Token));
        var final = await reader.ReadAsync(1);
        Assert.That(final.HasMore, Is.False);
        Assert.That(final.DataValues[0].Value!.Value.GetStatusCode(), Is.EqualTo(UaStatusCodes.BadNoData));
        using var fresh = await store.OpenReaderAsync(HistoryStoreTests.NodeId, Details(second, false));
        Assert.That((await fresh.ReadAsync(1)).DataValues[0].Value!.Value.GetStatusCode(), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>大正文品质查询的固定预算只允许引用快照和结果页，不能恢复逐值解码。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task QualityQueriesAvoidDecodingEveryByteString(bool second)
    {
        using var store = new UaMemoryHistoryStore();
        var values = Enumerable.Range(0, 1024).Select(static index => Value(index, UaStatusCodes.Good)).ToArray();
        var inserted = await HistoryStoreTests.Update(store, PerformUpdateType.Insert, values);
        Assert.That(inserted.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        var details = Details(second, false);
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(1023);
        await ReadRepeatedAsync(store, details, 12);
        var measurementThread = Environment.CurrentManagedThreadId;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var status = await ReadRepeatedAsync(store, details, 16);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(measurementThread));
        Assert.That(status, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(allocated, Is.LessThan(16 * 24_576), "Quality aggregation should allocate only snapshots and result pages.");
    }

    /// <summary>构造含较大正文的归档样本，状态码与内容独立。</summary>
    private static UaDataValue Value(int second, uint status) => HistoryStoreTests.Value(second, 0) with
    { Value = new UaVariant(UaBuiltInType.ByteString, new byte[256]), StatusCode = status };

    /// <summary>第一版与第二版使用同一个区间和品质配置，只改变标准函数身份。</summary>
    private static ReadProcessedDetails Details(bool second, bool reverse) => new()
    {
        StartTime = HistoryStoreTests.Origin.AddSeconds(reverse ? 10 : 0),
        EndTime = HistoryStoreTests.Origin.AddSeconds(reverse ? 0 : 10),
        AggregateType = new[] { second ? UaNodeIds.AggregateFunctionWorstQuality2 : UaNodeIds.AggregateFunctionWorstQuality },
        AggregateConfiguration = new AggregateConfiguration()
    };

    /// <summary>只累计结果状态，计量中不构造输入或断言对象。</summary>
    private static async ValueTask<uint> ReadRepeatedAsync(UaMemoryHistoryStore store, ReadProcessedDetails details, int count)
    {
        uint status = 0;
        for (var index = 0; index < count; index++)
        {
            using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
            status |= (await reader.ReadAsync(1)).DataValues[0].Value!.Value.GetStatusCode();
        }
        return status;
    }
}
