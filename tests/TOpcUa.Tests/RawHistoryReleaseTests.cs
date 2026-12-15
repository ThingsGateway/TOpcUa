using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>已提交历史页释放独占索引引用，失败页和其他游标的记录仍保持完整。</summary>
[NonParallelizable]
public sealed class RawHistoryReleaseTests
{
    /// <summary>生命周期断言采用固定UTC源时刻，不依赖机器当前时间。</summary>
    private static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>公共存储探针只处理本用例拥有的历史节点。</summary>
    private static readonly UaNodeId NodeId = new("raw-release", 1);

    /// <summary>页完成后已消费记录可回收，未读记录和固定准入预算继续由游标保有。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task SuccessfulPageReleasesOnlyConsumedRecords(bool modified, bool encoded)
    {
        var (reader, records, bodies) = CreateTrackedReader(modified);
        using (reader)
        {
            var retained = reader.RetainedBytes;
            Assert.That(await ConsumeAsync(reader, 2, encoded, modified), Is.EqualTo(1));
            Collect();
            Assert.That(records[0].IsAlive, Is.False);
            Assert.That(records[1].IsAlive, Is.False);
            Assert.That(bodies[0].IsAlive, Is.False);
            Assert.That(bodies[1].IsAlive, Is.False);
            Assert.That(records[2].IsAlive, Is.True);
            Assert.That(bodies[2].IsAlive, Is.True);
            Assert.That(reader.RetainedBytes, Is.EqualTo(retained));
            Assert.That(await ConsumeAsync(reader, 2, encoded, modified), Is.EqualTo(2));
            Collect();
            Assert.That(Array.TrueForAll(records, static reference => !reference.IsAlive), Is.True);
            Assert.That(Array.TrueForAll(bodies, static reference => !reference.IsAlive), Is.True);
            Assert.That(reader.RetainedBytes, Is.EqualTo(retained));
            var empty = await reader.ReadAsync(1);
            Assert.That(empty.DataValues, Is.Empty);
            Assert.That(empty.HasMore, Is.False);
            Assert.That(empty.ModificationInfos == null, Is.EqualTo(!modified));
            GC.KeepAlive(reader);
        }
    }

    /// <summary>两个查询各自拥有索引；一方完成不会清除另一方的旧快照或修改信息。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task IndependentCursorsRetainTheirOwnUnreadRecords(bool modified)
    {
        var (first, second, references) = CreatePairedReaders(modified);
        using (first)
        using (second)
        {
            Assert.That(await ConsumeAsync(first, 3, true, modified), Is.EqualTo(3));
            Collect();
            Assert.That(Array.TrueForAll(references, static reference => reference.IsAlive), Is.True);
            Assert.That(await ConsumeAsync(second, 1, false, modified), Is.Zero);
            Collect();
            Assert.That(references[0].IsAlive, Is.False);
            Assert.That(references[1].IsAlive, Is.True);
            Assert.That(await ConsumeAsync(second, 2, true, modified), Is.EqualTo(3));
            Collect();
            Assert.That(Array.TrueForAll(references, static reference => !reference.IsAlive), Is.True);
            GC.KeepAlive(first);
            GC.KeepAlive(second);
        }
    }

    /// <summary>值转换、编码或末次取消失败不提交部分页，后续普通读取仍返回整个剩余范围。</summary>
    [TestCase(false, "callback")]
    [TestCase(true, "callback")]
    [TestCase(false, "encoding")]
    [TestCase(true, "encoding")]
    [TestCase(false, "cancellation")]
    [TestCase(true, "cancellation")]
    public async Task FailedPageCanBeReadAgainAfterEarlierSuccess(bool modified, string failure)
    {
        var (reader, references, _) = CreateTrackedReader(modified);
        using (reader)
        using (var cancellation = new CancellationTokenSource())
        {
            Assert.That(await ConsumeAsync(reader, 1, false, modified), Is.Zero);
            var retained = reader.RetainedBytes;
            var visited = 0;
            Exception? rejected = null;
            try
            {
                reader.ReadEncoded(2, value =>
                {
                    if (++visited != 2) return value;
                    if (failure == "callback") throw new InvalidOperationException("History projection failed.");
                    if (failure == "encoding") return value with { SourcePicoseconds = ushort.MaxValue };
                    cancellation.Cancel();
                    return value;
                }, cancellation.Token);
            }
            catch (Exception exception) when (exception is InvalidOperationException or UaException or OperationCanceledException)
            {
                rejected = exception;
            }
            Assert.That(visited, Is.EqualTo(2));
            Assert.That(rejected, failure == "callback" ? Is.TypeOf<InvalidOperationException>()
                : failure == "encoding" ? Is.TypeOf<UaException>() : Is.TypeOf<OperationCanceledException>());
            Collect();
            Assert.That(references[1].IsAlive, Is.True);
            Assert.That(references[2].IsAlive, Is.True);
            Assert.That(reader.RetainedBytes, Is.EqualTo(retained));
            Assert.That(await ConsumeAsync(reader, 2, false, modified), Is.EqualTo(3));
            GC.KeepAlive(reader);
        }
    }

    /// <summary>第二遍修改信息编码失败时，第一遍已经完成的所有值仍属于同一未提交页。</summary>
    [Test]
    public async Task ModificationEncodingFailureRetainsTheWholePage()
    {
        var records = CreateRecords(true);
        records[1] = new UaHistoryRecord(records[1], new UaHistoryModification(
            new UaHistoryUpdateContext("\ud800", Origin.AddDays(1)), HistoryUpdateType.Replace));
        using var reader = new UaMemoryHistoryReader(records, true);
        var visited = 0;
        Assert.Throws<EncoderFallbackException>(() => reader.ReadEncoded(3, value => { visited++; return value; }));
        Assert.That(visited, Is.EqualTo(3));
        var page = await reader.ReadAsync(3);
        Assert.That(page.DataValues, Has.Length.EqualTo(3));
        Assert.That(page.DataValues[0].Value!.Value.GetInt32(), Is.Zero);
        Assert.That(page.DataValues[2].Value!.Value.GetInt32(), Is.EqualTo(2));
        Assert.That(page.ModificationInfos![1].UserName, Is.EqualTo("\ud800"));
        Assert.That(page.HasMore, Is.False);
    }

    /// <summary>公开页解码出错与预先取消均保留当前位置，不清除已解码但尚未交付的记录。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task OwnedPageFailureAndCancellationPreservePosition(bool modified)
    {
        var records = CreateRecords(modified);
        var damaged = records[1].Body;
        var original = damaged[0];
        using var reader = new UaMemoryHistoryReader(records, modified);
        damaged[0] = byte.MaxValue;
        await Assert.ThrowsAsync<UaException>(async () => await reader.ReadAsync(3));
        damaged[0] = original;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await reader.ReadAsync(3, cancellation.Token));
        Assert.That(await ConsumeAsync(reader, 3, false, modified), Is.EqualTo(3));
    }

    /// <summary>真实存储关闭后旧快照仍可读，进程总存活仅记录诊断，精确正文退场由独立弱引用用例核对。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task DisposedStoreAllowsConsumedLargeBodiesToBeCollected(bool modified, bool encoded)
    {
        const int count = 128;
        const int size = 64 * 1024;
        const int consumed = 96;
        using (var warmup = (await OpenClosedStoreAsync(8, size, modified)).Reader)
            await ConsumeLargeAsync(warmup, 8, encoded, modified, 0, size);
        var baseline = Collect();
        var (reader, store) = await OpenClosedStoreAsync(count, size, modified);
        using (reader)
        {
            var retained = reader.RetainedBytes;
            var opened = Collect();
            Assert.That(store.IsAlive, Is.False);
            await ConsumeLargeAsync(reader, consumed, encoded, modified, 0, size);
            var afterPages = Collect();
            TestContext.Out.WriteLine($"RawReleaseGc modified={modified}; encoded={encoded}; opened={opened}; afterPages={afterPages}; retained={retained}");
            Assert.That(reader.RetainedBytes, Is.EqualTo(retained));
            await ConsumeLargeAsync(reader, count - consumed, encoded, modified, consumed, size);
            var afterLast = Collect();
            TestContext.Out.WriteLine($"RawReleaseGc baseline={baseline}; afterLast={afterLast}");
            Assert.That(store.IsAlive, Is.False);
            GC.KeepAlive(reader);
        }
    }

    /// <summary>大正文按实际弱引用逐项确认回收，后台对象分配不能掩盖已读或未读记录的所有权。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task LargePagesReleaseExactlyConsumedBodies(bool modified, bool encoded)
    {
        const int count = 128, size = 64 * 1024, consumed = 96;
        var (reader, bodies) = CreateTrackedLargeReader(count, size, modified);
        using (reader)
        {
            await ConsumeLargeAsync(reader, consumed, encoded, modified, 0, size);
            Collect();
            for (var index = 0; index < count; index++)
                Assert.That(bodies[index].IsAlive, Is.EqualTo(index >= consumed), $"Body {index}");
            await ConsumeLargeAsync(reader, count - consumed, encoded, modified, consumed, size);
            Collect();
            Assert.That(Array.TrueForAll(bodies, static body => !body.IsAlive), Is.True);
            GC.KeepAlive(reader);
        }
    }

    /// <summary>只将记录交给真实分页器，测试侧仅保留大正文的弱引用。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (UaMemoryHistoryReader Reader, WeakReference[] Bodies) CreateTrackedLargeReader(int count, int size, bool modified)
    {
        var records = new UaHistoryRecord[count];
        var bodies = new WeakReference[count];
        var context = new UaHistoryUpdateContext("store-author", Origin.AddDays(1));
        for (var index = 0; index < count; index++)
        {
            var bytes = new byte[size];
            bytes.AsSpan().Fill((byte)index);
            var record = new UaHistoryRecord(new UaDataValue(new UaVariant(UaBuiltInType.ByteString, bytes),
                SourceTimestamp: Origin.AddTicks(index)));
            records[index] = modified ? new UaHistoryRecord(record, new UaHistoryModification(context, HistoryUpdateType.Delete)) : record;
            bodies[index] = new WeakReference(records[index].Body);
        }
        return (new UaMemoryHistoryReader(records, modified), bodies);
    }

    /// <summary>实际存储仍存活时继续保留归档正文，消费旧页只释放游标持有的索引引用。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ActiveStorePreservesDataAfterCursorConsumption(bool encoded)
    {
        using var store = new UaMemoryHistoryStore();
        await ArchiveAsync(store, 4, 32, false);
        using var first = await OpenAsync(store, 4, false);
        await ConsumeLargeAsync(first, 4, encoded, false, 0, 32);
        using var second = await OpenAsync(store, 4, false);
        await ConsumeLargeAsync(second, 4, !encoded, false, 0, 32);
    }

    /// <summary>让测试根只持有弱引用，以实际GC证明已消费对象的所有权终止。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (UaMemoryHistoryReader Reader, WeakReference[] Records, WeakReference[] Bodies) CreateTrackedReader(bool modified)
    {
        var records = CreateRecords(modified);
        var recordReferences = new WeakReference[records.Length];
        var bodyReferences = new WeakReference[records.Length];
        for (var index = 0; index < records.Length; index++)
        {
            recordReferences[index] = new WeakReference(records[index]);
            bodyReferences[index] = new WeakReference(records[index].Body);
        }
        return (new UaMemoryHistoryReader(records, modified), recordReferences, bodyReferences);
    }

    /// <summary>独立索引可共享不可变记录；两方都提交对应页后记录才可回收。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (UaMemoryHistoryReader First, UaMemoryHistoryReader Second, WeakReference[] Records) CreatePairedReaders(bool modified)
    {
        var records = CreateRecords(modified);
        var references = new WeakReference[records.Length];
        for (var index = 0; index < records.Length; index++) references[index] = new WeakReference(records[index]);
        return (new UaMemoryHistoryReader(records, modified),
            new UaMemoryHistoryReader(records.AsSpan().ToArray(), modified), references);
    }

    /// <summary>各行使用不同时间和修改作者，后续第二遍编码必须保持索引对应。</summary>
    private static UaHistoryRecord[] CreateRecords(bool modified)
    {
        var records = new UaHistoryRecord[3];
        for (var index = 0; index < records.Length; index++)
        {
            var record = new UaHistoryRecord(new UaDataValue(UaVariant.FromInt32(index),
                SourceTimestamp: Origin.AddSeconds(index)));
            records[index] = modified ? new UaHistoryRecord(record, new UaHistoryModification(
                new UaHistoryUpdateContext("author " + index, Origin.AddDays(index + 1)), HistoryUpdateType.Replace)) : record;
        }
        return records;
    }

    /// <summary>消费方法返回前释放页，只保留按内容计算的结果供调用方断言。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async ValueTask<long> ConsumeAsync(UaMemoryHistoryReader reader, int count, bool encoded, bool modified)
    {
        var page = await ReadAsync(reader, count, encoded);
        Assert.That(page.ModificationInfos == null, Is.EqualTo(!modified));
        long total = 0;
        for (var index = 0; index < page.DataValues.Length; index++)
        {
            var number = page.DataValues[index].Value!.Value.GetInt32();
            total += number;
            if (modified)
            {
                Assert.That(page.ModificationInfos![index].UserName, Is.EqualTo("author " + number));
                Assert.That(page.ModificationInfos[index].ModificationTime, Is.EqualTo(Origin.AddDays(number + 1)));
                Assert.That(page.ModificationInfos[index].UpdateType, Is.EqualTo(HistoryUpdateType.Replace));
            }
        }
        return total;
    }

    /// <summary>网络页经正式扩展对象解码，公开页直接使用正式读取结果。</summary>
    private static async ValueTask<UaHistoryPage> ReadAsync(UaMemoryHistoryReader reader, int count, bool encoded)
    {
        if (!encoded) return await reader.ReadAsync(count);
        var page = reader.ReadEncoded(count, static value => value);
        var body = (HistoryData)UaMessageEncoding.DecodeExtension(page.Body)!;
        return new UaHistoryPage(body.DataValues!.ToArray(), (body as HistoryModifiedData)?.ModificationInfos?.ToArray(), page.HasMore);
    }

    /// <summary>创建并释放真实公共store，返回的只有稳定游标及store弱引用。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async ValueTask<(UaMemoryHistoryReader Reader, WeakReference Store)> OpenClosedStoreAsync(int count, int size, bool modified)
    {
        using var store = new UaMemoryHistoryStore();
        await ArchiveAsync(store, count, size, modified);
        return (await OpenAsync(store, count, modified), new WeakReference(store));
    }

    /// <summary>通过公开修改入口归档大值，修改读采用实际删除生成的审计记录。</summary>
    private static async ValueTask ArchiveAsync(UaMemoryHistoryStore store, int count, int size, bool modified)
    {
        var values = new UaDataValue[count];
        for (var index = 0; index < count; index++)
        {
            var bytes = new byte[size];
            bytes.AsSpan().Fill((byte)index);
            values[index] = new UaDataValue(new UaVariant(UaBuiltInType.ByteString, bytes), SourceTimestamp: Origin.AddTicks(index));
        }
        var context = new UaHistoryUpdateContext("store-author", Origin.AddDays(1));
        var inserted = await store.UpdateAsync(new UpdateDataDetails
        {
            NodeId = NodeId,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = values
        }, context);
        Assert.That(inserted.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        if (modified)
        {
            var removed = await store.UpdateAsync(new DeleteRawModifiedDetails
            {
                NodeId = NodeId,
                StartTime = Origin,
                EndTime = Origin.AddTicks(count)
            }, context);
            Assert.That(removed.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        }
    }

    /// <summary>相同公开查询范围确保快照不依赖后续store状态。</summary>
    private static async ValueTask<UaMemoryHistoryReader> OpenAsync(UaMemoryHistoryStore store, int count, bool modified)
        => (UaMemoryHistoryReader)await store.OpenReaderAsync(NodeId, new ReadRawModifiedDetails
        {
            IsReadModified = modified,
            StartTime = Origin,
            EndTime = Origin.AddTicks(count)
        });

    /// <summary>大值页的头尾、来源时刻及修改信息全部核对，结果数组在返回前不再持有。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async ValueTask ConsumeLargeAsync(UaMemoryHistoryReader reader, int count, bool encoded, bool modified, int offset, int size)
    {
        const int maximumPageSize = 8;
        for (var consumed = 0; consumed < count;)
        {
            var page = await ReadAsync(reader, Math.Min(maximumPageSize, count - consumed), encoded);
            Assert.That(page.DataValues, Has.Length.EqualTo(Math.Min(maximumPageSize, count - consumed)));
            for (var index = 0; index < page.DataValues.Length; index++)
            {
                var value = page.DataValues[index];
                var body = (byte[])value.Value!.Value.Value!;
                Assert.That(body, Has.Length.EqualTo(size));
                Assert.That(body[0], Is.EqualTo((byte)(offset + consumed + index)));
                Assert.That(body[^1], Is.EqualTo((byte)(offset + consumed + index)));
                Assert.That(value.SourceTimestamp, Is.EqualTo(Origin.AddTicks(offset + consumed + index)));
                if (modified)
                {
                    Assert.That(page.ModificationInfos![index].UserName, Is.EqualTo("store-author"));
                    Assert.That(page.ModificationInfos[index].UpdateType, Is.EqualTo(HistoryUpdateType.Delete));
                }
            }
            ((byte[])page.DataValues[0].Value!.Value.Value!)[0] ^= byte.MaxValue;
            consumed += page.DataValues.Length;
        }
    }

    /// <summary>完全收集只用于生命周期回归断言，性能窗口采用自然GC另测。</summary>
    private static long Collect()
    {
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        return GC.GetTotalMemory(false);
    }
}
