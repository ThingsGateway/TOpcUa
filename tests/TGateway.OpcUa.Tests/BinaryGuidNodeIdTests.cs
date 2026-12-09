using System;
using System.Buffers;
using System.Runtime.CompilerServices;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// GUID 节点在批量 Variant 中保持完整身份，近期复用只减少不可变载体的重复分配。
/// </summary>
public sealed class BinaryGuidNodeIdTests
{
    /// <summary>
    /// 单节点、两个节点及相同 GUID 的不同命名空间都只能保留有限个 GUID 载体。
    /// </summary>
    [TestCase("Repeated")]
    [TestCase("Alternating")]
    [TestCase("Namespace")]
    [TestCase("Empty")]
    [NonParallelizable]
    public void RepeatedGuidNodesStayWithinResultAllocation(string shape)
    {
        const int count = 4096;
        const long allocationBudget = count * 16L + 4096;
        var first = new UaNodeId(shape == "Empty" ? Guid.Empty : Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), 1);
        var second = shape switch
        {
            "Alternating" => new UaNodeId(Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100"), 1),
            "Namespace" => new UaNodeId(first.GuidIdentifier, ushort.MaxValue),
            _ => first
        };
        var nodes = new UaNodeId[count];
        for (var index = 0; index < nodes.Length; index++)
            nodes[index] = index % 2 == 0 ? first : second;
        var bytes = Encode(nodes);
        _ = Decode(bytes);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = Decode(bytes);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Clear(bytes);
        for (var index = 0; index < actual.Length; index++)
        {
            Assert.That(actual[index].Type, Is.EqualTo(UaBuiltInType.NodeId));
            Assert.That(actual[index].IsArray, Is.False);
            Assert.That((UaNodeId)actual[index].Value!, Is.EqualTo(nodes[index]));
        }
        Assert.That(allocated, Is.LessThanOrEqualTo(allocationBudget), $"GUID node decoding allocated {allocated} bytes.");
    }

    /// <summary>
    /// 超出两个近期节点的顺序、不同类型和命名空间必须保持全部身份，不能把近似值当作命中。
    /// </summary>
    [Test]
    public void CacheEvictionAndMixedKindsPreserveEveryIdentifier()
    {
        var first = new UaNodeId(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), 1);
        var second = new UaNodeId(Guid.Parse("00112233-4455-6677-8899-aabbccddee00"), 1);
        var third = new UaNodeId(first.GuidIdentifier, ushort.MaxValue);
        UaNodeId[] nodes = [first, second, third, first, UaNodeIds.BaseEventType,
            new UaNodeId("00112233-4455-6677-8899-aabbccddeeff", 1), second, third, first];
        var bytes = Encode(nodes);
        var values = Decode(bytes);
        Array.Clear(bytes);
        for (var index = 0; index < values.Length; index++)
            Assert.That((UaNodeId)values[index].Value!, Is.EqualTo(nodes[index]));
    }

    /// <summary>
    /// 最近出现的 GUID 仍须完整读取后续正文，不能因相同前缀而接受截断输入。
    /// </summary>
    [TestCase(1)]
    [TestCase(8)]
    [TestCase(16)]
    public void TruncatedRepeatedGuidIsRejected(int missingBytes)
    {
        var node = new UaNodeId(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), ushort.MaxValue);
        var bytes = Encode(node, node);
        Assert.That(Assert.Throws<UaException>(() => Decode(bytes[..^missingBytes]))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>普通及扩展节点数组只为最终自有数组和两个近期 GUID 载体分配，分段输入保持相同预算。</summary>
    [TestCase(false, false, "Repeated")]
    [TestCase(false, true, "Alternating")]
    [TestCase(false, false, "Namespace")]
    [TestCase(false, true, "Empty")]
    [TestCase(true, false, "Repeated")]
    [TestCase(true, true, "Alternating")]
    [TestCase(true, false, "Namespace")]
    [TestCase(true, true, "Empty")]
    [NonParallelizable]
    public void GuidArraysKeepOnlyOwnedResultsAndRecentIdentifiers(bool expanded, bool segmented, string shape)
    {
        const int count = 4096;
        var first = new UaNodeId(shape == "Empty" ? Guid.Empty : Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), 1);
        var second = shape switch
        {
            "Alternating" => new UaNodeId(Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100"), 1),
            "Namespace" => new UaNodeId(first.GuidIdentifier, ushort.MaxValue),
            _ => first
        };
        var nodes = new UaNodeId[count];
        var expandedNodes = new UaExpandedNodeId[count];
        for (var index = 0; index < count; index++)
        {
            nodes[index] = index % 2 == 0 ? first : second;
            expandedNodes[index] = new UaExpandedNodeId(nodes[index], null, (uint)(index % 3));
        }
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteVariant(expanded ? new UaVariant(UaBuiltInType.ExpandedNodeId, expandedNodes, true)
            : new UaVariant(UaBuiltInType.NodeId, nodes, true));
        var wire = output.WrittenSpan.ToArray();
        _ = DecodeArray(wire, segmented);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = DecodeArray(wire, segmented);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Clear(wire);
        var elementSize = expanded ? Unsafe.SizeOf<UaExpandedNodeId>() : Unsafe.SizeOf<UaNodeId>();
        var allocationBudget = count * (long)elementSize + 4096;
        Assert.That(actual.Type, Is.EqualTo(expanded ? UaBuiltInType.ExpandedNodeId : UaBuiltInType.NodeId));
        Assert.That(actual.IsArray, Is.True);
        Assert.That(actual.Value, Is.EqualTo(expanded ? (object)expandedNodes : nodes));
        Assert.That(allocated, Is.LessThanOrEqualTo(allocationBudget), $"GUID array decoding allocated {allocated} bytes.");
    }

    /// <summary>跨越近期容量的 GUID 和命名空间必须逐项保真，URI 与服务器索引不参与 GUID 载体复用。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ExpandedGuidArraysPreserveDistinctIdentitiesAndRouting(bool segmented)
    {
        var nodes = new UaExpandedNodeId[257];
        for (var index = 0; index < nodes.Length; index++)
            nodes[index] = new UaExpandedNodeId(new UaNodeId(new Guid(index, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10),
                (ushort)(index % 3)), index % 2 == 0 ? "urn:guid:remote" : null, (uint)(index % 5));
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteVariant(new UaVariant(UaBuiltInType.ExpandedNodeId, nodes, true));
        var wire = output.WrittenSpan.ToArray();
        var decoded = (UaExpandedNodeId[])DecodeArray(wire, segmented).Value!;
        Array.Clear(wire);
        for (var index = 0; index < nodes.Length; index++)
        {
            var expected = nodes[index];
            if (expected.NamespaceUri != null)
                expected = expected with { NodeId = new UaNodeId(expected.NodeId.GuidIdentifier) };
            Assert.That(decoded[index], Is.EqualTo(expected));
        }
    }

    /// <summary>已命中的 GUID 仍完整读取后继节点，截断不能从近期结果恢复出伪造的完整值。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void TruncatedGuidArrayIsRejected(bool expanded)
    {
        var node = new UaNodeId(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), ushort.MaxValue);
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteVariant(expanded
            ? new UaVariant(UaBuiltInType.ExpandedNodeId, new[] { new UaExpandedNodeId(node), new UaExpandedNodeId(node) }, true)
            : new UaVariant(UaBuiltInType.NodeId, new[] { node, node }, true));
        var truncated = output.WrittenSpan[..^1].ToArray();
        Assert.That(Assert.Throws<UaException>(() => DecodeArray(truncated, false))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>长串唯一节点后仍须恢复重复身份复用，且缓存中的 GUID 不能覆盖新阶段的命名空间。</summary>
    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public void RepeatedPhaseAfterUniqueNodesRestoresBoundedAllocation(bool expanded)
    {
        const int prefixCount = 257;
        const int repeatedCount = 4096;
        var first = new UaNodeId(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), 1);
        var second = new UaNodeId(first.GuidIdentifier, ushort.MaxValue);
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        for (var index = 0; index < prefixCount + repeatedCount; index++)
        {
            var node = index < prefixCount
                ? new UaNodeId(new Guid(index, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10), 1)
                : index % 2 == 0 ? first : second;
            if (expanded) writer.WriteExpandedNodeId(new UaExpandedNodeId(node, ServerIndex: 3));
            else writer.WriteNodeId(node);
        }
        var reader = new UaBinaryReader(output.WrittenSpan);
        for (var index = 0; index < prefixCount; index++)
        {
            if (expanded) _ = reader.ReadExpandedNodeId();
            else _ = reader.ReadNodeId();
        }
        var values = new UaNodeId[repeatedCount];
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < repeatedCount; index++)
            values[index] = expanded ? reader.ReadExpandedNodeId().NodeId : reader.ReadNodeId();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        reader.EnsureEnd();
        for (var index = 0; index < values.Length; index++)
            Assert.That(values[index], Is.EqualTo((index + prefixCount) % 2 == 0 ? first : second));
        Assert.That(allocated, Is.LessThanOrEqualTo(4096), $"Repeated phase allocated {allocated} bytes.");
    }

    /// <summary>合并读取只适用于完整连续正文，任意截断处仍保留头和已完整命名空间的消费位置。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void TruncatedGuidBodyKeepsFieldPosition(bool expanded)
    {
        var node = new UaNodeId(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), ushort.MaxValue);
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        if (expanded) writer.WriteExpandedNodeId(new UaExpandedNodeId(node));
        else writer.WriteNodeId(node);
        for (var length = 1; length < output.WrittenCount; length++)
        {
            var reader = new UaBinaryReader(output.WrittenSpan[..length]);
            uint? status = null;
            try
            {
                if (expanded) _ = reader.ReadExpandedNodeId();
                else _ = reader.ReadNodeId();
            }
            catch (UaException error) { status = error.StatusCode; }
            Assert.That(status, Is.EqualTo(UaStatusCodes.BadDecodingError), $"length {length}");
            Assert.That(reader.Position, Is.EqualTo(length < 3 ? 1 : 3), $"length {length}");
        }
    }

    /// <summary>第二槽命中必须提升为最近身份，A、B、A、C 交错流只为被淘汰的 B 和 C 重新分配载体。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    [NonParallelizable]
    public void InterleavedNodesPromoteMostRecentIdentity(bool json, bool expanded)
    {
        const int count = 4096;
        var first = new UaNodeId(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), 1);
        var second = new UaNodeId(Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100"), 1);
        var third = new UaNodeId(Guid.Parse("01234567-89ab-cdef-0123-456789abcdef"), 1);
        var nodes = new UaNodeId[count];
        var expandedNodes = new UaExpandedNodeId[count];
        for (var index = 0; index < count; index++)
        {
            nodes[index] = (index % 4) switch { 1 => second, 3 => third, _ => first };
            expandedNodes[index] = new UaExpandedNodeId(nodes[index]);
        }
        var expected = new UaVariant(expanded ? UaBuiltInType.ExpandedNodeId : UaBuiltInType.NodeId,
            expanded ? (object)expandedNodes : nodes, true);
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, "urn:guid:interleaved" });
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteVariant(expected);
        var wire = json ? UaJsonEncoding.EncodeVariant(expected, context,
            options: UaJsonEncodingOptions.Compact with { ForceNamespaceUri = false }) : output.WrittenSpan.ToArray();
        _ = json ? UaJsonEncoding.DecodeVariant(wire, context) : DecodeArray(wire, false);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = json ? UaJsonEncoding.DecodeVariant(wire, context) : DecodeArray(wire, false);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Clear(wire);
        Assert.That(actual.Type, Is.EqualTo(expected.Type));
        Assert.That(actual.IsArray, Is.True);
        Assert.That(actual.Value, Is.EqualTo(expected.Value));
        var elementBytes = expanded ? Unsafe.SizeOf<UaExpandedNodeId>() : Unsafe.SizeOf<UaNodeId>();
        var budget = count * (long)elementBytes + (count / 2 + 1L) * 32 + 256;
        Assert.That(allocated, Is.LessThanOrEqualTo(budget), $"Interleaved GUID decoding allocated {allocated} bytes.");
    }

    /// <summary>同一公开 Variant 数组入口覆盖连续内存与真实分段读取，并确认消费完整正文。</summary>
    private static UaVariant DecodeArray(byte[] wire, bool segmented)
    {
        var reader = new UaBinaryReader(wire);
        if (segmented)
        {
            var first = new UaMessageSegment(wire.AsMemory(0, 12), 0);
            var last = first.Append(wire.AsMemory(12));
            reader = new UaBinaryReader(new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length));
        }
        var result = reader.ReadVariant();
        reader.EnsureEnd();
        return result;
    }

    /// <summary>
    /// 标准写入器准备独占输入，所有构造成本均位于解码计量窗口之外。
    /// </summary>
    private static byte[] Encode(params UaNodeId[] nodes)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteArrayLength(nodes.Length);
        foreach (var node in nodes)
            writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, node));
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// 经真实 Variant 解码入口返回完整自有数组，并拒绝未消费的正文。
    /// </summary>
    private static UaVariant[] Decode(byte[] bytes)
    {
        var reader = new UaBinaryReader(bytes);
        var values = new UaVariant[reader.ReadArrayLength()];
        for (var index = 0; index < values.Length; index++)
            values[index] = reader.ReadVariant();
        reader.EnsureEnd();
        return values;
    }
}
