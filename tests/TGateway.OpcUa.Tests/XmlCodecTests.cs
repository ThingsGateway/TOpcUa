using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml.Linq;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 以独立 XML 元素验证内置值、矩阵、错误与配额，避免编码和解码共享相同格式错误仍通过往返。
/// </summary>
public sealed class XmlCodecTests
{
    /// <summary>
    /// 业务身份使用固定 URI 目录，协议测试不修改全局或真实客户端映射。
    /// </summary>
    private static readonly UaTextEncodingContext Context = new(new[] { UaBinarySchema.UaNamespaceUri, "urn:xml:测试" },
        new[] { "urn:local", "urn:remote" });

    /// <summary>
    /// 标量黄金元素独立于生产源生成表，覆盖完整线宽、特殊浮点、空文本及复合内置值。
    /// </summary>
    public static IEnumerable<TestCaseData> Scalars()
    {
        yield return Case("Boolean", new UaVariant(UaBuiltInType.Boolean, true), "<Boolean>true</Boolean>");
        yield return Case("SByteMinimum", new UaVariant(UaBuiltInType.SByte, sbyte.MinValue), "<SByte>-128</SByte>");
        yield return Case("ByteMaximum", new UaVariant(UaBuiltInType.Byte, byte.MaxValue), "<Byte>255</Byte>");
        yield return Case("Int16Minimum", new UaVariant(UaBuiltInType.Int16, short.MinValue), "<Int16>-32768</Int16>");
        yield return Case("UInt16Maximum", new UaVariant(UaBuiltInType.UInt16, ushort.MaxValue), "<UInt16>65535</UInt16>");
        yield return Case("Int32Minimum", new UaVariant(UaBuiltInType.Int32, int.MinValue), "<Int32>-2147483648</Int32>");
        yield return Case("UInt32Maximum", new UaVariant(UaBuiltInType.UInt32, uint.MaxValue), "<UInt32>4294967295</UInt32>");
        yield return Case("Int64Minimum", UaVariant.FromInt64(long.MinValue), "<Int64>-9223372036854775808</Int64>");
        yield return Case("Int64Maximum", UaVariant.FromInt64(long.MaxValue), "<Int64>9223372036854775807</Int64>");
        yield return Case("UInt64Maximum", UaVariant.FromUInt64(ulong.MaxValue), "<UInt64>18446744073709551615</UInt64>");
        yield return Case("FloatFinite", UaVariant.FromFloat(1.25f), "<Float>1.25</Float>");
        yield return Case("FloatInfinity", UaVariant.FromFloat(float.PositiveInfinity), "<Float>INF</Float>");
        yield return Case("FloatNaN", UaVariant.FromFloat(float.NaN), "<Float>NaN</Float>");
        yield return Case("DoubleFinite", UaVariant.FromDouble(-1.25), "<Double>-1.25</Double>");
        yield return Case("DoubleNegativeInfinity", UaVariant.FromDouble(double.NegativeInfinity), "<Double>-INF</Double>");
        yield return Case("DoubleNegativeZero", UaVariant.FromDouble(-0.0), "<Double>-0</Double>");
        yield return Case("StringUnicode", new UaVariant(UaBuiltInType.String, " 中<&>\r\n文 "), "<String> 中&lt;&amp;&gt;&#xD;\n文 </String>");
        yield return Case("StringNull", new UaVariant(UaBuiltInType.String, null), "<String xsi:nil=\"true\" />");
        yield return Case("StringEmpty", new UaVariant(UaBuiltInType.String, ""), "<String />");
        yield return Case("DateTimeTicks", UaVariant.FromDateTime(new DateTime(2026, 12, 1, 2, 3, 4, DateTimeKind.Utc).AddTicks(1234567)),
            "<DateTime>2026-12-01T02:03:04.1234567Z</DateTime>");
        yield return Case("Guid", new UaVariant(UaBuiltInType.Guid, Guid.Parse("00112233-4455-6677-8899-aabbccddeeff")),
            "<Guid><String>00112233-4455-6677-8899-aabbccddeeff</String></Guid>");
        yield return Case("ByteString", new UaVariant(UaBuiltInType.ByteString, new byte[] { 0, 255, 1 }), "<ByteString>AP8B</ByteString>");
        yield return Case("ByteStringNull", new UaVariant(UaBuiltInType.ByteString, null), "<ByteString xsi:nil=\"true\" />");
        yield return Case("ByteStringEmpty", new UaVariant(UaBuiltInType.ByteString, Array.Empty<byte>()), "<ByteString />");
        yield return Case("XmlElement", new UaVariant(UaBuiltInType.XmlElement, "<v xmlns=\"urn:xml:value\">中</v>"),
            "<XmlElement><v xmlns=\"urn:xml:value\">中</v></XmlElement>");
        yield return Case("NodeString", new UaVariant(UaBuiltInType.NodeId, new UaNodeId("文本;id", 1)), "<NodeId><Identifier>ns=1;s=文本;id</Identifier></NodeId>");
        yield return Case("NodeGuid", new UaVariant(UaBuiltInType.NodeId, new UaNodeId(Guid.Empty, 1)),
            "<NodeId><Identifier>ns=1;g=00000000-0000-0000-0000-000000000000</Identifier></NodeId>");
        yield return Case("NodeOpaque", new UaVariant(UaBuiltInType.NodeId, new UaNodeId(new byte[] { 0, 255 }, 1)), "<NodeId><Identifier>ns=1;b=AP8=</Identifier></NodeId>");
        yield return Case("NodeNull", new UaVariant(UaBuiltInType.NodeId, default(UaNodeId)), "<NodeId xsi:nil=\"true\" />");
        yield return Case("ExpandedRemote", new UaVariant(UaBuiltInType.ExpandedNodeId, new UaExpandedNodeId(new UaNodeId("Remote"), "urn:unknown", 1)),
            "<ExpandedNodeId><Identifier>svr=1;nsu=urn:unknown;s=Remote</Identifier></ExpandedNodeId>");
        yield return Case("StatusCode", new UaVariant(UaBuiltInType.StatusCode, UaStatusCodes.BadTypeMismatch | UaStatusCodeMasks.Overflow),
            "<StatusCode><Code>" + (UaStatusCodes.BadTypeMismatch | UaStatusCodeMasks.Overflow).ToString(CultureInfo.InvariantCulture) + "</Code></StatusCode>");
        yield return Case("QualifiedName", new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(1, "Name:值")),
            "<QualifiedName><NamespaceIndex>1</NamespaceIndex><Name>Name:值</Name></QualifiedName>");
        yield return Case("LocalizedText", new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("", "zh-CN")),
            "<LocalizedText><Locale>zh-CN</Locale><Text /></LocalizedText>");
        yield return Case("OpaqueBinary", new UaVariant(UaBuiltInType.ExtensionObject,
            new UaExtensionObject(new UaNodeId("Vendor.Binary", 1), (byte)UaExtensionObjectEncodings.Binary, new byte[] { 0, 255, 1 })),
            "<ExtensionObject><TypeId><Identifier>ns=1;s=Vendor.Binary</Identifier></TypeId><Body><ByteString>AP8B</ByteString></Body></ExtensionObject>");
        yield return Case("OpaqueXml", new UaVariant(UaBuiltInType.ExtensionObject,
            new UaExtensionObject(new UaNodeId("Vendor.Xml", 1), (byte)UaExtensionObjectEncodings.Xml, Encoding.UTF8.GetBytes("<v xmlns=\"urn:vendor\">中</v>"))),
            "<ExtensionObject><TypeId><Identifier>ns=1;s=Vendor.Xml</Identifier></TypeId><Body><v xmlns=\"urn:vendor\">中</v></Body></ExtensionObject>");
    }

    /// <summary>
    /// 数组用独立 ListOf 包装与逐元素名称验证，不能把 Byte 数组误作单个 ByteString。
    /// </summary>
    public static IEnumerable<TestCaseData> Arrays()
    {
        yield return Case("BooleanArray", new UaVariant(UaBuiltInType.Boolean, new[] { false, true }, true), "<ListOfBoolean><Boolean>false</Boolean><Boolean>true</Boolean></ListOfBoolean>");
        yield return Case("SByteArray", new UaVariant(UaBuiltInType.SByte, new[] { sbyte.MinValue, sbyte.MaxValue }, true), "<ListOfSByte><SByte>-128</SByte><SByte>127</SByte></ListOfSByte>");
        yield return Case("ByteArray", new UaVariant(UaBuiltInType.Byte, new byte[] { 0, 255 }, true), "<ListOfByte><Byte>0</Byte><Byte>255</Byte></ListOfByte>");
        yield return Case("Int16Array", new UaVariant(UaBuiltInType.Int16, new short[] { -1, 2 }, true), "<ListOfInt16><Int16>-1</Int16><Int16>2</Int16></ListOfInt16>");
        yield return Case("UInt16Array", new UaVariant(UaBuiltInType.UInt16, new ushort[] { 0, ushort.MaxValue }, true), "<ListOfUInt16><UInt16>0</UInt16><UInt16>65535</UInt16></ListOfUInt16>");
        yield return Case("Int32Array", new UaVariant(UaBuiltInType.Int32, new[] { int.MinValue, int.MaxValue }, true), "<ListOfInt32><Int32>-2147483648</Int32><Int32>2147483647</Int32></ListOfInt32>");
        yield return Case("UInt32Array", new UaVariant(UaBuiltInType.UInt32, new[] { uint.MaxValue }, true), "<ListOfUInt32><UInt32>4294967295</UInt32></ListOfUInt32>");
        yield return Case("Int64Array", new UaVariant(UaBuiltInType.Int64, new[] { long.MinValue, long.MaxValue }, true), "<ListOfInt64><Int64>-9223372036854775808</Int64><Int64>9223372036854775807</Int64></ListOfInt64>");
        yield return Case("UInt64Array", new UaVariant(UaBuiltInType.UInt64, new[] { ulong.MaxValue }, true), "<ListOfUInt64><UInt64>18446744073709551615</UInt64></ListOfUInt64>");
        yield return Case("FloatArray", new UaVariant(UaBuiltInType.Float, new[] { float.NaN, float.NegativeInfinity }, true), "<ListOfFloat><Float>NaN</Float><Float>-INF</Float></ListOfFloat>");
        yield return Case("DoubleArray", new UaVariant(UaBuiltInType.Double, new[] { -0.0, double.PositiveInfinity }, true), "<ListOfDouble><Double>-0</Double><Double>INF</Double></ListOfDouble>");
        yield return Case("StringArray", new UaVariant(UaBuiltInType.String, new string?[] { null, "", " 中 " }, true), "<ListOfString><String xsi:nil=\"true\" /><String /><String> 中 </String></ListOfString>");
        yield return Case("DateTimeArray", new UaVariant(UaBuiltInType.DateTime, new[] { DateTime.UnixEpoch }, true), "<ListOfDateTime><DateTime>1970-01-01T00:00:00Z</DateTime></ListOfDateTime>");
        yield return Case("GuidArray", new UaVariant(UaBuiltInType.Guid, new[] { Guid.Empty }, true), "<ListOfGuid><Guid><String>00000000-0000-0000-0000-000000000000</String></Guid></ListOfGuid>");
        yield return Case("ByteStringArray", new UaVariant(UaBuiltInType.ByteString, new byte[]?[] { null, Array.Empty<byte>(), new byte[] { 0, 255 } }, true), "<ListOfByteString><ByteString xsi:nil=\"true\" /><ByteString /><ByteString>AP8=</ByteString></ListOfByteString>");
        yield return Case("XmlArray", new UaVariant(UaBuiltInType.XmlElement, new string?[] { null, "<x xmlns=\"urn:x\" />" }, true), "<ListOfXmlElement><XmlElement xsi:nil=\"true\" /><XmlElement><x xmlns=\"urn:x\" /></XmlElement></ListOfXmlElement>");
        yield return Case("NodeArray", new UaVariant(UaBuiltInType.NodeId, new[] { UaNodeIds.Int32 }, true), "<ListOfNodeId><NodeId><Identifier>" + UaNodeIds.Int32 + "</Identifier></NodeId></ListOfNodeId>");
        yield return Case("ExpandedArray", new UaVariant(UaBuiltInType.ExpandedNodeId, new[] { new UaExpandedNodeId(UaNodeIds.String) }, true), "<ListOfExpandedNodeId><ExpandedNodeId><Identifier>" + UaNodeIds.String + "</Identifier></ExpandedNodeId></ListOfExpandedNodeId>");
        yield return Case("StatusArray", new UaVariant(UaBuiltInType.StatusCode, new[] { UaStatusCodes.Good }, true), "<ListOfStatusCode><StatusCode><Code>0</Code></StatusCode></ListOfStatusCode>");
        yield return Case("QualifiedArray", new UaVariant(UaBuiltInType.QualifiedName, new[] { new UaQualifiedName(1, "A") }, true), "<ListOfQualifiedName><QualifiedName><NamespaceIndex>1</NamespaceIndex><Name>A</Name></QualifiedName></ListOfQualifiedName>");
        yield return Case("LocalizedArray", new UaVariant(UaBuiltInType.LocalizedText, new[] { new UaLocalizedText("A") }, true), "<ListOfLocalizedText><LocalizedText><Text>A</Text></LocalizedText></ListOfLocalizedText>");
        yield return Case("ExtensionArray", new UaVariant(UaBuiltInType.ExtensionObject, new[] { new UaExtensionObject(UaNodeIds.Range) }, true), "<ListOfExtensionObject><ExtensionObject><TypeId><Identifier>" + UaNodeIds.Range + "</Identifier></TypeId></ExtensionObject></ListOfExtensionObject>");
        yield return Case("DataValueArray", new UaVariant(UaBuiltInType.DataValue, new[] { new UaDataValue(null) }, true), "<ListOfDataValue><DataValue><StatusCode><Code>0</Code></StatusCode><SourcePicoseconds>0</SourcePicoseconds><ServerPicoseconds>0</ServerPicoseconds></DataValue></ListOfDataValue>");
        yield return Case("VariantArray", new UaVariant(UaBuiltInType.Variant, new[] { UaVariant.FromUInt64(ulong.MaxValue), default }, true), "<ListOfVariant><Variant><Value><UInt64>18446744073709551615</UInt64></Value></Variant><Variant><Value xsi:nil=\"true\" /></Variant></ListOfVariant>");
    }

    /// <summary>
    /// 先独立核对输出结构，再从黄金输入恢复准确 CLR 存储；非空数组必须独占，零元素数组允许共享不可变实例。
    /// </summary>
    [TestCaseSource(nameof(Scalars))]
    [TestCaseSource(nameof(Arrays))]
    public void BuiltInsMatchIndependentXmlElements(UaVariant value, string expected)
    {
        var encoded = UaXmlEncoding.EncodeVariant(value, Context);
        var golden = Document(expected);
        AssertXml(encoded, golden);
        var input = Encoding.UTF8.GetBytes(golden);
        var decoded = UaXmlEncoding.DecodeVariant(input, Context);
        Array.Fill(input, (byte)' ');
        Assert.That(decoded.Type, Is.EqualTo(value.Type));
        Assert.That(decoded.IsArray, Is.EqualTo(value.IsArray));
        Assert.That(UaValueOperations.ContentEquals(decoded, value), Is.True);
        if (value.Value is Array { Length: > 0 } original) Assert.That(decoded.Value, Is.Not.SameAs(original));
        if (value.Type == UaBuiltInType.Double && !value.IsArray && value.GetDouble() == 0)
            Assert.That(BitConverter.DoubleToInt64Bits(decoded.GetDouble()), Is.EqualTo(BitConverter.DoubleToInt64Bits(value.GetDouble())));
    }

    /// <summary>
    /// 显式空数组、null 数组及空 Variant 不合并，全部保持可独立识别的 XML 类型身份。
    /// </summary>
    [Test]
    public void NullEmptyAndAbsentValuesKeepTheirDistinctShapes()
    {
        var missing = UaXmlEncoding.DecodeVariant(UaXmlEncoding.EncodeVariant(default));
        Assert.That(missing.Type, Is.EqualTo(UaBuiltInType.Null));
        foreach (var values in new int[]?[] { null, Array.Empty<int>() })
        {
            var value = new UaVariant(UaBuiltInType.Int32, values, true);
            var restored = UaXmlEncoding.DecodeVariant(UaXmlEncoding.EncodeVariant(value));
            Assert.That(restored.Type, Is.EqualTo(UaBuiltInType.Int32));
            Assert.That(restored.IsArray, Is.True);
            if (values == null) Assert.That(restored.Value, Is.Null);
            else Assert.That(restored.Value, Is.TypeOf<int[]>().And.Empty);
        }
        var missingData = UaXmlEncoding.DecodeDataValue(UaXmlEncoding.EncodeDataValue(new UaDataValue(null)));
        var nullData = UaXmlEncoding.DecodeDataValue(UaXmlEncoding.EncodeDataValue(new UaDataValue(default(UaVariant))));
        Assert.That(missingData.Value, Is.Null);
        Assert.That(nullData.Value, Is.Not.Null);
        Assert.That(nullData.Value!.Value.Type, Is.EqualTo(UaBuiltInType.Null));
    }

    /// <summary>
    /// 矩阵必须采用 Matrix/Dimensions/Elements，展平元素不能额外套 ListOf 包装。
    /// </summary>
    [Test]
    public void MatrixUsesInlineElementsAndIndependentDimensions()
    {
        var values = new[] { 0UL, 1UL, 2UL, ulong.MaxValue };
        var shape = new[] { 2, 2 };
        var value = new UaVariant(UaBuiltInType.UInt64, values, true, shape);
        const string body = "<Matrix><Dimensions><Int32>2</Int32><Int32>2</Int32></Dimensions><Elements><UInt64>0</UInt64><UInt64>1</UInt64><UInt64>2</UInt64><UInt64>18446744073709551615</UInt64></Elements></Matrix>";
        AssertXml(UaXmlEncoding.EncodeVariant(value), Document(body));
        var decoded = UaXmlEncoding.DecodeVariant(Encoding.UTF8.GetBytes(Document(body)));
        Assert.That(UaValueOperations.ContentEquals(value, decoded), Is.True);
        Assert.That(decoded.Dimensions, Is.Not.SameAs(shape));
        Assert.That(decoded.Value, Is.Not.SameAs(values));
    }

    /// <summary>
    /// 无命名空间的 XML 正文在有默认命名空间的包装内仍保持无命名空间，不能被外层身份污染。
    /// </summary>
    [Test]
    public void InlineXmlPreservesItsNamespaceWithoutInheritingTheWrapper()
    {
        var value = new UaVariant(UaBuiltInType.XmlElement, "<v a=\"1\"><x /></v>");
        var bytes = UaXmlEncoding.EncodeVariant(value);
        var root = XElement.Parse(Encoding.UTF8.GetString(bytes));
        var inline = root.Descendants().Single(element => element.Name.LocalName == "v");
        Assert.That(inline.Name.NamespaceName, Is.Empty);
        Assert.That(inline.Element("x"), Is.Not.Null);
        var decoded = UaXmlEncoding.DecodeVariant(bytes);
        Assert.That(XElement.Parse((string)decoded.Value!).Name.NamespaceName, Is.Empty);
    }

    /// <summary>
    /// 独立输入同时证明双时标精度、完整品质、零诊断索引及皮秒饱和行为。
    /// </summary>
    [Test]
    public void DataValuesAndDiagnosticsRetainPresenceStatusAndPrecision()
    {
        var code = UaStatusCodes.BadTypeMismatch | UaStatusCodeMasks.Overflow;
        var xml = "<DataValue xmlns=\"" + UaXmlNames.TypesNamespace + "\"><Value><Value><UInt64>18446744073709551615</UInt64></Value></Value>"
            + "<StatusCode><Code>" + code.ToString(CultureInfo.InvariantCulture) + "</Code></StatusCode><SourceTimestamp>2026-12-01T00:00:00.0000001Z</SourceTimestamp>"
            + "<SourcePicoseconds>65535</SourcePicoseconds><ServerTimestamp>2026-12-01T00:00:00.0000002Z</ServerTimestamp><ServerPicoseconds>1</ServerPicoseconds></DataValue>";
        var value = UaXmlEncoding.DecodeDataValue(Encoding.UTF8.GetBytes(xml));
        Assert.That(value.Value!.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue));
        Assert.That(value.StatusCode, Is.EqualTo(code));
        Assert.That(value.SourceTimestamp!.Value.Ticks + 1, Is.EqualTo(value.ServerTimestamp!.Value.Ticks));
        Assert.That(value.SourcePicoseconds, Is.EqualTo(UaDataValue.MaximumPicoseconds));
        Assert.That(value.ServerPicoseconds, Is.EqualTo(1));
        var restored = UaXmlEncoding.DecodeDataValue(UaXmlEncoding.EncodeDataValue(value));
        Assert.That(restored, Is.EqualTo(value));
        using var reader = new UaXmlReader(Encoding.UTF8.GetBytes("<DiagnosticInfo xmlns=\"" + UaXmlNames.TypesNamespace + "\"><SymbolicId>0</SymbolicId><InnerDiagnosticInfo><AdditionalInfo>x</AdditionalInfo></InnerDiagnosticInfo></DiagnosticInfo>"));
        var diagnostic = reader.ReadDiagnosticInfo("DiagnosticInfo");
        reader.EnsureEnd();
        Assert.That(diagnostic!.SymbolicId, Is.Zero);
        Assert.That(diagnostic.NamespaceUri, Is.Null);
        Assert.That(diagnostic.InnerDiagnosticInfo!.AdditionalInfo, Is.EqualTo("x"));
    }

    /// <summary>
    /// 非法词法、混合数组、身份错误及矩阵不变量各自必须拒绝，名称只使用安全的固定标签。
    /// </summary>
    public static IEnumerable<TestCaseData> InvalidValues()
    {
        yield return Invalid("BooleanLexical", "<Boolean>True</Boolean>");
        yield return Invalid("ByteOverflow", "<Byte>256</Byte>");
        yield return Invalid("UIntNegative", "<UInt32>-1</UInt32>");
        yield return Invalid("UInt64Overflow", "<UInt64>18446744073709551616</UInt64>");
        yield return Invalid("Int64Overflow", "<Int64>-9223372036854775809</Int64>");
        yield return Invalid("IntegerFraction", "<Int32>1.5</Int32>");
        yield return Invalid("NestedScalar", "<String><x /></String>");
        yield return Invalid("NilWithContent", "<String xsi:nil=\"true\">x</String>");
        yield return Invalid("NilAttribute", "<String xsi:nil=\"yes\" />");
        yield return Invalid("Base64Length", "<ByteString>A</ByteString>");
        yield return Invalid("Base64Padding", "<ByteString>A===</ByteString>");
        yield return Invalid("Base64InteriorPadding", "<ByteString>AA=A</ByteString>");
        yield return Invalid("Base64Character", "<ByteString>!!!!</ByteString>");
        yield return Invalid("GuidLexical", "<Guid><String>invalid</String></Guid>");
        yield return Invalid("DuplicateIdentifier", "<NodeId><Identifier>i=1</Identifier><Identifier>i=2</Identifier></NodeId>");
        yield return Invalid("DuplicateQualifiedField", "<QualifiedName><Name>A</Name><Name>B</Name></QualifiedName>");
        yield return Invalid("DuplicateLocalizedField", "<LocalizedText><Text>A</Text><Text>B</Text></LocalizedText>");
        yield return Invalid("ForeignTypeNamespace", "<Int32 xmlns=\"urn:wrong\">1</Int32>");
        yield return Invalid("MixedArrayTypes", "<ListOfInt32><Int32>1</Int32><UInt32>2</UInt32></ListOfInt32>");
        yield return Invalid("ForeignArrayElement", "<ListOfInt32><Int32 xmlns=\"urn:wrong\">1</Int32></ListOfInt32>");
        yield return Invalid("VariantScalar", "<Variant><Value /></Variant>");
        yield return Invalid("DiagnosticVariant", "<DiagnosticInfo />");
        yield return Invalid("MatrixProduct", "<Matrix><Dimensions><Int32>2</Int32></Dimensions><Elements><Int32>1</Int32></Elements></Matrix>");
        yield return Invalid("MatrixZeroDimension", "<Matrix><Dimensions><Int32>0</Int32></Dimensions><Elements><Int32>1</Int32></Elements></Matrix>");
        yield return Invalid("MatrixMissingShape", "<Matrix><Dimensions xsi:nil=\"true\" /><Elements><Int32>1</Int32></Elements></Matrix>");
        yield return Invalid("MatrixEmptyElements", "<Matrix><Dimensions><Int32>1</Int32></Dimensions><Elements /></Matrix>");
        yield return Invalid("MatrixMixedTypes", "<Matrix><Dimensions><Int32>2</Int32></Dimensions><Elements><Int32>1</Int32><UInt32>2</UInt32></Elements></Matrix>");
        yield return Invalid("MultipleXmlChildren", "<XmlElement><x /><y /></XmlElement>");
        yield return Invalid("MultipleExtensionBodies", "<ExtensionObject><Body><x /><y /></Body></ExtensionObject>");
        yield return Invalid("DuplicateExtensionType", "<ExtensionObject><TypeId /><TypeId /></ExtensionObject>");
    }

    /// <summary>
    /// 每个非法分区必须产生标准解码状态，失败后新的合法调用仍完整恢复数值。
    /// </summary>
    [TestCaseSource(nameof(InvalidValues))]
    public void InvalidValuesRejectWithoutPoisoningTheNextRead(string body)
    {
        var error = Assert.Throws<UaException>(() => UaXmlEncoding.DecodeVariant(Encoding.UTF8.GetBytes(Document(body)), Context));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(UaXmlEncoding.DecodeVariant(Encoding.UTF8.GetBytes(Document("<UInt64>18446744073709551615</UInt64>"))).GetUInt64(), Is.EqualTo(ulong.MaxValue));
    }

    /// <summary>
    /// DTD、实体、截断、错误根及尾随文档都拒绝，不能仅依赖业务字段读取结束即认定成功。
    /// </summary>
    [TestCase("Dtd")]
    [TestCase("ExternalEntity")]
    [TestCase("Truncated")]
    [TestCase("TrailingRoot")]
    [TestCase("TrailingText")]
    [TestCase("WrongRoot")]
    public void DocumentBoundariesAndEntitiesAreRejected(string label)
    {
        var xml = label switch
        {
            "Dtd" => "<!DOCTYPE Variant [<!ENTITY x 'text'>]>" + Document("<String>&x;</String>"),
            "ExternalEntity" => "<!DOCTYPE Variant [<!ENTITY x SYSTEM 'file:///unavailable-opcua-xml-entity'>]>" + Document("<String>&x;</String>"),
            "Truncated" => Document("<Int32>1</Int32>")[..^4],
            "TrailingRoot" => Document("<Int32>1</Int32>") + "<extra />",
            "TrailingText" => Document("<Int32>1</Int32>") + "text",
            _ => "<Variant xmlns=\"urn:wrong\"><Value /></Variant>"
        };
        Assert.That(Assert.Throws<UaException>(() => UaXmlEncoding.DecodeVariant(Encoding.UTF8.GetBytes(xml)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>
    /// 精确字节、UTF-8 字符串、原始字节串、数组与物理深度分别验证边界和紧邻超限。
    /// </summary>
    [Test]
    public void LimitsApplyToActualBytesArraysAndPhysicalDepth()
    {
        var numeric = UaVariant.FromInt32(1);
        var bytes = UaXmlEncoding.EncodeVariant(numeric);
        var exact = new UaEncodingLimits(bytes.Length, bytes.Length, 10, 3);
        Assert.That(UaXmlEncoding.DecodeVariant(bytes, limits: exact).GetInt32(), Is.EqualTo(1));
        Assert.That(UaXmlEncoding.EncodeVariant(numeric, limits: exact), Is.EqualTo(bytes));
        var tooShort = new UaEncodingLimits(bytes.Length - 1, bytes.Length - 1, 10, 3);
        AssertLimit(() => UaXmlEncoding.DecodeVariant(bytes, limits: tooShort));
        AssertLimit(() => UaXmlEncoding.EncodeVariant(numeric, limits: tooShort));
        AssertLimit(() => UaXmlEncoding.DecodeVariant(bytes, limits: new UaEncodingLimits(4096, 4096, 10, 2)));
        AssertLimit(() => UaXmlEncoding.EncodeVariant(numeric, limits: new UaEncodingLimits(4096, 4096, 10, 2)));
        var stringLimit = new UaEncodingLimits(4096, 3, 10, 10);
        Assert.That(UaXmlEncoding.DecodeVariant(UaXmlEncoding.EncodeVariant(new UaVariant(UaBuiltInType.String, "中"), limits: stringLimit), limits: stringLimit).Value, Is.EqualTo("中"));
        AssertLimit(() => UaXmlEncoding.EncodeVariant(new UaVariant(UaBuiltInType.String, "中x"), limits: stringLimit));
        AssertLimit(() => UaXmlEncoding.DecodeVariant(Encoding.UTF8.GetBytes(Document("<String>中x</String>")), limits: stringLimit));
        Assert.That(UaXmlEncoding.DecodeVariant(Encoding.UTF8.GetBytes(Document("<ByteString> A P8B \n</ByteString>")), limits: stringLimit).Value, Is.EqualTo(new byte[] { 0, 255, 1 }));
        AssertLimit(() => UaXmlEncoding.DecodeVariant(Encoding.UTF8.GetBytes(Document("<ByteString>AAAAAA==</ByteString>")), limits: stringLimit));
        var arrayLimit = new UaEncodingLimits(4096, 4096, 1, 10);
        Assert.That(UaXmlEncoding.DecodeVariant(Encoding.UTF8.GetBytes(Document("<ListOfInt32><Int32>1</Int32></ListOfInt32>")), limits: arrayLimit).Value, Is.EqualTo(new[] { 1 }));
        AssertLimit(() => UaXmlEncoding.DecodeVariant(Encoding.UTF8.GetBytes(Document("<ListOfInt32><Int32>1</Int32><Int32>2</Int32></ListOfInt32>")), limits: arrayLimit));
        AssertLimit(() => UaXmlEncoding.EncodeVariant(new UaVariant(UaBuiltInType.Int32, new[] { 1, 2 }, true), limits: arrayLimit));
    }

    /// <summary>
    /// 未知字段、未知 XML 正文和嵌套诊断也受真实深度约束，数组增长不能重复获得累计预算。
    /// </summary>
    [Test]
    public void UnknownBodiesAndArrayGrowthCannotResetTheBudget()
    {
        var deep = "<ExtensionObject><Body><x xmlns=\"urn:x\"><a><b /></a></x></Body></ExtensionObject>";
        AssertLimit(() => UaXmlEncoding.DecodeVariant(Encoding.UTF8.GetBytes(Document(deep)), limits: new UaEncodingLimits(4096, 4096, 10, 5)));
        var unknown = "<LocalizedText><Unknown><a><b /></a></Unknown><Text>x</Text></LocalizedText>";
        AssertLimit(() => UaXmlEncoding.DecodeVariant(Encoding.UTF8.GetBytes(Document(unknown)), limits: new UaEncodingLimits(4096, 4096, 10, 5)));
        var large = Document("<ListOfString>" + string.Concat(Enumerable.Repeat("<String>" + new string('x', 80) + "</String>", 12)) + "</ListOfString>");
        var wire = Encoding.UTF8.GetBytes(large);
        AssertLimit(() => UaXmlEncoding.DecodeVariant(wire, limits: new UaEncodingLimits(wire.Length + 64, 256, 20, 10)));
        Assert.That(UaXmlEncoding.DecodeVariant(wire).Value, Has.Length.EqualTo(12));
    }

    /// <summary>
    /// 物理空字段不能读取外层兄弟，CDATA 与文本片段合并后仍保留精确内容。
    /// </summary>
    [Test]
    public void EmptyScopesAndCdataDoNotConsumeSiblingFields()
    {
        var xml = "<DataValue xmlns=\"" + UaXmlNames.TypesNamespace + "\"><Value /><StatusCode><Code>"
            + UaStatusCodes.BadNodeIdUnknown.ToString(CultureInfo.InvariantCulture) + "</Code></StatusCode></DataValue>";
        var value = UaXmlEncoding.DecodeDataValue(Encoding.UTF8.GetBytes(xml));
        Assert.That(value.Value, Is.Not.Null);
        Assert.That(value.Value!.Value.Type, Is.EqualTo(UaBuiltInType.Null));
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        var text = UaXmlEncoding.DecodeVariant(Encoding.UTF8.GetBytes(Document("<String> a<![CDATA[<&]]>中 </String>")));
        Assert.That(text.Value, Is.EqualTo(" a<&中 "));
    }

    /// <summary>
    /// 原始非法 Unicode、XML 字符、错误存储及非 XML 正文在写入边界直接拒绝。
    /// </summary>
    [Test]
    public void InvalidWritesCannotProduceACompletedMessage()
    {
        foreach (var text in new[] { new string('\uD800', 1), "\u0001" })
            Assert.That(Assert.Throws<UaException>(() => UaXmlEncoding.EncodeVariant(new UaVariant(UaBuiltInType.String, text)))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadEncodingError));
        Assert.That(Assert.Throws<UaException>(() => UaXmlEncoding.EncodeVariant(new UaVariant(UaBuiltInType.Null, 1)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingError));
        Assert.That(Assert.Throws<UaException>(() => UaXmlEncoding.EncodeVariant(new UaVariant(UaBuiltInType.Int32, "1")))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingError));
        Assert.That(Assert.Throws<UaException>(() => UaXmlEncoding.EncodeVariant(new UaVariant(UaBuiltInType.XmlElement, "<a /><b />")))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingError));
        Assert.That(Assert.Throws<UaException>(() => UaXmlEncoding.EncodeDataValue(new UaDataValue(null, SourcePicoseconds: 1)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingError));
    }

    /// <summary>
    /// 固定标签避免控制字符或原始二进制进入 TRX 用例名称。
    /// </summary>
    private static TestCaseData Case(string label, UaVariant value, string body) => new TestCaseData(value, body).SetName("XmlBuiltIn_" + label);

    /// <summary>
    /// 非法数据保留原文，仅把安全标签写入报告元数据。
    /// </summary>
    private static TestCaseData Invalid(string label, string body) => new TestCaseData(body).SetName("XmlInvalid_" + label);

    /// <summary>
    /// 黄金 Variant 文档固定标准命名空间，字段片段与生产编码器独立维护。
    /// </summary>
    private static string Document(string body) => "<Variant xmlns=\"" + UaXmlNames.TypesNamespace + "\" xmlns:xsi=\""
        + UaXmlNames.SchemaInstanceNamespace + "\"><Value>" + body + "</Value></Variant>";

    /// <summary>
    /// 比较展开名称、有效属性、正文及顺序，忽略仅有前缀或 xmlns 声明位置不同的等价表示。
    /// </summary>
    internal static void AssertXml(byte[] actual, string expected)
    {
        var actualElement = Normalize(XElement.Parse(Encoding.UTF8.GetString(actual), LoadOptions.PreserveWhitespace));
        var expectedElement = Normalize(XElement.Parse(expected, LoadOptions.PreserveWhitespace));
        Assert.That(XNode.DeepEquals(actualElement, expectedElement), Is.True, Encoding.UTF8.GetString(actual));
    }

    /// <summary>
    /// 测试自己的 XML 规范化不丢弃字符串空白、字段顺序或任何业务属性。
    /// </summary>
    private static XElement Normalize(XElement element) => new(element.Name,
        element.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration).OrderBy(attribute => attribute.Name.ToString(), StringComparer.Ordinal)
            .Select(attribute => new XAttribute(attribute.Name, attribute.Value)),
        element.Nodes().Select(node => node is XElement child ? (object)Normalize(child) : new XText(((XText)node).Value)));

    /// <summary>
    /// 配额错误必须有准确协议状态，不能把普通解析错误或任意异常当作限额通过。
    /// </summary>
    private static void AssertLimit(Action action) => Assert.That(Assert.Throws<UaException>(() => action())!.StatusCode,
        Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
}
