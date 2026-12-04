using System;
using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// Decimal 使用独立字节向量和精确整数字符串验证，不能用 DTO 的自往返掩盖不同的标准线格式。
/// </summary>
public sealed class DecimalTests
{
    /// <summary>
    /// 固定 Decimal 自身身份，不能用 DecimalDataType 或不存在的编码节点替代。
    /// </summary>
    private static readonly UaNodeId DecimalType = new(UaDataTypeIds.Decimal);

    /// <summary>
    /// 零值、符号扩展、超出 UInt64 的整数和比例极值都使用无内层长度的独立标准正文。
    /// </summary>
    [TestCase("0", (short)0, "000000", TestName = "Decimal_BinaryZero")]
    [TestCase("150", (short)2, "02009600", TestName = "Decimal_BinaryPositiveSign")]
    [TestCase("-129", (short)-3, "FDFF7FFF", TestName = "Decimal_BinaryNegativeSign")]
    [TestCase("18446744073709551616", short.MaxValue, "FF7F000000000000000001", TestName = "Decimal_BinaryBeyondUInt64")]
    [TestCase("-1", short.MinValue, "0080FF", TestName = "Decimal_BinaryMinimumScale")]
    public void IndependentBinaryBodiesKeepSignedPrecision(string integer, short scale, string hex)
    {
        var model = new UaDecimal(BigInteger.Parse(integer, CultureInfo.InvariantCulture), scale);
        var extension = UaMessageEncoding.EncodeExtension(model);
        Assert.That(extension.EncodingId, Is.EqualTo(DecimalType));
        Assert.That(extension.Body, Is.EqualTo(Convert.FromHexString(hex)));
        var restored = (UaDecimal)UaMessageEncoding.DecodeExtension(extension)!;
        Assert.That(restored.UnscaledValue.ToString(CultureInfo.InvariantCulture), Is.EqualTo(integer));
        Assert.That(restored.Scale, Is.EqualTo(scale));
        Assert.That(restored.Equals(model), Is.True);
    }

    /// <summary>
    /// 外层 Length 覆盖比例和全部整数八位组，紧邻的兄弟值不能被专用解码吞入。
    /// </summary>
    [Test]
    public void ExtensionLengthAndSiblingValuesHaveIndependentBoundaries()
    {
        var extension = UaMessageEncoding.EncodeExtension(new UaDecimal(150, 2));
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteExtensionObject(extension);
        writer.WriteInt32(17);
        Assert.That(buffer.WrittenSpan.ToArray(), Is.EqualTo(Convert.FromHexString("003201040000000200960011000000")));
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        var restored = (UaDecimal)UaMessageEncoding.DecodeExtension(reader.ReadExtensionObject())!;
        Assert.That(restored.UnscaledValue, Is.EqualTo(new BigInteger(150)));
        Assert.That(reader.ReadInt32(), Is.EqualTo(17));
        reader.EnsureEnd();
        Assert.That(UaMessageEncoding.DecodeExtension(UaMessageEncoding.EncodeExtension(new DecimalDataType { Scale = 2, Value = new byte[] { 150, 0 } })),
            Is.TypeOf<DecimalDataType>());
    }

    /// <summary>
    /// 缺少比例或整数的正文是无效值，拒绝后有效扩展仍能正常解码。
    /// </summary>
    [TestCase("", TestName = "Decimal_RejectEmptyBody")]
    [TestCase("00", TestName = "Decimal_RejectTruncatedScale")]
    [TestCase("0000", TestName = "Decimal_RejectMissingInteger")]
    public void InvalidBinaryBodiesDoNotBecomeZero(string hex)
    {
        var error = Assert.Throws<UaException>(() => UaMessageEncoding.DecodeExtension(
            new UaExtensionObject(DecimalType, (byte)UaExtensionObjectEncodings.Binary, Convert.FromHexString(hex))));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(((UaDecimal)UaMessageEncoding.DecodeExtension(UaMessageEncoding.EncodeExtension(new UaDecimal(0)))!).UnscaledValue.IsZero, Is.True);
    }

    /// <summary>
    /// Compact、Verbose 和 RawData 保留同一整数文本；XML 的 Value 也不能使用 ByteString 的 Base64 形式。
    /// </summary>
    [Test]
    public void TextModesKeepIntegerStringsAndTheSeparateDtoIdentity()
    {
        const string integer = "-123456789012345678901234567890123456789";
        var model = new UaDecimal(BigInteger.Parse(integer, CultureInfo.InvariantCulture), -7);
        foreach (var options in new[] { UaJsonEncodingOptions.Compact, UaJsonEncodingOptions.Verbose, UaJsonEncodingOptions.RawData })
        {
            var encoded = UaJsonEncoding.EncodeMessage(model, options: options);
            using var json = JsonDocument.Parse(encoded);
            Assert.That(json.RootElement.GetProperty("Scale").GetInt16(), Is.EqualTo(-7));
            Assert.That(json.RootElement.GetProperty("Value").GetString(), Is.EqualTo(integer));
            Assert.That((UaDecimal)UaJsonEncoding.DecodeMessage(encoded, DecimalType), Is.EqualTo(model));
        }
        var expected = "<Decimal xmlns=\"" + UaXmlNames.TypesNamespace + "\"><Scale>-7</Scale><Value>" + integer + "</Value></Decimal>";
        XmlCodecTests.AssertXml(UaXmlEncoding.EncodeMessage(model), expected);
        Assert.That((UaDecimal)UaXmlEncoding.DecodeMessage(Encoding.UTF8.GetBytes(expected)), Is.EqualTo(model));
        var xmlExtension = UaXmlEncoding.EncodeExtension(model);
        Assert.That(xmlExtension.EncodingId, Is.EqualTo(DecimalType));
        Assert.That((UaDecimal)UaMessageEncoding.DecodeExtension(xmlExtension)!, Is.EqualTo(model));
        Assert.That(UaXmlEncoding.ConvertExtension(xmlExtension, (byte)UaExtensionObjectEncodings.Binary,
            new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri })).Body, Is.EqualTo(UaMessageEncoding.EncodeExtension(model).Body));
    }

    /// <summary>
    /// 数值 token、分数、指数、空白、重复控制字段及比例溢出都不能改变 Decimal 的整数合同。
    /// </summary>
    [TestCase("{\"Value\":1}", TestName = "Decimal_JsonNumericValue")]
    [TestCase("{\"Value\":\"1.5\"}", TestName = "Decimal_JsonFraction")]
    [TestCase("{\"Value\":\"1e2\"}", TestName = "Decimal_JsonExponent")]
    [TestCase("{\"Value\":\" 1\"}", TestName = "Decimal_JsonWhitespace")]
    [TestCase("{\"Value\":null}", TestName = "Decimal_JsonNullInteger")]
    [TestCase("{\"Value\":\"\"}", TestName = "Decimal_JsonEmptyInteger")]
    [TestCase("{\"Scale\":32768}", TestName = "Decimal_JsonScaleOverflow")]
    [TestCase("{\"Scale\":1,\"Scale\":2}", TestName = "Decimal_JsonDuplicateScale")]
    [TestCase("{\"Value\":\"1\",\"Value\":\"2\"}", TestName = "Decimal_JsonDuplicateValue")]
    public void InvalidJsonValuesAreRejected(string json)
    {
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeMessage(Encoding.UTF8.GetBytes(json), DecimalType))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>
    /// XML 与 JSON 对整数使用相同词法；重复字段必须被拒绝，不能采用最后一个值。
    /// </summary>
    [TestCase("<Value>1.5</Value>", TestName = "Decimal_XmlFraction")]
    [TestCase("<Value>1e2</Value>", TestName = "Decimal_XmlExponent")]
    [TestCase("<Value />", TestName = "Decimal_XmlEmptyInteger")]
    [TestCase("<Scale>1</Scale><Scale>2</Scale>", TestName = "Decimal_XmlDuplicateScale")]
    [TestCase("<Value>1</Value><Value>2</Value>", TestName = "Decimal_XmlDuplicateValue")]
    public void InvalidXmlValuesAreRejected(string fields)
    {
        var xml = Encoding.UTF8.GetBytes("<Decimal xmlns=\"" + UaXmlNames.TypesNamespace + "\">" + fields + "</Decimal>");
        Assert.That(Assert.Throws<UaException>(() => UaXmlEncoding.DecodeMessage(xml))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>
    /// 整数八位组的准确上限与相邻超限分别校验；小端符号字节计入预算。
    /// </summary>
    [Test]
    public void IntegerByteQuotasIncludeTheSignOctet()
    {
        var limits = new UaEncodingLimits(maxMessageLength: 512, maxByteStringLength: 1);
        var valid = UaMessageEncoding.EncodeExtension(new UaDecimal(127), limits);
        Assert.That(valid.Body, Is.EqualTo(new byte[] { 0, 0, 127 }));
        Assert.That(((UaDecimal)UaMessageEncoding.DecodeExtension(valid, limits)!).UnscaledValue, Is.EqualTo(new BigInteger(127)));
        Assert.That(Assert.Throws<UaException>(() => UaMessageEncoding.EncodeExtension(new UaDecimal(128), limits))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var excessive = new UaExtensionObject(DecimalType, (byte)UaExtensionObjectEncodings.Binary, new byte[] { 0, 0, 128, 0 });
        Assert.That(Assert.Throws<UaException>(() => UaMessageEncoding.DecodeExtension(excessive, limits))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>
    /// 数组和矩阵中的每个 Decimal 都拥有独立扩展长度，三种编码保留形状、空值及精确整数。
    /// </summary>
    [Test]
    public void ExtensionMatricesPreserveEachIntegerAndNullElement()
    {
        var integer = BigInteger.One << 180;
        var elements = new[] { UaMessageEncoding.EncodeExtension(new UaDecimal(integer, 3)), default,
            UaMessageEncoding.EncodeExtension(new UaDecimal(-integer, -3)), UaMessageEncoding.EncodeExtension(new UaDecimal(0, short.MaxValue)) };
        var matrix = new UaVariant(UaBuiltInType.ExtensionObject, elements, true, new[] { 2, 2 });
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteVariant(matrix);
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        foreach (var restored in new[] { reader.ReadVariant(), UaJsonEncoding.DecodeVariant(UaJsonEncoding.EncodeVariant(matrix)),
            UaXmlEncoding.DecodeVariant(UaXmlEncoding.EncodeVariant(matrix)) })
        {
            Assert.That(restored.Dimensions, Is.EqualTo(new[] { 2, 2 }));
            var values = (UaExtensionObject[])restored.Value!;
            Assert.That(((UaDecimal)UaMessageEncoding.DecodeExtension(values[0])!).UnscaledValue, Is.EqualTo(integer));
            Assert.That(values[1].EncodingId.IsNull, Is.True);
            Assert.That(((UaDecimal)UaMessageEncoding.DecodeExtension(values[2])!).UnscaledValue, Is.EqualTo(-integer));
            Assert.That(((UaDecimal)UaMessageEncoding.DecodeExtension(values[3])!).Scale, Is.EqualTo(short.MaxValue));
        }
        reader.EnsureEnd();
    }
}
