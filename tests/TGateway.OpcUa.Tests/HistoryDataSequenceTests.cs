using System;
using System.Buffers;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 内建历史的同步编码与公开独占页必须具有相同线格式，失败和取消不能提交半页位置。
/// </summary>
public sealed class HistoryDataSequenceTests
{
    /// <summary>空页也必须保留正确正文，但稳定读取不为逐项回调重复创建闭包和委托。</summary>
    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public void EncodedPageCallbacksHaveNoPerReadAllocation(bool modified)
    {
        const int iterations = 128;
        const int warmupIterations = 64;
        const int rawPageBudget = 64;
        const int modifiedPageBudget = 112;
        using var source = new UaMemoryHistoryReader(Array.Empty<UaHistoryRecord>(), modified);
        for (var index = 0; index < warmupIterations; index++) source.ReadEncoded(1, static value => value);
        var bytes = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++)
        {
            var page = source.ReadEncoded(1, static value => value);
            bytes += page.Body.Body!.Length;
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(bytes, Is.EqualTo(iterations * (modified ? sizeof(int) * 2 : sizeof(int))));
        Assert.That(allocated, Is.LessThanOrEqualTo(iterations * (modified ? modifiedPageBudget : rawPageBudget)));
    }

    /// <summary>
    /// 继承字段保持标准数组顺序，缺失、空数组及不同长度由生成编码器原样表示。
    /// </summary>
    [TestCase(-1, -1)]
    [TestCase(0, 0)]
    [TestCase(2, 2)]
    [TestCase(2, 0)]
    public void GeneratedDataSequencePreservesWireFormat(int valueCount, int changeCount)
    {
        var values = valueCount < 0 ? null : Enumerable.Range(0, valueCount)
            .Select(static index => HistoryStoreTests.Value(index + 1, index * 10)).ToArray();
        var changes = changeCount < 0 ? null : Enumerable.Range(0, changeCount).Select(static index => new ModificationInfo
        {
            ModificationTime = HistoryStoreTests.Origin.AddDays(index + 1), UserName = "author " + index,
            UpdateType = index % 2 == 0 ? HistoryUpdateType.Replace : HistoryUpdateType.Delete
        }).ToArray();
        var expected = UaMessageEncoding.EncodeExtension(new HistoryModifiedData { DataValues = values, ModificationInfos = changes });
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        var change = new ModificationInfo();
        UaProtocolCodec.WriteHistoryModifiedDataSequence(ref writer, valueCount, index => values![index], changeCount, index =>
        {
            change.ModificationTime = changes![index].ModificationTime;
            change.UserName = changes[index].UserName;
            change.UpdateType = changes[index].UpdateType;
            return change;
        });
        Assert.That(output.WrittenSpan.ToArray(), Is.EqualTo(expected.Body));
    }

    /// <summary>
    /// 原始和修改历史在空页、分页及重复读取后保持字节、修改顺序和独立正文一致。
    /// </summary>
    [TestCase(false, 0)]
    [TestCase(false, 4)]
    [TestCase(true, 0)]
    [TestCase(true, 4)]
    public async Task EncodedPagesMatchOwnedPages(bool modified, int count)
    {
        var records = Records(count, modified);
        using var source = new UaMemoryHistoryReader(records, modified);
        using var reference = new UaMemoryHistoryReader(records.AsSpan().ToArray(), modified);
        byte[]? first = null;
        byte[]? saved = null;
        var consumed = 0;
        do
        {
            var page = await reference.ReadAsync(3);
            IUaEncodable model = modified
                ? new HistoryModifiedData { DataValues = page.DataValues, ModificationInfos = page.ModificationInfos }
                : new HistoryData { DataValues = page.DataValues };
            var expected = UaMessageEncoding.EncodeExtension(model);
            var actual = source.ReadEncoded(3, static value => value);
            Assert.That(actual.Count, Is.EqualTo(page.DataValues.Length));
            Assert.That(actual.HasMore, Is.EqualTo(page.HasMore));
            Assert.That(actual.Body.EncodingId, Is.EqualTo(expected.EncodingId));
            Assert.That(actual.Body.Encoding, Is.EqualTo(UaExtensionObjectEncodings.Binary));
            Assert.That(actual.Body.Body, Is.EqualTo(expected.Body));
            if (first == null)
            {
                first = actual.Body.Body!;
                saved = first.ToArray();
            }
            consumed += actual.Count;
            if (!actual.HasMore) break;
        } while (true);
        source.Dispose();
        Assert.That(consumed, Is.EqualTo(count));
        Assert.That(first, Is.EqualTo(saved));
    }

    /// <summary>
    /// 行转换异常、非法编码和中途取消均保留首行位置，后继成功页仍读取完整原始顺序。
    /// </summary>
    [TestCase(false, "Callback")]
    [TestCase(true, "Callback")]
    [TestCase(false, "Encoding")]
    [TestCase(true, "Encoding")]
    [TestCase(false, "Cancellation")]
    [TestCase(true, "Cancellation")]
    public async Task FailedEncodingDoesNotAdvanceCursor(bool modified, string failure)
    {
        var records = Records(3, modified);
        using var source = new UaMemoryHistoryReader(records, modified);
        using var reference = new UaMemoryHistoryReader(records.AsSpan().ToArray(), modified);
        using var cancellation = new CancellationTokenSource();
        var visited = 0;
        Exception? rejected = null;
        try
        {
            source.ReadEncoded(3, value =>
            {
                if (++visited != 2) return value;
                if (failure == "Callback") throw new InvalidOperationException("The value conversion failed.");
                if (failure == "Encoding") return value with { SourcePicoseconds = ushort.MaxValue };
                cancellation.Cancel();
                return value;
            }, cancellation.Token);
        }
        catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException or UaException)
        {
            rejected = exception;
        }
        Assert.That(visited, Is.EqualTo(2));
        if (failure == "Cancellation") Assert.That(rejected, Is.TypeOf<OperationCanceledException>());
        else if (failure == "Callback") Assert.That(rejected, Is.TypeOf<InvalidOperationException>());
        else
        {
            Assert.That(rejected, Is.TypeOf<UaException>());
            Assert.That(((UaException)rejected!).StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingError));
        }
        var expected = await reference.ReadAsync(3);
        var recovered = source.ReadEncoded(3, static value => value);
        var decoded = (HistoryData)UaMessageEncoding.DecodeExtension(recovered.Body)!;
        Assert.That(decoded.DataValues, Is.EqualTo(expected.DataValues));
        Assert.That(recovered.Count, Is.EqualTo(3));
        Assert.That(recovered.HasMore, Is.False);
        if (modified)
            Assert.That(((HistoryModifiedData)decoded).ModificationInfos!.Select(static value => value.UserName),
                Is.EqualTo(expected.ModificationInfos!.Select(static value => value.UserName)));
    }

    /// <summary>
    /// 大页保持独占分段正文；直接转发和解码均不合并，公开数组只物化一次且后续编码观察其修改。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void LargePageKeepsSegmentsUntilPublicArrayIsRequested(bool modified)
    {
        const int count = 4096;
        using var source = new UaMemoryHistoryReader(Records(count, modified), modified);
        var encoded = source.ReadEncoded(count, static value => value).Body;
        var deferred = encoded.DeferredBody!;
        Assert.That(deferred, Is.Not.Null);
        Assert.That(deferred.TryGetSequence(out var sequence), Is.True);
        Assert.That(sequence.IsSingleSegment, Is.False);
        foreach (var memory in sequence) Assert.That(memory.Length, Is.LessThanOrEqualTo(64 * 1024));
        var decoded = (HistoryData)UaMessageEncoding.DecodeExtension(encoded)!;
        Assert.That(decoded.DataValues, Has.Length.EqualTo(count));
        Assert.That(decoded.DataValues![0].Value!.Value.GetInt32(), Is.Zero);
        Assert.That(decoded.DataValues[^1].Value!.Value.GetInt32(), Is.EqualTo((count - 1) * 10));
        Assert.That(deferred.TryGetSequence(out _), Is.True);
        var output = new ArrayBufferWriter<byte>((int)sequence.Length + 16);
        var writer = new UaBinaryWriter(output);
        writer.WriteExtensionObject(encoded);
        Assert.That(deferred.TryGetSequence(out _), Is.True);
        var reader = new UaBinaryReader(output.WrittenSpan);
        var forwarded = reader.ReadExtensionObject();
        reader.EnsureEnd();
        var copy = encoded;
        var body = encoded.Body!;
        Assert.That(body, Is.EqualTo(forwarded.Body));
        Assert.That(copy.Body, Is.SameAs(body));
        Assert.That(deferred.TryGetSequence(out _), Is.False);
        source.Dispose();
        body[^1] ^= 1;
        var changed = new ArrayBufferWriter<byte>(output.WrittenCount);
        var changedWriter = new UaBinaryWriter(changed);
        changedWriter.WriteExtensionObject(encoded);
        Assert.That(changed.WrittenSpan[^1], Is.EqualTo(body[^1]));
    }

    /// <summary>
    /// 分段正文转发继续校验整个字节串和包含头部的消息总量，拒绝时不会物化公开数组。
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void SegmentedEncodingPreservesWholeBodyQuotas(bool byteStringLimit)
    {
        using var source = new UaMemoryHistoryReader(Records(4096, false), false);
        var value = source.ReadEncoded(4096, static item => item).Body;
        Assert.That(value.DeferredBody!.TryGetSequence(out var sequence), Is.True);
        var length = (int)sequence.Length;
        var limits = byteStringLimit ? new UaEncodingLimits(length + 16, length - 1) : new UaEncodingLimits(length, length);
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output, limits);
        UaException? rejected = null;
        try
        {
            writer.WriteExtensionObject(value);
        }
        catch (UaException exception)
        {
            rejected = exception;
        }
        Assert.That(rejected, Is.Not.Null);
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(value.DeferredBody.TryGetSequence(out _), Is.True);
    }

    /// <summary>
    /// 值与修改信息包含独立变化的数值、时标和作者，防止共享行对象将全页覆盖成最后一项。
    /// </summary>
    private static UaHistoryRecord[] Records(int count, bool modified)
    {
        var records = new UaHistoryRecord[count];
        for (var index = 0; index < count; index++)
        {
            var value = new UaHistoryRecord(HistoryStoreTests.Value(index + 1, index * 10) with
                { SourcePicoseconds = (ushort)(index + 1), ServerPicoseconds = (ushort)(index + 2) });
            records[index] = modified ? new UaHistoryRecord(value, new UaHistoryModification(
                new UaHistoryUpdateContext("author " + index, HistoryStoreTests.Origin.AddDays(index + 1)),
                index % 2 == 0 ? HistoryUpdateType.Replace : HistoryUpdateType.Delete)) : value;
        }
        return records;
    }
}
