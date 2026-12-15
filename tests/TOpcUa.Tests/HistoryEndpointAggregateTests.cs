using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>首末聚合只交付选中的原始记录，保留区间方向、独占正文和游标快照。</summary>
public sealed class HistoryEndpointAggregateTests
{
    /// <summary>两个方向按时间先后选首末记录，不把请求方向误当作值排序方向。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task EndpointsKeepOriginalBytesStatusAndTimestamps(bool last, bool reverse)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            new[] { 0, 1, 4, 5, 6, 9, 10 }.Select(Value).ToArray());
        var details = Details(last, reverse);
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var expected = reverse ? last ? new[] { 10, 5 } : new[] { 6, 1 } : last ? new[] { 4, 9 } : new[] { 0, 5 };
        for (var index = 0; index < expected.Length; index++)
        {
            var page = await reader.ReadAsync(1);
            Assert.That(page.HasMore, Is.EqualTo(index == 0));
            Assert.That(page.DataValues, Has.Length.EqualTo(1));
            var actual = page.DataValues[0];
            var original = Value(expected[index]);
            Assert.That(actual.StatusCode, Is.EqualTo(original.StatusCode));
            Assert.That(actual.SourceTimestamp, Is.EqualTo(original.SourceTimestamp));
            Assert.That(actual.ServerTimestamp, Is.EqualTo(original.ServerTimestamp));
            Assert.That(actual.Value!.Value.Value, Is.EqualTo(original.Value!.Value.Value));
        }
        Assert.That((await reader.ReadAsync(1)).DataValues, Is.Empty);
    }

    /// <summary>空窗仍返回带请求时刻的无数据，区间端点之外的记录不参与选择。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task EmptyIntervalKeepsNoDataAndRequestedTimestamp(bool last, bool reverse)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, Value(0), Value(20));
        var details = Details(last, reverse);
        details.StartTime = HistoryStoreTests.Origin.AddSeconds(reverse ? 15 : 5);
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(reverse ? 5 : 15);
        details.ProcessingInterval = 0;
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var page = await reader.ReadAsync(1);
        Assert.That(page.HasMore, Is.False);
        Assert.That(page.DataValues, Has.Length.EqualTo(1));
        Assert.That(page.DataValues[0].Value, Is.Null);
        Assert.That(page.DataValues[0].StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
        Assert.That(page.DataValues[0].SourceTimestamp, Is.EqualTo(details.StartTime));
        Assert.That(page.DataValues[0].ServerTimestamp, Is.EqualTo(details.StartTime));
    }

    /// <summary>取消不推进下一页，存储替换与调用方改写结果都不能改变已打开的旧快照。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task SnapshotSurvivesReplacementCancellationAndResultMutation(bool last, bool reverse)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            new[] { 0, 1, 4, 5, 6, 9, 10 }.Select(Value).ToArray());
        var details = Details(last, reverse);
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var first = await reader.ReadAsync(1);
        Array.Fill((byte[])first.DataValues[0].Value!.Value.Value!, byte.MaxValue);
        var target = reverse ? last ? 5 : 1 : last ? 9 : 5;
        var replacement = Value(target) with { Value = new UaVariant(UaBuiltInType.ByteString, new byte[] { 77 }) };
        await HistoryStoreTests.Update(store, PerformUpdateType.Replace, replacement);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await reader.ReadAsync(1, canceled.Token));
        var second = await reader.ReadAsync(1);
        Assert.That(second.HasMore, Is.False);
        Assert.That(second.DataValues[0].Value!.Value.Value, Is.EqualTo(Value(target).Value!.Value.Value));
        using var fresh = await store.OpenReaderAsync(HistoryStoreTests.NodeId, Details(last, reverse));
        var current = await fresh.ReadAsync(2);
        Assert.That(current.DataValues[1].Value!.Value.Value, Is.EqualTo(new byte[] { 77 }));
        Assert.That(current.DataValues[0].Value!.Value.Value, Is.Not.EqualTo(new byte[] { 255, 255 }));
        store.Dispose();
        Assert.That(second.DataValues[0].Value!.Value.Value, Is.EqualTo(Value(target).Value!.Value.Value));
    }

    /// <summary>缺失值、显式空值、矩阵和扩展正文直接保留原始数据形态，不转成数值摘要。</summary>
    [TestCase(false, "Absent")]
    [TestCase(true, "Absent")]
    [TestCase(false, "Null")]
    [TestCase(true, "Null")]
    [TestCase(false, "Matrix")]
    [TestCase(true, "Matrix")]
    [TestCase(false, "Extension")]
    [TestCase(true, "Extension")]
    public async Task SelectedRecordRetainsItsValueShape(bool last, string shape)
    {
        using var store = new UaMemoryHistoryStore();
        UaVariant? value = shape switch
        {
            "Absent" => null,
            "Null" => new UaVariant(UaBuiltInType.Null, null),
            "Matrix" => new UaVariant(UaBuiltInType.Int32, new[] { 1, 2, 3, 4 }, true, new[] { 2, 2 }),
            _ => new UaVariant(UaBuiltInType.ExtensionObject, new UaExtensionObject(new UaNodeId(5001, 1), 1, new byte[] { 1, 8, 3 }))
        };
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            Value(0) with { Value = value }, Value(5) with { Value = value }, Value(10));
        var details = Details(last, false);
        details.ProcessingInterval = 0;
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var actual = (await reader.ReadAsync(1)).DataValues.Single();
        Assert.That(actual.Value.HasValue, Is.EqualTo(value.HasValue));
        Assert.That(actual.SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin.AddSeconds(last ? 5 : 0)));
        if (value is not { } expected) return;
        Assert.That(actual.Value!.Value.Type, Is.EqualTo(expected.Type));
        Assert.That(actual.Value.Value.IsArray, Is.EqualTo(expected.IsArray));
        Assert.That(actual.Value.Value.Dimensions, Is.EqualTo(expected.Dimensions));
        if (shape == "Extension")
        {
            var extension = (UaExtensionObject)actual.Value.Value.Value!;
            Assert.That(extension.EncodingId, Is.EqualTo(new UaNodeId(5001, 1)));
            Assert.That(extension.Encoding, Is.EqualTo(1));
            Assert.That(extension.Body, Is.EqualTo(new byte[] { 1, 8, 3 }));
        }
        else Assert.That(actual.Value.Value.Value, Is.EqualTo(expected.Value));
    }

    /// <summary>公开查询保留快照与一个端点正文，禁止重新物化整个窗口的字节数组。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task LargeWindowsDoNotDecodeEveryPayload(bool last)
    {
        using var store = new UaMemoryHistoryStore();
        var values = Enumerable.Range(0, 1024).Select(static index => HistoryStoreTests.Value(index, 0)
            with
        { Value = new UaVariant(UaBuiltInType.ByteString, new byte[256]) }).ToArray();
        var inserted = await HistoryStoreTests.Update(store, PerformUpdateType.Insert, values);
        Assert.That(inserted.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        var details = Details(last, false);
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(1023);
        details.ProcessingInterval = 0;
        await ReadRepeatedAsync(store, details, 12);
        var measurementThread = Environment.CurrentManagedThreadId;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var length = await ReadRepeatedAsync(store, details, 16);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(measurementThread));
        Assert.That(length, Is.EqualTo(16 * 256));
        Assert.That(allocated, Is.LessThan(16 * 24_576), "Only the snapshot, endpoint payload, and result page should be allocated.");
    }

    /// <summary>固定字节正文与不同品质，暴露不当数值过滤或重新标记时间戳。</summary>
    private static UaDataValue Value(int second) => HistoryStoreTests.Value(second, 0) with
    {
        Value = new UaVariant(UaBuiltInType.ByteString, new byte[] { (byte)second, (byte)(second + 1) }),
        StatusCode = second == 0 ? UaStatusCodes.BadNoData : second == 5 ? UaStatusCodes.Uncertain : UaStatusCodes.Good
    };

    /// <summary>每页跨过五秒的半开区间，方向只交换请求边界。</summary>
    private static ReadProcessedDetails Details(bool last, bool reverse) => new()
    {
        StartTime = HistoryStoreTests.Origin.AddSeconds(reverse ? 10 : 0),
        EndTime = HistoryStoreTests.Origin.AddSeconds(reverse ? 0 : 10),
        ProcessingInterval = 5000,
        AggregateType = new[] { last ? UaNodeIds.AggregateFunctionEnd : UaNodeIds.AggregateFunctionStart },
        AggregateConfiguration = new AggregateConfiguration()
    };

    /// <summary>直接累计公开读取得到的正文长度，计量区间不执行断言及结果物化。</summary>
    private static async ValueTask<int> ReadRepeatedAsync(UaMemoryHistoryStore store, ReadProcessedDetails details, int count)
    {
        var length = 0;
        for (var index = 0; index < count; index++)
        {
            using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
            var page = await reader.ReadAsync(1);
            length += ((byte[])page.DataValues[0].Value!.Value.Value!).Length;
        }
        return length;
    }
}
