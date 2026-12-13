using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 独立注释流的组合身份、类型拒绝、分页所有权、聚合计数和实际文件恢复。
/// </summary>
public sealed class HistoryAnnotationTests
{
    /// <summary>
    /// 同源多个注释与跨源相同创建时间分别存在，替换和删除只改变准确组合键。
    /// </summary>
    [Test]
    public async Task CompositeIdentitySeparatesAnnotationsFromDataAndOtherSourceTimes()
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, Enumerable.Range(0, 11).Select(index => HistoryStoreTests.Value(index, index)).ToArray());
        var first = AnnotationValue(0, 100, "first");
        var result = await Update(store, PerformUpdateType.Insert, first, AnnotationValue(0, 200, "second"),
            HistoryStoreTests.Value(1, 999), AnnotationValue(5, 100, "other-source"));
        Assert.That(result.OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.BadTypeMismatch, UaStatusCodes.Good }));
        Assert.That((await Update(store, PerformUpdateType.Insert, first)).OperationResults![0], Is.EqualTo(UaStatusCodes.BadEntryExists));
        using var snapshot = await store.OpenAnnotationReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 10));
        Assert.That((await Update(store, PerformUpdateType.Replace, AnnotationValue(0, 100, "replaced"))).OperationResults![0], Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Update(store, PerformUpdateType.Replace, AnnotationValue(1, 100, "absent"))).OperationResults![0], Is.EqualTo(UaStatusCodes.BadNoEntryExists));
        Assert.That((await Update(store, PerformUpdateType.Remove, AnnotationValue(0, 200, "body-does-not-select"))).OperationResults![0], Is.EqualTo(UaStatusCodes.Good));
        var old = await snapshot.ReadAsync(10);
        Assert.That(old.DataValues.Select(value => Decode(value).Message), Is.EqualTo(new[] { "first", "second", "other-source" }));
        using var current = await store.OpenAnnotationReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 10));
        var page = await current.ReadAsync(10);
        Assert.That(page.DataValues.Select(value => Decode(value).Message), Is.EqualTo(new[] { "replaced", "other-source" }));
        Assert.That(page.DataValues.Select(value => value.SourceTimestamp), Is.EqualTo(new[] { HistoryStoreTests.Origin, HistoryStoreTests.Origin.AddSeconds(5) }));
        Assert.That(page.DataValues.Select(value => Decode(value).AnnotationTime), Is.EqualTo(Enumerable.Repeat(HistoryStoreTests.Origin.AddSeconds(100), 2)));
        var count = await HistoryAggregateTests.Read(store, UaNodeIdValues.AggregateFunctionAnnotationCount);
        Assert.That(count.Value!.Value.GetInt32(), Is.EqualTo(2));
        Assert.That((await HistoryAggregateTests.Read(store, UaNodeIdValues.AggregateFunctionCount)).Value!.Value.GetInt32(), Is.EqualTo(10));
    }

    /// <summary>
    /// 指定来源时刻保留请求顺序与重复值，同源全部注释分别交付，缺失时刻保留明确无数据品质。
    /// </summary>
    [Test]
    public async Task RequestedSourceTimesRetainMultipleAnnotationsAndExplicitMissingValues()
    {
        using var store = new UaMemoryHistoryStore();
        await Update(store, PerformUpdateType.Insert, AnnotationValue(0, 100, "a"), AnnotationValue(0, 200, "b"), AnnotationValue(5, 100, "c"));
        using var reader = await store.OpenAnnotationReaderAsync(HistoryStoreTests.NodeId, new ReadAnnotationDataDetails
        {
            ReqTimes = new[] { HistoryStoreTests.Origin.AddSeconds(5), HistoryStoreTests.Origin, HistoryStoreTests.Origin.AddSeconds(20), HistoryStoreTests.Origin.AddSeconds(5) }
        });
        var first = await reader.ReadAsync(2);
        Assert.That(first.HasMore, Is.True);
        Assert.That(first.DataValues.Select(value => Decode(value).Message), Is.EqualTo(new[] { "c", "a" }));
        var second = await reader.ReadAsync(3);
        Assert.That(second.HasMore, Is.False);
        Assert.That(Decode(second.DataValues[0]).Message, Is.EqualTo("b"));
        Assert.That(second.DataValues[1].StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
        Assert.That(second.DataValues[1].Value, Is.Null);
        Assert.That(second.DataValues[1].SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin.AddSeconds(20)));
        Assert.That(Decode(second.DataValues[2]).Message, Is.EqualTo("c"));
    }

    /// <summary>
    /// AnnotationCount仅计独立注释条目，重复来源时刻分别参与，半开晚端不混入当前区间。
    /// </summary>
    [Test]
    public async Task AnnotationCountHasItsOwnExactHalfOpenTimelineAndOutputContract()
    {
        using var store = new UaMemoryHistoryStore();
        await Update(store, PerformUpdateType.Insert, Enumerable.Range(0, 6).Select(index => AnnotationValue(index * 2, 100 + index, "entry")).ToArray());
        await Update(store, PerformUpdateType.Insert, AnnotationValue(2, 999, "same-source"));
        var result = await HistoryAggregateTests.Read(store, UaNodeIdValues.AggregateFunctionAnnotationCount);
        Assert.That(result.Value!.Value.Type, Is.EqualTo(UaBuiltInType.Int32));
        Assert.That(result.Value.Value.GetInt32(), Is.EqualTo(6));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated));
        Assert.That(result.SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin));
    }

    /// <summary>
    /// 同一端点的全部注释共同归属同一半开区间，反向不能只保留组合键中的第一条。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ReverseAnnotationCountsIncludeAllEntriesAtTheOwnedBoundary(bool reverse)
    {
        using var store = new UaMemoryHistoryStore();
        await Update(store, PerformUpdateType.Insert, AnnotationValue(0, 100, "a"), AnnotationValue(0, 200, "b"),
            AnnotationValue(5, 100, "c"), AnnotationValue(5, 200, "d"), AnnotationValue(5, 300, "e"),
            AnnotationValue(10, 100, "f"), AnnotationValue(10, 200, "g"));
        var details = HistoryAggregateTests.Details(UaNodeIdValues.AggregateFunctionAnnotationCount);
        details.ProcessingInterval = 5000;
        if (reverse) (details.StartTime, details.EndTime) = (details.EndTime, details.StartTime);
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var values = (await reader.ReadAsync(2)).DataValues;
        Assert.That(values.Select(value => value.Value!.Value.GetInt32()), Is.EqualTo(new[] { 2, 3 }));
        Assert.That(values.Select(value => value.SourceTimestamp), Is.EqualTo(new[] { details.StartTime, details.StartTime.AddSeconds(reverse ? -5 : 5) }));
    }

    /// <summary>
    /// 原始数据仍覆盖查询时，空注释区间必须为零；越过联合末端才进入Partial和BadNoData。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task AnnotationCountsUseCombinedDataCoverageAndExactDirectionalEdges(bool reverse)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 1), HistoryStoreTests.Value(20, 2));
        await Update(store, PerformUpdateType.Insert, AnnotationValue(5, 100, "a"), AnnotationValue(5, 200, "b"));
        var details = HistoryAggregateTests.Details(UaNodeIdValues.AggregateFunctionAnnotationCount);
        details.EndTime = HistoryStoreTests.Origin.AddSeconds(40);
        details.ProcessingInterval = 10000;
        if (reverse) (details.StartTime, details.EndTime) = (details.EndTime, details.StartTime);
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
        var page = await reader.ReadAsync(4);
        var calculated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated;
        Assert.That(page.HasMore, Is.False);
        Assert.That(page.DataValues.Select(value => value.Value?.Value), Is.EqualTo(reverse
            ? new object?[] { null, null, 0, 2 } : new object?[] { 2, 0, 0, null }));
        Assert.That(page.DataValues.Select(value => value.StatusCode), Is.EqualTo(reverse
            ? new[] { UaStatusCodes.BadNoData, UaStatusCodes.BadNoData, calculated, calculated }
            : new[] { calculated, calculated, calculated | UaStatusCodeMasks.HistorianPartial, UaStatusCodes.BadNoData }));
        Assert.That(page.DataValues.Select(value => value.SourceTimestamp), Is.EqualTo(Enumerable.Range(0, 4)
            .Select(index => details.StartTime.AddSeconds((reverse ? -10 : 10) * index))));
        Assert.That(page.DataValues.Select(value => value.ServerTimestamp), Is.EqualTo(page.DataValues.Select(value => value.SourceTimestamp)));
    }

    /// <summary>
    /// 完全没有历史返回无数据，只有原始历史而没有任何注释时仍交付确定的零计数。
    /// </summary>
    [Test]
    public async Task EmptyAnnotationsRemainDistinctFromAnEmptyHistoryCollection()
    {
        using var store = new UaMemoryHistoryStore();
        var empty = await HistoryAggregateTests.Read(store, UaNodeIdValues.AggregateFunctionAnnotationCount);
        Assert.That(empty.Value, Is.Null);
        Assert.That(empty.StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 1), HistoryStoreTests.Value(10, 2));
        var zero = await HistoryAggregateTests.Read(store, UaNodeIdValues.AggregateFunctionAnnotationCount);
        Assert.That(zero.Value!.Value.Type, Is.EqualTo(UaBuiltInType.Int32));
        Assert.That(zero.Value.Value.GetInt32(), Is.Zero);
        Assert.That(zero.StatusCode, Is.EqualTo(UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated));
        Assert.That(zero.SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin));
    }

    /// <summary>
    /// 数据与注释共用明确容量，注释删除只回收其正文，Replace在总条数满时仍可替换准确记录。
    /// </summary>
    [Test]
    public async Task AnnotationCapacityAndRemovalNeverEvictOtherHistory()
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions { MaximumValuesPerNode = 2 });
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 123));
        await Update(store, PerformUpdateType.Insert, AnnotationValue(0, 100, "a"));
        Assert.That((await Update(store, PerformUpdateType.Insert, AnnotationValue(0, 200, "b"))).OperationResults![0], Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That((await Update(store, PerformUpdateType.Replace, AnnotationValue(0, 100, "changed"))).OperationResults![0], Is.EqualTo(UaStatusCodes.Good));
        await Update(store, PerformUpdateType.Remove, AnnotationValue(0, 100, string.Empty));
        Assert.That((await Update(store, PerformUpdateType.Update, AnnotationValue(0, 200, "new"))).OperationResults![0], Is.EqualTo(UaStatusCodes.GoodEntryInserted));
        using var raw = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 10));
        Assert.That((await raw.ReadAsync(10)).DataValues.Single().Value!.Value.GetInt32(), Is.EqualTo(123));
    }

    /// <summary>
    /// 注释真实落盘后由全新实例回读，超出文件头namespace的写入失败且不改变日志或后继正常业务。
    /// </summary>
    [Test]
    public async Task JournalRestoresAnnotationIdentityAndRejectsUnboundNamespacesBeforeCommit()
    {
        var root = Path.GetDirectoryName(Environment.GetEnvironmentVariable("OPCUA_ARTIFACTS")
            ?? throw new InvalidOperationException("Run history tests with eng/run_dotnet.py."))!;
        var directory = Path.Combine(root, "annotation-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "history.bin");
        var namespaces = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:history" };
        try
        {
            using (var store = new UaFileHistoryStore(path, namespaces))
            {
                await Update(store, PerformUpdateType.Insert, AnnotationValue(0, 100, "a"), AnnotationValue(0, 200, "b"));
                await Update(store, PerformUpdateType.Replace, AnnotationValue(0, 100, "changed"));
                await Update(store, PerformUpdateType.Remove, AnnotationValue(0, 200, string.Empty));
                var length = new FileInfo(path).Length;
                var invalid = await store.UpdateAsync(new UpdateDataDetails
                {
                    NodeId = new UaNodeId("Outside", (ushort)namespaces.Length),
                    PerformInsertReplace = PerformUpdateType.Insert,
                    UpdateValues = new[] { HistoryStoreTests.Value(0, 999) }
                }, HistoryStoreTests.Context);
                Assert.That(invalid.OperationResults![0], Is.EqualTo(UaStatusCodes.BadNodeIdInvalid));
                Assert.That(new FileInfo(path).Length, Is.EqualTo(length));
                await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 123));
            }
            using var reopened = new UaFileHistoryStore(path, namespaces);
            using var reader = await reopened.OpenAnnotationReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 10));
            var value = (await reader.ReadAsync(10)).DataValues.Single();
            Assert.That(Decode(value).Message, Is.EqualTo("changed"));
            Assert.That(Decode(value).AnnotationTime, Is.EqualTo(HistoryStoreTests.Origin.AddSeconds(100)));
            Assert.That(value.SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin));
            using var raw = await reopened.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 10));
            Assert.That((await raw.ReadAsync(10)).DataValues.Single().Value!.Value.GetInt32(), Is.EqualTo(123));
        }
        finally { Directory.Delete(directory, true); }
    }

    /// <summary>
    /// 来源时间属于被注释数据，创建时间属于Annotation正文，两者故意使用不同时间轴。
    /// </summary>
    internal static UaDataValue AnnotationValue(int sourceSecond, int annotationSecond, string message) => new(
        new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(new Annotation
        {
            Message = message,
            UserName = "annotation-author",
            AnnotationTime = HistoryStoreTests.Origin.AddSeconds(annotationSecond)
        })), SourceTimestamp: HistoryStoreTests.Origin.AddSeconds(sourceSecond));

    /// <summary>
    /// 通过公开注释接口更新父变量归档，不复用数据更新入口或修改内存索引。
    /// </summary>
    internal static ValueTask<HistoryUpdateResult> Update(IUaAnnotationHistoryStore store, PerformUpdateType mode, params UaDataValue[] values)
        => store.UpdateAnnotationsAsync(new UpdateStructureDataDetails { NodeId = HistoryStoreTests.NodeId, PerformInsertReplace = mode, UpdateValues = values }, HistoryStoreTests.Context);

    /// <summary>
    /// 使用实际生成的ExtensionObject编解码读取Annotation字段。
    /// </summary>
    internal static Annotation Decode(UaDataValue value) => (Annotation)UaMessageEncoding.DecodeExtension((UaExtensionObject)value.Value!.Value.Value!)!;
}
