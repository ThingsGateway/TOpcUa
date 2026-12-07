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

/// <summary>历史数据与修改记录直接消费完整字段，验证所有权、协议错误和逻辑配额。</summary>
[NonParallelizable]
public sealed class HistoryValueSequenceTests
{
    /// <summary>原始值包含嵌套可变内容，分段读取和公开正文修改后均以当前独占内容为准。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void RawValuesPreserveReferencesAndPublicBodyChanges(bool segmented)
    {
        var input = new HistoryData { DataValues = new[]
        {
            new UaDataValue(UaVariant.FromInt32(7), SourceTimestamp: DateTime.UnixEpoch, SourcePicoseconds: 35),
            new UaDataValue(new UaVariant(UaBuiltInType.ByteString, new byte[] { 2, 4, 8 })),
            new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject,
                UaMessageEncoding.EncodeExtension(new Argument { Name = "nested" }))),
            new UaDataValue(new UaVariant(UaBuiltInType.Double, new[] { double.NaN, -0.0 }, true, new[] { 1, 2 }))
        } };
        var encoded = UaMessageEncoding.EncodeExtension(input);
        if (segmented) encoded = Segmented(encoded);
        var retained = new List<UaDataValue>();
        var count = UaProtocolCodec.ReadHistoryDataSequence(encoded, (index, value) =>
        {
            Assert.That(index, Is.EqualTo(retained.Count));
            retained.Add(value);
        });
        Assert.That(count, Is.EqualTo(input.DataValues.Length));
        for (var index = 0; index < count; index++)
        {
            Assert.That(retained[index].SourceTimestamp, Is.EqualTo(input.DataValues[index].SourceTimestamp));
            Assert.That(retained[index].SourcePicoseconds, Is.EqualTo(input.DataValues[index].SourcePicoseconds));
            Assert.That(UaValueOperations.ContentEquals(retained[index], input.DataValues[index]), Is.True);
        }
        var independent = (HistoryData)UaMessageEncoding.DecodeExtension(encoded)!;
        ((byte[])retained[1].Value!.Value.Value!)[0] = 99;
        Assert.That(((byte[])independent.DataValues![1].Value!.Value.Value!)[0], Is.EqualTo(2));
        var replacement = UaMessageEncoding.EncodeExtension(new HistoryData
            { DataValues = new[] { new UaDataValue(UaVariant.FromInt32(9)) } }).Body!;
        var mutable = UaMessageEncoding.EncodeExtension(new HistoryData
            { DataValues = new[] { new UaDataValue(UaVariant.FromInt32(7)) } });
        if (segmented) mutable = Segmented(mutable);
        replacement.CopyTo(mutable.Body!, 0);
        UaProtocolCodec.ReadHistoryDataSequence(mutable, static (_, value) => Assert.That(value.Value!.Value.GetInt32(), Is.EqualTo(9)));
        Array.Clear(encoded.Body!);
        Assert.That(((byte[])retained[1].Value!.Value.Value!)[0], Is.EqualTo(99));
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension((UaExtensionObject)retained[2].Value!.Value.Value!)!).Name, Is.EqualTo("nested"));
    }

    /// <summary>大嵌套扩展跨独占段时，修改子正文和物化父正文不能污染已经返回的其他子值。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void LargeNestedValuesKeepIndependentBodies(bool consume)
    {
        const int length = 80 * 1024;
        var nested = UaMessageEncoding.EncodeExtension(new Argument { Name = new string('a', length) });
        var encoded = UaMessageEncoding.EncodeExtension(new HistoryData { DataValues = new[]
            { new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, nested)) } });
        var parent = UaMessageEncoding.CopyExtensionBody(UaBinaryEncodingIds.HistoryData, encoded.Body!);
        Assert.That(parent.DeferredBody!.TryGetSequence(out var sequence), Is.True);
        Assert.That(sequence.IsSingleSegment, Is.False);
        UaExtensionObject retained = default;
        if (consume)
        {
            var count = UaProtocolCodec.ReadHistoryDataSequence(parent,
                (_, value) => retained = (UaExtensionObject)value.Value!.Value.Value!);
            Assert.That(count, Is.EqualTo(1));
        }
        else
        {
            var data = (HistoryData)UaMessageEncoding.DecodeExtension(parent)!;
            retained = (UaExtensionObject)data.DataValues![0].Value!.Value.Value!;
        }
        var second = (HistoryData)UaMessageEncoding.DecodeExtension(parent)!;
        var independent = (UaExtensionObject)second.DataValues![0].Value!.Value.Value!;
        var changed = UaMessageEncoding.EncodeExtension(new Argument { Name = new string('b', length) });
        changed.Body!.CopyTo(retained.Body!, 0);
        Array.Clear(encoded.Body!);
        var latest = (HistoryData)UaMessageEncoding.DecodeExtension(parent)!;
        var unchanged = (UaExtensionObject)latest.DataValues![0].Value!.Value.Value!;
        Array.Clear(parent.Body!);
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(retained)!).Name, Is.EqualTo(new string('b', length)));
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(independent)!).Name, Is.EqualTo(new string('a', length)));
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(unchanged)!).Name, Is.EqualTo(new string('a', length)));
    }

    /// <summary>每个数组独立保留 null、empty 和非等长数量，回调顺序与线上字段顺序一致。</summary>
    [TestCase(-1, -1)]
    [TestCase(0, 0)]
    [TestCase(2, 2)]
    [TestCase(2, 0)]
    [TestCase(0, 2)]
    public void ModifiedFieldsPreserveIndependentLengths(int values, int infos)
    {
        var input = new HistoryModifiedData
        {
            DataValues = values < 0 ? null : Enumerable.Range(0, values).Select(static index => new UaDataValue(UaVariant.FromInt32(index))).ToArray(),
            ModificationInfos = infos < 0 ? null : Enumerable.Range(0, infos).Select(static index => new ModificationInfo
                { ModificationTime = DateTime.UnixEpoch.AddTicks(index), UpdateType = (HistoryUpdateType)(index + 1), UserName = index == 0 ? null : "operator" }).ToArray()
        };
        var calls = new List<string>();
        var counts = UaProtocolCodec.ReadHistoryModifiedDataSequence(UaMessageEncoding.EncodeExtension(input),
            (index, value) =>
            {
                calls.Add("value");
                Assert.That(value.Value!.Value.GetInt32(), Is.EqualTo(index));
            },
            (index, time, kind, user) =>
            {
                calls.Add("info");
                Assert.That(time, Is.EqualTo(input.ModificationInfos![index].ModificationTime));
                Assert.That(kind, Is.EqualTo(input.ModificationInfos[index].UpdateType));
                Assert.That(user, Is.EqualTo(input.ModificationInfos[index].UserName));
            });
        Assert.That(counts.DataValues, Is.EqualTo(values));
        Assert.That(counts.ModificationInfos, Is.EqualTo(infos));
        Assert.That(calls, Is.EqualTo(Enumerable.Repeat("value", Math.Max(0, values)).Concat(Enumerable.Repeat("info", Math.Max(0, infos)))));
        var raw = UaProtocolCodec.ReadHistoryDataSequence(UaMessageEncoding.EncodeExtension(new HistoryData { DataValues = input.DataValues }),
            static (_, _) => { });
        Assert.That(raw, Is.EqualTo(values));
    }

    /// <summary>修改事件共用相同行读取和标量记录规则，保留事件空字段和未知枚举值。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ModifiedEventsReadRowsAndRecords(bool segmented)
    {
        var input = new HistoryModifiedEvent
        {
            Events = new[] { new HistoryEventFieldList { EventFields = null },
                new HistoryEventFieldList { EventFields = new[] { UaVariant.FromInt32(4) } } },
            ModificationInfos = new[] { new ModificationInfo { ModificationTime = DateTime.UnixEpoch,
                UpdateType = (HistoryUpdateType)127, UserName = "用户😀" } }
        };
        var encoded = UaMessageEncoding.EncodeExtension(input);
        if (segmented) encoded = Segmented(encoded);
        var counts = UaProtocolCodec.ReadHistoryModifiedEventSequence(encoded, static (index, missing, fields) =>
        {
            Assert.That(missing, Is.EqualTo(index == 0));
            Assert.That(fields.Length, Is.EqualTo(index));
            if (index == 1) Assert.That(fields[0].GetInt32(), Is.EqualTo(4));
        }, static (index, time, kind, user) =>
        {
            Assert.That(index, Is.Zero);
            Assert.That(time, Is.EqualTo(DateTime.UnixEpoch));
            Assert.That((int)kind, Is.EqualTo(127));
            Assert.That(user, Is.EqualTo("用户😀"));
        });
        Assert.That(counts.Events, Is.EqualTo(2));
        Assert.That(counts.ModificationInfos, Is.EqualTo(1));
    }

    /// <summary>身份、缺失、截断、尾随和非法数组长度均必须返回标准解码错误。</summary>
    [TestCase("Identity")]
    [TestCase("Encoding")]
    [TestCase("Missing")]
    [TestCase("Truncated")]
    [TestCase("Trailing")]
    [TestCase("NegativeLength")]
    public void InvalidModifiedBodyIsRejected(string failure)
    {
        var value = UaMessageEncoding.EncodeExtension(new HistoryModifiedData { DataValues = new[] { new UaDataValue(UaVariant.FromInt32(7)) },
            ModificationInfos = new[] { new ModificationInfo { UserName = "user" } } });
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
        var exception = Assert.Throws<UaException>(() => UaProtocolCodec.ReadHistoryModifiedDataSequence(value,
            static (_, _) => { }, static (_, _, _, _) => { }));
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>省去容器不能降低原逻辑配额，数组数、结构深度和分配预算继续限制相同输入。</summary>
    [TestCase("Count")]
    [TestCase("Depth")]
    [TestCase("Allocation")]
    public void ModifiedSequenceKeepsLogicalQuotas(string quota)
    {
        var value = UaMessageEncoding.EncodeExtension(new HistoryModifiedData
        {
            DataValues = Enumerable.Repeat(new UaDataValue(UaVariant.FromInt32(7)), 32).ToArray(),
            ModificationInfos = Enumerable.Range(0, 32).Select(static _ => new ModificationInfo()).ToArray()
        });
        if (quota == "Allocation") value = UaMessageEncoding.EncodeExtension(new HistoryModifiedData
        {
            DataValues = new UaDataValue[32], ModificationInfos = Array.Empty<ModificationInfo>()
        });
        var limits = quota switch
        {
            "Count" => new UaEncodingLimits(maxArrayLength: 1),
            "Depth" => new UaEncodingLimits(maxDepth: 1),
            "Allocation" => new UaEncodingLimits(maxMessageLength: value.Body!.Length, maxByteStringLength: value.Body.Length),
            _ => throw new InvalidOperationException("Unknown quota case.")
        };
        var exception = Assert.Throws<UaException>(() => UaProtocolCodec.ReadHistoryModifiedDataSequence(value,
            static (_, _) => { }, static (_, _, _, _) => { }, limits));
        Assert.That(exception!.StatusCode, Is.EqualTo(quota == "Count" ? UaStatusCodes.BadDecodingError : UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>值或修改记录的回调失败与取消均退出结构层级，未交付的后续记录保持在原边界。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void ConsumerExitRestoresReaderDepth(bool atRecord, bool cancel)
    {
        var value = UaMessageEncoding.EncodeExtension(new HistoryModifiedData
        {
            DataValues = Array.Empty<UaDataValue>(),
            ModificationInfos = new[] { new ModificationInfo(), new ModificationInfo() }
        });
        if (!atRecord) value = UaMessageEncoding.EncodeExtension(new HistoryModifiedData
        {
            DataValues = new[] { new UaDataValue(UaVariant.FromInt32(7)), new UaDataValue(UaVariant.FromInt32(9)) },
            ModificationInfos = Array.Empty<ModificationInfo>()
        });
        var reader = new UaBinaryReader(value.Body, new UaEncodingLimits(maxDepth: 3));
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        Action fail = () =>
        {
            calls++;
            if (cancel) cancellation.Cancel();
            else throw new InvalidOperationException("Consumer failed.");
        };
        try
        {
            UaProtocolCodec.ReadHistoryModifiedDataSequence(ref reader, (_, _) => fail(), (_, _, _, _) => fail(), cancellation.Token);
            Assert.Fail("The sequence must propagate the consumer exit.");
        }
        catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException)
        {
            Assert.That(exception.GetType(), Is.EqualTo(cancel ? typeof(OperationCanceledException) : typeof(InvalidOperationException)));
        }
        Assert.That(calls, Is.EqualTo(1));
        for (var index = 0; index < 3; index++) reader.EnterStructure();
        for (var index = 0; index < 3; index++) reader.ExitStructure();
        if (atRecord) Assert.That(UaProtocolCodec.ReadModificationInfo(ref reader).UserName, Is.Null);
        else
        {
            Assert.That(reader.ReadDataValue().Value!.Value.GetInt32(), Is.EqualTo(9));
            Assert.That(reader.ReadArrayLength(), Is.Zero);
        }
        reader.EnsureEnd();
    }

    /// <summary>调用前取消不会消费正文，也不交付任一值或修改字段。</summary>
    [Test]
    public void CancelledSequenceDoesNotRead()
    {
        var value = UaMessageEncoding.EncodeExtension(new HistoryModifiedData());
        var reader = new UaBinaryReader(value.Body);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            UaProtocolCodec.ReadHistoryModifiedDataSequence(ref reader, static (_, _) => Assert.Fail("Unexpected value."),
                static (_, _, _, _) => Assert.Fail("Unexpected record."), cancellation.Token);
            Assert.Fail("Cancellation must be observed.");
        }
        catch (OperationCanceledException)
        {
        }
        Assert.That(reader.Position, Is.Zero);
    }

    /// <summary>标量历史逐项读取不为每个值和修改记录创建容器，重复用户名的复用继续限于当前正文。</summary>
    [Test]
    public void NumericSequenceAvoidsArrayAndRecordAllocations()
    {
        const int count = 1000;
        var encoded = UaMessageEncoding.EncodeExtension(new HistoryModifiedData
        {
            DataValues = Enumerable.Range(0, count).Select(static index => new UaDataValue(UaVariant.FromInt32(index))).ToArray(),
            ModificationInfos = Enumerable.Range(0, count).Select(static _ => new ModificationInfo { UserName = "operator" }).ToArray()
        });
        long sum = 0;
        var records = 0;
        Action<int, UaDataValue> values = (_, value) => sum += value.Value!.Value.GetInt32();
        ModificationInfoValueConsumer infos = (_, _, _, user) =>
        {
            if (user != "operator") throw new InvalidOperationException("The user name changed.");
            records++;
        };
        for (var index = 0; index < 8; index++) UaProtocolCodec.ReadHistoryModifiedDataSequence(encoded, values, infos);
        sum = 0;
        records = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < 8; index++) UaProtocolCodec.ReadHistoryModifiedDataSequence(encoded, values, infos);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(sum, Is.EqualTo(8L * (count - 1) * count / 2));
        Assert.That(records, Is.EqualTo(8 * count));
        Assert.That(allocated, Is.LessThan(4096));
    }

    /// <summary>真实TCP修改历史逐页交付值和修改人，关闭连接后仍可重读原始独占正文。</summary>
    [TestCase(1)]
    [TestCase(16)]
    public async Task TcpModifiedPagesRemainConsumableAfterClose(int pageSize)
    {
        const int count = 5;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        var node = new UaNodeId("ValueSequenceHistory", 1);
        var origin = DateTime.UnixEpoch;
        var pages = new List<UaExtensionObject>();
        var values = Enumerable.Range(0, count).Select(static index => new UaDataValue(UaVariant.FromInt32(index),
            SourceTimestamp: DateTime.UnixEpoch.AddSeconds(index))).ToArray();
        var observed = new List<UaDataValue>();
        var users = new List<string?>();
        await using (var server = new UaServer { HistoryStore = store, HistoryOptions = new UaHistoryOptions { PageSize = pageSize } })
        {
            server.AddressSpace.AddNode(new UaNode(node, NodeClass.Variable, new UaQualifiedName(1, "ValueSequenceHistory"), default,
                dataType: UaNodeIds.Int32, value: new UaDataValue(UaVariant.FromInt32(0)),
                options: new UaNodeOptions { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite }));
            var inserted = await store.UpdateAsync(new UpdateDataDetails { NodeId = node, PerformInsertReplace = PerformUpdateType.Insert, UpdateValues = values },
                new UaHistoryUpdateContext("first", origin), timeout.Token);
            Assert.That(inserted.OperationResults, Is.EqualTo(Enumerable.Repeat(UaStatusCodes.Good, count)));
            var replaced = await store.UpdateAsync(new UpdateDataDetails { NodeId = node, PerformInsertReplace = PerformUpdateType.Replace, UpdateValues = values },
                new UaHistoryUpdateContext("second", origin.AddMinutes(1)), timeout.Token);
            Assert.That(replaced.OperationResults, Is.EqualTo(Enumerable.Repeat(UaStatusCodes.Good, count)));
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var endpoint = $"opc.tcp://127.0.0.1:{port}/value-sequence";
            await server.StartAsync(endpoint, timeout.Token);
            await using var client = new UaClient();
            await client.ConnectAsync(endpoint, timeout.Token);
            await client.OpenSessionAsync(timeout.Token);
            byte[]? point = null;
            do
            {
                var response = await client.HistoryReadAsync(new HistoryReadRequest
                {
                    HistoryReadDetails = UaExtensionObject.FromModel(new ReadRawModifiedDetails { IsReadModified = true,
                        StartTime = origin, EndTime = origin.AddSeconds(count), NumValuesPerNode = (uint)pageSize }),
                    TimestampsToReturn = TimestampsToReturn.Both,
                    NodesToRead = new[] { new HistoryReadValueId { NodeId = node, ContinuationPoint = point } }
                }, timeout.Token);
                Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
                Assert.That(response.Results, Has.Length.EqualTo(1));
                var result = response.Results![0];
                Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
                pages.Add(result.HistoryData);
                var counts = UaProtocolCodec.ReadHistoryModifiedDataSequence(result.HistoryData, (index, value) => observed.Add(value),
                    (index, time, kind, user) =>
                    {
                        Assert.That(time, Is.EqualTo(origin.AddMinutes(1)));
                        Assert.That(kind, Is.EqualTo(HistoryUpdateType.Replace));
                        users.Add(user);
                    }, cancellationToken: timeout.Token);
                Assert.That(counts.DataValues, Is.EqualTo(counts.ModificationInfos));
                point = result.ContinuationPoint;
                Assert.That(pages.Count, Is.LessThanOrEqualTo(count));
            } while (point is { Length: > 0 });
        }
        Assert.That(observed.Count, Is.EqualTo(count));
        Assert.That(observed.Select(static value => value.Value!.Value.GetInt32()), Is.EqualTo(Enumerable.Range(0, count)));
        Assert.That(users, Is.EqualTo(Enumerable.Repeat("second", count)));
        var replayed = 0;
        foreach (var page in pages)
            UaProtocolCodec.ReadHistoryModifiedDataSequence(page, (_, value) =>
            {
                Assert.That(value.Value!.Value.GetInt32(), Is.EqualTo(replayed++));
            }, static (_, _, _, _) => { });
        Assert.That(replayed, Is.EqualTo(count));
    }

    /// <summary>每字节独占分段强制多字节字段跨段读取，公开正文仍按同一所有权规则物化。</summary>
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
