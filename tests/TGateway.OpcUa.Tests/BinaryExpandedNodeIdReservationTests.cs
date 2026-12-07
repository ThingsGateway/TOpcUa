using System;
using System.Buffers;
using System.Collections.Generic;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

using TouchSocket.Core;

namespace TGateway.OpcUa.Tests;

/// <summary>扩展节点数组容量预留保留全部身份形式、命名空间覆盖、原失败前缀和输出所有权。</summary>
public sealed class BinaryExpandedNodeIdReservationTests
{
    /// <summary>业务夹具的非零命名空间同时越过紧凑头允许的单字节边界。</summary>
    private const ushort BusinessNamespaceIndex = 257;

    /// <summary>数值身份覆盖三种编码宽度及其边界，其他形式覆盖空值和非 ASCII 正文。</summary>
    private static UaExpandedNodeId[] CreateValues(int count)
    {
        var identities = new[]
        {
            new UaNodeId(byte.MaxValue),
            new UaNodeId((uint)byte.MaxValue + 1),
            new UaNodeId(ushort.MaxValue, byte.MaxValue),
            new UaNodeId((uint)ushort.MaxValue + 1, BusinessNamespaceIndex),
            new UaNodeId(uint.MaxValue, ushort.MaxValue),
            new UaNodeId(string.Empty, ushort.MaxValue),
            new UaNodeId("设备;😀", BusinessNamespaceIndex),
            new UaNodeId(Guid.Empty, ushort.MaxValue),
            new UaNodeId(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), BusinessNamespaceIndex),
            new UaNodeId(ReadOnlySpan<byte>.Empty, ushort.MaxValue),
            new UaNodeId(new byte[] { byte.MinValue, byte.MaxValue }, BusinessNamespaceIndex)
        };
        var result = new UaExpandedNodeId[count];
        for (var index = 0; index < count; index++)
        {
            var uri = (index / identities.Length % 3) switch { 0 => null, 1 => string.Empty, _ => "urn:设备:😀" };
            result[index] = new UaExpandedNodeId(identities[index % identities.Length], uri, index % 2 == 0 ? 0 : uint.MaxValue);
        }
        return result;
    }

    /// <summary>完整线字节与逐项编码相同，全部宽度、URI 与服务器字段独立于后续输入修改。</summary>
    [TestCase(-1, false)]
    [TestCase(0, false)]
    [TestCase(1, false)]
    [TestCase(31, false)]
    [TestCase(32, false)]
    [TestCase(99, false)]
    [TestCase(1024, true)]
    [TestCase(16384, true)]
    public void ArraysPreserveCompleteWireAndIdentity(int count, bool matrix)
    {
        var values = count < 0 ? null : CreateValues(count);
        var expected = values == null ? null : (UaExpandedNodeId[])values.Clone();
        var first = new ArrayBufferWriter<byte>();
        var second = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(first);
        var sequential = new UaBinaryWriter(second);
        writer.WriteExpandedNodeIdArray(values);
        sequential.WriteArrayLength(values?.Length ?? -1);
        if (values != null)
            foreach (var value in values) sequential.WriteExpandedNodeId(value);
        Assert.That(first.WrittenSpan.ToArray(), Is.EqualTo(second.WrittenSpan.ToArray()));

        var dimensions = matrix ? new[] { count / 32, 32 } : null;
        var output = new ArrayBufferWriter<byte>();
        var variantWriter = new UaBinaryWriter(output);
        variantWriter.WriteVariant(new UaVariant(UaBuiltInType.ExpandedNodeId, values, true, dimensions));
        if (values != null) Array.Fill(values, default);
        var reader = new UaBinaryReader(output.WrittenSpan);
        var decoded = reader.ReadVariant();
        reader.EnsureEnd();
        Assert.That(decoded.Type, Is.EqualTo(UaBuiltInType.ExpandedNodeId));
        Assert.That(decoded.IsArray, Is.True);
        Assert.That(decoded.Dimensions, Is.EqualTo(dimensions));
        var actual = (UaExpandedNodeId[]?)decoded.Value;
        if (expected == null)
        {
            Assert.That(actual, Is.Null);
            return;
        }
        Assert.That(actual, Has.Length.EqualTo(expected.Length));
        for (var index = 0; index < expected.Length; index++)
        {
            var value = expected[index];
            var normalized = value.NamespaceUri == null ? value : value with { NodeId = CreateLocalIdentity(value.NodeId) };
            Assert.That(actual![index], Is.EqualTo(normalized), $"element {index}");
        }
    }

    /// <summary>URI 覆盖只作用在线上命名空间，读取后规范化的身份仍保存每种标识的完整值。</summary>
    private static UaNodeId CreateLocalIdentity(UaNodeId value)
    {
        return value.Kind switch
        {
            0 => new UaNodeId(value.NumericIdentifier),
            1 => new UaNodeId(value.StringIdentifier!),
            UaNodeId.GuidKind => new UaNodeId(value.GuidIdentifier),
            _ => new UaNodeId(value.OpaqueIdentifier.Span)
        };
    }

    /// <summary>实际 AliasNameVerbose 字段通过生成器写入，后继字符串表与节点身份不被预留覆盖。</summary>
    [Test]
    public void GeneratedAliasReferencesPreserveFollowingFields()
    {
        var values = CreateValues(99);
        var model = new AliasNameVerboseDataType
        {
            AliasName = new UaQualifiedName(BusinessNamespaceIndex, "产线"),
            ReferencedNodes = values,
            ServerUris = new[] { "urn:first", "urn:second" },
            AliasNameCategoryId = UaNodeIds.ObjectsFolder
        };
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        model.Encode(ref writer);
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        var decoded = UaProtocolCodec.ReadAliasNameVerboseDataType(ref reader);
        reader.EnsureEnd();
        Assert.That(decoded.AliasName, Is.EqualTo(model.AliasName));
        Assert.That(decoded.ReferencedNodes, Has.Length.EqualTo(values.Length));
        for (var index = 0; index < values.Length; index++)
        {
            var value = values[index];
            var expected = value.NamespaceUri == null ? value : value with { NodeId = CreateLocalIdentity(value.NodeId) };
            Assert.That(decoded.ReferencedNodes![index], Is.EqualTo(expected), $"element {index}");
        }
        Assert.That(decoded.ServerUris, Is.EqualTo(model.ServerUris));
        Assert.That(decoded.AliasNameCategoryId, Is.EqualTo(model.AliasNameCategoryId));
    }

    /// <summary>坏字段、非法代理项和消息预算仍在同一元素失败，已提交的完整字段保持不变。</summary>
    [TestCase("message")]
    [TestCase("identifier-length")]
    [TestCase("identifier-utf8")]
    [TestCase("uri-length")]
    [TestCase("uri-utf8")]
    [TestCase("opaque-length")]
    public void FailuresKeepSequentialPrefix(string kind)
    {
        var values = new UaExpandedNodeId[64];
        Array.Fill(values, new UaExpandedNodeId(UaNodeIds.Server, "urn:x", uint.MaxValue));
        values[40] = kind switch
        {
            "identifier-length" => new UaExpandedNodeId(new UaNodeId(new string('a', 33)), "urn:x"),
            "identifier-utf8" => new UaExpandedNodeId(new UaNodeId("\ud800"), "urn:x"),
            "uri-length" => new UaExpandedNodeId(UaNodeIds.Server, new string('a', 33)),
            "uri-utf8" => new UaExpandedNodeId(UaNodeIds.Server, "\ud800"),
            "opaque-length" => new UaExpandedNodeId(new UaNodeId(new byte[33]), "urn:x"),
            _ => values[40]
        };
        var limits = new UaEncodingLimits(kind == "message" ? 257 : 4096, 32);
        var first = new ArrayBufferWriter<byte>();
        var second = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(first, limits);
        var sequential = new UaBinaryWriter(second, limits);
        Exception? error = null;
        Exception? expectedError = null;
        try { writer.WriteExpandedNodeIdArray(values); }
        catch (Exception value) { error = value; }
        try
        {
            sequential.WriteArrayLength(values.Length);
            foreach (var value in values) sequential.WriteExpandedNodeId(value);
        }
        catch (Exception value) { expectedError = value; }
        Assert.That(error, Is.Not.Null);
        Assert.That(error!.GetType(), Is.EqualTo(expectedError!.GetType()));
        if (error is UaException protocol && expectedError is UaException expectedProtocol)
            Assert.That(protocol.StatusCode, Is.EqualTo(expectedProtocol.StatusCode));
        Assert.That(first.WrittenSpan.ToArray(), Is.EqualTo(second.WrittenSpan.ToArray()));
        Assert.That(writer.WrittenCount, Is.EqualTo(sequential.WrittenCount));
        writer.WriteByte(0);
        sequential.WriteByte(0);
        Assert.That(first.WrittenSpan.ToArray(), Is.EqualTo(second.WrittenSpan.ToArray()));
    }

    /// <summary>数组数量越界在写入长度前失败，不能先申请大正文或提交任何前缀。</summary>
    [Test]
    public void ArrayQuotaRejectsBeforeWritingLength()
    {
        var values = CreateValues(32);
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output, new UaEncodingLimits(maxArrayLength: 31));
        UaException? failure = null;
        try { writer.WriteExpandedNodeIdArray(values); }
        catch (UaException error) { failure = error; }
        Assert.That(failure?.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(writer.WrittenCount, Is.Zero);
        Assert.That(output.WrittenCount, Is.Zero);
    }

    /// <summary>固定 ByteBlock 继续逐字段申请，在容量不足时保留相同前缀和可继续写入的位置。</summary>
    [Test]
    public void FixedByteBlockKeepsSequentialFailurePosition()
    {
        var values = CreateValues(99);
        using var first = new ByteBlock(new byte[257]);
        using var second = new ByteBlock(new byte[257]);
        first.Reset();
        second.Reset();
        var writer = new UaBinaryWriter(first);
        var sequential = new UaBinaryWriter(second);
        Exception? error = null;
        Exception? expectedError = null;
        try { writer.WriteExpandedNodeIdArray(values); }
        catch (Exception value) { error = value; }
        try
        {
            sequential.WriteArrayLength(values.Length);
            foreach (var value in values) sequential.WriteExpandedNodeId(value);
        }
        catch (Exception value) { expectedError = value; }
        Assert.That(error, Is.TypeOf<NotSupportedException>());
        Assert.That(expectedError, Is.TypeOf<NotSupportedException>());
        Assert.That(first.Span.ToArray(), Is.EqualTo(second.Span.ToArray()));
        Assert.That(writer.WrittenCount, Is.EqualTo(sequential.WrittenCount));
        writer.WriteByte(0);
        sequential.WriteByte(0);
        Assert.That(first.Span.ToArray(), Is.EqualTo(second.Span.ToArray()));
    }

    /// <summary>自定义 ByteBlock 容量申请序列保持逐项合同，不能跳过分配器的既有行为。</summary>
    [Test]
    public void CustomByteBlockKeepsCapacityRequests()
    {
        var values = CreateValues(1024);
        var firstRequests = new List<int>();
        var secondRequests = new List<int>();
        using var first = new ByteBlock(1024, size => { firstRequests.Add(size); return new byte[size]; }, static _ => { });
        using var second = new ByteBlock(1024, size => { secondRequests.Add(size); return new byte[size]; }, static _ => { });
        var writer = new UaBinaryWriter(first);
        var sequential = new UaBinaryWriter(second);
        writer.WriteExpandedNodeIdArray(values);
        sequential.WriteArrayLength(values.Length);
        foreach (var value in values) sequential.WriteExpandedNodeId(value);
        Assert.That(firstRequests, Is.EqualTo(secondRequests));
        Assert.That(first.Span.ToArray(), Is.EqualTo(second.Span.ToArray()));
    }

    /// <summary>非连续输出每次提交后都会破坏旧区域，数组编码不能保存前一次借用的 Span。</summary>
    [Test]
    public void SegmentedWriterKeepsOwnedOutput()
    {
        var values = CreateValues(99);
        using var first = new SegmentedByteWriter();
        using var second = new SegmentedByteWriter();
        var writer = new UaBinaryWriter(first);
        var sequential = new UaBinaryWriter(second);
        writer.WriteExpandedNodeIdArray(values);
        sequential.WriteArrayLength(values.Length);
        foreach (var value in values) sequential.WriteExpandedNodeId(value);
        Assert.That(first.ToArray(), Is.EqualTo(second.ToArray()));
    }
}
