using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

using NUnit.Framework;

using TOpcUa.Protocol;

using UaRange = TOpcUa.Protocol.Range;

namespace TOpcUa.Tests;

/// <summary>
/// 用独立现代JSON文本验证内置类型、容器、身份、配额及静态标准消息，避免只做本库自往返。
/// </summary>
public sealed class JsonCodecTests
{
    /// <summary>
    /// JSON测试模型和远程服务器的固定身份，业务节点采用字符串标识。
    /// </summary>
    private static readonly UaTextEncodingContext Context = new(new[] { UaBinarySchema.UaNamespaceUri, "urn:json;测试" },
        new[] { "urn:local", "urn:remote" });

    /// <summary>
    /// 原始Unicode错误数据不进入用例名称，孤立代理项必须按原样测试。
    /// </summary>
    private const char UnpairedHighSurrogate = '\uD800';

    /// <summary>
    /// 独立标量正文覆盖全部可作为Variant标量的内置类型及数值边界。
    /// </summary>
    public static IEnumerable<TestCaseData> ScalarCases()
    {
        yield return Scalar("Boolean", UaBuiltInType.Boolean, true, "true");
        yield return Scalar("SByteMinimum", UaBuiltInType.SByte, sbyte.MinValue, "-128");
        yield return Scalar("ByteMaximum", UaBuiltInType.Byte, byte.MaxValue, "255");
        yield return Scalar("Int16Minimum", UaBuiltInType.Int16, short.MinValue, "-32768");
        yield return Scalar("UInt16Maximum", UaBuiltInType.UInt16, ushort.MaxValue, "65535");
        yield return Scalar("Int32Minimum", UaBuiltInType.Int32, int.MinValue, "-2147483648");
        yield return Scalar("UInt32Maximum", UaBuiltInType.UInt32, uint.MaxValue, "4294967295");
        yield return Scalar("Int64Minimum", UaBuiltInType.Int64, long.MinValue, "\"-9223372036854775808\"");
        yield return Scalar("Int64Maximum", UaBuiltInType.Int64, long.MaxValue, "\"9223372036854775807\"");
        yield return Scalar("UInt64Maximum", UaBuiltInType.UInt64, ulong.MaxValue, "\"18446744073709551615\"");
        yield return Scalar("FloatFinite", UaBuiltInType.Float, 1.25f, "1.25");
        yield return Scalar("FloatNaN", UaBuiltInType.Float, float.NaN, "\"NaN\"");
        yield return Scalar("FloatPositiveInfinity", UaBuiltInType.Float, float.PositiveInfinity, "\"Infinity\"");
        yield return Scalar("DoubleFinite", UaBuiltInType.Double, -1.25, "-1.25");
        yield return Scalar("DoubleNegativeInfinity", UaBuiltInType.Double, double.NegativeInfinity, "\"-Infinity\"");
        yield return Scalar("DoubleNegativeZero", UaBuiltInType.Double, -0.0, "-0");
        yield return Scalar("StringUnicode", UaBuiltInType.String, "中\n文", "\"中\\n文\"");
        yield return Scalar("StringNull", UaBuiltInType.String, null, "null");
        yield return Scalar("StringEmpty", UaBuiltInType.String, string.Empty, "\"\"");
        yield return Scalar("DateTimeTicks", UaBuiltInType.DateTime, new DateTime(2026, 12, 1, 2, 3, 4, DateTimeKind.Utc).AddTicks(1234567),
            "\"2026-12-01T02:03:04.1234567Z\"");
        yield return Scalar("Guid", UaBuiltInType.Guid, Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), "\"00112233-4455-6677-8899-aabbccddeeff\"");
        yield return Scalar("ByteString", UaBuiltInType.ByteString, new byte[] { 0, 255, 1 }, "\"AP8B\"");
        yield return Scalar("XmlElement", UaBuiltInType.XmlElement, "<v>中</v>", "\"<v>中</v>\"");
        yield return Scalar("NodeNumeric", UaBuiltInType.NodeId, new UaNodeId(uint.MaxValue, 1), "\"nsu=urn:json%3B测试;i=4294967295\"");
        yield return Scalar("NodeString", UaBuiltInType.NodeId, new UaNodeId("文本;id", 1), "\"nsu=urn:json%3B测试;s=文本;id\"");
        yield return Scalar("NodeGuid", UaBuiltInType.NodeId, new UaNodeId(Guid.Empty, 1), "\"nsu=urn:json%3B测试;g=00000000-0000-0000-0000-000000000000\"");
        yield return Scalar("NodeOpaque", UaBuiltInType.NodeId, new UaNodeId(new byte[] { 0, 255 }, 1), "\"nsu=urn:json%3B测试;b=AP8=\"");
        yield return Scalar("ExpandedRemote", UaBuiltInType.ExpandedNodeId, new UaExpandedNodeId(new UaNodeId("Remote"), "urn:unknown", 1),
            "\"svu=urn:remote;nsu=urn:unknown;s=Remote\"");
        yield return Scalar("StatusCode", UaBuiltInType.StatusCode, UaStatusCodes.BadTypeMismatch | UaStatusCodeMasks.Overflow,
            "{\"Code\":" + (UaStatusCodes.BadTypeMismatch | UaStatusCodeMasks.Overflow) + "}");
        yield return Scalar("QualifiedName", UaBuiltInType.QualifiedName, new UaQualifiedName(1, "Name:值"), "\"nsu=urn:json%3B测试;Name:值\"");
        yield return Scalar("LocalizedText", UaBuiltInType.LocalizedText, new UaLocalizedText("文本", "zh-CN"), "{\"Text\":\"文本\",\"Locale\":\"zh-CN\"}");
        yield return Scalar("OpaqueBinary", UaBuiltInType.ExtensionObject,
            new UaExtensionObject(new UaNodeId("Vendor.Binary", 1), (byte)UaExtensionObjectEncodings.Binary, new byte[] { 0, 255, 1 }),
            "{\"UaTypeId\":\"nsu=urn:json%3B测试;s=Vendor.Binary\",\"UaEncoding\":1,\"UaBody\":\"AP8B\"}");
        yield return Scalar("OpaqueXml", UaBuiltInType.ExtensionObject,
            new UaExtensionObject(new UaNodeId("Vendor.Xml", 1), (byte)UaExtensionObjectEncodings.Xml, Encoding.UTF8.GetBytes("<v>中</v>")),
            "{\"UaTypeId\":\"nsu=urn:json%3B测试;s=Vendor.Xml\",\"UaEncoding\":2,\"UaBody\":\"<v>中</v>\"}");
    }

    /// <summary>
    /// 数组逐内置类型使用准确CLR存储，字节数组与ByteString数组分开验证。
    /// </summary>
    public static IEnumerable<TestCaseData> ArrayCases()
    {
        yield return ArrayCase("Boolean", UaBuiltInType.Boolean, new[] { false, true }, "[false,true]");
        yield return ArrayCase("SByte", UaBuiltInType.SByte, new[] { sbyte.MinValue, sbyte.MaxValue }, "[-128,127]");
        yield return ArrayCase("Byte", UaBuiltInType.Byte, new byte[] { 0, 255 }, "[0,255]");
        yield return ArrayCase("Int16", UaBuiltInType.Int16, new[] { short.MinValue, short.MaxValue }, "[-32768,32767]");
        yield return ArrayCase("UInt16", UaBuiltInType.UInt16, new ushort[] { 0, ushort.MaxValue }, "[0,65535]");
        yield return ArrayCase("Int32", UaBuiltInType.Int32, new[] { int.MinValue, int.MaxValue }, "[-2147483648,2147483647]");
        yield return ArrayCase("UInt32", UaBuiltInType.UInt32, new uint[] { 0, uint.MaxValue }, "[0,4294967295]");
        yield return ArrayCase("Int64", UaBuiltInType.Int64, new[] { long.MinValue, long.MaxValue }, "[\"-9223372036854775808\",\"9223372036854775807\"]");
        yield return ArrayCase("UInt64", UaBuiltInType.UInt64, new ulong[] { 0, ulong.MaxValue }, "[\"0\",\"18446744073709551615\"]");
        yield return ArrayCase("Float", UaBuiltInType.Float, new[] { 1.25f, float.NaN }, "[1.25,\"NaN\"]");
        yield return ArrayCase("Double", UaBuiltInType.Double, new[] { -0.0, double.NegativeInfinity }, "[-0,\"-Infinity\"]");
        yield return ArrayCase("String", UaBuiltInType.String, new string?[] { null, "" }, "[null,\"\"]");
        yield return ArrayCase("DateTime", UaBuiltInType.DateTime, new[] { DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc) }, "[\"0001-01-01T00:00:00Z\"]");
        yield return ArrayCase("Guid", UaBuiltInType.Guid, new[] { Guid.Empty }, "[\"00000000-0000-0000-0000-000000000000\"]");
        yield return ArrayCase("ByteString", UaBuiltInType.ByteString, new byte[]?[] { null, Array.Empty<byte>(), new byte[] { 0, 255 } }, "[null,\"\",\"AP8=\"]");
        yield return ArrayCase("XmlElement", UaBuiltInType.XmlElement, new string?[] { null, "<v/>" }, "[null,\"<v/>\"]");
        yield return ArrayCase("NodeId", UaBuiltInType.NodeId, new[] { default(UaNodeId), new UaNodeId("Value", 1) }, "[null,\"nsu=urn:json%3B测试;s=Value\"]");
        yield return ArrayCase("ExpandedNodeId", UaBuiltInType.ExpandedNodeId, new[] { default(UaExpandedNodeId) }, "[null]");
        yield return ArrayCase("StatusCode", UaBuiltInType.StatusCode, new[] { UaStatusCodes.Good, UaStatusCodes.BadTypeMismatch }, "[{}, {\"Code\":" + UaStatusCodes.BadTypeMismatch + "}]");
        yield return ArrayCase("QualifiedName", UaBuiltInType.QualifiedName, new[] { new UaQualifiedName(0, "1:name") }, "[\"0:1:name\"]");
        yield return ArrayCase("LocalizedText", UaBuiltInType.LocalizedText, new[] { default(UaLocalizedText), new UaLocalizedText("Text") }, "[null,{\"Text\":\"Text\"}]");
        yield return ArrayCase("ExtensionObject", UaBuiltInType.ExtensionObject, new[] { default(UaExtensionObject) }, "[null]");
        yield return ArrayCase("DataValue", UaBuiltInType.DataValue, new[] { new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue)) },
            "[{\"UaType\":" + (byte)UaBuiltInType.UInt64 + ",\"Value\":\"18446744073709551615\"}]");
        yield return ArrayCase("Variant", UaBuiltInType.Variant, new[] { UaVariant.FromInt64(long.MinValue), default(UaVariant) },
            "[{\"UaType\":" + (byte)UaBuiltInType.Int64 + ",\"Value\":\"-9223372036854775808\"},null]");
    }

    /// <summary>
    /// 黄金Value文本单独构造，解码另反转字段顺序，防止编码器与解码器共享顺序错误。
    /// </summary>
    [TestCaseSource(nameof(ScalarCases))]
    [TestCaseSource(nameof(ArrayCases))]
    public void BuiltInValuesMatchIndependentModernJson(UaVariant value, string expectedBody)
    {
        var bytes = UaJsonEncoding.EncodeVariant(value, Context);
        using var encoded = JsonDocument.Parse(bytes);
        using var expected = JsonDocument.Parse(expectedBody);
        var root = encoded.RootElement;
        Assert.That(root.GetProperty("UaType").GetByte(), Is.EqualTo((byte)value.Type));
        Assert.That(JsonElement.DeepEquals(root.GetProperty("Value"), expected.RootElement), Is.True);
        Assert.That(root.TryGetProperty("Type", out _), Is.False);
        Assert.That(root.TryGetProperty("Body", out _), Is.False);
        var golden = Encoding.UTF8.GetBytes("{\"Value\":" + expectedBody + ",\"UaType\":" + (byte)value.Type + "}");
        var decoded = UaJsonEncoding.DecodeVariant(golden, Context);
        Assert.That(decoded.Type, Is.EqualTo(value.Type));
        Assert.That(decoded.IsArray, Is.EqualTo(value.IsArray));
        Assert.That(UaValueOperations.ContentEquals(decoded, value), Is.True);
        if (value.Value is Array source && decoded.Value is Array copy)
            Assert.That(copy, Is.Not.SameAs(source));
    }

    /// <summary>
    /// 空数组、空LocalizedText、空标准身份及缺失Value使用JSON规定的归一，不冒充Binary位级保真。
    /// </summary>
    [Test]
    public void JsonNullDefaultsAndEmptyArraysNormalizeWithoutLosingType()
    {
        Assert.That(Encoding.UTF8.GetString(UaJsonEncoding.EncodeVariant(default)), Is.EqualTo("null"));
        foreach (var type in new[] { UaBuiltInType.String, UaBuiltInType.ByteString, UaBuiltInType.NodeId, UaBuiltInType.LocalizedText })
        {
            var decoded = UaJsonEncoding.DecodeVariant(Encoding.UTF8.GetBytes("{\"UaType\":" + (byte)type + "}"), Context);
            Assert.That(decoded.Type, Is.EqualTo(type));
            Assert.That(decoded.IsArray, Is.False);
        }
        var empty = new UaVariant(UaBuiltInType.UInt64, null, true);
        var array = UaJsonEncoding.DecodeVariant(UaJsonEncoding.EncodeVariant(empty));
        Assert.That(array.Value, Is.TypeOf<ulong[]>().And.Empty);
        var text = new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("", ""));
        var normalized = UaJsonEncoding.DecodeVariant(UaJsonEncoding.EncodeVariant(text));
        Assert.That(normalized.Value, Is.EqualTo(default(UaLocalizedText)));
        using var writer = new UaJsonWriter(Context);
        Assert.That(Assert.Throws<UaException>(() => writer.WriteQualifiedName(new UaQualifiedName(1, null)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingError));
    }

    /// <summary>
    /// 矩阵保持扁平值和独立维度数组；嵌套Variant数组不丢失子值的UaType。
    /// </summary>
    [Test]
    public void MatrixDimensionsAndNestedVariantsPreserveIndependentStorage()
    {
        var value = new UaVariant(UaBuiltInType.Int32, new[] { int.MinValue, 0, 1, int.MaxValue }, true, new[] { 2, 2 });
        var expected = "{\"Dimensions\":[2,2],\"Value\":[-2147483648,0,1,2147483647],\"UaType\":" + (byte)UaBuiltInType.Int32 + "}";
        var decoded = UaJsonEncoding.DecodeVariant(Encoding.UTF8.GetBytes(expected));
        Assert.That(UaValueOperations.ContentEquals(decoded, value), Is.True);
        var copied = UaJsonEncoding.DecodeVariant(UaJsonEncoding.EncodeVariant(value));
        Assert.That(copied.Dimensions, Is.EqualTo(new[] { 2, 2 }).And.Not.SameAs(value.Dimensions));
        Assert.That(copied.Value, Is.EqualTo(value.Value).And.Not.SameAs(value.Value));
        var nested = new UaVariant(UaBuiltInType.Variant, new[] { value, UaVariant.FromUInt64(ulong.MaxValue) }, true);
        var restored = UaJsonEncoding.DecodeVariant(UaJsonEncoding.EncodeVariant(nested));
        Assert.That(UaValueOperations.ContentEquals(restored, nested), Is.True);
        Assert.That(((UaVariant[])restored.Value!)[1].GetUInt64(), Is.EqualTo(ulong.MaxValue));
    }

    /// <summary>
    /// DataValue使用同层Variant字段，完整品质、双时标、皮秒及诊断零索引有独立文本来源。
    /// </summary>
    [Test]
    public void DataValueAndDiagnosticFieldsHaveModernCanonicalMeaning()
    {
        var status = UaStatusCodes.BadTypeMismatch | UaStatusCodeMasks.Overflow;
        var time = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(1);
        var value = new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue), status, time, time.AddTicks(1), 1, UaDataValue.MaximumPicoseconds);
        using var writer = new UaJsonWriter();
        writer.WriteDataValue(value);
        using var document = JsonDocument.Parse(writer.GetEncodedBytes());
        Assert.That(document.RootElement.GetProperty("Value").GetString(), Is.EqualTo("18446744073709551615"));
        Assert.That(document.RootElement.GetProperty("UaType").GetByte(), Is.EqualTo((byte)UaBuiltInType.UInt64));
        var golden = "{\"ServerPicoseconds\":9999,\"SourcePicoseconds\":1,\"ServerTimestamp\":\"2026-12-01T00:00:00.0000002Z\","
            + "\"SourceTimestamp\":\"2026-12-01T00:00:00.0000001Z\",\"Status\":{\"Code\":" + status
            + "},\"Value\":\"18446744073709551615\",\"UaType\":" + (byte)UaBuiltInType.UInt64 + "}";
        var reader = new UaJsonReader(Encoding.UTF8.GetBytes(golden));
        var restored = reader.ReadDataValue();
        reader.EnsureEnd();
        Assert.That(UaValueOperations.ContentEquals(restored, value), Is.True);
        var diagnosticReader = new UaJsonReader("{\"SymbolicId\":0,\"NamespaceUri\":1,\"Locale\":2,\"LocalizedText\":3,\"AdditionalInfo\":\"detail\",\"InnerDiagnosticInfo\":{\"SymbolicId\":0}}"u8);
        var diagnostic = diagnosticReader.ReadDiagnosticInfo()!;
        diagnosticReader.EnsureEnd();
        Assert.That((diagnostic.SymbolicId, diagnostic.NamespaceUri, diagnostic.Locale, diagnostic.LocalizedText), Is.EqualTo((0, 1, 2, 3)));
        Assert.That(diagnostic.AdditionalInfo, Is.EqualTo("detail"));
        Assert.That(diagnostic.InnerDiagnosticInfo!.SymbolicId, Is.EqualTo(0));
        using var diagnostics = new UaJsonWriter();
        diagnostics.WriteDiagnosticInfo(diagnostic);
        using var saved = JsonDocument.Parse(diagnostics.GetEncodedBytes());
        Assert.That(saved.RootElement.GetProperty("InnerDiagnosticInfo").GetProperty("SymbolicId").GetInt32(), Is.Zero);
    }

    /// <summary>
    /// 标准ExtensionObject使用数据类型身份，未知内联JSON复制后继续保留，Binary边界仍明确拒绝JSON标签。
    /// </summary>
    [Test]
    public void KnownAndUnknownExtensionBodiesKeepTheirEncodingAndOwnership()
    {
        var source = UaMessageEncoding.EncodeExtension(new UaRange { Low = -1.25, High = 2.5 });
        using var writer = new UaJsonWriter();
        writer.WriteExtensionObject(source);
        using var document = JsonDocument.Parse(writer.GetEncodedBytes());
        Assert.That(document.RootElement.GetProperty("UaTypeId").GetString(), Is.EqualTo(UaNodeIds.Range.ToString()));
        Assert.That(document.RootElement.GetProperty("Low").GetDouble(), Is.EqualTo(-1.25));
        Assert.That(document.RootElement.GetProperty("High").GetDouble(), Is.EqualTo(2.5));
        Assert.That(document.RootElement.TryGetProperty("UaEncoding", out _), Is.False);
        var reader = new UaJsonReader(writer.GetEncodedBytes());
        var restored = reader.ReadExtensionObject();
        reader.EnsureEnd();
        Assert.That(restored.EncodingId, Is.EqualTo(source.EncodingId));
        Assert.That(restored.Body, Is.EqualTo(source.Body).And.Not.SameAs(source.Body));
        var knownText = Encoding.UTF8.GetBytes("{\"High\":2.5,\"Low\":-1.25,\"UaTypeId\":\"" + UaNodeIds.Range + "\"}");
        var knownReader = new UaJsonReader(knownText);
        var known = knownReader.ReadExtensionObject();
        knownReader.EnsureEnd();
        var range = (UaRange)UaMessageEncoding.DecodeExtension(known)!;
        Assert.That((range.Low, range.High), Is.EqualTo((-1.25, 2.5)));
        var unknownText = Encoding.UTF8.GetBytes("{\"UaTypeId\":\"nsu=urn:json%3B测试;s=Unknown\",\"Counter\":\"18446744073709551615\",\"Fields\":[1,null]}");
        var unknownReader = new UaJsonReader(unknownText, Context);
        var unknown = unknownReader.ReadExtensionObject();
        unknownReader.EnsureEnd();
        Assert.That(unknown.Encoding, Is.EqualTo((byte)UaExtensionObjectEncodings.Json));
        Assert.That(unknown.EncodingId, Is.EqualTo(new UaNodeId("Unknown", 1)));
        Assert.That(unknown.Body, Is.EqualTo(unknownText).And.Not.SameAs(unknownText));
        var clone = (UaExtensionObject)UaValueOperations.Clone(new UaVariant(UaBuiltInType.ExtensionObject, unknown)).Value!;
        Assert.That(clone.Body, Is.EqualTo(unknown.Body).And.Not.SameAs(unknown.Body));
        using var replay = new UaJsonWriter(Context);
        replay.WriteExtensionObject(clone);
        Assert.That(replay.GetEncodedBytes(), Is.EqualTo(unknownText));
        Assert.That(UaMessageEncoding.DecodeExtension(unknown), Is.Null);
        Assert.That(Assert.Throws<UaException>(() => WriteBinaryExtension(unknown))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingError));
        using var mismatch = new UaJsonWriter(Context);
        Assert.That(Assert.Throws<UaException>(() => mismatch.WriteExtensionObject(unknown with { EncodingId = new UaNodeId("Other", 1) }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingError));
    }

    /// <summary>
    /// 无效文本逐个保留安全名称，覆盖重复字段、数值精度、类型与矩阵形状拒绝。
    /// </summary>
    [TestCase("{\"UaType\":7,\"UaType\":7,\"Value\":1}", TestName = "JsonInvalid_DuplicateType")]
    [TestCase("{\"UaType\":7,\"Value\":1,\"V\\u0061lue\":2}", TestName = "JsonInvalid_EscapedDuplicate")]
    [TestCase("{\"UaType\":7,\"Value\":1,\"Extra\":0,\"Extra\":1}", TestName = "JsonInvalid_UnknownDuplicate")]
    [TestCase("{\"UaType\":7,\"Value\":1,\"Extra\":{\"A\":0,\"\\u0041\":1}}", TestName = "JsonInvalid_UnknownNestedDuplicate")]
    [TestCase("{\"UaType\":7,\"Value\":1,\"Extra\":[{\"A\":0},{\"B\":0,\"B\":1}]}", TestName = "JsonInvalid_UnknownArrayDuplicate")]
    [TestCase("{\"UaType\":7,\"Value\":1,\"\\uD800\":1}", TestName = "JsonInvalid_PropertySurrogate")]
    [TestCase("{\"Value\":1}", TestName = "JsonInvalid_MissingType")]
    [TestCase("{\"UaType\":26,\"Value\":1}", TestName = "JsonInvalid_UnknownType")]
    [TestCase("{\"UaType\":25,\"Value\":{}}", TestName = "JsonInvalid_DiagnosticVariant")]
    [TestCase("{\"UaType\":24,\"Value\":{}}", TestName = "JsonInvalid_ScalarVariant")]
    [TestCase("{\"UaType\":9,\"Value\":18446744073709551615}", TestName = "JsonInvalid_NumericUInt64")]
    [TestCase("{\"UaType\":9,\"Value\":\"18446744073709551616\"}", TestName = "JsonInvalid_UInt64Overflow")]
    [TestCase("{\"UaType\":8,\"Value\":\"9223372036854775808\"}", TestName = "JsonInvalid_Int64Overflow")]
    [TestCase("{\"UaType\":6,\"Value\":1.5}", TestName = "JsonInvalid_FractionalInteger")]
    [TestCase("{\"UaType\":2,\"Value\":-129}", TestName = "JsonInvalid_SByteOverflow")]
    [TestCase("{\"UaType\":3,\"Value\":256}", TestName = "JsonInvalid_ByteOverflow")]
    [TestCase("{\"UaType\":10,\"Value\":1e99}", TestName = "JsonInvalid_FloatOverflow")]
    [TestCase("{\"UaType\":11,\"Value\":\"infinity\"}", TestName = "JsonInvalid_FloatMarker")]
    [TestCase("{\"UaType\":15,\"Value\":\"%%%\"}", TestName = "JsonInvalid_Base64")]
    [TestCase("{\"UaType\":6,\"Value\":[1,2],\"Dimensions\":[2,2]}", TestName = "JsonInvalid_MatrixProduct")]
    [TestCase("{\"UaType\":6,\"Value\":[1,2],\"Dimensions\":[-1,2]}", TestName = "JsonInvalid_MatrixNegative")]
    [TestCase("{\"UaType\":6,\"Value\":[1,2],\"Dimensions\":[]}", TestName = "JsonInvalid_MatrixEmpty")]
    [TestCase("{\"UaType\":6,\"Value\":1,\"Dimensions\":[1]}", TestName = "JsonInvalid_ScalarDimensions")]
    [TestCase("{\"UaType\":0,\"Value\":1}", TestName = "JsonInvalid_NullCarriesValue")]
    [TestCase("{\"UaType\":6,\"Value\":1} {}", TestName = "JsonInvalid_TrailingRoot")]
    [TestCase("{\"UaType\":6,\"Value\":[1}", TestName = "JsonInvalid_TruncatedArray")]
    public void InvalidValuesFailWithProtocolStatusAndLeaveOtherMessagesUsable(string text)
    {
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeVariant(Encoding.UTF8.GetBytes(text), Context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(UaJsonEncoding.DecodeVariant("{\"UaType\":9,\"Value\":\"18446744073709551615\"}"u8).GetUInt64(), Is.EqualTo(ulong.MaxValue));
    }

    /// <summary>
    /// UTF8、base64解码长度、元素数、共享分配和嵌套分别在真实边界生效。
    /// </summary>
    [Test]
    public void ByteArrayStringDepthAndAllocationQuotasAreSharedAndRecoverable()
    {
        var limits = new UaEncodingLimits(512, 8, 2, 4);
        var exactly = new UaVariant(UaBuiltInType.ByteString, new byte[8]);
        var decoded = UaJsonEncoding.DecodeVariant(UaJsonEncoding.EncodeVariant(exactly, limits: limits), limits: limits);
        Assert.That(decoded.Value, Is.EqualTo(new byte[8]));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeVariant("{\"UaType\":15,\"Value\":\"AAAAAAAAAAAA\"}"u8, limits: limits))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeVariant("{\"UaType\":6,\"Value\":[1,2,3]}"u8, limits: limits))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeVariant(Encoding.UTF8.GetBytes("{\"UaType\":12,\"Value\":\"中文文\"}"), limits: limits))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.EncodeVariant(new UaVariant(UaBuiltInType.String, new string(UnpairedHighSurrogate, 1))))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeVariant("{\"UaType\":12,\"Value\":\"\\uD800\"}"u8))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        var nested = new UaVariant(UaBuiltInType.Variant, new[] { new UaVariant(UaBuiltInType.Variant,
            new[] { UaVariant.FromUInt64(ulong.MaxValue) }, true) }, true);
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.EncodeVariant(nested, limits: limits))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var dense = "{\"UaType\":12,\"Value\":[" + string.Join(',', Enumerable.Repeat("null", 20)) + "]}";
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeVariant(Encoding.UTF8.GetBytes(dense),
            limits: new UaEncodingLimits(128, 64, 100)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var exactText = new UaVariant(UaBuiltInType.String, "中文字");
        var textLimits = new UaEncodingLimits(512, 9);
        Assert.That(UaJsonEncoding.DecodeVariant(UaJsonEncoding.EncodeVariant(exactText, limits: textLimits), limits: textLimits).Value,
            Is.EqualTo("中文字"));
    }

    /// <summary>
    /// 显式维度必须在编码前完整校验，空维度、标量和缺失存储不能静默降级为一维数组。
    /// </summary>
    [Test]
    public void InvalidMatrixStorageIsRejectedBeforeDimensionsCanBeDropped()
    {
        var invalid = new[]
        {
            new UaVariant(UaBuiltInType.Int32, new[] { 1, 2 }, true, Array.Empty<int>()),
            new UaVariant(UaBuiltInType.Int32, new[] { 1, 2 }, true, new[] { 2, 2 }),
            new UaVariant(UaBuiltInType.Int32, new[] { 1, 2 }, true, new[] { -1, -2 }),
            new UaVariant(UaBuiltInType.Int32, Array.Empty<int>(), true, new[] { 0, 2 }),
            new UaVariant(UaBuiltInType.Int32, null, true, new[] { 1 }),
            UaVariant.FromInt32(1) with { Dimensions = new[] { 1 } }
        };
        foreach (var value in invalid)
        {
            Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.EncodeVariant(value))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadEncodingError));
            using var writer = new UaJsonWriter();
            Assert.That(Assert.Throws<UaException>(() => writer.WriteDataValue(new UaDataValue(value)))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadEncodingError));
        }
        Assert.That(UaJsonEncoding.DecodeVariant("{\"UaType\":0,\"Value\":null}"u8).Type, Is.EqualTo(UaBuiltInType.Null));
        using var emptyWriter = new UaJsonWriter();
        Assert.That(Assert.Throws<UaException>(() => emptyWriter.WriteDataValue(new UaDataValue(
            new UaVariant(UaBuiltInType.Null, new[] { 1 }, true))))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingError));
    }

    /// <summary>
    /// 带偏移和无偏移日期都恢复同一UTC时间点，编码结果固定为UTC且不依赖机器时区。
    /// </summary>
    [TestCase("2026-12-01T02:03:04.1234567Z", TestName = "JsonDateTime_Utc")]
    [TestCase("2026-12-01T10:03:04.1234567+08:00", TestName = "JsonDateTime_PositiveOffset")]
    [TestCase("2026-11-30T21:03:04.1234567-05:00", TestName = "JsonDateTime_NegativeOffset")]
    [TestCase("2026-12-01T02:03:04.1234567", TestName = "JsonDateTime_AssumedUtc")]
    public void Iso8601TimesAreIndependentOfHostTimeZone(string text)
    {
        var expected = new DateTime(2026, 12, 1, 2, 3, 4, DateTimeKind.Utc).AddTicks(1234567);
        var reader = new UaJsonReader(Encoding.UTF8.GetBytes("\"" + text + "\""));
        Assert.That(reader.ReadDateTime(), Is.EqualTo(expected));
        reader.EnsureEnd();
    }

    /// <summary>
    /// 成员索引扩容后仍辨认转义名称，对象退出后允许同名兄弟及数组元素并复用槽位。
    /// </summary>
    [Test]
    public void UnknownObjectMembersRemainScopedAcrossGrowthAndReuse()
    {
        var fields = string.Join(',', Enumerable.Range(0, 80).Select(index => "\"Field" + index + "\":" + index));
        var siblings = string.Join(',', Enumerable.Repeat("{\"A\":1,\"Child\":{\"A\":2}}", 80));
        var prefix = "{\"UaType\":7,\"Value\":123,\"Extra\":{\"Items\":[" + siblings + "]," + fields;
        var valid = Encoding.UTF8.GetBytes(prefix + "}}");
        Assert.That(UaJsonEncoding.DecodeVariant(valid).GetUInt32(), Is.EqualTo(123u));
        Assert.That(UaJsonEncoding.DecodeVariant("{\"UaType\":7,\"Value\":123,\"Extra\":{\"costarring\":0,\"liquid\":1}}"u8).GetUInt32(),
            Is.EqualTo(123u));
        var longName = new string('A', 300) + "中";
        var longPrefix = "{\"UaType\":7,\"Value\":123,\"" + longName + "\":1";
        Assert.That(UaJsonEncoding.DecodeVariant(Encoding.UTF8.GetBytes(longPrefix + "}")).GetUInt32(), Is.EqualTo(123u));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeVariant(Encoding.UTF8.GetBytes(longPrefix + ",\""
            + new string('A', 300) + "\\u4e2d\":2}")))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        var invalid = Encoding.UTF8.GetBytes(prefix + ",\"Fie\\u006cd79\":0}}");
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeVariant(invalid))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(UaJsonEncoding.DecodeVariant(valid).GetUInt32(), Is.EqualTo(123u));
    }

    /// <summary>
    /// 未知内联正文嵌入Variant时使用真实外层深度，不能通过RawValue绕过嵌套配额。
    /// </summary>
    [Test]
    public void UnknownJsonBodiesRespectTheirEnclosingDepth()
    {
        var body = "{\"UaTypeId\":\"nsu=urn:json%3B测试;s=Deep\",\"A\":{\"B\":{\"C\":{}}}}";
        var reader = new UaJsonReader(Encoding.UTF8.GetBytes(body), Context);
        var extension = reader.ReadExtensionObject();
        reader.EnsureEnd();
        using var standalone = new UaJsonWriter(Context, new UaEncodingLimits(1024, 1024, 10, 4));
        standalone.WriteExtensionObject(extension);
        Assert.That(standalone.GetEncodedBytes(), Is.EqualTo(Encoding.UTF8.GetBytes(body)));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.EncodeVariant(
            new UaVariant(UaBuiltInType.ExtensionObject, extension), Context, new UaEncodingLimits(1024, 1024, 10, 4)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>
    /// 大正文的每次快照独占数组，后续快照、重复释放和另一编码器的写入不会改变已返回的内容。
    /// </summary>
    [TestCase(1)]
    [TestCase(1024)]
    [TestCase(65536)]
    public void WriterSnapshotsOwnTheirBytesAfterGrowthAndDisposal(int length)
    {
        var value = new byte[length];
        for (var index = 0; index < value.Length; index++)
            value[index] = unchecked((byte)index);
        using var writer = new UaJsonWriter();
        writer.WriteByteString(value);
        var first = writer.GetEncodedBytes();
        var second = writer.GetEncodedBytes();
        Assert.That(first, Is.Not.SameAs(second));
        Assert.That(first, Is.EqualTo(second));
        Array.Fill(first, byte.MaxValue);
        Assert.That(writer.GetEncodedBytes(), Is.EqualTo(second));
        writer.Dispose();
        writer.Dispose();
        Array.Fill(value, byte.MaxValue);
        using (var next = new UaJsonWriter())
        {
            next.WriteByteString(value);
            Assert.That(next.GetEncodedBytes(), Is.Not.EqualTo(second));
        }
        using var document = JsonDocument.Parse(second);
        var decoded = document.RootElement.GetBytesFromBase64();
        Assert.That(decoded, Has.Length.EqualTo(length));
        for (var index = 0; index < decoded.Length; index++)
            Assert.That(decoded[index], Is.EqualTo(unchecked((byte)index)));
    }

    /// <summary>
    /// 两个同时存活并交错扩容的编码器保有各自未完成的正文，不会复用对方正在写入的缓冲。
    /// </summary>
    [Test]
    public void InterleavedWritersKeepIndependentGrowingBodies()
    {
        const int count = 16384;
        using var positive = new UaJsonWriter();
        using var negative = new UaJsonWriter();
        positive.StartArray(count);
        negative.StartArray(count);
        for (var index = 0; index < count; index++)
        {
            positive.WriteInt32(index);
            negative.WriteInt32(-index);
        }
        positive.EndArray();
        negative.EndArray();
        var positiveBytes = positive.GetEncodedBytes();
        positive.Dispose();
        var negativeBytes = negative.GetEncodedBytes();
        negative.Dispose();
        using var positiveDocument = JsonDocument.Parse(positiveBytes);
        using var negativeDocument = JsonDocument.Parse(negativeBytes);
        Assert.That(positiveDocument.RootElement.GetArrayLength(), Is.EqualTo(count));
        Assert.That(negativeDocument.RootElement.GetArrayLength(), Is.EqualTo(count));
        var expectedPositive = 0;
        foreach (var element in positiveDocument.RootElement.EnumerateArray())
            Assert.That(element.GetInt32(), Is.EqualTo(expectedPositive++));
        var expectedNegative = 0;
        foreach (var element in negativeDocument.RootElement.EnumerateArray())
            Assert.That(element.GetInt32(), Is.EqualTo(expectedNegative--));
    }

    /// <summary>
    /// 已提交和待提交字节共用消息边界，超限失败释放缓冲后下一条消息仍能独立完成。
    /// </summary>
    [TestCase(31)]
    [TestCase(4096)]
    public void WriterChecksExactMessageBoundaryAfterBufferGrowth(int length)
    {
        var value = new string('x', length);
        var exact = new UaEncodingLimits(length + 2, length);
        using var successful = new UaJsonWriter(limits: exact);
        successful.WriteString(value);
        var expected = successful.GetEncodedBytes();
        Assert.That(expected, Has.Length.EqualTo(length + 2));
        using (var limited = new UaJsonWriter(limits: new UaEncodingLimits(length + 1, length)))
        {
            Assert.That(Assert.Throws<UaException>(() => limited.WriteString(value))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        }
        using var recovered = new UaJsonWriter(limits: exact);
        recovered.WriteString(value);
        Assert.That(recovered.GetEncodedBytes(), Is.EqualTo(expected));
    }

    /// <summary>
    /// 已释放实例再次写入或释放不能触及后来创建的编码器，未完成正文退出也不污染下一条消息。
    /// </summary>
    [Test]
    public void DisposedWriterCannotAffectItsSuccessor()
    {
        using var previous = new UaJsonWriter();
        previous.StartObject();
        previous.WriteProperty("Abandoned");
        previous.WriteString("secret");
        previous.Dispose();
        using var next = new UaJsonWriter();
        next.StartObject();
        next.WriteProperty("Value");
        Assert.Throws<ObjectDisposedException>(() => previous.WriteInt32(100));
        Assert.Throws<ObjectDisposedException>(() => previous.GetEncodedBytes());
        previous.Dispose();
        next.WriteInt32(7);
        next.EndObject();
        Assert.That(next.GetEncodedBytes(), Is.EqualTo("{\"Value\":7}"u8.ToArray()));
    }

    /// <summary>按值传递的句柄共享租约，副本释放后原句柄不能释放或写入后来租出的状态。</summary>
    [Test]
    public void WriterCopiesShareOneLeaseAndRejectStaleAccess()
    {
        using var original = new UaJsonWriter();
        var copy = original;
        original.StartArray(2);
        copy.WriteInt32(3);
        original.WriteInt32(5);
        copy.EndArray();
        Assert.That(original.GetEncodedBytes(), Is.EqualTo("[3,5]"u8.ToArray()));
        copy.Dispose();
        using var next = new UaJsonWriter();
        next.StartArray(1);
        Assert.Throws<ObjectDisposedException>(() => original.WriteInt32(99));
        Assert.Throws<ObjectDisposedException>(() => copy.GetEncodedBytes());
        original.Dispose();
        copy.Dispose();
        next.WriteInt32(7);
        next.EndArray();
        Assert.That(next.GetEncodedBytes(), Is.EqualTo("[7]"u8.ToArray()));
    }

    /// <summary>零初始化的句柄不拥有租约，重复释放安全且不能写入另一实例的正文。</summary>
    [Test]
    public void DefaultWriterHasNoLease()
    {
        var empty = default(UaJsonWriter);
        empty.Dispose();
        using var next = new UaJsonWriter();
        next.WriteString("live");
        Assert.Throws<ObjectDisposedException>(() => empty.WriteNull());
        Assert.Throws<ObjectDisposedException>(() => empty.GetEncodedBytes());
        empty.Dispose();
        Assert.That(next.GetEncodedBytes(), Is.EqualTo("\"live\""u8.ToArray()));
    }

    /// <summary>
    /// 默认词法器复用不能覆盖显式缩进和深度规则，定制编码失败后默认编码仍使用自身配额。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void WriterReuseKeepsExplicitFormattingAndDepth(bool indented)
    {
        using (var warmup = new UaJsonWriter())
            warmup.WriteNull();
        using (var restricted = new UaJsonWriter(limits: new UaEncodingLimits(maxDepth: 2),
            options: UaJsonEncodingOptions.Compact with { Indented = indented }))
        {
            restricted.StartArray(1);
            restricted.StartArray(1);
            Assert.That(Assert.Throws<UaException>(() => restricted.StartArray(1))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
            restricted.WriteInt32(1);
            restricted.EndArray();
            restricted.EndArray();
            using var document = JsonDocument.Parse(restricted.GetEncodedBytes());
            Assert.That(document.RootElement[0][0].GetInt32(), Is.EqualTo(1));
            var text = Encoding.UTF8.GetString(restricted.GetEncodedBytes());
            Assert.That(text.Contains('\n'), Is.EqualTo(indented));
        }
        using var normal = new UaJsonWriter();
        normal.StartArray(1);
        normal.StartArray(1);
        normal.StartArray(1);
        normal.WriteInt32(2);
        normal.EndArray();
        normal.EndArray();
        normal.EndArray();
        Assert.That(normal.GetEncodedBytes(), Is.EqualTo("[[[2]]]"u8.ToArray()));
    }

    /// <summary>
    /// 测试数据显式指定安全名称，原始边界值与Unicode正文只进入数据部分。
    /// </summary>
    private static TestCaseData Scalar(string name, UaBuiltInType type, object? value, string expected) =>
        new TestCaseData(new UaVariant(type, value), expected).SetName("JsonScalar_" + name);

    /// <summary>
    /// 数组案例保留准确CLR类型及独立文本，不通过被测编码器构造预期值。
    /// </summary>
    private static TestCaseData ArrayCase(string name, UaBuiltInType type, Array value, string expected) =>
        new TestCaseData(new UaVariant(type, value, true), expected).SetName("JsonArray_" + name);

    /// <summary>
    /// 通过真实Binary入口验证JSON专有正文不会错误进入二位编码域。
    /// </summary>
    private static void WriteBinaryExtension(UaExtensionObject value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteExtensionObject(value);
    }
}
