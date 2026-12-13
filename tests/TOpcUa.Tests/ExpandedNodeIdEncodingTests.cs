using System;
using System.Buffers;

using NUnit.Framework;

namespace TOpcUa.Tests;

/// <summary>
/// 独立线向量覆盖绝对身份的命名空间覆盖、标识宽度和编码失败后的继续使用。
/// </summary>
public sealed class ExpandedNodeIdEncodingTests
{
    /// <summary>
    /// 绝对身份在 NodeId 头中声明后续命名空间 URI。
    /// </summary>
    private const byte NamespaceUriFlag = 128;

    /// <summary>
    /// 远端服务器身份在 NodeId 头中声明后续服务器索引。
    /// </summary>
    private const byte ServerIndexFlag = 64;

    /// <summary>
    /// URI 只覆盖线上索引，数值宽度和各标识内容遵循黄金向量，原值仍可独立编码。
    /// </summary>
    [TestCase("ns=257;i=255", "020101FF000000", "00FF", TestName = "ExpandedNodeId_TwoByteAfterNamespaceOverride")]
    [TestCase("ns=257;i=256", "02010100010000", "01000001", TestName = "ExpandedNodeId_FourByteStartAfterNamespaceOverride")]
    [TestCase("ns=255;i=65535", "01FFFFFF", "0100FFFF", TestName = "ExpandedNodeId_FourByteBoundary")]
    [TestCase("ns=256;i=65536", "02000100000100", "02000000000100", TestName = "ExpandedNodeId_FullWidthAfterNamespaceOverride")]
    [TestCase("ns=257;s=a;b", "03010103000000613B62", "03000003000000613B62", TestName = "ExpandedNodeId_StringNamespaceOverride")]
    [TestCase("ns=257;g=00112233-4455-6677-8899-aabbccddeeff", "04010133221100554477668899AABBCCDDEEFF", "04000033221100554477668899AABBCCDDEEFF", TestName = "ExpandedNodeId_GuidNamespaceOverride")]
    [TestCase("ns=257;b=AQL/", "050101030000000102FF", "050000030000000102FF", TestName = "ExpandedNodeId_OpaqueNamespaceOverride")]
    public void ExpandedIdentifiersPreserveGoldenWireAndOriginalNamespace(string identity, string localHex, string absoluteHex)
    {
        var node = UaNodeId.Parse(identity);
        foreach (var uri in new string?[] { null, string.Empty, "urn:x" })
            foreach (var server in new[] { 0u, uint.MaxValue })
            {
                var bodyHex = uri == null ? localHex : absoluteHex;
                var header = Convert.ToByte(bodyHex[..2], 16);
                header |= (byte)((uri != null ? NamespaceUriFlag : 0) | (server != 0 ? ServerIndexFlag : 0));
                var uriHex = uri == null ? string.Empty : uri.Length == 0 ? "00000000" : "0500000075726E3A78";
                var serverHex = server == 0 ? string.Empty : "FFFFFFFF";
                var expected = Convert.FromHexString(header.ToString("X2") + bodyHex[2..] + uriHex + serverHex + localHex);
                var expanded = new UaExpandedNodeId(node, uri, server);
                var output = new ArrayBufferWriter<byte>();
                var writer = new UaBinaryWriter(output);
                writer.WriteExpandedNodeId(expanded);
                writer.WriteNodeId(node);
                Assert.That(output.WrittenSpan.ToArray(), Is.EqualTo(expected));
                Assert.That(writer.WrittenCount, Is.EqualTo(expected.Length));
                using var segmented = new SegmentedByteWriter();
                var segmentedWriter = new UaBinaryWriter(segmented);
                segmentedWriter.WriteExpandedNodeId(expanded);
                segmentedWriter.WriteNodeId(node);
                Assert.That(segmented.ToArray(), Is.EqualTo(expected));
                Assert.That(segmentedWriter.WrittenCount, Is.EqualTo(expected.Length));
                var reader = new UaBinaryReader(expected);
                var expectedNode = uri == null ? node : UaNodeId.Parse(identity[(identity.IndexOf(';') + 1)..]);
                Assert.That(reader.ReadExpandedNodeId(), Is.EqualTo(new UaExpandedNodeId(expectedNode, uri, server)));
                Assert.That(reader.ReadNodeId(), Is.EqualTo(node));
                reader.EnsureEnd();
                Assert.That(expanded.NodeId, Is.EqualTo(UaNodeId.Parse(identity)));
            }
    }

    /// <summary>
    /// 标识、URI 和服务器各字段的预算失败都保留完整前缀，后继写入仍使用准确的剩余额度。
    /// </summary>
    [TestCase("ns=257;g=00112233-4455-6677-8899-aabbccddeeff", "C4000033221100554477668899AABBCCDDEEFF0500000075726E3A78FFFFFFFF", new int[] { 1, 3, 19, 23, 28, 32 }, TestName = "ExpandedNodeId_GuidMessageLimitPrefixes")]
    [TestCase("ns=257;b=AQL/", "C50000030000000102FF0500000075726E3A78FFFFFFFF", new int[] { 1, 3, 7, 10, 14, 19, 23 }, TestName = "ExpandedNodeId_OpaqueMessageLimitPrefixes")]
    public void ExpandedIdentifierLimitsPreserveCompleteFieldPrefixes(string identity, string hex, int[] boundaries)
    {
        var expected = Convert.FromHexString(hex);
        var value = new UaExpandedNodeId(UaNodeId.Parse(identity), "urn:x", uint.MaxValue);
        for (var available = 0; available <= expected.Length; available++)
        {
            using var output = new SegmentedByteWriter();
            var writer = new UaBinaryWriter(output, new UaEncodingLimits(sizeof(ulong) + available, 5));
            writer.WriteUInt64(0);
            UaException? failure = null;
            try
            {
                writer.WriteExpandedNodeId(value);
            }
            catch (UaException error)
            {
                failure = error;
            }
            var committed = 0;
            foreach (var boundary in boundaries)
            {
                if (boundary <= available)
                {
                    committed = boundary;
                }
            }
            Assert.That(failure?.StatusCode, Is.EqualTo(available == expected.Length ? (uint?)null : UaStatusCodes.BadEncodingLimitsExceeded), $"budget: {available}");
            Assert.That(writer.WrittenCount, Is.EqualTo(sizeof(ulong) + committed), $"budget: {available}");
            Assert.That(output.ToArray().AsSpan(sizeof(ulong)).ToArray(), Is.EqualTo(expected.AsSpan(0, committed).ToArray()), $"budget: {available}");
            writer.WriteRaw(new byte[available - committed]);
            Assert.That(writer.WrittenCount, Is.EqualTo(sizeof(ulong) + available));
            Assert.That(output.ToArray().Length, Is.EqualTo(sizeof(ulong) + available));
        }
    }
}
