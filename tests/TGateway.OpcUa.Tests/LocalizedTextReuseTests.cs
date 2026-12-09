using System;
using System.Buffers;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>消息内少量轮转值复用文本与标量载体，保留严格解码、字段存在状态和独立所有权。</summary>
public sealed class LocalizedTextReuseTests
{
    /// <summary>重复、交替及满容量轮转同时覆盖静态及对象消费，分段输入沿同一生成入口解码。</summary>
    [TestCase(1, false, false)]
    [TestCase(1, false, true)]
    [TestCase(1, true, false)]
    [TestCase(1, true, true)]
    [TestCase(2, false, false)]
    [TestCase(2, false, true)]
    [TestCase(2, true, false)]
    [TestCase(2, true, true)]
    [TestCase(3, false, false)]
    [TestCase(3, false, true)]
    [TestCase(3, true, false)]
    [TestCase(3, true, true)]
    [TestCase(4, false, false)]
    [TestCase(4, false, true)]
    [TestCase(4, true, false)]
    [TestCase(4, true, true)]
    [NonParallelizable]
    public void RepeatedVariantsAvoidPerElementStringsAndBoxes(int distinctCount, bool segmented, bool objectAccess)
    {
        const int count = 768;
        const int warmupIterations = 64;
        const long allocationBudget = 1024;
        var choices = Choices();
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        long expected = 0;
        for (var index = 0; index < count; index++)
        {
            var value = choices[index % distinctCount];
            writer.WriteVariant(UaVariant.FromLocalizedText(value));
            expected += Checksum(value);
        }
        var sequence = Sequence(output.WrittenMemory, segmented);
        for (var index = 0; index < warmupIterations; index++) _ = Consume(sequence, segmented, objectAccess, count);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = Consume(sequence, segmented, objectAccess, count);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(actual, Is.EqualTo(expected));
        Assert.That(allocated, Is.LessThanOrEqualTo(allocationBudget));
    }

    /// <summary>本地化数组仅保留最终结构数组和少量字符串，不为近期文本复用创建每项装箱。</summary>
    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public void RotatingArraysKeepValuesWithoutElementBoxes(bool segmented)
    {
        const int count = 768;
        var choices = Choices();
        var expected = new UaLocalizedText[count];
        for (var index = 0; index < count; index++) expected[index] = choices[index % choices.Length];
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteVariant(new UaVariant(UaBuiltInType.LocalizedText, expected, true));
        var bytes = output.WrittenSpan.ToArray();
        var sequence = Sequence(bytes, segmented);
        for (var index = 0; index < 64; index++) _ = Decode(sequence, segmented);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = Decode(sequence, segmented);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Clear(bytes);
        Assert.That(result.Value, Is.EqualTo(expected));
        Assert.That(result.IsArray, Is.True);
        Assert.That(allocated, Is.LessThanOrEqualTo(count * 2L * IntPtr.Size + 1024));
    }

    /// <summary>超过容量的值及空字段保持内容、大小写和规范化差异，淘汰后已返回的值仍有效。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void EvictionAndPresenceKeepExactOwnedValues(bool segmented)
    {
        UaLocalizedText[] expected = [new("café", "fr-FR"), new("cafe\u0301", "fr-FR"), new("Café", "fr-fr"),
            new("温😀", "zh-CN"), new("温😁", "zh-CN"), new(null, "en-US"), new("", null),
            new(null, ""), new("", ""), default, new("café", "fr-FR")];
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        foreach (var value in expected) writer.WriteVariant(UaVariant.FromLocalizedText(value));
        var bytes = output.WrittenSpan.ToArray();
        var sequence = Sequence(bytes, segmented);
        var reader = segmented ? new UaBinaryReader(sequence) : new UaBinaryReader(sequence.FirstSpan);
        var actual = new UaLocalizedText[expected.Length];
        for (var index = 0; index < actual.Length; index++) actual[index] = reader.ReadVariant().GetLocalizedText();
        reader.EnsureEnd();
        Array.Clear(bytes);
        Assert.That(actual, Is.EqualTo(expected));
    }

    /// <summary>命中已解码载体也必须先消费字段并扣除配额，超预算仍停在正文长度之后。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ReusedVariantsStillConsumeEachFieldQuota(bool segmented)
    {
        const string locale = "en-US";
        var value = UaVariant.FromLocalizedText(new("变量abc", locale));
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        for (var index = 0; index < 3; index++) writer.WriteVariant(value);
        var sequence = Sequence(output.WrittenMemory, segmented);
        var limits = new UaEncodingLimits(maxMessageLength: output.WrittenCount, maxByteStringLength: output.WrittenCount);
        var reader = segmented ? new UaBinaryReader(sequence, limits) : new UaBinaryReader(sequence.FirstSpan, limits);
        Assert.That(reader.ReadVariant().GetLocalizedText(), Is.EqualTo(value.GetLocalizedText()));
        Assert.That(reader.ReadVariant().GetLocalizedText(), Is.EqualTo(value.GetLocalizedText()));
        var previous = reader.Position;
        uint? status = null;
        try { reader.ReadVariant(); }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(reader.Position, Is.EqualTo(previous + 2 * sizeof(byte) + 2 * sizeof(int) + locale.Length));
    }

    /// <summary>公共后缀不代表完整内容相同，普通值、节点及元数据缓存均逐字段保留精确文本。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void MatchingSuffixesPreserveValuesAcrossTextConsumers(bool segmented)
    {
        string[] texts = ["left.End", "rite.End", "LEFT.End", "rite.EnD", "温度.End", "温度.EnD", "left.End"];
        using var nodeCache = new UaDecodedTextCache();
        using var metadataCache = new UaMetadataTextCache();
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        foreach (var text in texts)
        {
            writer.WriteString(text);
            writer.WriteNodeId(new UaNodeId(text, 1));
            writer.WriteString(text);
            writer.WriteLocalizedText(new UaLocalizedText(text, "en-US"));
            writer.WriteVariant(UaVariant.FromLocalizedText(new UaLocalizedText(text, "en-US")));
        }
        var bytes = output.WrittenSpan.ToArray();
        var actual = new string?[texts.Length * 5];
        for (var repetition = 0; repetition < 2; repetition++)
        {
            var sequence = Sequence(bytes, segmented);
            var reader = segmented
                ? new UaBinaryReader(sequence, cache: nodeCache, metadataTextCache: metadataCache)
                : new UaBinaryReader(bytes.AsMemory(), null, false, metadataCache, nodeCache);
            for (var index = 0; index < texts.Length; index++)
            {
                var offset = index * 5;
                actual[offset] = reader.ReadString();
                actual[offset + 1] = reader.ReadNodeId().StringIdentifier;
                actual[offset + 2] = reader.ReadMetadataString();
                actual[offset + 3] = reader.ReadLocalizedText().Text;
                actual[offset + 4] = reader.ReadVariant().GetLocalizedText().Text;
            }
            reader.EnsureEnd();
        }
        Array.Clear(bytes);
        for (var index = 0; index < texts.Length; index++)
        {
            for (var field = 0; field < 5; field++)
                Assert.That(actual[index * 5 + field], Is.EqualTo(texts[index]));
        }
    }

    /// <summary>长度及首尾相同仍须完整核对，非法中间字节不能借缓存命中跳过严格 UTF-8 校验。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void MatchingSuffixDoesNotHideInvalidUtf8(bool segmented)
    {
        const string text = "name.end";
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteString(text);
        var malformed = System.Text.Encoding.UTF8.GetBytes(text);
        malformed[1] = byte.MaxValue;
        writer.WriteByteString(malformed);
        var followingPosition = output.WrittenCount;
        writer.WriteString(text);
        var sequence = Sequence(output.WrittenMemory, segmented);
        var reader = segmented ? new UaBinaryReader(sequence) : new UaBinaryReader(sequence.FirstSpan);
        Assert.That(reader.ReadString(), Is.EqualTo(text));
        uint? status = null;
        try { _ = reader.ReadString(); }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(reader.Position, Is.EqualTo(followingPosition));
        Assert.That(reader.ReadString(), Is.EqualTo(text));
        reader.EnsureEnd();
    }

    /// <summary>四个语言与正文都不同的值，使轮转同时覆盖两类文本槽位的全部容量。</summary>
    private static UaLocalizedText[] Choices() => [new("报警一😀", "zh-CN"), new("Alarm two", "en-US"), new("Alarm drei", "de-DE"), new("Alarme quatre", "fr-FR")];

    /// <summary>消费正文和语言的长度及字符，保持强类型和对象入口的业务结果一致。</summary>
    private static long Checksum(UaLocalizedText value) => value.Text!.Length + value.Locale!.Length + value.Text[0] + value.Locale[0];

    /// <summary>计量区只创建读取器并消费完整字段，输入分段和断言均在区外准备。</summary>
    private static long Consume(ReadOnlySequence<byte> sequence, bool segmented, bool objectAccess, int count)
    {
        var reader = segmented ? new UaBinaryReader(sequence) : new UaBinaryReader(sequence.FirstSpan);
        long checksum = 0;
        for (var index = 0; index < count; index++)
        {
            var variant = reader.ReadVariant();
            var value = objectAccess ? (UaLocalizedText)variant.Value! : variant.GetLocalizedText();
            checksum += Checksum(value);
        }
        reader.EnsureEnd();
        return checksum;
    }

    /// <summary>完整数组由公开 Variant 读取入口构造，返回后继续持有自有字段。</summary>
    private static UaVariant Decode(ReadOnlySequence<byte> sequence, bool segmented)
    {
        var reader = segmented ? new UaBinaryReader(sequence) : new UaBinaryReader(sequence.FirstSpan);
        var result = reader.ReadVariant();
        reader.EnsureEnd();
        return result;
    }

    /// <summary>分段节点仅在准备阶段构造，七字节边界覆盖语言和 Unicode 正文的跨段读取。</summary>
    private static ReadOnlySequence<byte> Sequence(ReadOnlyMemory<byte> bytes, bool segmented)
    {
        if (!segmented) return new ReadOnlySequence<byte>(bytes);
        const int segmentLength = 7;
        var first = new UaMessageSegment(bytes[..Math.Min(bytes.Length, segmentLength)], 0);
        var last = first;
        for (var offset = first.Memory.Length; offset < bytes.Length; offset += segmentLength)
            last = last.Append(bytes.Slice(offset, Math.Min(segmentLength, bytes.Length - offset)));
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }
}
