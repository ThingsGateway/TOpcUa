using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>GUID 首字段与共享后缀仍构成完整身份，批量节点不扩大值布局或依赖输入存储。</summary>
public sealed class GuidNodeIdSuffixTests
{
    /// <summary>超过全局身份容量的连续新节点只为公开节点对象分配，不再逐项复制相同后缀。</summary>
    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public void StreamingGuidsReuseOnlyTheImmutableSuffix(bool variant)
    {
        const int count = 4096;
        Assert.That(Unsafe.SizeOf<UaNodeId>(), Is.EqualTo(16));
        Assert.That(Unsafe.SizeOf<UaVariant>(), Is.EqualTo(16));
        var expected = CreateNodes(count, false);
        var bytes = Encode(expected, variant);
        var retained = new UaNodeId[count];
        Read(bytes, variant, retained);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Read(bytes, variant, retained);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Clear(bytes);
        var budget = variant ? count * 32L + 1024 : 1024;
        Assert.That(allocated, Is.LessThanOrEqualTo(budget));
        Assert.That(retained, Is.EqualTo(expected));
        for (var index = 0; index < retained.Length; index++)
            Assert.That(retained[index].NumericIdentifier, Is.Zero);
    }

    /// <summary>首字段和后缀各位变化后仍能独立编码、解析、比较和查字典，旧节点不会被新节点覆盖。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void AllGuidBitsRemainPartOfIdentity(bool variant, bool segmented)
    {
        var expected = CreateNodes(129, true);
        var bytes = Encode(expected, variant);
        var actual = new UaNodeId[expected.Length];
        Read(bytes, variant, actual, segmented);
        Array.Clear(bytes);
        var map = new Dictionary<UaNodeId, int>();
        for (var index = 0; index < actual.Length; index++) map.Add(actual[index], index);
        for (var index = 0; index < actual.Length; index++)
        {
            Assert.That(actual[index], Is.EqualTo(expected[index]));
            Assert.That(actual[index].GetHashCode(), Is.EqualTo(expected[index].GetHashCode()));
            Assert.That(UaNodeId.Parse(actual[index].ToString()), Is.EqualTo(expected[index]));
            Assert.That(map[expected[index]], Is.EqualTo(index));
        }
        Assert.That(Encode(actual, variant), Is.EqualTo(Encode(expected, variant)));
    }

    /// <summary>各消息只含一个变化 GUID 且刻意碰撞同槽，旧公开对象保留时仍只需要新的节点装箱。</summary>
    [Test]
    [NonParallelizable]
    public void SingleValueMessagesRetainTheirOwnPrefix()
    {
        const int count = 2048;
        var expected = new UaNodeId[count];
        var messages = new byte[count][];
        var retained = new UaVariant[count];
        for (var index = 0; index < count; index++)
        {
            var identifier = new Guid(index * 512, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10);
            expected[index] = new UaNodeId(identifier, ushort.MaxValue);
            messages[index] = Encode([expected[index]], true);
        }
        for (var index = 0; index < count; index++)
        {
            var reader = new UaBinaryReader(messages[index]);
            retained[index] = reader.ReadVariant();
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < count; index++)
        {
            var reader = new UaBinaryReader(messages[index]);
            retained[index] = reader.ReadVariant();
            reader.EnsureEnd();
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        for (var index = 0; index < count; index++) Array.Clear(messages[index]);
        Assert.That(allocated, Is.LessThanOrEqualTo(count * 32L + 1024));
        for (var index = 0; index < count; index++)
        {
            Assert.That(retained[index].Value, Is.EqualTo(expected[index]));
            Assert.That(((UaNodeId)retained[index].Value!).GuidIdentifier,
                Is.EqualTo(new Guid(index * 512, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10)));
        }
    }

    /// <summary>已共享后缀的节点再次经过三种公开数组编码，全部位仍独立保留并允许输入立即清空。</summary>
    [TestCase("Binary")]
    [TestCase("Json")]
    [TestCase("Xml")]
    public void SharedSuffixValuesRoundTripAcrossEncodings(string encoding)
    {
        var expected = CreateNodes(129, true);
        var shared = new UaNodeId[expected.Length];
        Read(Encode(expected, false), false, shared);
        var value = new UaVariant(UaBuiltInType.NodeId, shared, true);
        var context = new UaTextEncodingContext([UaBinarySchema.UaNamespaceUri, "urn:guid:one", "urn:guid:two"]);
        byte[] bytes;
        UaVariant decoded;
        if (encoding == "Json")
        {
            bytes = UaJsonEncoding.EncodeVariant(value, context);
            decoded = UaJsonEncoding.DecodeVariant(bytes, context);
        }
        else if (encoding == "Xml")
        {
            bytes = UaXmlEncoding.EncodeVariant(value, context);
            decoded = UaXmlEncoding.DecodeVariant(bytes, context);
        }
        else
        {
            var output = new ArrayBufferWriter<byte>();
            var writer = new UaBinaryWriter(output);
            writer.WriteVariant(value);
            bytes = output.WrittenSpan.ToArray();
            var reader = new UaBinaryReader(bytes);
            decoded = reader.ReadVariant();
            reader.EnsureEnd();
        }
        Array.Clear(bytes);
        Assert.That(decoded.Type, Is.EqualTo(UaBuiltInType.NodeId));
        Assert.That(decoded.IsArray, Is.True);
        Assert.That(decoded.Value, Is.TypeOf<UaNodeId[]>());
        Assert.That((UaNodeId[])decoded.Value!, Is.EqualTo(expected));
    }

    /// <summary>全零后缀由空与非空首字段复用时，仅零命名空间中的完整空 GUID 具有空节点语义。</summary>
    [Test]
    public void EmptyGuidUsesAllBitsAndNamespace()
    {
        UaNodeId[] expected = [new(Guid.Empty), new(new Guid(1, 0, 0, new byte[8])),
            new(new Guid(0, 1, 0, new byte[8])), new(Guid.Empty, 1), new(Guid.Empty)];
        var actual = new UaNodeId[expected.Length];
        Read(Encode(expected, true), true, actual);
        Assert.That(actual, Is.EqualTo(expected));
        for (var index = 0; index < actual.Length; index++)
            Assert.That(actual[index].IsNull, Is.EqualTo(index is 0 or 4));
    }

    /// <summary>输入在每个 GUID 字节位置截断时，共享后缀不得补齐缺失部分或污染下一条完整消息。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void TruncatedGuidCannotReuseMissingBytes(bool variant)
    {
        var expected = CreateNodes(2, false);
        var bytes = Encode(expected, variant);
        var actual = new UaNodeId[expected.Length];
        for (var missing = 1; missing <= 16; missing++)
        {
            var broken = bytes[..^missing];
            Assert.That(Assert.Throws<UaException>(() => Read(broken, variant, actual))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadDecodingError));
        }
        Read(bytes, variant, actual);
        Assert.That(actual, Is.EqualTo(expected));
    }

    /// <summary>首字段持续变化，另一组输入轮流改变后缀全部位；命名空间独立轮转。</summary>
    private static UaNodeId[] CreateNodes(int count, bool changeSuffix)
    {
        var result = new UaNodeId[count];
        for (var index = 0; index < result.Length; index++)
        {
            var bytes = new byte[16];
            bytes.AsSpan().Fill(0x5a);
            if (changeSuffix)
            {
                if (index != 0) bytes[(index - 1) / 8] ^= (byte)(1 << ((index - 1) % 8));
            }
            else System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes, index);
            var identifier = new Guid(bytes);
            result[index] = new UaNodeId(identifier, (ushort)(index % 3));
            Assert.That(result[index].GuidIdentifier, Is.EqualTo(identifier));
        }
        return result;
    }

    /// <summary>通过正式编码器写入相同完整节点，布局测试不自造协议读取路径。</summary>
    private static byte[] Encode(UaNodeId[] nodes, bool variant)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        foreach (var node in nodes)
            if (variant) writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, node));
            else writer.WriteNodeId(node);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>原有对象入口实际拆箱每个节点，结果保留到读取器和输入失效之后。</summary>
    private static void Read(byte[] bytes, bool variant, UaNodeId[] result, bool segmented = false)
    {
        var reader = new UaBinaryReader(bytes);
        if (segmented)
        {
            var first = new UaMessageSegment(bytes.AsMemory(0, 10), 0);
            var last = first.Append(bytes.AsMemory(10));
            reader = new UaBinaryReader(new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length));
        }
        for (var index = 0; index < result.Length; index++)
            result[index] = variant ? (UaNodeId)reader.ReadVariant().Value! : reader.ReadNodeId();
        reader.EnsureEnd();
    }
}
