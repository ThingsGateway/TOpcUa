using System;
using System.Buffers;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>服务器分段请求保持独立字段、节点缓存、配额和真实跨块写入的行为。</summary>
public sealed class SegmentedRequestTests
{
    /// <summary>同步解码结束后请求不依赖输入帧，字节串和扩展正文仍为业务独占数组。</summary>
    [TestCase(3)]
    [TestCase(257)]
    [TestCase(8192)]
    public void MutableRequestFieldsOutliveSegmentStorage(int chunkSize)
    {
        var bytes = Enumerable.Range(0, 16384).Select(static index => (byte)index).ToArray();
        var text = new string('名', 8000) + "🙂";
        var extension = UaMessageEncoding.EncodeExtension(new Argument { Name = text });
        var source = new WriteRequest
        {
            NodesToWrite = new[]
            {
                new WriteValue { NodeId = new UaNodeId("分段.字节串", 1), AttributeId = UaAttributeIds.Value,
                    Value = new UaDataValue(new UaVariant(UaBuiltInType.ByteString, bytes)) },
                new WriteValue { NodeId = new UaNodeId("分段.结构", 1), AttributeId = UaAttributeIds.Value,
                    Value = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, extension)) }
            }
        };
        var wire = UaMessageEncoding.EncodeRequest(source, new RequestHeader { AuditEntryId = "审计🙂", RequestHandle = 7 });
        var segments = Split(wire, chunkSize);
        var decoded = (WriteRequest)UaServerConnection.DecodeRequest(segments, cache: new UaDecodedTextCache());
        var decodedBytes = (byte[])decoded.NodesToWrite![0].Value.Value!.Value.Value!;
        var decodedExtension = (UaExtensionObject)decoded.NodesToWrite[1].Value.Value!.Value.Value!;
        Assert.That(decodedExtension.DeferredBody, Is.Null);
        Assert.That(decodedBytes, Is.Not.SameAs(bytes));
        Assert.That(decodedExtension.Body, Is.Not.SameAs(extension.Body));
        foreach (var segment in segments)
            if (MemoryMarshal.TryGetArray(segment, out var storage)) Array.Clear(storage.Array!);
        Assert.That(decoded.RequestHeader.AuditEntryId, Is.EqualTo("审计🙂"));
        Assert.That(decoded.RequestHeader.RequestHandle, Is.EqualTo(7));
        Assert.That(decodedBytes, Is.EqualTo(bytes));
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(decodedExtension)!).Name, Is.EqualTo(text));
        Assert.That(decoded.NodesToWrite.Select(static value => value.NodeId), Is.EqualTo(source.NodesToWrite!.Select(static value => value.NodeId)));
    }

    /// <summary>跨段身份继续经过连接已有缓存，第二次请求复用完整文本且保留不同命名空间。</summary>
    [Test]
    public void RepeatedSegmentedRequestsUseTheConnectionIdentityCache()
    {
        var expected = Enumerable.Range(0, 200).Select(static index => new UaNodeId("节点🙂." + index, (ushort)(index % 3 + 1))).ToArray();
        var source = new ReadRequest
        {
            NodesToRead = expected.Select(static id => new ReadValueId
            { NodeId = id, AttributeId = UaAttributeIds.Value }).ToArray()
        };
        var wire = UaMessageEncoding.EncodeRequest(source, new RequestHeader());
        var cache = new UaDecodedTextCache();
        var first = (ReadRequest)UaServerConnection.DecodeRequest(Split(wire, 11), cache: cache);
        var second = (ReadRequest)UaServerConnection.DecodeRequest(Split(wire, 17), cache: cache);
        Assert.That(second.NodesToRead!.Select(static value => value.NodeId), Is.EqualTo(expected));
        for (var index = 0; index < expected.Length; index++)
            Assert.That(second.NodesToRead![index].NodeId.StringIdentifier, Is.SameAs(first.NodesToRead![index].NodeId.StringIdentifier));
    }

    /// <summary>分段请求沿用输入大小、截断和尾随字节校验，失败不破坏后继合法请求。</summary>
    [Test]
    public void InvalidSegmentedRequestsPreserveProtocolErrors()
    {
        var source = new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
            { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } }
        };
        var wire = UaMessageEncoding.EncodeRequest(source, new RequestHeader());
        Assert.That(Assert.Throws<UaException>(() => UaServerConnection.DecodeRequest(Split(wire[..^1], 3)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => UaServerConnection.DecodeRequest(Split(wire.Concat(new byte[] { 1 }).ToArray(), 3)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => UaServerConnection.DecodeRequest(Split(wire, 3),
            new UaEncodingLimits(wire.Length - 1, wire.Length - 1)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var response = UaMessageEncoding.EncodeMessage(new ReadResponse { ResponseHeader = new ResponseHeader() });
        Assert.That(Assert.Throws<UaException>(() => UaServerConnection.DecodeRequest(Split(response, 3)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadServiceUnsupported));
        Assert.That(((ReadRequest)UaServerConnection.DecodeRequest(Split(wire, 3))).NodesToRead![0].NodeId,
            Is.EqualTo(UaNodeIds.ServerStatusState));
    }

    /// <summary>真实服务器接收大于一个UACP帧的写入，后续小写入与保留的早期结果互不影响。</summary>
    [Test]
    public async Task ChunkedWritesPreserveTheirValuesAfterLaterRequests()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var nodeId = new UaNodeId("Segmented.Request.Bytes", 1);
        await using var server = new UaServer();
        server.AddressSpace.AddNode(new UaNode(nodeId, NodeClass.Variable, new(1, "Bytes"), default, UaNodeIds.ByteString,
            new UaDataValue(new UaVariant(UaBuiltInType.ByteString, Array.Empty<byte>())), true));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        byte[]? retained = null;
        byte[]? initial = null;
        for (var round = 0; round < 4; round++)
        {
            var value = Enumerable.Range(0, round == 3 ? 17 : UaTcpHeader.DefaultMaximumChunkLength * 2 + round)
                .Select(index => (byte)(index + round)).ToArray();
            var written = await client.WriteAsync(new WriteRequest
            {
                NodesToWrite = new[] { new WriteValue
                { NodeId = nodeId, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(new UaVariant(UaBuiltInType.ByteString, value)) } }
            }, timeout.Token);
            Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            var read = await client.ReadAsync(new ReadRequest
            {
                TimestampsToReturn = TimestampsToReturn.Neither,
                NodesToRead = new[] { new ReadValueId { NodeId = nodeId, AttributeId = UaAttributeIds.Value } }
            }, timeout.Token);
            Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
            var actual = (byte[])read.Results[0].Value!.Value.Value!;
            Assert.That(actual, Is.EqualTo(value));
            retained ??= actual;
            initial ??= value;
        }
        Assert.That(retained, Is.EqualTo(initial));
    }

    /// <summary>每段使用自有数组模拟已校验帧，测试可在解码后覆写全部原始存储。</summary>
    private static ReadOnlySequence<byte> Split(byte[] wire, int chunkSize)
    {
        var first = new UaMessageSegment(wire.AsSpan(0, Math.Min(wire.Length, chunkSize)).ToArray(), 0);
        var last = first;
        for (var offset = last.Memory.Length; offset < wire.Length; offset += chunkSize)
            last = last.Append(wire.AsSpan(offset, Math.Min(chunkSize, wire.Length - offset)).ToArray());
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }
}
