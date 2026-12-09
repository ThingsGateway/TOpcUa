using System;
using System.Buffers.Binary;
using System.Threading.Tasks;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>验证动态结构编码的正文所有权、异常恢复和并发隔离。</summary>
public sealed class DynamicEncodingBufferTests
{
    /// <summary>后续编码与输入修改都不能覆盖已交给调用方的正文。</summary>
    [TestCase(24)]
    [TestCase(1016)]
    [TestCase(131072)]
    public void EncodedBodiesRemainIndependentAfterFurtherEncodes(int length)
    {
        var (registry, descriptor) = CreateRegistry();
        var payload = new byte[length];
        payload.AsSpan().Fill(0x41);
        var value = new UaStructureValue(descriptor) { [0] = 17, [1] = payload };
        var first = registry.Encode(value);
        payload.AsSpan().Fill(0x62);
        value[0] = 29;
        var second = registry.Encode(value);
        Assert.That(first.Body, Is.Not.SameAs(second.Body));
        Assert.That(BinaryPrimitives.ReadInt32LittleEndian(first.Body), Is.EqualTo(17));
        Assert.That(BinaryPrimitives.ReadInt32LittleEndian(second.Body), Is.EqualTo(29));
        Assert.That(first.Body!.AsSpan(8).IndexOfAnyExcept((byte)0x41), Is.EqualTo(-1));
        Assert.That(second.Body!.AsSpan(8).IndexOfAnyExcept((byte)0x62), Is.EqualTo(-1));
    }

    /// <summary>写入前缀后类型或配额失败，后继请求仍需得到完整且精确的独占正文。</summary>
    [Test]
    public void FailedEncodesDoNotContaminateFollowingResults()
    {
        var (registry, descriptor) = CreateRegistry();
        var value = new UaStructureValue(descriptor) { [0] = 123, [1] = "invalid" };
        Assert.That(Assert.Throws<UaException>(() => registry.Encode(value))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        value[1] = new byte[2048];
        Assert.That(Assert.Throws<UaException>(() => registry.Encode(value, new UaEncodingLimits(maxByteStringLength: 16)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        value[0] = 7;
        value[1] = new byte[] { 3, 9 };
        var result = registry.Encode(value);
        Assert.That(result.Body, Is.EqualTo(new byte[] { 7, 0, 0, 0, 2, 0, 0, 0, 3, 9 }));
        Assert.That(registry.Decode(result)![1], Is.EqualTo(new byte[] { 3, 9 }));
    }

    /// <summary>共享注册表的并发编码必须各自拥有正文，保留的结果不能被其他线程复用覆盖。</summary>
    [Test]
    public void ConcurrentEncodesRetainEveryDistinctBody()
    {
        var (registry, descriptor) = CreateRegistry();
        var bodies = new byte[512][];
        Parallel.For(0, bodies.Length, index =>
        {
            var payload = new byte[64];
            payload.AsSpan().Fill((byte)index);
            var value = new UaStructureValue(descriptor) { [0] = index, [1] = payload };
            bodies[index] = registry.Encode(value).Body!;
        });
        for (var index = 0; index < bodies.Length; index++)
        {
            Assert.That(BinaryPrimitives.ReadInt32LittleEndian(bodies[index]), Is.EqualTo(index));
            Assert.That(bodies[index].Length, Is.EqualTo(72));
            Assert.That(bodies[index].AsSpan(8).IndexOfAnyExcept((byte)index), Is.EqualTo(-1));
        }
    }

    /// <summary>通过公开描述器注册真实字段计划，测试不修改编码器内部状态。</summary>
    private static (UaComplexTypeRegistry Registry, UaTypeDescriptor Descriptor) CreateRegistry()
    {
        var descriptor = new UaTypeDescriptor(new UaNodeId("DynamicBuffer", 2), new UaNodeId("DynamicBuffer.Binary", 2), "DynamicBuffer", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Number", UaNodeIds.Int32), new UaFieldDescriptor("Payload", UaNodeIds.ByteString) });
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { descriptor });
        return (registry, descriptor);
    }
}
