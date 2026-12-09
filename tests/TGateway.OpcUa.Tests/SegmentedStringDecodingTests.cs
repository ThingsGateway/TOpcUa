using System;
using System.Buffers;
using System.Text;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>跨段文本保持严格 UTF-8、字段配额及独立字符串，重复值不创建逐段临时解码对象。</summary>
public sealed class SegmentedStringDecodingTests
{
    /// <summary>各分段形态先完成循环预热，再验证长度前缀跨段或落在段尾时不创建中间数组。</summary>
    [TestCase(1)]
    [TestCase(4)]
    [TestCase(7)]
    public void FragmentedLengthPrefixesAvoidTemporaryArrays(int segmentLength)
    {
        const int count = 1024;
        const int warmupIterations = 64;
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        for (var index = 0; index < count; index++) writer.WriteInt32(index);
        var sequence = Segment(output.WrittenMemory, segmentLength);
        for (var index = 0; index < warmupIterations; index++) _ = ReadIntegers(sequence, count);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var sum = ReadIntegers(sequence, count);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(sum, Is.EqualTo((long)count * (count - 1) / 2));
        Assert.That(allocated, Is.Zero);
    }

    /// <summary>短文本与长文本分别经过栈和池化路径，重复及交替名称只保留两个独立字符串。</summary>
    [TestCase("Ascii", 1)]
    [TestCase("Unicode", 7)]
    [TestCase("Alternating", 1)]
    [TestCase("Long", 7)]
    public void RepeatedFragmentedTextAvoidsPerFieldDecoderObjects(string shape, int segmentLength)
    {
        const int count = 256;
        var first = shape == "Ascii" ? "Tag.Value" : shape == "Long" ? new string('温', 300) + "😀" : "设备.温度😀";
        var second = shape == "Alternating" ? "报警.压力🙂" : first;
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        for (var index = 0; index < count; index++) writer.WriteString(index % 2 == 0 ? first : second);
        var bytes = output.WrittenSpan.ToArray();
        var sequence = Segment(bytes, segmentLength);
        var reader = new UaBinaryReader(sequence);
        var actual = new string?[count];
        for (var index = 0; index < count; index++) actual[index] = reader.ReadString();
        reader.EnsureEnd();
        for (var index = 0; index < count; index++) Assert.That(actual[index], Is.EqualTo(index % 2 == 0 ? first : second));
        _ = ReadStrings(sequence, count);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var sum = ReadStrings(sequence, count);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Clear(bytes);
        Assert.That(sum, Is.EqualTo((long)count / 2 * (first.Length + second.Length)));
        Assert.That(actual[0], Is.EqualTo(first));
        Assert.That(actual[^1], Is.EqualTo(second));
        Assert.That(allocated, Is.LessThanOrEqualTo(4096 + (first.Length + second.Length) * 2L));
    }

    /// <summary>多字节正文跨越不同缓冲大小后，长度和后继字段都保持精确，输入改写不能污染结果。</summary>
    [TestCase(85)]
    [TestCase(86)]
    [TestCase(170)]
    [TestCase(171)]
    [TestCase(1024)]
    public void LongFieldsPreserveBoundariesAndOwnership(int characterCount)
    {
        var text = new string('温', characterCount) + "😀\0尾";
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteString(text);
        writer.WriteString(text);
        writer.WriteString("end");
        var bytes = output.WrittenSpan.ToArray();
        var reader = new UaBinaryReader(Segment(bytes, 7));
        var first = reader.ReadString();
        var second = reader.ReadString();
        var last = reader.ReadString();
        reader.EnsureEnd();
        Array.Clear(bytes);
        Assert.That(first, Is.EqualTo(text));
        Assert.That(second, Is.EqualTo(text));
        Assert.That(last, Is.EqualTo("end"));
        Assert.That(reader.Position, Is.EqualTo(bytes.Length));
    }

    /// <summary>缓存候选不能掩盖跨段非法 UTF-8，失败仍消费当前正文并允许读取后继合法字段。</summary>
    [TestCase("E6B8A9F09F")]
    [TestCase("E6B8A9E080AF")]
    [TestCase("E6B8A9EDA080")]
    [TestCase("E6B8A9F4908080")]
    [TestCase("E6B8A980")]
    public void InvalidUtf8PreservesTheFollowingField(string invalidHex)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteString("温温");
        var invalid = Convert.FromHexString(invalidHex);
        writer.WriteByteString(invalid);
        var followingPosition = output.WrittenCount;
        writer.WriteString("after");
        var reader = new UaBinaryReader(Segment(output.WrittenMemory, 1));
        Assert.That(reader.ReadString(), Is.EqualTo("温温"));
        uint? status = null;
        try { reader.ReadString(); }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(reader.Position, Is.EqualTo(followingPosition));
        Assert.That(reader.ReadString(), Is.EqualTo("after"));
        reader.EnsureEnd();
    }

    /// <summary>长非法字段也释放临时存储，不能污染紧随其后的合法正文。</summary>
    [Test]
    public void InvalidLongTextReleasesTemporaryStorage()
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        var invalid = Encoding.UTF8.GetBytes(new string('温', 300));
        invalid[^1] = byte.MaxValue;
        writer.WriteByteString(invalid);
        writer.WriteString("恢复😀");
        var reader = new UaBinaryReader(Segment(output.WrittenMemory, 7));
        uint? status = null;
        try { reader.ReadString(); }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(reader.ReadString(), Is.EqualTo("恢复😀"));
        reader.EnsureEnd();
    }

    /// <summary>重复文本即使命中也按声明字节扣除配额，失败位置停在当前字段长度之后。</summary>
    [TestCase(1)]
    [TestCase(7)]
    public void CachedTextStillConsumesLogicalQuota(int segmentLength)
    {
        const string text = "变量abc";
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        for (var index = 0; index < 3; index++) writer.WriteString(text);
        var reader = new UaBinaryReader(Segment(output.WrittenMemory, segmentLength),
            new UaEncodingLimits(maxMessageLength: output.WrittenCount, maxByteStringLength: output.WrittenCount));
        Assert.That(reader.ReadString(), Is.EqualTo(text));
        Assert.That(reader.ReadString(), Is.EqualTo(text));
        var previousPosition = reader.Position;
        uint? status = null;
        try { reader.ReadString(); }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(reader.Position, Is.EqualTo(previousPosition + sizeof(int)));
    }

    /// <summary>共享输入数组只提供借用视图，创建节点的成本位于解码测量之外。</summary>
    private static ReadOnlySequence<byte> Segment(ReadOnlyMemory<byte> bytes, int length)
    {
        var first = new UaMessageSegment(bytes[..Math.Min(bytes.Length, length)], 0);
        var last = first;
        for (var offset = first.Memory.Length; offset < bytes.Length; offset += length)
            last = last.Append(bytes.Slice(offset, Math.Min(length, bytes.Length - offset)));
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    /// <summary>完整消费整数并校验尾部，分配窗口内不创建断言和格式化文字。</summary>
    private static long ReadIntegers(ReadOnlySequence<byte> sequence, int count)
    {
        var reader = new UaBinaryReader(sequence);
        long sum = 0;
        for (var index = 0; index < count; index++) sum += reader.ReadInt32();
        reader.EnsureEnd();
        return sum;
    }

    /// <summary>完整消费文本长度并校验尾部，测量覆盖实际字符串读取和缓存比较。</summary>
    private static long ReadStrings(ReadOnlySequence<byte> sequence, int count)
    {
        var reader = new UaBinaryReader(sequence);
        long sum = 0;
        for (var index = 0; index < count; index++) sum += reader.ReadString()!.Length;
        reader.EnsureEnd();
        return sum;
    }
}
