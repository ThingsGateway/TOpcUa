using System;
using System.Buffers;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 用独立线字节向量验证 NodeId 宽度切换与标识身份。
/// </summary>
public sealed class NodeIdCodecTests
{
    /// <summary>
    /// 覆盖最短编码切换前、切换点和最大无符号编号，避免双方同错的往返测试。
    /// </summary>
    [TestCase(0u, (ushort)0, "0000", TestName = "NumericWidths_Null")]
    [TestCase(255u, (ushort)0, "00FF", TestName = "NumericWidths_TwoByteBoundary")]
    [TestCase(256u, (ushort)0, "01000001", TestName = "NumericWidths_FourByteStart")]
    [TestCase(65535u, (ushort)255, "01FFFFFF", TestName = "NumericWidths_FourByteBoundary")]
    [TestCase(65536u, (ushort)255, "02FF0000000100", TestName = "NumericWidths_FullIdentifierStart")]
    [TestCase(1u, (ushort)256, "02000101000000", TestName = "NumericWidths_FullNamespaceStart")]
    [TestCase(uint.MaxValue, ushort.MaxValue, "02FFFFFFFFFFFF", TestName = "NumericWidths_UnsignedMaximum")]
    public void NumericWidthsHaveCanonicalWireEncoding(uint identifier, ushort ns, string hex)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteNodeId(new UaNodeId(identifier, ns));
        Assert.That(Convert.ToHexString(buffer.WrittenSpan), Is.EqualTo(hex));
        var reader = new UaBinaryReader(Convert.FromHexString(hex));
        Assert.That(reader.ReadNodeId(), Is.EqualTo(new UaNodeId(identifier, ns)));
        Assert.That(reader.Remaining, Is.Zero);
    }

    /// <summary>
    /// 验证文本中分号保留、GUID 字节序及字节标识不借用外部数组。
    /// </summary>
    [Test]
    public void StringGuidOpaqueRoundTrip()
    {
        var opaque = new byte[] { 1, 2, 255 };
        var node = new UaNodeId(opaque.AsSpan(), 3);
        opaque[0] = 8;
        var values = new[]
        {
            UaNodeId.Parse("ns=2;s=a;b;c"),
            new UaNodeId(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), 2),
            node
        };
        foreach (var value in values)
        {
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new UaBinaryWriter(buffer);
            writer.WriteNodeId(value);
            var reader = new UaBinaryReader(buffer.WrittenSpan);
            Assert.That(reader.ReadNodeId(), Is.EqualTo(value));
            Assert.That(UaNodeId.Parse(value.ToString()), Is.EqualTo(value));
        }
        Assert.That(node.OpaqueIdentifier.ToArray(), Is.EqualTo(new byte[] { 1, 2, 255 }));
        var guidBuffer = new ArrayBufferWriter<byte>();
        var guidWriter = new UaBinaryWriter(guidBuffer);
        guidWriter.WriteNodeId(values[1]);
        Assert.That(Convert.ToHexString(guidBuffer.WrittenSpan), Is.EqualTo("04020033221100554477668899AABBCCDDEEFF"));
    }

    /// <summary>
    /// URI 与服务器位必须编码在 NodeId 头中，URI 使在线命名空间索引归零。
    /// </summary>
    [Test]
    public void ExpandedIdentifierCarriesUriAndServer()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteExpandedNodeId(new UaExpandedNodeId(new UaNodeId(7, 9), "urn:x", 3));
        Assert.That(Convert.ToHexString(buffer.WrittenSpan), Is.EqualTo("C0070500000075726E3A7803000000"));
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        Assert.That(reader.ReadExpandedNodeId(), Is.EqualTo(new UaExpandedNodeId(UaNodeIds.UInt32, "urn:x", 3)));
    }
}
