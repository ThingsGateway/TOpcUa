using System;
using System.Buffers;
using System.Runtime.InteropServices;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>不透明节点只取得一份最终存储，仍保留外部输入隔离、独立结果及全部长度配额。</summary>
public sealed class OpaqueNodeIdDecodingTests
{
    /// <summary>标准 Binary 不透明标识头，后接命名空间和有符号 ByteString 长度。</summary>
    private const byte OpaqueEncoding = 5;

    /// <summary>前缀、正文和最后一字节处的分段均不得改变标识或保留可改写输入。</summary>
    [TestCase(1)]
    [TestCase(4)]
    [TestCase(32)]
    [TestCase(8192)]
    [TestCase(65542)]
    public void SegmentedOpaqueIdentityKeepsOwnedBytes(int split)
    {
        var input = new byte[65536];
        for (var index = 0; index < input.Length; index++) input[index] = (byte)(index * 31 + 7);
        var expected = new UaNodeId(input, ushort.MaxValue);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteNodeId(expected);
        var wire = buffer.WrittenSpan.ToArray();
        var sequence = Split(wire, split);
        var reader = new UaBinaryReader(sequence);
        var actual = reader.ReadNodeId();
        reader.EnsureEnd();
        Assert.That(reader.Position, Is.EqualTo(wire.Length));
        Array.Clear(input);
        Array.Clear(wire);
        Assert.That(actual, Is.EqualTo(expected));
        Assert.That(actual.Kind, Is.EqualTo(UaNodeId.OpaqueKind));
        Assert.That(actual.NamespaceIndex, Is.EqualTo(ushort.MaxValue));
    }

    /// <summary>两个相同不透明结果仍分别拥有独占数组，修改其中一个不能污染另一个或原节点。</summary>
    [Test]
    public void SegmentedRepeatedOpaqueNodesKeepIndependentStorage()
    {
        var expected = new UaNodeId(new byte[] { 1, 2, 3, 4 }, 1);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteNodeId(expected);
        writer.WriteNodeId(expected);
        var reader = new UaBinaryReader(Split(buffer.WrittenSpan.ToArray(), 9));
        var first = reader.ReadNodeId();
        var second = reader.ReadNodeId();
        reader.EnsureEnd();
        Assert.That(MemoryMarshal.TryGetArray(first.OpaqueIdentifier, out var storage), Is.True);
        storage.Array![storage.Offset] = 9;
        Assert.That(first, Is.Not.EqualTo(expected));
        Assert.That(second, Is.EqualTo(expected));
        Assert.That(expected.OpaqueIdentifier.Span[0], Is.EqualTo(1));
    }

    /// <summary>负一及零长度仍归一到不透明空值，不能丢失非零命名空间或标识种类。</summary>
    [TestCase(-1, (ushort)0)]
    [TestCase(0, (ushort)0)]
    [TestCase(-1, ushort.MaxValue)]
    [TestCase(0, ushort.MaxValue)]
    public void NullAndEmptyOpaqueBodiesRetainIdentity(int length, ushort namespaceIndex)
    {
        var wire = EncodeHeader(length, namespaceIndex);
        var reader = new UaBinaryReader(Split(wire, 4));
        var value = reader.ReadNodeId();
        reader.EnsureEnd();
        Assert.That(value.Kind, Is.EqualTo(UaNodeId.OpaqueKind));
        Assert.That(value.NamespaceIndex, Is.EqualTo(namespaceIndex));
        Assert.That(value.OpaqueIdentifier.IsEmpty, Is.True);
        Assert.That(value.IsNull, Is.EqualTo(namespaceIndex == 0));
    }

    /// <summary>非法负长度和截断正文在连续及跨段路径上返回相同协议错误。</summary>
    [TestCase(-2, false)]
    [TestCase(-2, true)]
    [TestCase(int.MinValue, false)]
    [TestCase(int.MinValue, true)]
    [TestCase(4096, false)]
    [TestCase(4096, true)]
    public void InvalidOpaqueLengthIsRejected(int length, bool segmented)
    {
        var wire = EncodeHeader(length, ushort.MaxValue);
        AssertStatus(wire, segmented, null, 0, UaStatusCodes.BadDecodingError);
    }

    /// <summary>复用ByteString解码后，字段上限及已消耗的消息分配预算仍逐次执行。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void OpaqueIdentityPreservesFieldAndMessageQuotas(bool segmented)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteNodeId(new UaNodeId(new byte[32], 1));
        var wire = buffer.WrittenSpan.ToArray();
        AssertStatus(wire, segmented, new UaEncodingLimits(64, 31), 0, UaStatusCodes.BadDecodingError);
        AssertStatus(wire, segmented, new UaEncodingLimits(64, 32), 33, UaStatusCodes.BadEncodingLimitsExceeded);
    }

    /// <summary>跨段正文只允许最终数组的成本，防止再次引入等长中间复制。</summary>
    [Test]
    [NonParallelizable]
    public void SegmentedOpaqueBodyAllocatesOneOwnedArray()
    {
        const int length = 65536;
        const int operations = 16;
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteNodeId(new UaNodeId(new byte[length], 1));
        var sequence = Split(buffer.WrittenSpan.ToArray(), 32);
        _ = DecodeRepeated(sequence, 1);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var checksum = DecodeRepeated(sequence, operations);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(checksum, Is.EqualTo(operations * length));
        Assert.That(allocated, Is.InRange((long)operations * length, (long)operations * (length + 64)));
    }

    /// <summary>只保留大小校验值，使测量包含每个独立结果且不受断言框架分配干扰。</summary>
    private static int DecodeRepeated(ReadOnlySequence<byte> sequence, int operations)
    {
        var checksum = 0;
        for (var index = 0; index < operations; index++)
        {
            var reader = new UaBinaryReader(sequence);
            checksum += reader.ReadNodeId().OpaqueIdentifier.Length;
            reader.EnsureEnd();
        }
        return checksum;
    }

    /// <summary>只编码待验证的协议头，声明长度与实际剩余字节独立。</summary>
    private static byte[] EncodeHeader(int length, ushort namespaceIndex)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteByte(OpaqueEncoding);
        writer.WriteUInt16(namespaceIndex);
        writer.WriteInt32(length);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>已有消息段包装同一可变源数组，覆写源可验证解码器是否真正取得所有权。</summary>
    private static ReadOnlySequence<byte> Split(byte[] wire, int offset)
    {
        var first = new UaMessageSegment(wire.AsMemory(0, offset), 0);
        var last = first.Append(wire.AsMemory(offset));
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    /// <summary>按真实读取器入口消耗预算并捕获状态码，不依赖异常文案或反射。</summary>
    private static void AssertStatus(byte[] wire, bool segmented, UaEncodingLimits? limits, int usedBudget, uint status)
    {
        try
        {
            var reader = segmented ? new UaBinaryReader(Split(wire, 4), limits) : new UaBinaryReader(wire, limits);
            reader.ClaimAllocation(usedBudget);
            _ = reader.ReadNodeId();
            Assert.Fail("Expected an opaque NodeId decoding failure.");
        }
        catch (UaException exception)
        {
            Assert.That(exception.StatusCode, Is.EqualTo(status));
        }
    }
}
