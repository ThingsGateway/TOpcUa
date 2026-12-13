using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 新增标准类型用独立线向量校验继承、位宽、任意精度及可选字段，防止三个编码器共同犯错仍往返通过。
/// </summary>
public sealed class StandardTypeCodecTests
{
    /// <summary>
    /// 信任列表的四组证书分别保留 null、空组、空证书和有内容证书，不将 ByteString 数组降为单个字节串。
    /// </summary>
    [Test]
    public void TrustListsPreserveIndependentBinaryAndTextArrayStates()
    {
        const string golden = "0F000000" + "020000000200000001FFFFFFFFFF" + "00000000" + "FFFFFFFF" + "0100000000000000";
        var model = (TrustListDataType)ReadBinary(UaBinaryEncodingIds.TrustListDataType, golden);
        Assert.That(model.SpecifiedLists, Is.EqualTo((uint)TrustListMasks.All));
        Assert.That(model.TrustedCertificates, Has.Length.EqualTo(2));
        Assert.That(model.TrustedCertificates![0], Is.EqualTo(new byte[] { 1, 255 }));
        Assert.That(model.TrustedCertificates[1], Is.Null);
        Assert.That(model.TrustedCrls, Is.Empty);
        Assert.That(model.IssuerCertificates, Is.Null);
        Assert.That(model.IssuerCrls, Has.Length.EqualTo(1));
        Assert.That(model.IssuerCrls![0], Is.Empty);
        Assert.That(UaMessageEncoding.EncodeExtension(model).Body, Is.EqualTo(Convert.FromHexString(golden)));
        var xml = Xml("TrustListDataType", "<SpecifiedLists>15</SpecifiedLists><TrustedCertificates><ByteString>Af8=</ByteString>"
            + "<ByteString xsi:nil=\"true\" /></TrustedCertificates><TrustedCrls /><IssuerCertificates xsi:nil=\"true\" />"
            + "<IssuerCrls><ByteString /></IssuerCrls>");
        XmlCodecTests.AssertXml(UaXmlEncoding.EncodeMessage(model), xml);
        Assert.That(UaMessageEncoding.EncodeExtension(UaXmlEncoding.DecodeMessage(Encoding.UTF8.GetBytes(xml))).Body,
            Is.EqualTo(Convert.FromHexString(golden)));
        using var json = JsonDocument.Parse(UaJsonEncoding.EncodeMessage(model));
        Assert.That(json.RootElement.GetProperty("TrustedCertificates")[0].GetString(), Is.EqualTo("Af8="));
        Assert.That(json.RootElement.GetProperty("TrustedCertificates")[1].ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(json.RootElement.GetProperty("TrustedCrls").GetArrayLength(), Is.Zero);
        Assert.That(json.RootElement.GetProperty("IssuerCrls")[0].GetString(), Is.Empty);
        Assert.That(UaMessageEncoding.EncodeExtension(UaJsonEncoding.DecodeMessage(UaJsonEncoding.EncodeMessage(model))).Body,
            Is.EqualTo(Convert.FromHexString(golden)));
    }

    /// <summary>
    /// 配置派生类型必须先写记录名称和属性，随后按标准声明写节点、布尔数组和 UInt32 选项集。
    /// </summary>
    [Test]
    public void ConfigurationInheritanceAndNetworkEnumsKeepTheirDeclaredWidths()
    {
        const string golden = "0100000067FFFFFFFF0055" + "01000000000F" + "020000000100" + "41000000";
        var model = (CertificateGroupDataType)ReadBinary(UaBinaryEncodingIds.CertificateGroupDataType, golden);
        Assert.That(model.Name, Is.EqualTo("g"));
        Assert.That(model.RecordProperties, Is.Null);
        Assert.That(model.Purpose, Is.EqualTo(UaNodeIds.ObjectsFolder));
        Assert.That(model.CertificateTypes, Is.EqualTo(new[] { UaNodeIds.ByteString }));
        Assert.That(model.IsCertificateAssigned, Is.EqualTo(new[] { true, false }));
        Assert.That(model.ValidationOptions, Is.EqualTo(TrustListValidationOptions.SuppressCertificateExpired | TrustListValidationOptions.CheckRevocationStatusOffline));
        foreach (var restored in new[] { UaXmlEncoding.DecodeMessage(UaXmlEncoding.EncodeMessage(model)), UaJsonEncoding.DecodeMessage(UaJsonEncoding.EncodeMessage(model)) })
            Assert.That(UaMessageEncoding.EncodeExtension(restored).Body, Is.EqualTo(Convert.FromHexString(golden)));
        var network = (LldpManagementAddressType)ReadBinary(UaBinaryEncodingIds.LldpManagementAddressType,
            "010000000100000061FFFFFF7F02000000");
        Assert.That(network.Address, Is.EqualTo("a"));
        Assert.That((int)network.IfSubtype, Is.EqualTo(int.MaxValue));
        Assert.That(network.IfId, Is.EqualTo(2u));
        Assert.That(UaMessageEncoding.EncodeExtension(UaJsonEncoding.DecodeMessage(UaJsonEncoding.EncodeMessage(network))).Body,
            Is.EqualTo(Convert.FromHexString("010000000100000061FFFFFF7F02000000")));
    }

    /// <summary>
    /// Decimal 的有符号比例和任意长度整数不经过 CLR decimal 或浮点，抽象数值字段仍保留实际 Variant 宽度。
    /// </summary>
    [Test]
    public void DecimalAndAbstractNumbersDoNotLoseIntegerPrecision()
    {
        const string decimalGolden = "FDFF11000000" + "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF7F";
        var value = (DecimalDataType)ReadBinary(UaBinaryEncodingIds.DecimalDataType, decimalGolden);
        Assert.That(value.Scale, Is.EqualTo(-3));
        Assert.That(value.Value, Has.Length.EqualTo(17));
        Assert.That(value.Value![^1], Is.EqualTo(127));
        foreach (var restored in new[] { UaXmlEncoding.DecodeMessage(UaXmlEncoding.EncodeMessage(value)), UaJsonEncoding.DecodeMessage(UaJsonEncoding.EncodeMessage(value)) })
            Assert.That(UaMessageEncoding.EncodeExtension(restored).Body, Is.EqualTo(Convert.FromHexString(decimalGolden)));
        const string numberGolden = "06F9FFFFFF09FFFFFFFFFFFFFFFF";
        var range = (NumberRange)ReadBinary(UaBinaryEncodingIds.NumberRange, numberGolden);
        Assert.That(range.Low.GetInt32(), Is.EqualTo(-7));
        Assert.That(range.High.GetUInt64(), Is.EqualTo(ulong.MaxValue));
        Assert.That(UaMessageEncoding.EncodeExtension(UaJsonEncoding.DecodeMessage(UaJsonEncoding.EncodeMessage(range))).Body,
            Is.EqualTo(Convert.FromHexString(numberGolden)));
    }

    /// <summary>
    /// 空 Union 仍有 UInt32 选择器，任何非零分支或截断控制字段都不能被当成空正文接受。
    /// </summary>
    [Test]
    public void StandardUnionRootKeepsItsZeroSelectorAcrossEncodings()
    {
        var model = ReadBinary(UaBinaryEncodingIds.Union, "00000000");
        Assert.That(model, Is.TypeOf<Union>());
        Assert.That(UaMessageEncoding.EncodeExtension(model).Body, Is.EqualTo(new byte[sizeof(uint)]));
        using var json = JsonDocument.Parse(UaJsonEncoding.EncodeMessage(model));
        Assert.That(json.RootElement.GetProperty("SwitchField").GetUInt32(), Is.Zero);
        XmlCodecTests.AssertXml(UaXmlEncoding.EncodeMessage(model), Xml("Union", "<SwitchField>0</SwitchField>"));
        Assert.That(Assert.Throws<UaException>(() => ReadBinary(UaBinaryEncodingIds.Union, "01000000"))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => ReadBinary(UaBinaryEncodingIds.Union, string.Empty))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeMessage("{\"SwitchField\":1}"u8, new UaNodeId(UaDataTypeIds.Union)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => UaXmlEncoding.DecodeMessage(Encoding.UTF8.GetBytes(Xml("Union", "<SwitchField>1</SwitchField>"))))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(UaMessageEncoding.EncodeExtension(ReadBinary(UaBinaryEncodingIds.Union, "00000000")).Body, Is.EqualTo(new byte[sizeof(uint)]));
    }

    /// <summary>
    /// 五个可选位的所有组合都有稳定报告名，掩码不是被测编码器生成的预期结果。
    /// </summary>
    public static IEnumerable<TestCaseData> OptionalMasks()
    {
        for (var mask = 0; mask <= (int)(LogRecordMask.EventType | LogRecordMask.SourceNode | LogRecordMask.SourceName
            | LogRecordMask.TraceContext | LogRecordMask.AdditionalData); mask++)
            yield return new TestCaseData((LogRecordMask)mask).SetName("Standard_LogRecordMask_" + mask.ToString("D2", CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Binary 掩码位按可选声明计数，必选 Message 夹在可选字段之间时不能移动到掩码前或尾部。
    /// </summary>
    [TestCaseSource(nameof(OptionalMasks))]
    public void LogRecordOptionalCombinationsMatchIndependentBytes(LogRecordMask mask)
    {
        var model = new LogRecord
        {
            Severity = 17,
            EventType = UaNodeIds.BaseEventType,
            SourceNode = UaNodeIds.Server,
            TraceContext = new TraceContextDataType { SpanId = 1, ParentSpanId = 2, ParentIdentifier = "p" },
            HasEventType = mask.HasFlag(LogRecordMask.EventType),
            HasSourceNode = mask.HasFlag(LogRecordMask.SourceNode),
            HasSourceName = mask.HasFlag(LogRecordMask.SourceName),
            HasTraceContext = mask.HasFlag(LogRecordMask.TraceContext),
            HasAdditionalData = mask.HasFlag(LogRecordMask.AdditionalData)
        };
        var golden = ((uint)mask).ToString("X2", CultureInfo.InvariantCulture) + "000000" + "00000000000000001100"
            + (model.HasEventType ? "0100F907" : string.Empty) + (model.HasSourceNode ? "0100CD08" : string.Empty)
            + (model.HasSourceName ? "FFFFFFFF" : string.Empty) + "00"
            + (model.HasTraceContext ? "00000000000000000000000000000000010000000000000002000000000000000100000070" : string.Empty)
            + (model.HasAdditionalData ? "FFFFFFFF" : string.Empty);
        Assert.That(UaMessageEncoding.EncodeExtension(model).Body, Is.EqualTo(Convert.FromHexString(golden)));
        var decoded = (LogRecord)ReadBinary(UaBinaryEncodingIds.LogRecord, golden);
        Assert.That(new[] { decoded.HasEventType, decoded.HasSourceNode, decoded.HasSourceName, decoded.HasTraceContext, decoded.HasAdditionalData },
            Is.EqualTo(new[] { model.HasEventType, model.HasSourceNode, model.HasSourceName, model.HasTraceContext, model.HasAdditionalData }));
        Assert.That(decoded.Severity, Is.EqualTo(17));
        if (model.HasTraceContext)
        {
            Assert.That(decoded.TraceContext!.SpanId, Is.EqualTo(1ul));
            Assert.That(decoded.TraceContext.ParentSpanId, Is.EqualTo(2ul));
            Assert.That(decoded.TraceContext.ParentIdentifier, Is.EqualTo("p"));
        }
        foreach (var restored in new[] { UaXmlEncoding.DecodeMessage(UaXmlEncoding.EncodeMessage(decoded)), UaJsonEncoding.DecodeMessage(UaJsonEncoding.EncodeMessage(decoded)) })
            Assert.That(UaMessageEncoding.EncodeExtension(restored).Body, Is.EqualTo(Convert.FromHexString(golden)));
    }

    /// <summary>
    /// 可选字段是否出现独立于默认值；所有 JSON 模式及 XML 都保留显式 null 和空数组，并忽略未选字段的陈旧内容。
    /// </summary>
    [Test]
    public void OptionalTextModesPreserveNullEmptyAndSuppressedArtifacts()
    {
        var model = new LogRecord
        {
            SourceName = null,
            HasSourceName = true,
            HasAdditionalData = true,
            AdditionalData = Array.Empty<NameValuePair>(),
            SourceNode = UaNodeIds.Server,
            TraceContext = new TraceContextDataType { ParentIdentifier = "stale" }
        };
        foreach (var options in new[] { UaJsonEncodingOptions.Compact, UaJsonEncodingOptions.Verbose, UaJsonEncodingOptions.RawData })
        {
            var bytes = UaJsonEncoding.EncodeMessage(model, options: options);
            using var document = JsonDocument.Parse(bytes);
            Assert.That(document.RootElement.GetProperty("SourceName").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(document.RootElement.GetProperty("AdditionalData").GetArrayLength(), Is.Zero);
            Assert.That(document.RootElement.TryGetProperty("SourceNode", out _), Is.False);
            Assert.That(document.RootElement.TryGetProperty("TraceContext", out _), Is.False);
            Assert.That(document.RootElement.TryGetProperty("EncodingMask", out var mask), Is.EqualTo(options == UaJsonEncodingOptions.Compact));
            if (options == UaJsonEncodingOptions.Compact) Assert.That(mask.GetUInt32(), Is.EqualTo((uint)(LogRecordMask.SourceName | LogRecordMask.AdditionalData)));
            var restored = (LogRecord)UaJsonEncoding.DecodeMessage(bytes, new UaNodeId(UaDataTypeIds.LogRecord));
            Assert.That(restored.HasSourceName && restored.HasAdditionalData, Is.True);
            Assert.That(restored.SourceName, Is.Null);
            Assert.That(restored.AdditionalData, Is.Empty);
            Assert.That(restored.HasSourceNode || restored.HasTraceContext, Is.False);
        }
        var xml = UaXmlEncoding.EncodeMessage(model);
        var decoded = (LogRecord)UaXmlEncoding.DecodeMessage(xml);
        Assert.That(decoded.HasSourceName && decoded.HasAdditionalData, Is.True);
        Assert.That(decoded.SourceName, Is.Null);
        Assert.That(decoded.AdditionalData, Is.Empty);
        var nullArray = (LogRecord)UaJsonEncoding.DecodeMessage("{\"AdditionalData\":null}"u8, new UaNodeId(UaDataTypeIds.LogRecord));
        Assert.That(nullArray.HasAdditionalData, Is.True);
        Assert.That(nullArray.AdditionalData, Is.Null);
        Assert.That(UaMessageEncoding.EncodeExtension(nullArray).Body, Is.Not.EqualTo(UaMessageEncoding.EncodeExtension(new LogRecord()).Body));
    }

    /// <summary>
    /// 错误控制、重复制品、重复字段及截断正文均不能静默修复，拒绝后同一类型的合法读取仍可继续。
    /// </summary>
    [TestCase("UnknownMaskBits")]
    [TestCase("MaskFieldConflict")]
    [TestCase("DuplicateMask")]
    [TestCase("DuplicateField")]
    [TestCase("DuplicateTypeIdentity")]
    public void OptionalTextRejectsAmbiguousInputsAndRecovers(string label)
    {
        var json = label switch
        {
            "UnknownMaskBits" => "{\"EncodingMask\":32}",
            "MaskFieldConflict" => "{\"SourceName\":\"x\",\"EncodingMask\":0}",
            "DuplicateMask" => "{\"EncodingMask\":0,\"EncodingMask\":0}",
            "DuplicateField" => "{\"SourceName\":null,\"SourceName\":\"x\"}",
            _ => "{\"UaTypeId\":\"" + new UaNodeId(UaDataTypeIds.LogRecord) + "\",\"UaTypeId\":\"" + new UaNodeId(UaDataTypeIds.LogRecord) + "\"}"
        };
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeMessage(Encoding.UTF8.GetBytes(json), new UaNodeId(UaDataTypeIds.LogRecord)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        if (label != "DuplicateTypeIdentity")
        {
            var body = label switch
            {
                "UnknownMaskBits" => "<EncodingMask>32</EncodingMask>",
                "MaskFieldConflict" => "<SourceName>x</SourceName><EncodingMask>0</EncodingMask>",
                "DuplicateMask" => "<EncodingMask>0</EncodingMask><EncodingMask>0</EncodingMask>",
                _ => "<SourceName>x</SourceName><SourceName>x</SourceName><EncodingMask>4</EncodingMask>"
            };
            Assert.That(Assert.Throws<UaException>(() => UaXmlEncoding.DecodeMessage(Encoding.UTF8.GetBytes(Xml("LogRecord", body))))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadDecodingError));
        }
        var valid = (LogRecord)UaJsonEncoding.DecodeMessage("{\"SourceName\":\"ok\",\"EncodingMask\":4}"u8, new UaNodeId(UaDataTypeIds.LogRecord));
        Assert.That(valid.HasSourceName, Is.True);
        Assert.That(valid.SourceName, Is.EqualTo("ok"));
        var restored = (LogRecord)UaXmlEncoding.DecodeMessage(Encoding.UTF8.GetBytes(Xml("LogRecord", "<EncodingMask>4</EncodingMask><SourceName>ok</SourceName>")));
        Assert.That(restored.HasSourceName, Is.True);
        Assert.That(restored.SourceName, Is.EqualTo("ok"));
    }

    /// <summary>
    /// 二进制未知存在位和已声明字段的截断都在交付对象前失败，后继合法输入不会继承失败状态。
    /// </summary>
    [TestCase("UnknownMaskBits", "20000000")]
    [TestCase("TruncatedRequiredField", "00000000")]
    [TestCase("TruncatedOptionalField", "040000000000000000000000000001000000")]
    public void OptionalBinaryRejectsMalformedBodiesAndRecovers(string label, string body)
    {
        Assert.That(Assert.Throws<UaException>(() => ReadBinary(UaBinaryEncodingIds.LogRecord, body))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        var valid = (LogRecord)ReadBinary(UaBinaryEncodingIds.LogRecord, "000000000000000000000000000000");
        Assert.That(valid.HasSourceName || valid.HasAdditionalData || valid.HasTraceContext, Is.False);
    }

    /// <summary>
    /// 按指定编码标识解码预期的二进制扩展正文。
    /// </summary>
    private static IUaEncodable ReadBinary(uint encodingId, string body) => UaMessageEncoding.DecodeExtension(
        new UaExtensionObject(new UaNodeId(encodingId), (byte)UaExtensionObjectEncodings.Binary, Convert.FromHexString(body)))!;

    /// <summary>
    /// 独立 XML 文本使用标准类型命名空间并允许显式 nil，字段词法由各用例单独指定。
    /// </summary>
    private static string Xml(string name, string body) => "<" + name + " xmlns=\"" + UaXmlNames.TypesNamespace + "\" xmlns:xsi=\""
        + UaXmlNames.SchemaInstanceNamespace + "\">" + body + "</" + name + ">";
}
