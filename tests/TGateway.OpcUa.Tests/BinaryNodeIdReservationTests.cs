using System;
using System.Buffers;
using System.Collections.Generic;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

using TouchSocket.Core;

namespace TGateway.OpcUa.Tests;

/// <summary>普通节点数组预留保留四类身份、三种数值宽度、逐字段失败位置与输出所有权。</summary>
public sealed class BinaryNodeIdReservationTests
{
    /// <summary>数值身份越过紧凑编码边界，其他身份覆盖空值、Unicode和字节正文。</summary>
    private static UaNodeId[] CreateValues(int count)
    {
        var identities = new[]
        {
            default(UaNodeId),
            new UaNodeId(byte.MaxValue),
            new UaNodeId((uint)byte.MaxValue + 1),
            new UaNodeId(ushort.MaxValue, byte.MaxValue),
            new UaNodeId((uint)ushort.MaxValue + 1, ushort.MaxValue),
            new UaNodeId(uint.MaxValue, ushort.MaxValue),
            new UaNodeId(string.Empty, ushort.MaxValue),
            new UaNodeId("设备;😀", ushort.MaxValue),
            new UaNodeId(Guid.Empty, ushort.MaxValue),
            new UaNodeId(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), ushort.MaxValue),
            new UaNodeId(ReadOnlySpan<byte>.Empty, ushort.MaxValue),
            new UaNodeId(new byte[] { byte.MinValue, byte.MaxValue }, ushort.MaxValue)
        };
        var result = new UaNodeId[count];
        for (var index = 0; index < count; index++) result[index] = identities[index % identities.Length];
        return result;
    }

    /// <summary>新旧写入顺序的完整字节相同，数组或矩阵的每项身份不受后续输入修改影响。</summary>
    [TestCase(-1, false)]
    [TestCase(0, false)]
    [TestCase(1, false)]
    [TestCase(31, false)]
    [TestCase(32, false)]
    [TestCase(96, false)]
    [TestCase(1024, true)]
    [TestCase(16384, true)]
    public void ArraysRetainEveryIdentityAndWireByte(int count, bool matrix)
    {
        var values = count < 0 ? null : CreateValues(count);
        var expected = values == null ? null : (UaNodeId[])values.Clone();
        var first = new ArrayBufferWriter<byte>();
        var second = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(first);
        var sequential = new UaBinaryWriter(second);
        writer.WriteNodeIdArray(values);
        sequential.WriteArrayLength(values?.Length ?? -1);
        if (values != null)
            foreach (var value in values) sequential.WriteNodeId(value);
        Assert.That(first.WrittenSpan.ToArray(), Is.EqualTo(second.WrittenSpan.ToArray()));
        var dimensions = matrix ? new[] { count / 32, 32 } : null;
        var output = new ArrayBufferWriter<byte>();
        var variantWriter = new UaBinaryWriter(output);
        variantWriter.WriteVariant(new UaVariant(UaBuiltInType.NodeId, values, true, dimensions));
        if (values != null) Array.Fill(values, default);
        var reader = new UaBinaryReader(output.WrittenSpan);
        var result = reader.ReadVariant();
        reader.EnsureEnd();
        Assert.That(result.Type, Is.EqualTo(UaBuiltInType.NodeId));
        Assert.That(result.IsArray, Is.True);
        Assert.That(result.Dimensions, Is.EqualTo(dimensions));
        Assert.That(result.Value, Is.EqualTo(expected));
    }

    /// <summary>注册节点服务的生成字段经过生产编码器，响应头与所有节点均完整还原。</summary>
    [Test]
    public void GeneratedRegistrationResponseKeepsHeaderAndNodes()
    {
        var values = CreateValues(96);
        var expected = (UaNodeId[])values.Clone();
        var model = new RegisterNodesResponse
        {
            ResponseHeader = new ResponseHeader { ServiceResult = UaStatusCodes.Uncertain },
            RegisteredNodeIds = values
        };
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        model.Encode(ref writer);
        Array.Fill(values, default);
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        var result = UaProtocolCodec.ReadRegisterNodesResponse(ref reader);
        reader.EnsureEnd();
        Assert.That(result.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Uncertain));
        Assert.That(result.RegisteredNodeIds, Is.EqualTo(expected));
    }

    /// <summary>字符数、UTF8字节数、非法代理项和消息预算失败保留与原标量相同的已提交前缀。</summary>
    [TestCase("message")]
    [TestCase("char-length")]
    [TestCase("byte-length")]
    [TestCase("utf8")]
    [TestCase("opaque")]
    public void InvalidFieldsKeepFailurePrefix(string kind)
    {
        var values = new UaNodeId[64];
        Array.Fill(values, UaNodeIds.Server);
        values[40] = kind switch
        {
            "char-length" => new UaNodeId(new string('x', 33)),
            "byte-length" => new UaNodeId(new string('设', 11)),
            "utf8" => new UaNodeId("\ud800"),
            "opaque" => new UaNodeId(new byte[33]),
            _ => values[40]
        };
        var limits = new UaEncodingLimits(kind == "message" ? 131 : 4096, 32);
        var first = new ArrayBufferWriter<byte>();
        var second = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(first, limits);
        var sequential = new UaBinaryWriter(second, limits);
        Exception? error = null;
        Exception? expectedError = null;
        try { writer.WriteNodeIdArray(values); }
        catch (Exception value) { error = value; }
        try
        {
            sequential.WriteArrayLength(values.Length);
            foreach (var value in values) sequential.WriteNodeId(value);
        }
        catch (Exception value) { expectedError = value; }
        Assert.That(error, Is.Not.Null);
        Assert.That(error!.GetType(), Is.EqualTo(expectedError!.GetType()));
        if (error is UaException protocol && expectedError is UaException expectedProtocol)
            Assert.That(protocol.StatusCode, Is.EqualTo(expectedProtocol.StatusCode));
        Assert.That(writer.WrittenCount, Is.EqualTo(sequential.WrittenCount));
        Assert.That(first.WrittenSpan.ToArray(), Is.EqualTo(second.WrittenSpan.ToArray()));
        writer.WriteByte(0);
        sequential.WriteByte(0);
        Assert.That(first.WrittenSpan.ToArray(), Is.EqualTo(second.WrittenSpan.ToArray()));
    }

    /// <summary>数量超限必须在长度字段提交前失败，保持原数组限额合同。</summary>
    [Test]
    public void ArrayQuotaRejectsBeforeLength()
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output, new UaEncodingLimits(maxArrayLength: 31));
        UaException? failure = null;
        try { writer.WriteNodeIdArray(CreateValues(32)); }
        catch (UaException error) { failure = error; }
        Assert.That(failure?.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(writer.WrittenCount, Is.Zero);
        Assert.That(output.WrittenCount, Is.Zero);
    }

    /// <summary>固定外部缓冲在相同字段位置失败，并保留继续使用writer的准确偏移。</summary>
    [Test]
    public void FixedBufferPreservesFailurePrefix()
    {
        var values = CreateValues(96);
        using var first = new ByteBlock(new byte[257]);
        using var second = new ByteBlock(new byte[257]);
        first.Reset();
        second.Reset();
        var writer = new UaBinaryWriter(first);
        var sequential = new UaBinaryWriter(second);
        Exception? error = null;
        Exception? expectedError = null;
        try { writer.WriteNodeIdArray(values); }
        catch (Exception value) { error = value; }
        try
        {
            sequential.WriteArrayLength(values.Length);
            foreach (var value in values) sequential.WriteNodeId(value);
        }
        catch (Exception value) { expectedError = value; }
        Assert.That(error, Is.TypeOf<NotSupportedException>());
        Assert.That(expectedError, Is.TypeOf<NotSupportedException>());
        Assert.That(writer.WrittenCount, Is.EqualTo(sequential.WrittenCount));
        Assert.That(first.Span.ToArray(), Is.EqualTo(second.Span.ToArray()));
        writer.WriteByte(0);
        sequential.WriteByte(0);
        Assert.That(first.Span.ToArray(), Is.EqualTo(second.Span.ToArray()));
    }

    /// <summary>调用方分配器的扩容请求与逐项节点写入完全一致。</summary>
    [Test]
    public void CustomBufferPreservesCapacityRequests()
    {
        var values = CreateValues(1024);
        var firstRequests = new List<int>();
        var secondRequests = new List<int>();
        using var first = new ByteBlock(1024, size => { firstRequests.Add(size); return new byte[size]; }, static _ => { });
        using var second = new ByteBlock(1024, size => { secondRequests.Add(size); return new byte[size]; }, static _ => { });
        var writer = new UaBinaryWriter(first);
        var sequential = new UaBinaryWriter(second);
        writer.WriteNodeIdArray(values);
        sequential.WriteArrayLength(values.Length);
        foreach (var value in values) sequential.WriteNodeId(value);
        Assert.That(firstRequests, Is.EqualTo(secondRequests));
        Assert.That(first.Span.ToArray(), Is.EqualTo(second.Span.ToArray()));
    }

    /// <summary>逐段输出在提交后破坏借用区域，节点编码必须只消费当前有效的Span。</summary>
    [Test]
    public void SegmentedWriterKeepsEveryCommittedByte()
    {
        var values = CreateValues(96);
        using var first = new SegmentedByteWriter();
        using var second = new SegmentedByteWriter();
        var writer = new UaBinaryWriter(first);
        var sequential = new UaBinaryWriter(second);
        writer.WriteNodeIdArray(values);
        sequential.WriteArrayLength(values.Length);
        foreach (var value in values) sequential.WriteNodeId(value);
        Assert.That(first.ToArray(), Is.EqualTo(second.ToArray()));
    }
}
