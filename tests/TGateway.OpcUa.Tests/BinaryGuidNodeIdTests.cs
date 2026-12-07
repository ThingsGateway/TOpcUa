using System;
using System.Buffers;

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
