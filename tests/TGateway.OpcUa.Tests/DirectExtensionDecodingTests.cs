using System;
using System.Buffers;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>已知扩展正文的直接解码必须保留独立值、精确边界及整条消息共享的配额。</summary>
public sealed class DirectExtensionDecodingTests
{
    /// <summary>真实客户端在接收回调中直接读取跨帧历史页，续点与关闭连接后的正文所有权保持有效。</summary>
    [Test]
    public async Task ClientProjectionReadsChunkedHistoryAndKeepsValuesAfterDisconnect()
    {
        const int payloadLength = 40000;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        var values = Enumerable.Range(1, 3).Select(static index => HistoryStoreTests.Value(index, index) with
        {
            Value = new UaVariant(UaBuiltInType.ByteString, Enumerable.Repeat((byte)index, payloadLength).ToArray())
        }).ToArray();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, values);
        await HistoryStoreTests.Update(store, PerformUpdateType.Replace, values);
        await using var server = new UaServer { HistoryStore = store, HistoryOptions = new UaHistoryOptions { PageSize = 2 } };
        server.AddressSpace.AddNode(new UaNode(HistoryStoreTests.NodeId, NodeClass.Variable, new UaQualifiedName(1, "HistoryBytes"),
            new UaLocalizedText("HistoryBytes"), UaNodeIds.ByteString, values[0], options: new UaNodeOptions
            {
                AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead, Historizing = true
            }));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        DirectHistoryResponse retained;
        await using (var client = new UaClient())
        {
            await client.ConnectAsync(endpoint, timeout.Token);
            await client.OpenSessionAsync(timeout.Token);
            var request = new HistoryReadRequest
            {
                TimestampsToReturn = TimestampsToReturn.Both,
                HistoryReadDetails = UaMessageEncoding.EncodeExtension(HistoryStoreTests.Range(0, 4, modified: true)),
                NodesToRead = new[] { new HistoryReadValueId { NodeId = HistoryStoreTests.NodeId } }
            };
            retained = await client.InvokeAsync(request, DirectHistoryResponse.Read, timeout.Token);
            Assert.That(retained.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(retained.Data.DataValues, Has.Length.EqualTo(2));
            request.NodesToRead[0].ContinuationPoint = retained.Results[0].ContinuationPoint;
            var final = await client.InvokeAsync(request, DirectHistoryResponse.Read, timeout.Token);
            Assert.That(final.Data.DataValues, Has.Length.EqualTo(1));
            Assert.That(final.Results![0].ContinuationPoint, Is.Null.Or.Empty);
        }
        await HistoryStoreTests.Update(store, PerformUpdateType.Replace, values.Select(static value => value with
        {
            Value = new UaVariant(UaBuiltInType.ByteString, new byte[payloadLength])
        }).ToArray());
        for (var index = 0; index < retained.Data.DataValues!.Length; index++)
        {
            var value = retained.Data.DataValues[index];
            Assert.That((byte[])value.Value!.Value.Value!, Is.All.EqualTo((byte)(index + 1)));
            Assert.That(value.SourceTimestamp, Is.EqualTo(values[index].SourceTimestamp));
            Assert.That(retained.Data.ModificationInfos![index].UpdateType, Is.EqualTo(HistoryUpdateType.Replace));
        }
    }

    /// <summary>正文跨任意帧切分后仍完整交付模型，后继字段不能成为子正文的一部分。</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(7)]
    [TestCase(128)]
    public void GeneratedModelKeepsIndependentValuesAndTheFollowingField(int segmentSize)
    {
        var payload = Enumerable.Range(0, 1024).Select(static index => (byte)index).ToArray();
        var nested = UaMessageEncoding.EncodeExtension(new LiteralOperand
        {
            Value = new UaVariant(UaBuiltInType.ByteString, payload)
        });
        var encoded = Wire(nested);
        var input = segmentSize == 0 ? new ReadOnlySequence<byte>(encoded) : Split(encoded, segmentSize);
        var reader = segmentSize == 0 ? new UaBinaryReader(encoded) : new UaBinaryReader(input);
        var value = reader.ReadExtensionObject(new UaNodeId(UaBinaryEncodingIds.LiteralOperand), UaProtocolCodec.ReadLiteralOperand);
        Assert.That(reader.ReadUInt32(), Is.EqualTo(UaStatusCodes.BadNoData));
        reader.EnsureEnd();
        Array.Clear(encoded);
        var result = (byte[])value.Value.Value!;
        Assert.That(result, Is.EqualTo(payload));
        Assert.That(result, Is.Not.SameAs(payload));
    }

    /// <summary>直接解码中的未知嵌套扩展仍取得独立正文，不能把接收帧的借用期传给返回模型。</summary>
    [TestCase(0)]
    [TestCase(3)]
    public void NestedRawExtensionDoesNotRetainBorrowedStorage(int segmentSize)
    {
        var body = UaMessageEncoding.EncodeExtension(new Argument { Name = "嵌套正文🙂" });
        var encoded = Wire(UaMessageEncoding.EncodeExtension(new LiteralOperand
        {
            Value = new UaVariant(UaBuiltInType.ExtensionObject, body)
        }));
        var reader = segmentSize == 0 ? new UaBinaryReader(encoded) : new UaBinaryReader(Split(encoded, segmentSize));
        var value = reader.ReadExtensionObject(new UaNodeId(UaBinaryEncodingIds.LiteralOperand), UaProtocolCodec.ReadLiteralOperand);
        var nested = (UaExtensionObject)value.Value.Value!;
        Array.Clear(encoded);
        Assert.That(nested.DeferredBody, Is.Null);
        Assert.That(nested.Body, Is.EqualTo(body.Body));
        Assert.That(nested.Body, Is.Not.SameAs(body.Body));
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(nested)!).Name, Is.EqualTo("嵌套正文🙂"));
    }

    /// <summary>错误编码身份、非二进制、缺失正文、截断及正文内尾随字节均不能被视作成功模型。</summary>
    [TestCase("identity")]
    [TestCase("xml")]
    [TestCase("missing")]
    [TestCase("truncated")]
    [TestCase("trailing")]
    public void InvalidBoundedBodiesAreRejected(string fault)
    {
        var extension = UaMessageEncoding.EncodeExtension(new Argument { Name = "argument" });
        if (fault == "identity") extension = extension with { EncodingId = new UaNodeId(UaBinaryEncodingIds.LiteralOperand) };
        if (fault == "xml") extension = extension with { Encoding = (byte)UaExtensionObjectEncodings.Xml };
        if (fault == "missing") extension = extension with { Body = null };
        if (fault == "trailing") extension = extension with { Body = extension.Body!.Concat(new byte[] { 1 }).ToArray() };
        var wire = Wire(extension);
        if (fault == "truncated") wire = wire[..^(sizeof(uint) + 1)];
        var error = Assert.Throws<UaException>(() => DecodeArgument(wire));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>父读取器的已用深度不能在进入扩展正文时清零。</summary>
    [Test]
    public void NestedDecoderUsesTheParentsDepthLimit()
    {
        var wire = Wire(UaMessageEncoding.EncodeExtension(new Argument { Name = "argument" }));
        var error = Assert.Throws<UaException>(() => DecodeArgument(wire,
            new UaEncodingLimits(maxDepth: 1), parentDepth: true));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>两段正文共享模型分配预算，不能为每个子读取器重新获得整条消息的限额。</summary>
    [Test]
    public void MultipleBodiesShareOneAllocationBudget()
    {
        var extension = UaMessageEncoding.EncodeExtension(new LiteralOperand
        {
            Value = new UaVariant(UaBuiltInType.ByteString, new byte[1024])
        });
        var single = Wire(extension);
        var wire = single[..^sizeof(uint)].Concat(single).ToArray();
        var error = Assert.Throws<UaException>(() => DecodeTwo(wire));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>用户解码器失败后外层仍停在声明正文末尾，不会将正文余字节误作下一字段。</summary>
    [Test]
    public void DecoderFailureDoesNotExposeBodyBytesAsTheNextField()
    {
        var wire = Wire(UaMessageEncoding.EncodeExtension(new Argument { Name = "argument" }));
        var reader = new UaBinaryReader(wire);
        try
        {
            reader.ReadExtensionObject<Argument>(new UaNodeId(UaBinaryEncodingIds.Argument),
                static (ref UaBinaryReader body) => throw new InvalidOperationException("Decoder failed."));
            Assert.Fail("The decoder exception was not propagated.");
        }
        catch (InvalidOperationException)
        {
            Assert.That(reader.ReadUInt32(), Is.EqualTo(UaStatusCodes.BadNoData));
            reader.EnsureEnd();
        }
    }

    /// <summary>大字节串只分配最终值，连续与跨段的直接读取均不分配另一份原始扩展正文。</summary>
    [TestCase(0)]
    [TestCase(17)]
    [NonParallelizable]
    public void LargePayloadAllocatesOnlyItsOwnedValue(int segmentSize)
    {
        const int payloadLength = 16384;
        const int iterations = 64;
        var wire = Wire(UaMessageEncoding.EncodeExtension(new LiteralOperand
        {
            Value = new UaVariant(UaBuiltInType.ByteString, new byte[payloadLength])
        }));
        var sequence = segmentSize == 0 ? new ReadOnlySequence<byte>(wire) : Split(wire, segmentSize);
        for (var index = 0; index < 32; index++) _ = DecodeLiteral(sequence).Value;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var total = 0;
        for (var index = 0; index < iterations; index++) total += ((byte[])DecodeLiteral(sequence).Value.Value!).Length;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(total, Is.EqualTo(payloadLength * iterations));
        Assert.That(allocated, Is.LessThanOrEqualTo((payloadLength + 1024L) * iterations));
    }

    /// <summary>异常断言通过普通方法建立读取器，避免让 ref struct 跨越委托捕获边界。</summary>
    private static Argument DecodeArgument(byte[] wire, UaEncodingLimits? limits = null, bool parentDepth = false)
    {
        var reader = new UaBinaryReader(wire, limits);
        if (parentDepth) reader.EnterStructure();
        return reader.ReadExtensionObject(new UaNodeId(UaBinaryEncodingIds.Argument), UaProtocolCodec.ReadArgument);
    }

    /// <summary>各正文的原始字节及其生成模型都应从同一剩余预算扣除。</summary>
    private static void DecodeTwo(byte[] wire)
    {
        var reader = new UaBinaryReader(wire, new UaEncodingLimits(4096, 4096));
        _ = reader.ReadExtensionObject(new UaNodeId(UaBinaryEncodingIds.LiteralOperand), UaProtocolCodec.ReadLiteralOperand);
        _ = reader.ReadExtensionObject(new UaNodeId(UaBinaryEncodingIds.LiteralOperand), UaProtocolCodec.ReadLiteralOperand);
    }

    /// <summary>最终字节串必须在本次方法返回后独立存活，调用者随后完整消费其内容。</summary>
    private static LiteralOperand DecodeLiteral(ReadOnlySequence<byte> input)
    {
        var reader = new UaBinaryReader(input);
        return reader.ReadExtensionObject(new UaNodeId(UaBinaryEncodingIds.LiteralOperand), UaProtocolCodec.ReadLiteralOperand);
    }

    /// <summary>尾部固定状态码用于验证扩展正文边界，编码本身仍使用正式原语。</summary>
    private static byte[] Wire(UaExtensionObject extension)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteExtensionObject(extension);
        writer.WriteUInt32(UaStatusCodes.BadNoData);
        return output.WrittenSpan.ToArray();
    }

    /// <summary>分段直接借用同一输入数组，覆写源数组可真实检出任何跨解码期的借用。</summary>
    private static ReadOnlySequence<byte> Split(byte[] input, int size)
    {
        var first = new UaMessageSegment(input.AsMemory(0, Math.Min(size, input.Length)), 0);
        var last = first;
        for (var offset = last.Memory.Length; offset < input.Length; offset += size)
            last = last.Append(input.AsMemory(offset, Math.Min(size, input.Length - offset)));
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }
}
