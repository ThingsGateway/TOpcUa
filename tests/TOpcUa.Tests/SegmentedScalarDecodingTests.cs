using System;
using System.Buffers;
using System.Buffers.Binary;

using NUnit.Framework;

namespace TOpcUa.Tests;

/// <summary>固定宽度标量跨段解码保持完整位模式、消费位置和无中间数组的内存预算。</summary>
public sealed class SegmentedScalarDecodingTests
{
    /// <summary>空段、首段内偏移、段尾与零字节读取交错时，剩余长度和标量位置仍保持一致。</summary>
    [Test]
    public void EmptySegmentsAndPartialReadsKeepTheExactPosition()
    {
        const byte prefix = 17;
        var bytes = new byte[1 + sizeof(short) + sizeof(int) + sizeof(long)];
        bytes[0] = prefix;
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(1), short.MinValue);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1 + sizeof(short)), int.MaxValue);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(1 + sizeof(short) + sizeof(int)), long.MinValue);
        var first = new UaMessageSegment(ReadOnlyMemory<byte>.Empty, 0);
        var last = first.Append(bytes.AsMemory(0, 3)).Append(ReadOnlyMemory<byte>.Empty)
            .Append(bytes.AsMemory(3, 1)).Append(ReadOnlyMemory<byte>.Empty)
            .Append(bytes.AsMemory(4, bytes.Length - 4)).Append(ReadOnlyMemory<byte>.Empty);
        var reader = new UaBinaryReader(new ReadOnlySequence<byte>(first, 0, last, 0));
        Assert.That(reader.ReadRaw(0).Length, Is.Zero);
        Assert.That(reader.ReadByte(), Is.EqualTo(prefix));
        Assert.That(reader.Position, Is.EqualTo(1));
        Assert.That(reader.Remaining, Is.EqualTo(bytes.Length - 1));
        Assert.That(reader.ReadInt16(), Is.EqualTo(short.MinValue));
        Assert.That(reader.ReadRaw(0).Length, Is.Zero);
        Assert.That(reader.ReadInt32(), Is.EqualTo(int.MaxValue));
        Assert.That(reader.ReadInt64(), Is.EqualTo(long.MinValue));
        Assert.That(reader.Position, Is.EqualTo(bytes.Length));
        Assert.That(reader.Remaining, Is.Zero);
        Assert.That(reader.ReadRaw(0).Length, Is.Zero);
        reader.EnsureEnd();
    }

    /// <summary>字段起点位于首段中间时，截断失败不得消耗余下字节或改变下一次读取。</summary>
    [Test]
    public void TruncatedFieldAfterPrefixKeepsUnreadBytes()
    {
        var bytes = new byte[] { 11, 22, 33, 44, 55 };
        var reader = new UaBinaryReader(Segment(bytes, 3));
        Assert.That(reader.ReadByte(), Is.EqualTo(bytes[0]));
        uint? status = null;
        try { reader.ReadInt64(); }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(reader.Position, Is.EqualTo(1));
        Assert.That(reader.Remaining, Is.EqualTo(bytes.Length - 1));
        Assert.That(reader.ReadInt32(), Is.EqualTo(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(1))));
        reader.EnsureEnd();
    }

    /// <summary>黄金字节独立于生产写入器，覆盖有符号边界、浮点负零、日期零值和GUID字节序。</summary>
    private static byte[] GoldenBytes(string shape) => Convert.FromHexString(shape switch
    {
        "Int16" => "0080",
        "UInt16" => "FFFF",
        "Int32" => "00000080",
        "UInt32" => "FFFFFFFF",
        "Int64" => "0000000000000080",
        "UInt64" => "FFFFFFFFFFFFFFFF",
        "Float" => "00000080",
        "Double" => "0000000000000080",
        "DateTime" => "0000000000000000",
        "Guid" => "33221100554477668899AABBCCDDEEFF",
        _ => throw new ArgumentException("Unknown scalar shape.", nameof(shape))
    });

    /// <summary>黄金字段逐元素校验后统计热态分配，限制跨段读取不为每个标量创建临时数组。</summary>
    [TestCase("Int16")]
    [TestCase("UInt16")]
    [TestCase("Int32")]
    [TestCase("UInt32")]
    [TestCase("Int64")]
    [TestCase("UInt64")]
    [TestCase("Float")]
    [TestCase("Double")]
    [TestCase("DateTime")]
    [TestCase("Guid")]
    [NonParallelizable]
    public void FragmentedScalarsAvoidIntermediateArrays(string shape)
    {
        const int count = 256;
        const int warmupIterations = 64;
        const int allocationBudget = 128;
        var field = GoldenBytes(shape);
        var bytes = new byte[field.Length * count];
        for (var index = 0; index < count; index++) field.CopyTo(bytes, index * field.Length);
        var sequence = Segment(bytes, 1);
        var reader = new UaBinaryReader(sequence);
        var expected = ExpectedValue(shape);
        for (var index = 0; index < count; index++) Assert.That(ReadValue(ref reader, shape), Is.EqualTo(expected));
        reader.EnsureEnd();
        Assert.That(reader.Position, Is.EqualTo(bytes.Length));
        for (var index = 0; index < warmupIterations; index++) _ = Consume(sequence, shape, count);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = Consume(sequence, shape, count);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(actual, Is.EqualTo(unchecked(expected * count)));
        Assert.That(allocated, Is.LessThanOrEqualTo(allocationBudget));
    }

    /// <summary>截断的完整字段不消费任何字节，错误状态与连续输入保持一致。</summary>
    [TestCase("Int16")]
    [TestCase("UInt16")]
    [TestCase("Int32")]
    [TestCase("UInt32")]
    [TestCase("Int64")]
    [TestCase("UInt64")]
    [TestCase("Float")]
    [TestCase("Double")]
    [TestCase("DateTime")]
    [TestCase("Guid")]
    public void TruncatedScalarsDoNotAdvanceTheReader(string shape)
    {
        var field = GoldenBytes(shape);
        for (var length = 0; length < field.Length; length++)
        {
            var reader = new UaBinaryReader(Segment(field.AsMemory(0, length), 1));
            uint? status = null;
            try { _ = ReadValue(ref reader, shape); }
            catch (UaException exception) { status = exception.StatusCode; }
            Assert.That(status, Is.EqualTo(UaStatusCodes.BadDecodingError));
            Assert.That(reader.Position, Is.Zero);
            Assert.That(reader.Remaining, Is.EqualTo(length));
        }
    }

    /// <summary>每个分段边界均保留GUID全部字节和浮点特殊值的原始负号及NaN负载。</summary>
    [TestCase(1)]
    [TestCase(3)]
    [TestCase(7)]
    [TestCase(15)]
    public void FloatingPointAndGuidBitsSurviveSegmentBoundaries(int segmentLength)
    {
        var bits = new ulong[] { 0, 1UL << 63, 0x7ff0000000000000, 0xfff0000000000000, 0x7ff8000012345678 };
        foreach (var value in bits)
        {
            var bytes = new byte[sizeof(ulong)];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
            var reader = new UaBinaryReader(Segment(bytes, segmentLength));
            Assert.That(unchecked((ulong)BitConverter.DoubleToInt64Bits(reader.ReadDouble())), Is.EqualTo(value));
            reader.EnsureEnd();
        }
        var guidReader = new UaBinaryReader(Segment(GoldenBytes("Guid"), segmentLength));
        Assert.That(guidReader.ReadGuid(), Is.EqualTo(new Guid("00112233-4455-6677-8899-aabbccddeeff")));
        guidReader.EnsureEnd();
    }

    /// <summary>各标量的预期值明确来自黄金字节，不调用生产解码器构造断言。</summary>
    private static long ExpectedValue(string shape) => shape switch
    {
        "Int16" => short.MinValue,
        "UInt16" => ushort.MaxValue,
        "Int32" => int.MinValue,
        "UInt32" => uint.MaxValue,
        "Int64" or "Double" => long.MinValue,
        "UInt64" => -1,
        "Float" => int.MinValue,
        "DateTime" => 0,
        "Guid" => new Guid("00112233-4455-6677-8899-aabbccddeeff").GetHashCode(),
        _ => throw new ArgumentException("Unknown scalar shape.", nameof(shape))
    };

    /// <summary>热态窗口只累计无装箱值，不把断言、测试数据和分段节点创建算入读取分配。</summary>
    private static long Consume(ReadOnlySequence<byte> sequence, string shape, int count)
    {
        var reader = new UaBinaryReader(sequence);
        long result = 0;
        for (var index = 0; index < count; index++) result = unchecked(result + ReadValue(ref reader, shape));
        reader.EnsureEnd();
        return result;
    }

    /// <summary>调用对应公开标量入口，浮点按位消费，避免值相等性掩盖负零或NaN负载变化。</summary>
    private static long ReadValue(ref UaBinaryReader reader, string shape) => shape switch
    {
        "Int16" => reader.ReadInt16(),
        "UInt16" => reader.ReadUInt16(),
        "Int32" => reader.ReadInt32(),
        "UInt32" => reader.ReadUInt32(),
        "Int64" => reader.ReadInt64(),
        "UInt64" => unchecked((long)reader.ReadUInt64()),
        "Float" => BitConverter.SingleToInt32Bits(reader.ReadFloat()),
        "Double" => BitConverter.DoubleToInt64Bits(reader.ReadDouble()),
        "DateTime" => reader.ReadDateTime().Ticks,
        "Guid" => reader.ReadGuid().GetHashCode(),
        _ => throw new ArgumentException("Unknown scalar shape.", nameof(shape))
    };

    /// <summary>节点仅借用固定测试输入，空输入也保留可供读取器检查的合法序列。</summary>
    private static ReadOnlySequence<byte> Segment(ReadOnlyMemory<byte> bytes, int segmentLength)
    {
        var first = new UaMessageSegment(bytes[..Math.Min(segmentLength, bytes.Length)], 0);
        var last = first;
        for (var offset = first.Memory.Length; offset < bytes.Length; offset += segmentLength)
            last = last.Append(bytes.Slice(offset, Math.Min(segmentLength, bytes.Length - offset)));
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }
}
