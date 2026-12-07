using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>逐行读取保留事件字段、空值、配额与取消语义，物化接口仍返回独立可变模型。</summary>
[NonParallelizable]
public sealed class HistorySequenceDecodingTests
{
    /// <summary>行长不同且夹有空引用与空数组时，回调只看到当前有效字段及原始空值标记。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void SequenceMatchesMaterializedFields(bool segmented)
    {
        var input = new HistoryEvent
        {
            Events = new[]
            {
                new HistoryEventFieldList { EventFields = new[] { UaVariant.FromInt32(7), UaVariant.FromDateTime(DateTime.UnixEpoch),
                    new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("报警", "zh-CN")) } },
                new HistoryEventFieldList { EventFields = null },
                new HistoryEventFieldList { EventFields = Array.Empty<UaVariant>() },
                new HistoryEventFieldList { EventFields = new[] { UaVariant.FromUInt64(ulong.MaxValue) } }
            }
        };
        var encoded = UaMessageEncoding.EncodeExtension(input);
        if (segmented) encoded = Segmented(encoded);
        var rows = new List<UaVariant[]?>();
        var count = UaProtocolCodec.ReadHistoryEventSequence(encoded, (index, isNull, fields) =>
        {
            Assert.That(index, Is.EqualTo(rows.Count));
            rows.Add(isNull ? null : fields.ToArray());
        });
        Assert.That(count, Is.EqualTo(input.Events.Length));
        Assert.That(rows, Has.Count.EqualTo(count));
        for (var index = 0; index < rows.Count; index++)
            Assert.That(rows[index], Is.EqualTo(input.Events[index].EventFields));
        var first = (HistoryEvent)UaMessageEncoding.DecodeExtension(encoded)!;
        var second = (HistoryEvent)UaMessageEncoding.DecodeExtension(encoded)!;
        first.Events![0].EventFields![0] = UaVariant.FromInt32(-1);
        Assert.That(second.Events![0].EventFields![0].GetInt32(), Is.EqualTo(7));
    }

    /// <summary>外层缺失与空集合均不触发回调，返回数量仍区分两种线格式。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void EmptySequencePreservesOuterNull(bool missing)
    {
        var value = UaMessageEncoding.EncodeExtension(new HistoryEvent
            { Events = missing ? null : Array.Empty<HistoryEventFieldList>() });
        var count = UaProtocolCodec.ReadHistoryEventSequence(value,
            static (_, _, _) => Assert.Fail("An empty sequence must not deliver a row."));
        Assert.That(count, Is.EqualTo(missing ? -1 : 0));
    }

    /// <summary>Binary身份、截断和尾随字节都必须拒绝，逐行交付不能变成宽松解码。</summary>
    [TestCase("Identity")]
    [TestCase("Encoding")]
    [TestCase("Missing")]
    [TestCase("Truncated")]
    [TestCase("Trailing")]
    [TestCase("NegativeLength")]
    public void InvalidBodyIsRejected(string failure)
    {
        var value = UaMessageEncoding.EncodeExtension(new HistoryEvent { Events = new[]
            { new HistoryEventFieldList { EventFields = new[] { UaVariant.FromInt32(7) } } } });
        value = failure switch
        {
            "Identity" => value with { EncodingId = new UaNodeId(UaBinaryEncodingIds.HistoryData) },
            "Encoding" => value with { Encoding = (byte)UaExtensionObjectEncodings.Xml },
            "Missing" => value with { Body = null },
            "Truncated" => value with { Body = value.Body![..^1] },
            "Trailing" => value with { Body = value.Body!.Concat(new byte[] { 0 }).ToArray() },
            "NegativeLength" => value with { Body = new byte[] { 254, 255, 255, 255 } },
            _ => throw new InvalidOperationException("Unknown rejection case.")
        };
        var exception = Assert.Throws<UaException>(() => UaProtocolCodec.ReadHistoryEventSequence(value, static (_, _, _) => { }));
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>嵌套行与整个逻辑数组继续扣除原配额，缓冲复用不能放宽恶意输入的准入。</summary>
    [TestCase("Count")]
    [TestCase("Depth")]
    [TestCase("Allocation")]
    public void SequenceKeepsLogicalQuotas(string quota)
    {
        var fields = new[] { UaVariant.FromInt32(7), UaVariant.FromInt32(9) };
        var value = UaMessageEncoding.EncodeExtension(new HistoryEvent { Events = Enumerable.Range(0, 16)
            .Select(_ => new HistoryEventFieldList { EventFields = fields }).ToArray() });
        var limits = quota switch
        {
            "Count" => new UaEncodingLimits(maxArrayLength: 1),
            "Depth" => new UaEncodingLimits(maxDepth: 1),
            "Allocation" => new UaEncodingLimits(maxMessageLength: value.Body!.Length, maxByteStringLength: value.Body.Length),
            _ => throw new InvalidOperationException("Unknown quota case.")
        };
        var exception = Assert.Throws<UaException>(() => UaProtocolCodec.ReadHistoryEventSequence(value, static (_, _, _) => { }, limits));
        Assert.That(exception!.StatusCode, Is.EqualTo(quota == "Count" ? UaStatusCodes.BadDecodingError : UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>回调取消或异常后退出全部结构层级，不再交付后续行，同一reader的剩余字节可按原边界消费。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void CallbackExitRestoresReaderDepth(bool cancel)
    {
        var value = UaMessageEncoding.EncodeExtension(new HistoryEvent { Events = new[]
            { new HistoryEventFieldList { EventFields = Array.Empty<UaVariant>() },
                new HistoryEventFieldList { EventFields = Array.Empty<UaVariant>() } } });
        var reader = new UaBinaryReader(value.Body, new UaEncodingLimits(maxDepth: 2));
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        try
        {
            UaProtocolCodec.ReadHistoryEventSequence(ref reader, (_, _, _) =>
            {
                calls++;
                if (cancel) cancellation.Cancel();
                else throw new InvalidOperationException("Consumer failed.");
            }, cancellation.Token);
            Assert.Fail("The sequence must propagate the consumer exit.");
        }
        catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException)
        {
            Assert.That(exception.GetType(), Is.EqualTo(cancel ? typeof(OperationCanceledException) : typeof(InvalidOperationException)));
        }
        Assert.That(calls, Is.EqualTo(1));
        reader.EnterStructure();
        reader.EnterStructure();
        reader.ExitStructure();
        reader.ExitStructure();
        Assert.That(reader.ReadInt32(), Is.Zero);
        reader.EnsureEnd();
    }

    /// <summary>已经取消的操作不消费任何字段，也不调用消费者。</summary>
    [Test]
    public void CancellationBeforeReadDoesNotConsumeInput()
    {
        var value = UaMessageEncoding.EncodeExtension(new HistoryEvent());
        var reader = new UaBinaryReader(value.Body);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            UaProtocolCodec.ReadHistoryEventSequence(ref reader, static (_, _, _) => Assert.Fail("Unexpected row."), cancellation.Token);
            Assert.Fail("The cancellation must be observed.");
        }
        catch (OperationCanceledException)
        {
        }
        Assert.That(reader.Position, Is.Zero);
    }

    /// <summary>固定数值行只需一份字段缓冲，分配预算防止重新引入整页行数组和逐行模型。</summary>
    [Test]
    public void NumericSequenceDoesNotAllocatePerRowContainers()
    {
        var value = UaMessageEncoding.EncodeExtension(new HistoryEvent { Events = Enumerable.Range(0, 512)
            .Select(static index => new HistoryEventFieldList { EventFields = new[] { UaVariant.FromInt32(index) } }).ToArray() });
        long sum = 0;
        UaSequenceValueConsumer<UaVariant> consume = (_, _, fields) => sum += fields[0].GetInt32();
        for (var warmup = 0; warmup < 8; warmup++) UaProtocolCodec.ReadHistoryEventSequence(value, consume);
        sum = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var iteration = 0; iteration < 8; iteration++) UaProtocolCodec.ReadHistoryEventSequence(value, consume);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(sum, Is.EqualTo(8L * 511 * 512 / 2));
        Assert.That(allocated, Is.LessThan(4096));
    }

    /// <summary>递增行长按几何容量增长，避免每增加一个字段就重新分配并产生平方级分配总量。</summary>
    [Test]
    public void GrowingRowsUseAmortizedBufferCapacity()
    {
        var value = UaMessageEncoding.EncodeExtension(new HistoryEvent { Events = Enumerable.Range(1, 256)
            .Select(static count => new HistoryEventFieldList { EventFields = Enumerable.Repeat(UaVariant.FromInt32(count), count).ToArray() })
            .ToArray() });
        var rows = 0;
        UaSequenceValueConsumer<UaVariant> consume = (index, isNull, fields) =>
        {
            if (isNull || fields.Length != index + 1 || fields[0].GetInt32() != fields.Length
                || fields[^1].GetInt32() != fields.Length)
                throw new InvalidOperationException("The growing row fields are incorrect.");
            rows++;
        };
        UaProtocolCodec.ReadHistoryEventSequence(value, consume);
        rows = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        UaProtocolCodec.ReadHistoryEventSequence(value, consume);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(rows, Is.EqualTo(256));
        Assert.That(allocated, Is.LessThan(32768));
    }

    /// <summary>逐行读取的数组、矩阵、扩展和身份值保留完整类型与内容，后续行复用不污染已复制的字段。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ReferencedValuesRemainValidAfterNextRow(bool segmented)
    {
        var expected = new[]
        {
            new UaVariant(UaBuiltInType.ByteString, new byte[] { 1, 3, 5 }),
            new UaVariant(UaBuiltInType.UInt64, new[] { 0UL, ulong.MaxValue }, true),
            new UaVariant(UaBuiltInType.Double, new[] { double.NaN, double.NegativeInfinity, -0.0, 7.5 }, true, new[] { 2, 2 }),
            new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("报警😀", "zh-CN")),
            new UaVariant(UaBuiltInType.NodeId, new UaNodeId("reference-identity", 2)),
            new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(new Argument { Name = "payload" })),
            new UaVariant(UaBuiltInType.Variant, new[] { UaVariant.FromInt32(int.MinValue), UaVariant.FromBoolean(true) }, true)
        };
        var source = UaMessageEncoding.EncodeExtension(new HistoryEvent { Events = new[]
            { new HistoryEventFieldList { EventFields = expected },
                new HistoryEventFieldList { EventFields = Enumerable.Repeat(UaVariant.FromInt32(-1), expected.Length).ToArray() } } });
        var encodedBody = source.Body!;
        if (segmented) source = Segmented(source);
        UaVariant[]? retained = null;
        var count = UaProtocolCodec.ReadHistoryEventSequence(source, (index, _, fields) =>
        {
            if (index == 0) retained = fields.ToArray();
            else Assert.That(fields[0].GetInt32(), Is.EqualTo(-1));
        });
        Assert.That(count, Is.EqualTo(2));
        Assert.That(retained, Has.Length.EqualTo(expected.Length));
        for (var index = 0; index < expected.Length; index++)
            Assert.That(UaValueOperations.ContentEquals(retained![index], expected[index]), Is.True, "Field " + index);
        Array.Clear(encodedBody);
        for (var index = 0; index < expected.Length; index++)
            Assert.That(UaValueOperations.ContentEquals(retained![index], expected[index]), Is.True, "Owned field " + index);
    }

    /// <summary>真实历史响应跨TCP帧及分页后仍可逐行消费，连接释放不改变已交付正文和复制字段。</summary>
    [TestCase(1)]
    [TestCase(16)]
    public async Task TcpPagesRemainConsumableAfterConnectionCloses(int pageSize)
    {
        const int count = 5;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        var sourceId = new UaNodeId("SequenceHistory", 1);
        var origin = DateTime.UnixEpoch;
        var messages = Enumerable.Range(0, count).Select(static index => new string((char)('a' + index), 24000)).ToArray();
        var pages = new List<UaExtensionObject>();
        var rows = new List<UaVariant[]>();
        await using (var server = new UaServer { HistoryStore = store, HistoryOptions = new UaHistoryOptions { PageSize = pageSize } })
        {
            server.AddressSpace.AddNode(new UaNode(sourceId, NodeClass.Object, new UaQualifiedName(1, "SequenceHistory"),
                default, eventNotifier: EventNotifierType.HistoryRead | EventNotifierType.HistoryWrite));
            var filter = new EventFilter { SelectClauses = new[] { "EventId", "Time", "Severity", "Message", "SourceNode", "EventType" }
                .Select(static name => new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType,
                    AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, name) } }).ToArray() };
            var inserted = await store.UpdateEventsAsync(new UpdateEventDetails
            {
                NodeId = sourceId, Filter = filter, PerformInsertReplace = PerformUpdateType.Insert,
                EventData = Enumerable.Range(0, count).Select(index => new HistoryEventFieldList { EventFields = new[]
                {
                    new UaVariant(UaBuiltInType.ByteString, new[] { (byte)index }), UaVariant.FromDateTime(origin.AddSeconds(index)),
                    UaVariant.FromUInt16((ushort)(500 + index)),
                    new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText(messages[index])),
                    new UaVariant(UaBuiltInType.NodeId, sourceId), new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseEventType)
                } }).ToArray()
            }, new UaHistoryUpdateContext("sequence-reader", origin), server.AddressSpace, timeout.Token);
            Assert.That(inserted.OperationResults, Is.EqualTo(Enumerable.Repeat(UaStatusCodes.GoodEntryInserted, count)));
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var endpoint = $"opc.tcp://127.0.0.1:{port}/sequence-history";
            await server.StartAsync(endpoint, timeout.Token);
            await using var client = new UaClient();
            await client.ConnectAsync(endpoint, timeout.Token);
            await client.OpenSessionAsync(timeout.Token);
            var details = UaExtensionObject.FromModel(new ReadEventDetails { StartTime = origin, EndTime = origin.AddSeconds(count), Filter = filter });
            byte[]? point = null;
            do
            {
                var response = await client.HistoryReadAsync(new HistoryReadRequest
                {
                    HistoryReadDetails = details, TimestampsToReturn = TimestampsToReturn.Neither,
                    NodesToRead = new[] { new HistoryReadValueId { NodeId = sourceId, ContinuationPoint = point } }
                }, timeout.Token);
                Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
                Assert.That(response.Results, Has.Length.EqualTo(1));
                var result = response.Results![0];
                Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
                pages.Add(result.HistoryData);
                var delivered = UaProtocolCodec.ReadHistoryEventSequence(result.HistoryData, (index, isNull, fields) =>
                {
                    Assert.That(index, Is.InRange(0, pageSize - 1));
                    Assert.That(isNull, Is.False);
                    rows.Add(fields.ToArray());
                }, cancellationToken: timeout.Token);
                Assert.That(delivered, Is.EqualTo(Math.Min(pageSize, count - (pages.Count - 1) * pageSize)));
                point = result.ContinuationPoint;
                Assert.That(pages.Count, Is.LessThanOrEqualTo(count));
            } while (point is { Length: > 0 });
        }
        Assert.That(pages, Has.Count.EqualTo((count + pageSize - 1) / pageSize));
        Assert.That(rows, Has.Count.EqualTo(count));
        for (var index = 0; index < count; index++)
        {
            Assert.That(rows[index], Has.Length.EqualTo(6));
            Assert.That(rows[index][0].Type, Is.EqualTo(UaBuiltInType.ByteString));
            Assert.That(rows[index][0].Value, Is.EqualTo(new[] { (byte)index }));
            Assert.That(rows[index][1].GetDateTime(), Is.EqualTo(origin.AddSeconds(index)));
            Assert.That(rows[index][2].GetUInt16(), Is.EqualTo((ushort)(500 + index)));
            Assert.That(rows[index][3].GetLocalizedText().Text, Is.EqualTo(messages[index]));
            Assert.That(rows[index][4].Value, Is.EqualTo(sourceId));
            Assert.That(rows[index][5].Value, Is.EqualTo(UaNodeIds.BaseEventType));
        }
        var retainedCount = 0;
        foreach (var page in pages)
            UaProtocolCodec.ReadHistoryEventSequence(page, (_, isNull, fields) =>
            {
                Assert.That(isNull, Is.False);
                Assert.That(fields[3].GetLocalizedText().Text, Is.EqualTo(messages[retainedCount++]));
            });
        Assert.That(retainedCount, Is.EqualTo(count));
    }

    /// <summary>每字节独占分段可强制所有多字节字段跨界，分段正文与公开物化后读取保持相同内容。</summary>
    private static UaExtensionObject Segmented(UaExtensionObject value)
    {
        var body = value.Body!;
        var first = new UaMessageSegment(body.AsMemory(0, 1), 0);
        var last = first;
        for (var index = 1; index < body.Length; index++) last = last.Append(body.AsMemory(index, 1));
        return UaExtensionObject.FromOwnedBody(value.EncodingId, value.Encoding,
            new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length));
    }
}
