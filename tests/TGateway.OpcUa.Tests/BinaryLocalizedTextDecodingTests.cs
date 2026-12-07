using System;
using System.Buffers;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>本地化字段的近期复用保持严格解码、独占正文和每字段逻辑配额。</summary>
public sealed class BinaryLocalizedTextDecodingTests
{
    /// <summary>二进制本地化值仅包含语言标签时使用此存在位。</summary>
    private const byte LocaleMask = 1;

    /// <summary>二进制本地化值仅包含正文时使用此存在位。</summary>
    private const byte TextMask = 2;

    /// <summary>数组与矩阵中的双语言交替只分配最终数组和少量不可变文本。</summary>
    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public void AlternatingArrayAvoidsPerElementStrings(bool matrix)
    {
        const int count = 4096;
        const long budget = count * 16L + 8192;
        UaLocalizedText[] choices = [new("设备报警😀", "zh-CN"), new("Alarm", "en-US"), default, new(null, "en-US")];
        var values = new UaLocalizedText[count];
        for (var index = 0; index < count; index++) values[index] = choices[index % choices.Length];
        var dimensions = matrix ? new[] { 64, 64 } : null;
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteVariant(new UaVariant(UaBuiltInType.LocalizedText, values, true, dimensions));
        var bytes = output.WrittenSpan.ToArray();
        _ = DecodeVariant(bytes);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var decoded = DecodeVariant(bytes);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Clear(bytes);
        Assert.That(decoded.Type, Is.EqualTo(UaBuiltInType.LocalizedText));
        Assert.That(decoded.IsArray, Is.True);
        Assert.That(decoded.Dimensions, Is.EqualTo(dimensions));
        Assert.That(decoded.Value, Is.EqualTo(values));
        Assert.That(allocated, Is.LessThanOrEqualTo(budget), $"LocalizedText array decoding allocated {allocated} bytes.");
    }

    /// <summary>三个不同值、空字段与 Unicode 规范差异都保留原始文本，不按近似内容复用。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void DistinctFieldsAndPresenceStatesRemainExact(bool segmented)
    {
        UaLocalizedText[] values = [new("café", "fr-FR"), new("cafe\u0301", "fr-FR"), new("Café", "fr-fr"),
            new("温😀", "zh-CN"), new("温😁", "zh-CN"), new(null, "en-US"), new(string.Empty, null),
            new(null, string.Empty), new(string.Empty, string.Empty), default, new("café", "fr-FR")];
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        foreach (var value in values) writer.WriteLocalizedText(value);
        var bytes = output.WrittenSpan.ToArray();
        var reader = CreateReader(bytes, segmented);
        var actual = new UaLocalizedText[values.Length];
        for (var index = 0; index < values.Length; index++) actual[index] = reader.ReadLocalizedText();
        reader.EnsureEnd();
        Array.Clear(bytes);
        Assert.That(actual, Is.EqualTo(values));
    }

    /// <summary>已有相近缓存内容不能让截断代理对、过长编码或孤立续字节通过校验。</summary>
    [TestCase(false, "E6B8A9F09F")]
    [TestCase(false, "E6B8A9E080AF")]
    [TestCase(false, "E6B8A9EDA080")]
    [TestCase(true, "E6B8A9F4908080")]
    [TestCase(true, "E6B8A980")]
    public void CachedFieldStillRejectsInvalidUtf8(bool locale, string invalidHex)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        var expected = locale ? new UaLocalizedText(null, "温温") : new UaLocalizedText("温温");
        writer.WriteLocalizedText(expected);
        writer.WriteByte(locale ? LocaleMask : TextMask);
        writer.WriteByteString(Convert.FromHexString(invalidHex));
        var reader = new UaBinaryReader(output.WrittenSpan);
        Assert.That(reader.ReadLocalizedText(), Is.EqualTo(expected));
        uint? status = null;
        try { reader.ReadLocalizedText(); }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>复用字符串不减少每次声明的最坏 UTF-16 预算，重复字段仍会在原位置耗尽配额。</summary>
    [Test]
    public void RepeatedLocalizedFieldsConsumeOriginalQuota()
    {
        const string text = "变量abc";
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        var expected = new UaLocalizedText(text);
        for (var index = 0; index < 3; index++) writer.WriteLocalizedText(expected);
        var reader = new UaBinaryReader(output.WrittenSpan, new UaEncodingLimits(maxMessageLength: output.WrittenCount,
            maxByteStringLength: output.WrittenCount));
        Assert.That(reader.ReadLocalizedText(), Is.EqualTo(expected));
        Assert.That(reader.ReadLocalizedText(), Is.EqualTo(expected));
        uint? status = null;
        try { reader.ReadLocalizedText(); }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>使用公开 Variant 解码入口，结果数组在返回后继续持有独立内容。</summary>
    private static UaVariant DecodeVariant(byte[] bytes)
    {
        var reader = new UaBinaryReader(bytes);
        var result = reader.ReadVariant();
        reader.EnsureEnd();
        return result;
    }

    /// <summary>单字节区段使所有长度和 Unicode 字段跨界，保持与公开连续输入相同的消费顺序。</summary>
    private static UaBinaryReader CreateReader(byte[] bytes, bool segmented)
    {
        if (!segmented) return new UaBinaryReader(bytes);
        var first = new UaMessageSegment(bytes.AsMemory(0, 1), 0);
        var last = first;
        for (var index = 1; index < bytes.Length; index++) last = last.Append(bytes.AsMemory(index, 1));
        return new UaBinaryReader(new ReadOnlySequence<byte>(first, 0, last, 1));
    }
}
