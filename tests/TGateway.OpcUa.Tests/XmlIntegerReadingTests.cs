using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Xml;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>验证整数流式读取的标准词法、分片、配额与独占结果。</summary>
public sealed class XmlIntegerReadingTests
{
    /// <summary>八种整数共享词法样例，各自的上下界及越界仍由标准转换器独立判断。</summary>
    public static IEnumerable<TestCaseData> IntegerCases()
    {
        foreach (var type in new[] { UaBuiltInType.SByte, UaBuiltInType.Byte, UaBuiltInType.Int16, UaBuiltInType.UInt16,
            UaBuiltInType.Int32, UaBuiltInType.UInt32, UaBuiltInType.Int64, UaBuiltInType.UInt64 })
        {
            var bounds = Bounds(type);
            var values = new[] { "", "0", "+0", "-0", " \t+1\r\n", "000001", "+", "-", "--1", "+ 1", "1 2", "1.0", "1e0", "0x1",
                "\u00a01", "\u0661", "1\u2003", "-\u200e1", bounds.Min.ToString(CultureInfo.InvariantCulture),
                bounds.Max.ToString(CultureInfo.InvariantCulture), (bounds.Min - 1).ToString(CultureInfo.InvariantCulture),
                (bounds.Max + 1).ToString(CultureInfo.InvariantCulture), new string('0', 63) + "1", new string('0', 64) + "1",
                new string('0', 1023) + "1", new string('0', 4096) + "1", new string('0', 63) + "\U0001F600", new string(' ', 1024) + "1" };
            for (var index = 0; index < values.Length; index++)
                yield return new TestCaseData(type, values[index], values[index]).SetName($"XmlInteger_{type}_Lexical{index}");
            yield return new TestCaseData(type, "1<![CDATA[2]]><!-- boundary -->&#x33;", "123").SetName($"XmlInteger_{type}_Fragments");
            yield return new TestCaseData(type, "<![CDATA[]]>", "").SetName($"XmlInteger_{type}_EmptyCdata");
            yield return new TestCaseData(type, "<![CDATA[+]]>" + new string('0', 64) + "&#x31;", "+" + new string('0', 64) + "1")
                .SetName($"XmlInteger_{type}_LongFragments");
        }
    }

    /// <summary>协议默认空值恢复零，其余内容与 XmlConvert 的准确宽度、符号和空白规则一致。</summary>
    [TestCaseSource(nameof(IntegerCases))]
    public void IntegerLexicalContentMatchesXmlConvert(UaBuiltInType type, string body, string text)
    {
        object? expected = null;
        var invalid = false;
        try { expected = ParseStandard(type, text.Length == 0 ? "0" : text); }
        catch (Exception exception) when (exception is FormatException or OverflowException) { invalid = true; }
        var name = type.ToString();
        using var reader = Reader("<" + name + ">" + body + "</" + name + "><Int32>7</Int32>");
        Assert.That(reader.StartElement("Root"), Is.True);
        if (invalid)
        {
            Assert.That(Assert.Throws<UaException>(() => ReadInteger(reader, type))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadDecodingError));
            return;
        }
        Assert.That(ReadInteger(reader, type), Is.EqualTo(expected));
        Assert.That(reader.ReadInt32("Int32"), Is.EqualTo(7));
        reader.EndElement();
        reader.EnsureEnd();
    }

    /// <summary>分片及单片整数都以还原后的实际 UTF-8 字节计算字段上限。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void IntegerByteLimitIncludesEveryFragment(bool split)
    {
        var body = "<Int32>" + (split ? "000<![CDATA[00]]>&#x31;" : "000001") + "</Int32>";
        using (var reader = Reader(body, new UaEncodingLimits(4096, 6, 20, 10)))
        {
            reader.StartElement("Root");
            Assert.That(reader.ReadInt32("Int32"), Is.EqualTo(1));
            reader.EndElement();
            reader.EnsureEnd();
        }
        using var limited = Reader(body, new UaEncodingLimits(4096, 5, 20, 10));
        limited.StartElement("Root");
        Assert.That(Assert.Throws<UaException>(() => limited.ReadInt32("Int32"))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>整数复用暂存空间后仍消耗消息累计预算，不能靠重复标量绕过模型的剩余配额。</summary>
    [Test]
    public void RepeatedIntegersCannotResetTheMessageBudget()
    {
        const string body = "<Int32>1</Int32><Int32>2</Int32><Int32>3</Int32><Int32>4</Int32>";
        using (var reader = Reader(body, new UaEncodingLimits(512, 20, 20, 10)))
        {
            reader.StartElement("Root");
            reader.ClaimAllocation(400);
            Assert.That(Assert.Throws<UaException>(() =>
            {
                for (var index = 0; index < 4; index++) reader.ReadInt32("Int32");
            })!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        }
        using var complete = Reader(body, new UaEncodingLimits(512, 20, 20, 10));
        complete.StartElement("Root");
        for (var index = 1; index <= 4; index++) Assert.That(complete.ReadInt32("Int32"), Is.EqualTo(index));
        complete.EndElement();
        complete.EnsureEnd();
    }

    /// <summary>长值后读取空值及短值不包含旧字符，两个读取器与重复释放也不共享在用租约。</summary>
    [Test]
    public void ConsecutiveValuesAndReadersKeepIndependentState()
    {
        using var first = Reader("<Int32>" + new string('0', 4096) + "123</Int32><Int32/><Int32>-7</Int32>");
        using var second = Reader("<Int32>" + new string('0', 64) + "456</Int32><Int32>89</Int32>");
        first.StartElement("Root");
        second.StartElement("Root");
        Assert.That(first.ReadInt32("Int32"), Is.EqualTo(123));
        Assert.That(second.ReadInt32("Int32"), Is.EqualTo(456));
        Assert.That(first.ReadInt32("Int32"), Is.Zero);
        Assert.That(first.ReadInt32("Int32"), Is.EqualTo(-7));
        first.EndElement();
        first.EnsureEnd();
        first.Dispose();
        first.Dispose();
        Assert.That(second.ReadInt32("Int32"), Is.EqualTo(89));
        second.EndElement();
        second.EnsureEnd();
    }

    /// <summary>分块读取仍拒绝嵌套元素、错误 nil、非法 Unicode 与不完整文档。</summary>
    [TestCase("<Int32>1<Int32>2</Int32></Int32>", TestName = "XmlInteger_InvalidNestedElement")]
    [TestCase("<Int32 xsi:nil=\"true\">1</Int32>", TestName = "XmlInteger_InvalidNilContent")]
    [TestCase("<Int32 xsi:nil=\"yes\"/>", TestName = "XmlInteger_InvalidNilAttribute")]
    [TestCase("<Int32>1\u0000</Int32>", TestName = "XmlInteger_InvalidNullCharacter")]
    [TestCase("<Int32>&#xD800;</Int32>", TestName = "XmlInteger_InvalidSurrogateEntity")]
    [TestCase("<Int32>1", TestName = "XmlInteger_TruncatedElement")]
    public void InvalidIntegerXmlIsRejected(string body)
    {
        using var reader = Reader(body);
        reader.StartElement("Root");
        Assert.That(Assert.Throws<UaException>(() => reader.ReadInt32("Int32"))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>大整数数组只物化数值与独占数组，输入覆盖和后继解码不会改变已交付结果。</summary>
    [Test]
    public void LargeIntegerArrayAvoidsPerElementStrings()
    {
        var values = new int[16384];
        for (var index = 0; index < values.Length; index++) values[index] = index * 31 - values.Length;
        var wire = UaXmlEncoding.EncodeVariant(new UaVariant(UaBuiltInType.Int32, values, true));
        _ = UaXmlEncoding.DecodeVariant(wire);
        _ = UaXmlEncoding.DecodeVariant(wire);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var decoded = UaXmlEncoding.DecodeVariant(wire);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        wire.AsSpan().Clear();
        _ = UaXmlEncoding.DecodeVariant(UaXmlEncoding.EncodeVariant(UaVariant.FromInt32(-1)));
        Assert.That(decoded.Value, Is.EqualTo(values));
        Assert.That(allocated, Is.LessThan(350000));
    }

    /// <summary>标准转换器作为独立词法依据，不使用驱动的解析实现计算期望值。</summary>
    private static object ParseStandard(UaBuiltInType type, string value) => type switch
    {
        UaBuiltInType.SByte => XmlConvert.ToSByte(value),
        UaBuiltInType.Byte => XmlConvert.ToByte(value),
        UaBuiltInType.Int16 => XmlConvert.ToInt16(value),
        UaBuiltInType.UInt16 => XmlConvert.ToUInt16(value),
        UaBuiltInType.Int32 => XmlConvert.ToInt32(value),
        UaBuiltInType.UInt32 => XmlConvert.ToUInt32(value),
        UaBuiltInType.Int64 => XmlConvert.ToInt64(value),
        UaBuiltInType.UInt64 => XmlConvert.ToUInt64(value),
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    /// <summary>分别进入八个公开整数入口，避免测试自身将所有值放宽成六十四位解析。</summary>
    private static object ReadInteger(UaXmlReader reader, UaBuiltInType type) => type switch
    {
        UaBuiltInType.SByte => reader.ReadSByte(nameof(UaBuiltInType.SByte)),
        UaBuiltInType.Byte => reader.ReadByte(nameof(UaBuiltInType.Byte)),
        UaBuiltInType.Int16 => reader.ReadInt16(nameof(UaBuiltInType.Int16)),
        UaBuiltInType.UInt16 => reader.ReadUInt16(nameof(UaBuiltInType.UInt16)),
        UaBuiltInType.Int32 => reader.ReadInt32(nameof(UaBuiltInType.Int32)),
        UaBuiltInType.UInt32 => reader.ReadUInt32(nameof(UaBuiltInType.UInt32)),
        UaBuiltInType.Int64 => reader.ReadInt64(nameof(UaBuiltInType.Int64)),
        UaBuiltInType.UInt64 => reader.ReadUInt64(nameof(UaBuiltInType.UInt64)),
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    /// <summary>完整宽度边界用于构造紧邻越界样例，计算过程不发生整数回绕。</summary>
    private static (BigInteger Min, BigInteger Max) Bounds(UaBuiltInType type) => type switch
    {
        UaBuiltInType.SByte => (sbyte.MinValue, sbyte.MaxValue),
        UaBuiltInType.Byte => (byte.MinValue, byte.MaxValue),
        UaBuiltInType.Int16 => (short.MinValue, short.MaxValue),
        UaBuiltInType.UInt16 => (ushort.MinValue, ushort.MaxValue),
        UaBuiltInType.Int32 => (int.MinValue, int.MaxValue),
        UaBuiltInType.UInt32 => (uint.MinValue, uint.MaxValue),
        UaBuiltInType.Int64 => (long.MinValue, long.MaxValue),
        UaBuiltInType.UInt64 => (ulong.MinValue, ulong.MaxValue),
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    /// <summary>测试数据从 UTF-8 文档进入真实 XML 词法器，所有标量共用同一根与命名空间。</summary>
    private static UaXmlReader Reader(string body, UaEncodingLimits? limits = null) => new(Encoding.UTF8.GetBytes(
        "<Root xmlns=\"" + UaXmlNames.TypesNamespace + "\" xmlns:xsi=\"" + UaXmlNames.SchemaInstanceNamespace + "\">" + body + "</Root>"), limits: limits);
}
