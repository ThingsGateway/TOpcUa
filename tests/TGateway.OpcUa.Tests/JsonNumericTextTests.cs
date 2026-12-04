using System;
using System.Text;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>固定数字文本、枚举提示和特殊浮点的语法、消费位置及原有配额，不使用编码器生成测试输入。</summary>
public sealed class JsonNumericTextTests
{
    /// <summary>枚举提示只取末尾数值，长提示触发租用路径，转义不改变数字或特殊浮点值。</summary>
    [TestCase("signed", "\"\\u002b00042\"", "42")]
    [TestCase("unsigned", "\"00042\"", "42")]
    [TestCase("signed-enum", "\"提示_含下划线_\\u002d42\"", "-42")]
    [TestCase("unsigned-enum", "\"提示_含下划线_42\"", "42")]
    [TestCase("signed-enum", "long", "42")]
    [TestCase("unsigned-enum", "long", "42")]
    [TestCase("float", "\"\\u004eaN\"", "NaN")]
    [TestCase("double", "\"\\u002dInfinity\"", "-Infinity")]
    public void EscapedAndNamedScalarsKeepTheirValue(string kind, string json, string expected)
    {
        if (json == "long") json = "\"" + new string('中', 512) + "_42\"";
        var reader = new UaJsonReader(Encoding.UTF8.GetBytes("[" + json + ",17]"));
        Assert.That(reader.ReadArrayLength(0), Is.EqualTo(2));
        var value = Read(ref reader, kind);
        Assert.That(reader.ReadInt32(), Is.EqualTo(17));
        reader.EndArray();
        reader.EnsureEnd();
        Assert.That(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), Is.EqualTo(expected));
    }

    /// <summary>文本数值及特殊浮点的 null 继续恢复零，且不吞掉下一个数组成员。</summary>
    [TestCase("signed")]
    [TestCase("unsigned")]
    [TestCase("signed-enum")]
    [TestCase("unsigned-enum")]
    [TestCase("float")]
    [TestCase("double")]
    public void NullScalarsRetainDefaultsAndFollowingValue(string kind)
    {
        var reader = new UaJsonReader("[null,17]"u8);
        Assert.That(reader.ReadArrayLength(0), Is.EqualTo(2));
        Assert.That(Convert.ToDouble(Read(ref reader, kind), System.Globalization.CultureInfo.InvariantCulture), Is.Zero);
        Assert.That(reader.ReadInt32(), Is.EqualTo(17));
        reader.EndArray();
        reader.EnsureEnd();
    }

    /// <summary>无符号拒绝符号、整数文本拒绝 JSON 数字及空白、特殊浮点拒绝其他名称和普通数值文本。</summary>
    [TestCase("signed", "42")]
    [TestCase("signed", "\" 42\"")]
    [TestCase("signed", "\"9223372036854775808\"")]
    [TestCase("unsigned", "\"+42\"")]
    [TestCase("unsigned", "\"-0\"")]
    [TestCase("unsigned", "\"18446744073709551616\"")]
    [TestCase("signed-enum", "\"Hint_\"")]
    [TestCase("unsigned-enum", "\"Hint_+42\"")]
    [TestCase("signed-enum", "42.5")]
    [TestCase("float", "\"nan\"")]
    [TestCase("double", "\"1.25\"")]
    [TestCase("double", "\"+Infinity\"")]
    public void InvalidScalarSyntaxKeepsDecodingError(string kind, string json)
    {
        Assert.That(ReadFailure(Encoding.UTF8.GetBytes(json), kind), Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>失败发生在文本已消费之后，后继数组元素仍由原读取器继续消费。</summary>
    [TestCase("signed")]
    [TestCase("unsigned")]
    [TestCase("signed-enum")]
    [TestCase("unsigned-enum")]
    [TestCase("float")]
    [TestCase("double")]
    public void InvalidTextLeavesReaderAtTheNextValue(string kind)
    {
        var reader = new UaJsonReader("[\"invalid\",17]"u8);
        Assert.That(reader.ReadArrayLength(0), Is.EqualTo(2));
        uint? status = null;
        try { Read(ref reader, kind); }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(reader.ReadInt32(), Is.EqualTo(17));
        reader.EndArray();
        reader.EnsureEnd();
    }

    /// <summary>保留原解码字符预算，移除临时字符串不能让同一消息绕过第二个字段的累计限制。</summary>
    [TestCase("signed", "1234567890123456789")]
    [TestCase("unsigned", "18446744073709551615")]
    [TestCase("signed-enum", "Hint_1234567890")]
    [TestCase("unsigned-enum", "Hint_1234567890")]
    [TestCase("float", "-Infinity")]
    [TestCase("double", "-Infinity")]
    public void NumericTextKeepsTheCumulativeQuota(string kind, string text)
    {
        var input = Encoding.UTF8.GetBytes("[\"" + text + "\",\"" + text + "\"]");
        var reader = new UaJsonReader(input, limits: new UaEncodingLimits(maxMessageLength: input.Length, maxByteStringLength: text.Length));
        Assert.That(reader.ReadArrayLength(0), Is.EqualTo(2));
        Read(ref reader, kind);
        uint? status = null;
        try { Read(ref reader, kind); }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>数字解析前仍严格验证原始 UTF8 和代理项，不允许解析器静默替换非法字符。</summary>
    [TestCase("signed")]
    [TestCase("unsigned")]
    [TestCase("signed-enum")]
    [TestCase("unsigned-enum")]
    [TestCase("float")]
    [TestCase("double")]
    public void NumericTextRejectsInvalidUnicode(string kind)
    {
        Assert.That(ReadFailure("\"\\ud800\""u8.ToArray(), kind), Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(ReadFailure(new byte[] { (byte)'"', byte.MaxValue, (byte)'"' }, kind), Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>只调用现有公开读取器，测试可同时覆盖数值、枚举及浮点的各自入口。</summary>
    private static object Read(ref UaJsonReader reader, string kind) => kind switch
    {
        "signed" => reader.ReadInt64(),
        "unsigned" => reader.ReadUInt64(),
        "signed-enum" => reader.ReadEnumeration(),
        "unsigned-enum" => reader.ReadUnsignedEnumeration(),
        "float" => reader.ReadFloat(),
        "double" => reader.ReadDouble(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>构造阶段词法错误和读取阶段格式错误均返回原始协议状态供断言。</summary>
    private static uint? ReadFailure(byte[] input, string kind)
    {
        try
        {
            var reader = new UaJsonReader(input);
            Read(ref reader, kind);
            reader.EnsureEnd();
            return null;
        }
        catch (UaException exception) { return exception.StatusCode; }
    }
}
