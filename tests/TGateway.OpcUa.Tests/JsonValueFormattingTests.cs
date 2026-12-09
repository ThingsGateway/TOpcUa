using System;
using System.Globalization;
using System.Text;
using System.Text.Json;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>验证直接UTF8格式化的精度、配额、文化和完整数组的中间分配上限。</summary>
public sealed class JsonValueFormattingTests
{
    /// <summary>无小数、尾零和百纳秒边界采用固定协议文本，最大时间仍按现有秒精度特例编码。</summary>
    [TestCase(0, "2026-12-01T02:03:04Z")]
    [TestCase(1, "2026-12-01T02:03:04.0000001Z")]
    [TestCase(1000, "2026-12-01T02:03:04.0001Z")]
    [TestCase(1234567, "2026-12-01T02:03:04.1234567Z")]
    [TestCase(9999999, "2026-12-01T02:03:04.9999999Z")]
    public void TimestampTextPreservesFraction(int ticks, string expected)
    {
        var value = new DateTime(2026, 12, 1, 2, 3, 4, DateTimeKind.Utc).AddTicks(ticks);
        using var writer = new UaJsonWriter();
        writer.WriteDateTime(value);
        Assert.That(Encoding.UTF8.GetString(writer.GetEncodedBytes()), Is.EqualTo('"' + expected + '"'));
    }

    /// <summary>时间范围两端和最大值前一刻分别验证固定栈容量及最大值的既有归一规则。</summary>
    [TestCase("0001-01-01T00:00:00", "0001-01-01T00:00:00Z")]
    [TestCase("9999-12-31T23:59:59.9999998", "9999-12-31T23:59:59.9999998Z")]
    [TestCase("9999-12-31T23:59:59.9999999", "9999-12-31T23:59:59Z")]
    public void TimestampRangeHasExactProtocolText(string input, string expected)
    {
        var value = DateTime.Parse(input, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        using var writer = new UaJsonWriter();
        writer.WriteDateTime(value);
        Assert.That(Encoding.UTF8.GetString(writer.GetEncodedBytes()), Is.EqualTo('"' + expected + '"'));
    }

    /// <summary>本地时间转换为同一UTC瞬间，未指定Kind则直接保留钟面值。</summary>
    [Test]
    public void TimestampKindsRetainExistingUtcContract()
    {
        var utc = new DateTime(2026, 12, 1, 2, 3, 4, DateTimeKind.Utc).AddTicks(1234567);
        var expected = UaJsonEncoding.EncodeVariant(UaVariant.FromDateTime(utc));
        var local = UaJsonEncoding.EncodeVariant(UaVariant.FromDateTime(utc.ToLocalTime()));
        var unspecified = UaJsonEncoding.EncodeVariant(UaVariant.FromDateTime(DateTime.SpecifyKind(utc, DateTimeKind.Unspecified)));
        Assert.That(local, Is.EqualTo(expected));
        Assert.That(unspecified, Is.EqualTo(expected));
    }

    /// <summary>极值、负号、十进制数字和GUID大小写不随当前文化改变。</summary>
    [Test]
    [NonParallelizable]
    public void FormattingRemainsInvariantAcrossCurrentCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            using var writer = new UaJsonWriter();
            writer.StartArray(4);
            writer.WriteInt64(long.MinValue);
            writer.WriteUInt64(ulong.MaxValue);
            writer.WriteGuid(Guid.Parse("AABBCCDD-EEFF-0011-2233-445566778899"));
            writer.WriteDateTime(new DateTime(2026, 12, 1, 2, 3, 4, DateTimeKind.Utc).AddTicks(1));
            writer.EndArray();
            Assert.That(Encoding.UTF8.GetString(writer.GetEncodedBytes()), Is.EqualTo(
                "[\"-9223372036854775808\",\"18446744073709551615\",\"aabbccdd-eeff-0011-2233-445566778899\",\"2026-12-01T02:03:04.0000001Z\"]"));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    /// <summary>字段配额取实际输出字节数；拒绝发生在词法写入前，随后可继续写合法值。</summary>
    [TestCase("Signed", "-9223372036854775808")]
    [TestCase("Unsigned", "18446744073709551615")]
    [TestCase("Guid", "aabbccdd-eeff-0011-2233-445566778899")]
    [TestCase("Timestamp", "2026-12-01T02:03:04.1234567Z")]
    public void FormattedTextHonorsExactFieldQuota(string kind, string expected)
    {
        using (var writer = new UaJsonWriter(limits: new UaEncodingLimits(maxByteStringLength: expected.Length)))
        {
            WriteSample(writer, kind);
            Assert.That(Encoding.UTF8.GetString(writer.GetEncodedBytes()), Is.EqualTo('"' + expected + '"'));
        }
        using var limited = new UaJsonWriter(limits: new UaEncodingLimits(maxByteStringLength: expected.Length - 1));
        var error = Assert.Throws<UaException>(() => WriteSample(limited, kind));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        limited.WriteString("ok");
        Assert.That(limited.GetEncodedBytes(), Is.EqualTo("\"ok\""u8.ToArray()));
    }

    /// <summary>栈容量不能代替实际长度，单字符整数在一字节配额下仍应成功。</summary>
    [Test]
    public void ShortIntegerUsesWrittenLength()
    {
        using var writer = new UaJsonWriter(limits: new UaEncodingLimits(maxByteStringLength: 1));
        writer.StartArray(2);
        writer.WriteInt64(0);
        writer.WriteUInt64(9);
        writer.EndArray();
        Assert.That(Encoding.UTF8.GetString(writer.GetEncodedBytes()), Is.EqualTo("[\"0\",\"9\"]"));
    }

    /// <summary>JSON引号计入消息配额，格式化字段本身与整条消息分别执行边界检查。</summary>
    [TestCase("Signed", "-9223372036854775808")]
    [TestCase("Unsigned", "18446744073709551615")]
    [TestCase("Guid", "aabbccdd-eeff-0011-2233-445566778899")]
    [TestCase("Timestamp", "2026-12-01T02:03:04.1234567Z")]
    public void FormattedTextHonorsExactMessageQuota(string kind, string expected)
    {
        using (var writer = new UaJsonWriter(limits: new UaEncodingLimits(expected.Length + 2, expected.Length)))
        {
            WriteSample(writer, kind);
            Assert.That(writer.GetEncodedBytes().Length, Is.EqualTo(expected.Length + 2));
        }
        using var limited = new UaJsonWriter(limits: new UaEncodingLimits(expected.Length + 1, expected.Length));
        var error = Assert.Throws<UaException>(() => WriteSample(limited, kind));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>完整类型数组经预热后只容许最终独占正文和固定编码器成本，不容许逐元素中间字符串。</summary>
    [TestCase("Signed")]
    [TestCase("Unsigned")]
    [TestCase("Guid")]
    [TestCase("Timestamp")]
    [TestCase("DataValue")]
    [NonParallelizable]
    public void ArraysAvoidPerElementFormattingStrings(string kind)
    {
        const int count = 4096;
        const int warmupIterations = 8;
        const long fixedAllocationBudget = 8192;
        var value = CreateArray(kind, count);
        for (var iteration = 0; iteration < warmupIterations; iteration++)
            _ = UaJsonEncoding.EncodeVariant(value);
        var start = GC.GetAllocatedBytesForCurrentThread();
        var bytes = UaJsonEncoding.EncodeVariant(value);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.That(allocated, Is.LessThanOrEqualTo(bytes.LongLength + fixedAllocationBudget));
        using var document = JsonDocument.Parse(bytes);
        Assert.That(document.RootElement.GetProperty("Value").GetArrayLength(), Is.EqualTo(count));
        var restored = UaJsonEncoding.DecodeVariant(bytes);
        Array.Clear(bytes);
        Assert.That(restored.Type, Is.EqualTo(value.Type));
        Assert.That(restored.IsArray, Is.True);
        Assert.That(restored.Value, Is.EqualTo(value.Value));
    }

    /// <summary>固定非默认值确保每次调用实际执行对应格式化入口。</summary>
    private static void WriteSample(UaJsonWriter writer, string kind)
    {
        switch (kind)
        {
            case "Signed": writer.WriteInt64(long.MinValue); break;
            case "Unsigned": writer.WriteUInt64(ulong.MaxValue); break;
            case "Guid": writer.WriteGuid(Guid.Parse("aabbccdd-eeff-0011-2233-445566778899")); break;
            case "Timestamp": writer.WriteDateTime(new DateTime(2026, 12, 1, 2, 3, 4, DateTimeKind.Utc).AddTicks(1234567)); break;
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    /// <summary>在计量窗口外构造强类型数组，DataValue同时覆盖嵌套数值与两个独立时标。</summary>
    private static UaVariant CreateArray(string kind, int count)
    {
        var signed = new long[count];
        var unsigned = new ulong[count];
        var identifiers = new Guid[count];
        var timestamps = new DateTime[count];
        var data = new UaDataValue[count];
        var instant = new DateTime(2026, 12, 1, 2, 3, 4, DateTimeKind.Utc);
        for (var index = 0; index < count; index++)
        {
            signed[index] = long.MinValue + index;
            unsigned[index] = ulong.MaxValue - (ulong)index;
            identifiers[index] = new Guid(index, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10);
            timestamps[index] = instant.AddTicks(index + 1);
            data[index] = new UaDataValue(UaVariant.FromUInt64(unsigned[index]), SourceTimestamp: timestamps[index],
                ServerTimestamp: instant.AddSeconds(1).AddTicks(index), SourcePicoseconds: 1, ServerPicoseconds: 2);
        }
        return kind switch
        {
            "Signed" => new UaVariant(UaBuiltInType.Int64, signed, true),
            "Unsigned" => new UaVariant(UaBuiltInType.UInt64, unsigned, true),
            "Guid" => new UaVariant(UaBuiltInType.Guid, identifiers, true),
            "Timestamp" => new UaVariant(UaBuiltInType.DateTime, timestamps, true),
            "DataValue" => new UaVariant(UaBuiltInType.DataValue, data, true),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }
}
