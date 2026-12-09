using System;
using System.Buffers;
using System.Threading.Tasks;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>数值节点的不可变装箱可跨消息复用，槽位冲突及并发不能改变完整节点身份。</summary>
public sealed class NumericNodeIdStorageTests
{
    /// <summary>用固定步长构造大量槽位冲突，完整编号仍必须保持独立身份。</summary>
    private const uint IdentityStride = 64;

    /// <summary>反复创建独立读取器消费同一事件类型，计量不包含输入和断言，不再逐消息装箱。</summary>
    [Test]
    [NonParallelizable]
    public void RepeatedNumericIdentityAcrossReadersAvoidsBoxing()
    {
        const int count = 4096;
        const long allocationBudget = 1024;
        var expected = UaNodeIds.BaseEventType;
        var bytes = Encode(expected);
        for (var index = 0; index < 32; index++) _ = Decode(bytes);
        var before = GC.GetAllocatedBytesForCurrentThread();
        long sum = 0;
        for (var index = 0; index < count; index++) sum += Decode(bytes).NumericIdentifier;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(sum, Is.EqualTo(count * (long)expected.NumericIdentifier));
        Assert.That(allocated, Is.LessThanOrEqualTo(allocationBudget));
    }

    /// <summary>完整编号和命名空间都参与命中判定，截断仍经原读取器报错，旧返回值不会被淘汰覆盖。</summary>
    [Test]
    public void CollisionsAndNamespaceChangesKeepIndependentValues()
    {
        const int count = 257;
        var values = new UaVariant[count];
        for (var index = 0; index < count; index++)
        {
            var expected = new UaNodeId(checked(uint.MaxValue - (uint)index * IdentityStride), (ushort)(index % 3));
            var reader = new UaBinaryReader(Encode(expected));
            values[index] = reader.ReadVariant();
            reader.EnsureEnd();
        }
        for (var index = 0; index < count; index++)
            Assert.That(values[index].Value,
                Is.EqualTo(new UaNodeId(checked(uint.MaxValue - (uint)index * IdentityStride), (ushort)(index % 3))));
        var truncated = Encode(new UaNodeId(uint.MaxValue, ushort.MaxValue))[..^1];
        Assert.That(Assert.Throws<UaException>(() => Decode(truncated))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>并发消息命中和替换同一有限槽位时，每个返回装箱始终属于该次完整解码的身份。</summary>
    [Test]
    public void ConcurrentReadersDoNotPublishAnotherIdentity()
    {
        const int workers = 8, iterations = 2048;
        var bytes = new byte[workers][];
        var expected = new UaNodeId[workers];
        for (var worker = 0; worker < workers; worker++)
        {
            expected[worker] = new UaNodeId(checked(uint.MaxValue - (uint)worker * IdentityStride), ushort.MaxValue);
            bytes[worker] = Encode(expected[worker]);
        }
        Parallel.For(0, workers, worker =>
        {
            for (var iteration = 0; iteration < iterations; iteration++)
                if (Decode(bytes[worker]) != expected[worker])
                    throw new InvalidOperationException("A concurrent numeric node identity was replaced.");
        });
    }

    /// <summary>通用构造继续保留调用方提供的装箱身份，不经解码专属缓存改写对象。</summary>
    [Test]
    public void ExplicitObjectStorageRetainsCallerIdentity()
    {
        object expected = UaNodeIds.BaseEventType;
        var value = new UaVariant(UaBuiltInType.NodeId, expected);
        Assert.That(value.Value, Is.SameAs(expected));
        Assert.That(Decode(Encode((UaNodeId)expected)), Is.EqualTo(expected));
    }

    /// <summary>由公开编码器构造完整节点标量线格式。</summary>
    private static byte[] Encode(UaNodeId node)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, node));
        return output.WrittenSpan.ToArray();
    }

    /// <summary>独立读取器完整消费节点，再从公开对象入口取出不可变节点值。</summary>
    private static UaNodeId Decode(byte[] bytes)
    {
        var reader = new UaBinaryReader(bytes);
        var value = (UaNodeId)reader.ReadVariant().Value!;
        reader.EnsureEnd();
        return value;
    }
}
