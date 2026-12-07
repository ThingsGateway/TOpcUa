using System;
using System.Collections.Generic;
using System.Text;
using System.Xml;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>验证布尔和浮点 XML 的标准词法、分片、预算与读取器生命周期。</summary>
public sealed class XmlScalarReadingTests
{
    /// <summary>以标准转换器判定有效内容，覆盖大小写、Unicode 空白、极值和分片边界。</summary>
    public static IEnumerable<TestCaseData> ScalarCases()
    {
        foreach (var type in new[] { UaBuiltInType.Boolean, UaBuiltInType.Float, UaBuiltInType.Double })
        {
            var values = new[] { "", "0", "-0", "+0", "1", "-1", "true", "false", "TRUE", "False",
                " \t1\r\n", " ", "\u00a01", "1\u2003", "\u00851", "NaN", "nan", "+NaN", "-NaN", "NAN",
                "INF", "-INF", "+INF", "inf", "Infinity", "+Infinity", "-Infinity", "infinity", "∞",
                ".5", "1.", "1e+2", "1e-9999", "-1e-9999", "1e9999", "-1e9999", "1,000", "1_000",
                "0x1", "١", "3.4028235E+38", "-3.4028235E+38", "1.7976931348623157E+308",
                "1.401298464324817E-45", "4.9406564584124654E-324", new string('0', 4096) + "1" };
            for (var index = 0; index < values.Length; index++)
                yield return new TestCaseData(type, values[index], values[index]).SetName($"XmlScalar_{type}_Lexical{index}");
            yield return new TestCaseData(type, "1<![CDATA[.2]]><!-- boundary -->&#x35;", "1.25")
                .SetName($"XmlScalar_{type}_Fragments");
            yield return new TestCaseData(type, "<![CDATA[]]>", "").SetName($"XmlScalar_{type}_EmptyCdata");
            yield return new TestCaseData(type, "<![CDATA[-]]>" + new string('0', 64), "-" + new string('0', 64))
                .SetName($"XmlScalar_{type}_LongNegativeZero");
            yield return new TestCaseData(type, "t<![CDATA[ru]]>e", "true").SetName($"XmlScalar_{type}_BooleanFragments");
            yield return new TestCaseData(type, "I<![CDATA[N]]>F", "INF").SetName($"XmlScalar_{type}_InfinityFragments");
        }
    }

    /// <summary>通过真实字段入口比较标准结果，成功后继续读取后继字段，失败必须返回协议解码状态。</summary>
    [TestCaseSource(nameof(ScalarCases))]
    public void ScalarLexicalContentMatchesXmlConvert(UaBuiltInType type, string body, string text)
    {
        object? expected = null;
        var invalid = false;
        try { expected = ParseStandard(type, text.Length == 0 ? "0" : text); }
        catch (Exception exception) when (exception is FormatException or OverflowException) { invalid = true; }
        var name = type.ToString();
        using var reader = Reader("<" + name + ">" + body + "</" + name + "><Int32>7</Int32>");
        reader.StartElement("Root");
        if (invalid)
        {
            Assert.That(Assert.Throws<UaException>(() => ReadScalar(reader, type))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadDecodingError));
            return;
        }
        AssertValue(ReadScalar(reader, type), expected!);
        Assert.That(reader.ReadInt32("Int32"), Is.EqualTo(7));
        reader.EndElement();
        reader.EnsureEnd();
    }

    /// <summary>字段 UTF-8 上限包含全部片段；通过边界之后的下一字节必须拒绝。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ScalarByteLimitIncludesAllFragments(bool split)
    {
        var body = "<Double>" + (split ? "000<![CDATA[00]]>&#x31;" : "000001") + "</Double>";
        using (var reader = Reader(body, new UaEncodingLimits(4096, 6, 20, 10)))
        {
            reader.StartElement("Root");
            Assert.That(reader.ReadDouble("Double"), Is.EqualTo(1));
            reader.EndElement();
            reader.EnsureEnd();
        }
        using var limited = Reader(body, new UaEncodingLimits(4096, 5, 20, 10));
        limited.StartElement("Root");
        Assert.That(Assert.Throws<UaException>(() => limited.ReadDouble("Double"))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>复用字符存储仍按原字段和合并曲线扣减预算，不能重置或省略逻辑配额。</summary>
    [TestCase(false, 26)]
    [TestCase(true, 224)]
    public void ScalarLogicalBudgetIsPreserved(bool split, int cost)
    {
        var body = split ? "<Double>1<![CDATA[.2]]>5</Double>" : "<Double>1</Double>";
        for (var remaining = cost - 1; remaining <= cost; remaining++)
        {
            using var reader = Reader(body, new UaEncodingLimits(1024, 50, 20, 10));
            reader.StartElement("Root");
            reader.ClaimAllocation(1024 - 56 - remaining);
            if (remaining < cost)
                Assert.That(Assert.Throws<UaException>(() => reader.ReadDouble("Double"))!.StatusCode,
                    Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
            else
            {
                Assert.That(reader.ReadDouble("Double"), Is.EqualTo(split ? 1.25 : 1));
                reader.EndElement();
                reader.EnsureEnd();
            }
        }
    }

    /// <summary>空、nil、长短值及双读取器交错不会复用上一字段的有效字符。</summary>
    [Test]
    public void ScalarCharactersKeepReaderAndFieldOwnership()
    {
        using var first = Reader("<Double>" + new string('0', 4096) + "1.25</Double><Boolean/><Float xsi:nil=\"true\"/><Double>-0</Double>");
        using var second = Reader("<Boolean>f<![CDATA[als]]>e</Boolean><Float>INF</Float>");
        first.StartElement("Root");
        second.StartElement("Root");
        Assert.That(first.ReadDouble("Double"), Is.EqualTo(1.25));
        Assert.That(second.ReadBoolean("Boolean"), Is.False);
        Assert.That(first.ReadBoolean("Boolean"), Is.False);
        Assert.That(first.ReadFloat("Float"), Is.Zero);
        Assert.That(BitConverter.DoubleToInt64Bits(first.ReadDouble("Double")), Is.EqualTo(BitConverter.DoubleToInt64Bits(-0d)));
        first.EndElement();
        first.EnsureEnd();
        first.Dispose();
        first.Dispose();
        Assert.That(second.ReadFloat("Float"), Is.EqualTo(float.PositiveInfinity));
        second.EndElement();
        second.EnsureEnd();
    }

    /// <summary>无属性、不同命名空间及重新绑定前缀的字段只按完整属性身份识别空值，且不影响后继字段。</summary>
    [TestCase("<String>plain</String>", "plain", TestName = "XmlScalar_NilWithoutAttributes")]
    [TestCase("<String xsi:nil=\"true\"/>", null, TestName = "XmlScalar_NilTrueBetweenFields")]
    [TestCase("<String xsi:nil=\"1\"/>", null, TestName = "XmlScalar_NilOneBetweenFields")]
    [TestCase("<String xsi:nil=\"false\">value</String>", "value", TestName = "XmlScalar_NilFalseBetweenFields")]
    [TestCase("<String xsi:nil=\"0\">value</String>", "value", TestName = "XmlScalar_NilZeroBetweenFields")]
    [TestCase("<String nil=\"true\">unqualified</String>", "unqualified", TestName = "XmlScalar_NilUnqualifiedAttribute")]
    [TestCase("<String xmlns:xsi=\"urn:test:other\" xsi:nil=\"true\">foreign</String>", "foreign", TestName = "XmlScalar_NilReboundPrefix")]
    [TestCase("<String xmlns:n=\"" + UaXmlNames.SchemaInstanceNamespace + "\" n:nil=\"true\"/>", null, TestName = "XmlScalar_NilAlternatePrefix")]
    public void NilAttributeUsesItsNamespaceAndCurrentElement(string body, string? expected)
    {
        using var reader = Reader("<String>before</String>" + body + "<String>after</String><String xsi:nil=\"true\"/>");
        reader.StartElement("Root");
        Assert.That(reader.ReadString("String"), Is.EqualTo("before"));
        Assert.That(reader.ReadString("String"), Is.EqualTo(expected));
        Assert.That(reader.ReadString("String"), Is.EqualTo("after"));
        Assert.That(reader.ReadString("String"), Is.Null);
        reader.EndElement();
        reader.EnsureEnd();
    }

    /// <summary>结构错误、nil 错误和非法字符仍在正式 XML 读取入口拒绝。</summary>
    [TestCase("<Double>1<Double>2</Double></Double>", TestName = "XmlScalar_InvalidNestedElement")]
    [TestCase("<Double xsi:nil=\"true\">1</Double>", TestName = "XmlScalar_InvalidNilContent")]
    [TestCase("<Double xsi:nil=\"yes\"/>", TestName = "XmlScalar_InvalidNilAttribute")]
    [TestCase("<Double>1\u0000</Double>", TestName = "XmlScalar_InvalidNullCharacter")]
    [TestCase("<Double>&#xD800;</Double>", TestName = "XmlScalar_InvalidSurrogateEntity")]
    [TestCase("<Double>1", TestName = "XmlScalar_TruncatedElement")]
    public void InvalidScalarXmlIsRejected(string body)
    {
        using var reader = Reader(body);
        reader.StartElement("Root");
        Assert.That(Assert.Throws<UaException>(() => reader.ReadDouble("Double"))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>完整数组避免逐元素文本副本，输入销毁和后继读取不能修改已交付的独占结果。</summary>
    [TestCase(UaBuiltInType.Boolean, 70000)]
    [TestCase(UaBuiltInType.Float, 115000)]
    [TestCase(UaBuiltInType.Double, 190000)]
    public void LargeScalarArrayAvoidsIntermediateStrings(UaBuiltInType type, long maximumBytes)
    {
        const int length = 16384;
        var booleans = new bool[length];
        var singles = new float[length];
        var doubles = new double[length];
        for (var index = 0; index < length; index++)
        {
            booleans[index] = index % 3 != 1;
            singles[index] = index * 1.25f - 8192.5f;
            doubles[index] = index * 1.25 - 8192.5;
        }
        Array values = type switch
        {
            UaBuiltInType.Boolean => booleans,
            UaBuiltInType.Float => singles,
            UaBuiltInType.Double => doubles,
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
        var wire = UaXmlEncoding.EncodeVariant(new UaVariant(type, values, true));
        _ = UaXmlEncoding.DecodeVariant(wire);
        _ = UaXmlEncoding.DecodeVariant(wire);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var decoded = UaXmlEncoding.DecodeVariant(wire);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        wire.AsSpan().Clear();
        _ = UaXmlEncoding.DecodeVariant(UaXmlEncoding.EncodeVariant(UaVariant.FromInt32(-1)));
        Assert.That(decoded.Value, Is.EqualTo(values));
        Assert.That(allocated, Is.LessThan(maximumBytes));
    }

    /// <summary>标准转换器独立提供词法期望，避免测试重复实现被测解析算法。</summary>
    private static object ParseStandard(UaBuiltInType type, string value) => type switch
    {
        UaBuiltInType.Boolean => XmlConvert.ToBoolean(value),
        UaBuiltInType.Float => XmlConvert.ToSingle(value),
        UaBuiltInType.Double => XmlConvert.ToDouble(value),
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    /// <summary>分别进入公开的布尔、单精度和双精度入口，保留准确声明宽度。</summary>
    private static object ReadScalar(UaXmlReader reader, UaBuiltInType type) => type switch
    {
        UaBuiltInType.Boolean => reader.ReadBoolean(nameof(UaBuiltInType.Boolean)),
        UaBuiltInType.Float => reader.ReadFloat(nameof(UaBuiltInType.Float)),
        UaBuiltInType.Double => reader.ReadDouble(nameof(UaBuiltInType.Double)),
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    /// <summary>逐位验证有限浮点和负零，非数只比较其协议语义。</summary>
    private static void AssertValue(object actual, object expected)
    {
        if (expected is float single && !float.IsNaN(single))
            Assert.That(BitConverter.SingleToInt32Bits((float)actual), Is.EqualTo(BitConverter.SingleToInt32Bits(single)));
        else if (expected is double precision && !double.IsNaN(precision))
            Assert.That(BitConverter.DoubleToInt64Bits((double)actual), Is.EqualTo(BitConverter.DoubleToInt64Bits(precision)));
        else Assert.That(actual, Is.EqualTo(expected));
    }

    /// <summary>从实际 UTF-8 文档进入词法器，各字段共用同一命名空间和消息预算。</summary>
    private static UaXmlReader Reader(string body, UaEncodingLimits? limits = null) => new(Encoding.UTF8.GetBytes(
        "<Root xmlns=\"" + UaXmlNames.TypesNamespace + "\" xmlns:xsi=\"" + UaXmlNames.SchemaInstanceNamespace + "\">" + body + "</Root>"), limits: limits);
}
