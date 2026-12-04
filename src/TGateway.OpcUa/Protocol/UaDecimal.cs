using System;
using System.Globalization;
using System.Numerics;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 任意精度十进制值，实际数值为未缩放整数乘以十的负 Scale 次方；保留原始比例且不借用可变字节数组。
/// </summary>
public sealed partial class UaDecimal : IEquatable<UaDecimal>
{
    /// <summary>
    /// log10(2) 的向下有理近似，转换前估计十进制最少位数，不能因上界取整拒绝恰好满足配额的值。
    /// </summary>
    private const long MinimumDecimalDigitsNumerator = 301029995, MinimumDecimalDigitsDenominator = 1000000000;

    /// <summary>
    /// 固定整数和有符号比例，实例可在调用方、缓存与并发编码间安全共享。
    /// </summary>
    public UaDecimal(BigInteger unscaledValue, short scale = 0)
    {
        UnscaledValue = unscaledValue;
        Scale = scale;
    }

    /// <summary>
    /// 任意精度有符号整数，不经过浮点或 CLR decimal 中间表示。
    /// </summary>
    public BigInteger UnscaledValue { get; }

    /// <summary>
    /// 十进制小数位数，可以为负；正值保留末尾小数零。
    /// </summary>
    public short Scale { get; }

    /// <summary>
    /// 按整数和比例比较完整表示，不合并数值相同但声明精度不同的值。
    /// </summary>
    public bool Equals(UaDecimal? other) => other != null && Scale == other.Scale && UnscaledValue == other.UnscaledValue;

    /// <summary>
    /// 只有同类完整表示相同才相等。
    /// </summary>
    public override bool Equals(object? obj) => obj is UaDecimal other && Equals(other);

    /// <summary>
    /// 哈希与保留比例的相等规则一致。
    /// </summary>
    public override int GetHashCode() => HashCode.Combine(UnscaledValue, Scale);

    /// <summary>
    /// 使用文化无关的精确科学记数文本，不展开最高三万余个比例零。
    /// </summary>
    public override string ToString() => string.Concat(UnscaledValue.ToString(CultureInfo.InvariantCulture), "E",
        (-(int)Scale).ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// 对声明为 Decimal 的字段校验扩展身份和正文；空扩展保持协议空值，普通结构不能冒充数值。
    /// </summary>
    public static UaExtensionObject ValidateExtension(UaExtensionObject value)
    {
        if (value.EncodingId.IsNull && value.Encoding == UaExtensionObjectEncodings.None && value.Body == null)
        {
            return value;
        }
        if (value.EncodingId != new UaNodeId(UaDataTypeIds.Decimal)
            || value.Encoding != UaExtensionObjectEncodings.None && value.Encoding != UaExtensionObjectEncodings.Binary
                && value.Encoding != UaExtensionObjectEncodings.Xml
            || value.Encoding == UaExtensionObjectEncodings.None && value.Body != null
            || value.Encoding == UaExtensionObjectEncodings.Binary && (value.Body == null || value.Body.Length <= sizeof(short)))
        {
            throw new UaException(UaStatusCodes.BadTypeMismatch, "The extension object is not a valid Decimal value.");
        }
        if (value.Encoding == UaExtensionObjectEncodings.Xml && UaMessageEncoding.DecodeExtension(value) is not UaDecimal)
        {
            throw new UaException(UaStatusCodes.BadTypeMismatch, "The XML extension object is not a Decimal value.");
        }
        return value;
    }

    /// <summary>
    /// 文本编码前限制整数和十进制字符工作区，避免超限值先分配完整十进制字符串。
    /// </summary>
    internal string FormatInteger(UaEncodingLimits limits)
    {
        var bytes = UnscaledValue.GetByteCount();
        var bits = BigInteger.Abs(UnscaledValue).GetBitLength();
        var minimumDigits = bits == 0 ? 1 : (bits - 1) * MinimumDecimalDigitsNumerator / MinimumDecimalDigitsDenominator + 1;
        if (bytes > limits.MaxByteStringLength || minimumDigits + (UnscaledValue.Sign < 0 ? 1 : 0) > limits.MaxByteStringLength)
        {
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The Decimal integer exceeds its encoding limit.");
        }
        var text = UnscaledValue.ToString(CultureInfo.InvariantCulture);
        if (text.Length > limits.MaxByteStringLength)
        {
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The Decimal text exceeds its encoding limit.");
        }
        return text;
    }

    /// <summary>
    /// 只接受带可选正负号的十进制整数字符串，拒绝空值、分数、指数及空白，解析后仍核对整数存储预算。
    /// </summary>
    internal static BigInteger ParseInteger(string? text, UaEncodingLimits limits)
    {
        if (text == null || !BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "The Decimal unscaled value must be a signed integer string.");
        }
        if (value.GetByteCount() > limits.MaxByteStringLength)
        {
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The Decimal integer exceeds its decoding limit.");
        }
        return value;
    }
}
