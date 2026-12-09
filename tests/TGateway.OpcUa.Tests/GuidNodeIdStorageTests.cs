using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>跨消息复用 GUID 身份时，完整值、有限保留量和公开对象所有权必须同时成立。</summary>
public sealed class GuidNodeIdStorageTests
{
    /// <summary>解码器最多保留五百一十二个 GUID 身份，持续变化的远端输入不能扩大容量。</summary>
    private const int MaximumRetainedIdentities = 512;

    /// <summary>独立读取器重复消费同一 GUID 时，不应每次重新分配 GUID 和节点装箱。</summary>
    [Test]
    [NonParallelizable]
    public void RepeatedIdentityAcrossReadersAvoidsBoxing()
    {
        const int count = 4096;
        const long allocationBudget = 1024;
        var expected = new UaNodeId(Identifier(17), ushort.MaxValue);
        var wire = Encode(expected);
        for (var index = 0; index < 32; index++) _ = Decode(wire);
        var before = GC.GetAllocatedBytesForCurrentThread();
        long sum = 0;
        for (var index = 0; index < count; index++)
            sum += ((UaNodeId)Decode(wire).Value!).GuidIdentifier.GetHashCode();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(sum, Is.EqualTo(count * (long)expected.GuidIdentifier.GetHashCode()));
        Assert.That(allocated, Is.LessThanOrEqualTo(allocationBudget));
    }

    /// <summary>槽位不断淘汰且命名空间变化时，旧值仍可保留，输入破坏和截断不能污染完整身份。</summary>
    [Test]
    public void EvictionAndNamespacesKeepIndependentValues()
    {
        const int count = MaximumRetainedIdentities * 4;
        var retained = new UaVariant[count];
        for (var index = 0; index < count; index++)
        {
            var wire = Encode(new UaNodeId(Identifier(index), (ushort)(index % 3)));
            retained[index] = Decode(wire);
            Array.Clear(wire);
        }
        for (var index = 0; index < count; index++)
            Assert.That(retained[index].Value, Is.EqualTo(new UaNodeId(Identifier(index), (ushort)(index % 3))));
        var valid = Encode(new UaNodeId(Identifier(17), ushort.MaxValue));
        _ = Decode(valid);
        for (var removed = 1; removed <= 16; removed++)
            Assert.That(Assert.Throws<UaException>(() => Decode(valid[..^removed]))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Decode(valid).Value, Is.EqualTo(new UaNodeId(Identifier(17), ushort.MaxValue)));
    }

    /// <summary>并行读取具有大量相同槽位的身份，完整 GUID 与命名空间都参与命中判定。</summary>
    [Test]
    public void ConcurrentReadersDoNotPublishAnotherIdentity()
    {
        const int workers = 8, iterations = 2048;
        var wire = new byte[workers][];
        var expected = new UaNodeId[workers];
        for (var worker = 0; worker < workers; worker++)
        {
            expected[worker] = new UaNodeId(Identifier(worker * MaximumRetainedIdentities), (ushort)(worker % 2));
            wire[worker] = Encode(expected[worker]);
        }
        Parallel.For(0, workers, worker =>
        {
            for (var iteration = 0; iteration < iterations; iteration++)
                if ((UaNodeId)Decode(wire[worker]).Value! != expected[worker])
                    throw new InvalidOperationException("A concurrent GUID node identity was replaced.");
        });
    }

    /// <summary>持续不同身份最多留下固定容量的不可变对象，缓存不保留输入字节或全部历史值。</summary>
    [Test]
    [NonParallelizable]
    public void RetainedIdentitiesStayBounded()
    {
        var references = PopulateIdentities();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var retained = 0;
        foreach (var reference in references)
            if (reference.IsAlive) retained++;
        Assert.That(retained, Is.InRange(0, MaximumRetainedIdentities));
        GC.KeepAlive(references);
    }

    /// <summary>普通构造始终保留调用方的 GUID 节点装箱，解码缓存不替换已有公开对象。</summary>
    [Test]
    public void ExplicitObjectStorageRetainsCallerIdentity()
    {
        object expected = new UaNodeId(Identifier(17), ushort.MaxValue);
        _ = Decode(Encode((UaNodeId)expected));
        var actual = new UaVariant(UaBuiltInType.NodeId, expected);
        Assert.That(actual.Value, Is.SameAs(expected));
    }

    /// <summary>全位变化且跨固定表容量的输入只保留 GUID 载体，完整读取后即使输入清空仍可恢复所有身份。</summary>
    [Test]
    [NonParallelizable]
    public void RandomGuidVariantsRetainOneCarrierPerNode()
    {
        const int count = MaximumRetainedIdentities * 8;
        var random = new Random(83741);
        var bytes = new byte[16];
        var expected = new UaNodeId[count];
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        for (var index = 0; index < count; index++)
        {
            random.NextBytes(bytes);
            expected[index] = new UaNodeId(new Guid(bytes), (ushort)(index % 3));
            writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, expected[index]));
        }

        var wire = buffer.WrittenSpan.ToArray();
        var retained = new UaVariant[count];
        var reader = new UaBinaryReader(wire);
        for (var index = 0; index < count; index++) retained[index] = reader.ReadVariant();
        reader.EnsureEnd();
        reader = new UaBinaryReader(wire);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < count; index++) retained[index] = reader.ReadVariant();
        reader.EnsureEnd();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Clear(wire);
        Assert.That(allocated, Is.LessThanOrEqualTo(count * 32L + 1024));
        for (var index = 0; index < count; index++)
            Assert.That(retained[index].Value, Is.EqualTo(expected[index]));
    }

    /// <summary>类型化和对象入口交付同一完整身份，显式对象、近期槽淘汰与非节点输入都按实际形态处理。</summary>
    [Test]
    public void TypedNodeIdMatchesOwnedObjectAndEncodings()
    {
        var guid = Guid.Parse("cb9551af-ef90-4ddf-b3ef-10a8c39cf791");
        var context = new UaTextEncodingContext([UaBinarySchema.UaNamespaceUri, "urn:guid:typed"]);
        UaNodeId[] nodes = [new UaNodeId(guid, 1), new UaNodeId(guid), new UaNodeId(uint.MaxValue),
            new UaNodeId("node", 1), new UaNodeId(new byte[] { 0, 4, 255 }, 1), new UaNodeId(Guid.Empty, 1)];
        foreach (var id in nodes)
        {
            var wire = Encode(id);
            var scalar = Decode(wire);
            Array.Clear(wire);
            var explicitScalar = new UaVariant(UaBuiltInType.NodeId, id);
            Assert.That(scalar.GetNodeId(), Is.EqualTo(id));
            Assert.That(scalar, Is.EqualTo(explicitScalar));
            Assert.That(scalar.GetHashCode(), Is.EqualTo(explicitScalar.GetHashCode()));
            Assert.That(scalar.Equals(new UaVariant(UaBuiltInType.NodeId, "invalid")), Is.False);
            Assert.That(new UaVariant(UaBuiltInType.NodeId, "invalid").Equals(scalar), Is.False);
            Assert.That(UaJsonEncoding.DecodeVariant(UaJsonEncoding.EncodeVariant(scalar, context), context).GetNodeId(), Is.EqualTo(id));
            Assert.That(UaXmlEncoding.DecodeVariant(UaXmlEncoding.EncodeVariant(scalar, context), context).GetNodeId(), Is.EqualTo(id));
        }
        Assert.Throws<InvalidCastException>(() => UaVariant.FromUInt32(3).GetNodeId());
        Assert.Throws<InvalidCastException>(() => new UaVariant(UaBuiltInType.NodeId, nodes, true).GetNodeId());
    }

    /// <summary>弱引用在独立栈帧中建立，回收时不会因最后一个局部变量延长节点寿命。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] PopulateIdentities()
    {
        var references = new WeakReference[MaximumRetainedIdentities * 8];
        for (var index = 0; index < references.Length; index++)
            references[index] = new WeakReference(Decode(Encode(new UaNodeId(Identifier(index), ushort.MaxValue))).Value!);
        return references;
    }

    /// <summary>固定 GUID 的全部字段参与身份，首字段变化为测试提供大量不同节点。</summary>
    private static Guid Identifier(int value) => new(value, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10);

    /// <summary>公开编码器提供完整节点标量，构造成本位于分配窗口之外。</summary>
    private static byte[] Encode(UaNodeId node)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, node));
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>新读取器通过原有 Variant 对象入口交付身份，必须消费完整正文。</summary>
    private static UaVariant Decode(byte[] wire)
    {
        var reader = new UaBinaryReader(wire);
        var value = reader.ReadVariant();
        reader.EnsureEnd();
        return value;
    }
}
