using System;
using System.Buffers;
using System.Runtime.InteropServices;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 验证事件字段中的重复节点身份保持值语义、独占字节存储及有界解码成本。
/// </summary>
public sealed class BinaryNodeIdDecodingTests
{
    /// <summary>
    /// 重复类型与来源节点的批量解码只需返回数组及少量稳定身份，防止逐字段重新装箱。
    /// </summary>
    [Test]
    [NonParallelizable]
    public void RepeatedEventNodeIdsRemainWithinAllocationBudget()
    {
        const int count = 4096;
        const long maximumAllocatedBytes = count * 16L + 4096;
        var type = UaNodeIds.BaseEventType;
        var source = new UaNodeId("History.Events", ushort.MaxValue);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteArrayLength(count);
        for (var index = 0; index < count; index++)
            writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, index % 2 == 0 ? type : source));
        var bytes = buffer.WrittenSpan.ToArray();
        _ = Decode(bytes);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var values = Decode(bytes);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Clear(bytes);
        for (var index = 0; index < count; index++)
        {
            Assert.That(values[index].Type, Is.EqualTo(UaBuiltInType.NodeId));
            Assert.That(values[index].IsArray, Is.False);
            Assert.That((UaNodeId)values[index].Value!, Is.EqualTo(index % 2 == 0 ? type : source));
        }
        Assert.That(allocated, Is.LessThanOrEqualTo(maximumAllocatedBytes), $"NodeId decoding allocated {allocated} bytes.");
        GC.KeepAlive(values);
    }

    /// <summary>
    /// 相同文本、数值和命名空间的不同组合不能因近期身份复用而相互混淆。
    /// </summary>
    [Test]
    public void NodeKindNamespaceAndCompleteIdentifierRemainDistinct()
    {
        var guid = new Guid("090E04E1-1AB0-432F-B0F9-2812E32D8974");
        UaNodeId[] nodes = [UaNodeIds.BaseEventType, new UaNodeId(uint.MaxValue, ushort.MaxValue),
            new UaNodeId("123", 1), new UaNodeId(123, 1), new UaNodeId("123", 2),
            new UaNodeId("节点😀", 1), new UaNodeId(guid, 1), new UaNodeId(guid, 2),
            new UaNodeId(new byte[] { 1, 2, 3 }, 1), new UaNodeId(new byte[] { 1, 2, 4 }, 1)];
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteArrayLength(nodes.Length * 2);
        foreach (var node in nodes)
        {
            writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, node));
            writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, node));
        }
        var bytes = buffer.WrittenSpan.ToArray();
        var actual = Decode(bytes);
        Array.Clear(bytes);
        for (var index = 0; index < actual.Length; index++)
            Assert.That((UaNodeId)actual[index].Value!, Is.EqualTo(nodes[index / 2]));
    }

    /// <summary>
    /// 不透明节点的每次解码仍拥有独立字节，不能因值相同而共享可提取的底层数组。
    /// </summary>
    [Test]
    public void RepeatedOpaqueNodesKeepIndependentByteStorage()
    {
        var node = new UaNodeId(new byte[] { 1, 2, 3 }, 1);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteArrayLength(2);
        writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, node));
        writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, node));
        var values = Decode(buffer.WrittenSpan.ToArray());
        var first = (UaNodeId)values[0].Value!;
        var second = (UaNodeId)values[1].Value!;
        Assert.That(MemoryMarshal.TryGetArray(first.OpaqueIdentifier, out var storage), Is.True);
        storage.Array![storage.Offset] = 9;
        Assert.That(first.OpaqueIdentifier.Span[0], Is.EqualTo(9));
        Assert.That(second.OpaqueIdentifier.Span[0], Is.EqualTo(1));
        Assert.That(node.OpaqueIdentifier.Span[0], Is.EqualTo(1));
    }

    /// <summary>
    /// 已解码的重复节点仍逐次校验实际字节，后续截断不能直接返回先前的身份。
    /// </summary>
    [Test]
    public void TruncatedRepeatedNodeIsRejected()
    {
        var node = new UaNodeId(uint.MaxValue, ushort.MaxValue);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteArrayLength(2);
        writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, node));
        writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, node));
        var bytes = buffer.WrittenSpan[..^1].ToArray();
        Assert.That(Assert.Throws<UaException>(() => Decode(bytes))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>
    /// 身份复用不得降低每个文本字段的原有逻辑预算，第三次出现仍可被消息配额拒绝。
    /// </summary>
    [Test]
    public void RepeatedStringNodeIdsStillConsumeTheOriginalAllocationQuota()
    {
        const string identifier = "Name.Value";
        var node = new UaNodeId(identifier, 1);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        for (var index = 0; index < 3; index++) writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, node));
        var reader = new UaBinaryReader(buffer.WrittenSpan, new UaEncodingLimits(maxMessageLength: buffer.WrittenCount,
            maxByteStringLength: identifier.Length));
        Assert.That((UaNodeId)reader.ReadVariant().Value!, Is.EqualTo(node));
        Assert.That((UaNodeId)reader.ReadVariant().Value!, Is.EqualTo(node));
        uint? rejected = null;
        try { reader.ReadVariant(); }
        catch (UaException exception) { rejected = exception.StatusCode; }
        Assert.That(rejected, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>
    /// 通过公共 Variant 解码路径返回独占结果，计量窗口不包含输入构造及断言。
    /// </summary>
    private static UaVariant[] Decode(byte[] bytes)
    {
        var reader = new UaBinaryReader(bytes);
        var values = new UaVariant[reader.ReadArrayLength()];
        for (var index = 0; index < values.Length; index++) values[index] = reader.ReadVariant();
        reader.EnsureEnd();
        return values;
    }
}
