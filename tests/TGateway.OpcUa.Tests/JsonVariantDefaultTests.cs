using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

using NUnit.Framework;

using TGateway.OpcUa.Models;
using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>按真实Variant类型核对可空默认值，保护独立模式、嵌套结构与业务同名字段。</summary>
public sealed class JsonVariantDefaultTests
{
    /// <summary>仅此配置打开默认Value省略，普通结构字段继续采用完整输出。</summary>
    private static readonly UaJsonEncodingOptions Options = UaJsonEncodingOptions.Verbose with
    {
        EnumerationAsNumber = true,
        OmitDefaultVariantValues = true
    };

    /// <summary>包含动态模型所需URI，但测试不通过名称匹配修改生成的JSON。</summary>
    private static readonly string[] Namespaces = { UaBinarySchema.UaNamespaceUri, "urn:test:generated:graph",
        "urn:test:generated:base", "urn:test:generated:metadata", "urn:test:generated:main" };

    /// <summary>静态与动态模型共用明确URI目录，数字索引不决定默认值判断。</summary>
    private static readonly UaTextEncodingContext Context = new(Namespaces);

    /// <summary>按官方语料标识分别报告标量、数组、矩阵和结构，失败项不遮蔽后续场景。</summary>
    private static IEnumerable<TestCaseData> OfficialCases()
    {
        using var stream = typeof(JsonVariantDefaultTests).Assembly.GetManifestResourceStream("official-variant-defaults.json")
            ?? throw new FileNotFoundException("The official JSON corpus is missing.");
        using var document = JsonDocument.Parse(stream);
        foreach (var item in document.RootElement.EnumerateArray())
        {
            yield return new TestCaseData(item.GetProperty("Binary").GetBytesFromBase64(),
                item.GetProperty("SelfDescribing").GetRawText())
                .SetName("OfficialVariant(" + item.GetProperty("Name").GetString() + ")");
        }
    }

    /// <summary>补充空引用与空GUID数组的独立官方样本；Binary不能表达的DataValue对象存在位另行记录。</summary>
    private static IEnumerable<TestCaseData> SupplementalOfficialCases()
    {
        using var stream = typeof(JsonVariantDefaultTests).Assembly.GetManifestResourceStream("official-variant-defaults-supplemental.json")
            ?? throw new FileNotFoundException("The supplemental official JSON corpus is missing.");
        using var document = JsonDocument.Parse(stream);
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var name = item.GetProperty("Name").GetString();
            if (name == "null-datavalue")
                continue;
            yield return new TestCaseData(item.GetProperty("Binary").GetBytesFromBase64(),
                item.GetProperty("SelfDescribing").GetRawText()).SetName("OfficialDefault(" + name + ")");
        }
    }

    /// <summary>由官方二进制原值产生JSON，预期来自同一语料中的独立官方输出。</summary>
    [TestCaseSource(nameof(OfficialCases))]
    [TestCaseSource(nameof(SupplementalOfficialCases))]
    public void OfficialBinaryCorpusMatchesSelfDescribingJson(byte[] binary, string expected)
    {
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, "urn:integration:values" });
        var reader = new UaBinaryReader(binary);
        var value = reader.ReadVariant();
        reader.EnsureEnd();
        AssertJson(UaJsonEncoding.EncodeVariant(value, context, options: Options), expected);
    }

    /// <summary>只有可空类型的零标量省略Value，解码后恢复相同类型及语义。</summary>
    [TestCase(UaBuiltInType.String)]
    [TestCase(UaBuiltInType.DateTime)]
    [TestCase(UaBuiltInType.Guid)]
    [TestCase(UaBuiltInType.ByteString)]
    [TestCase(UaBuiltInType.XmlElement)]
    [TestCase(UaBuiltInType.NodeId)]
    [TestCase(UaBuiltInType.ExpandedNodeId)]
    [TestCase(UaBuiltInType.QualifiedName)]
    [TestCase(UaBuiltInType.LocalizedText)]
    [TestCase(UaBuiltInType.ExtensionObject)]
    public void NullableScalarPreservesTypeWhenValueIsOmitted(UaBuiltInType type)
    {
        var value = DefaultValue(type);
        var bytes = UaJsonEncoding.EncodeVariant(value, Context, options: Options);
        using var document = JsonDocument.Parse(bytes);
        Assert.That(document.RootElement.GetProperty("UaType").GetByte(), Is.EqualTo((byte)type));
        Assert.That(document.RootElement.TryGetProperty("Value", out _), Is.False);
        var decoded = UaJsonEncoding.DecodeVariant(bytes, Context);
        Assert.That(decoded.Type, Is.EqualTo(type));
        Assert.That(decoded.IsArray, Is.False);
        Assert.That(decoded, Is.EqualTo(value));
    }

    /// <summary>默认模式均保留原Value，开启选项不修改共享预设或后续写入器。</summary>
    [Test]
    public void DefaultOptionsKeepExistingGuidAndDateTimeOutput()
    {
        var guid = new UaVariant(UaBuiltInType.Guid, Guid.Empty);
        const string legacy = "{\"UaType\":14,\"Value\":\"00000000-0000-0000-0000-000000000000\"}";
        AssertJson(UaJsonEncoding.EncodeVariant(guid), legacy);
        AssertJson(UaJsonEncoding.EncodeVariant(guid, options: UaJsonEncodingOptions.Verbose), legacy);
        AssertJson(UaJsonEncoding.EncodeVariant(guid, options: UaJsonEncodingOptions.RawData), legacy);
        AssertJson(UaJsonEncoding.EncodeVariant(guid, options: Options), "{\"UaType\":14}");
        AssertJson(UaJsonEncoding.EncodeVariant(guid), legacy);
        AssertJson(UaJsonEncoding.EncodeVariant(UaVariant.FromDateTime(default)),
            "{\"UaType\":13,\"Value\":\"0001-01-01T00:00:00Z\"}");
    }

    /// <summary>既有DataValue值模型不区分同一空Binary的对象存在标记，新选项保持其显式空对象输出。</summary>
    [Test]
    public void EmptyDataValueKeepsCurrentValueModelContract()
    {
        var bytes = new byte[] { (byte)UaBuiltInType.DataValue, 0 };
        var reader = new UaBinaryReader(bytes);
        var value = reader.ReadVariant();
        reader.EnsureEnd();
        AssertJson(UaJsonEncoding.EncodeVariant(value, options: Options), "{\"UaType\":23,\"Value\":{}}");
        AssertJson(UaJsonEncoding.EncodeVariant(value), "{\"UaType\":23,\"Value\":{}}");
    }

    /// <summary>数值默认值、状态Good及显式空DataValue不属于可省略的空引用。</summary>
    [TestCase(UaBuiltInType.Boolean)]
    [TestCase(UaBuiltInType.Int32)]
    [TestCase(UaBuiltInType.Double)]
    [TestCase(UaBuiltInType.StatusCode)]
    [TestCase(UaBuiltInType.DataValue)]
    public void NonNullableDefaultsKeepValue(UaBuiltInType type)
    {
        var value = DefaultValue(type);
        using var document = JsonDocument.Parse(UaJsonEncoding.EncodeVariant(value, options: Options));
        Assert.That(document.RootElement.TryGetProperty("Value", out var body), Is.True);
        if (type is UaBuiltInType.StatusCode or UaBuiltInType.DataValue)
            Assert.That(body.EnumerateObject().Count(), Is.Zero);
        Assert.That(UaJsonEncoding.DecodeVariant(Encoding.UTF8.GetBytes(document.RootElement.GetRawText())), Is.EqualTo(value));
    }

    /// <summary>可空类型的null数组仍编码为空数组，使接收方不能误恢复为标量。</summary>
    [TestCase(UaBuiltInType.String)]
    [TestCase(UaBuiltInType.DateTime)]
    [TestCase(UaBuiltInType.Guid)]
    [TestCase(UaBuiltInType.ByteString)]
    [TestCase(UaBuiltInType.ExtensionObject)]
    public void NullArraysKeepRank(UaBuiltInType type)
    {
        var value = new UaVariant(type, null, true);
        var bytes = UaJsonEncoding.EncodeVariant(value, options: Options);
        using var document = JsonDocument.Parse(bytes);
        Assert.That(document.RootElement.GetProperty("Value").ValueKind, Is.EqualTo(JsonValueKind.Array));
        Assert.That(document.RootElement.GetProperty("Value").GetArrayLength(), Is.Zero);
        var decoded = UaJsonEncoding.DecodeVariant(bytes);
        Assert.That(decoded.Type, Is.EqualTo(type));
        Assert.That(decoded.IsArray, Is.True);
        Assert.That((Array)decoded.Value!, Is.Empty);
    }

    /// <summary>Variant矩阵保留外层尺寸，内部每个元素独立执行可空默认值规则。</summary>
    [Test]
    public void VariantMatrixOmitsOnlyElementDefaults()
    {
        var value = new UaVariant(UaBuiltInType.Variant, new[]
        {
            DefaultValue(UaBuiltInType.Guid), DefaultValue(UaBuiltInType.NodeId),
            DefaultValue(UaBuiltInType.DateTime), UaVariant.FromInt32(0)
        }, true, new[] { 2, 2 });
        var bytes = UaJsonEncoding.EncodeVariant(value, options: Options);
        AssertJson(bytes, "{\"UaType\":24,\"Value\":[{\"UaType\":14},{\"UaType\":17},{\"UaType\":13},{\"UaType\":6,\"Value\":0}],\"Dimensions\":[2,2]}");
        var decoded = UaJsonEncoding.DecodeVariant(bytes);
        Assert.That(decoded.Dimensions, Is.EqualTo(value.Dimensions));
        Assert.That(decoded.Value, Is.EqualTo(value.Value));
    }

    /// <summary>DataValue仍保存状态与时间；嵌套DataValue采用相同可空默认值规则。</summary>
    [Test]
    public void DataValueRetainsMetadataAndNestedDefaults()
    {
        var timestamp = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var value = new UaDataValue(DefaultValue(UaBuiltInType.Guid), UaStatusCodes.BadTypeMismatch, timestamp);
        var bytes = UaJsonEncoding.EncodeDataValue(value, options: Options);
        using var document = JsonDocument.Parse(bytes);
        Assert.That(document.RootElement.TryGetProperty("Value", out _), Is.False);
        Assert.That(document.RootElement.GetProperty("Status").GetProperty("Code").GetUInt32(), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(document.RootElement.GetProperty("SourceTimestamp").GetString(), Is.EqualTo("2024-01-02T03:04:05Z"));
        Assert.That(UaJsonEncoding.DecodeDataValue(bytes), Is.EqualTo(value));
        var nested = new UaVariant(UaBuiltInType.DataValue, value);
        using var nestedDocument = JsonDocument.Parse(UaJsonEncoding.EncodeVariant(nested, options: Options));
        var body = nestedDocument.RootElement.GetProperty("Value");
        Assert.That(body.GetProperty("UaType").GetByte(), Is.EqualTo((byte)UaBuiltInType.Guid));
        Assert.That(body.TryGetProperty("Value", out _), Is.False);
        Assert.That(UaJsonEncoding.DecodeVariant(Encoding.UTF8.GetBytes(nestedDocument.RootElement.GetRawText())), Is.EqualTo(nested));
    }

    /// <summary>具体裸日期保留最小时间文本，具体空GUID按显式模式写null而非丢弃整个值。</summary>
    [Test]
    public void BareValuesKeepTheirOwnScalarEncoding()
    {
        using var dates = new UaJsonWriter(options: Options);
        dates.WriteDateTime(default);
        AssertJson(dates.GetEncodedBytes(), "\"0001-01-01T00:00:00Z\"");
        using var guids = new UaJsonWriter(options: Options);
        guids.WriteGuid(Guid.Empty);
        AssertJson(guids.GetEncodedBytes(), "null");
        using var legacy = new UaJsonWriter();
        legacy.WriteGuid(Guid.Empty);
        AssertJson(legacy.GetEncodedBytes(), "\"00000000-0000-0000-0000-000000000000\"");
    }

    /// <summary>裸DataValue依赖外部类型，省略选项仍保留Value存在性和独立标量规则。</summary>
    [TestCase(UaBuiltInType.DateTime)]
    [TestCase(UaBuiltInType.Guid)]
    public void RawDataValuesRetainExplicitValueWithoutType(UaBuiltInType type)
    {
        var value = new UaDataValue(DefaultValue(type));
        var options = UaJsonEncodingOptions.RawData with { OmitDefaultVariantValues = true };
        var bytes = UaJsonEncoding.EncodeDataValue(value, options: options);
        using var document = JsonDocument.Parse(bytes);
        Assert.That(document.RootElement.TryGetProperty("UaType", out _), Is.False);
        Assert.That(document.RootElement.TryGetProperty("Value", out var body), Is.True);
        if (type == UaBuiltInType.DateTime)
            Assert.That(body.GetString(), Is.EqualTo("0001-01-01T00:00:00Z"));
        else
            Assert.That(body.ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(UaJsonEncoding.DecodeDataValue(bytes, type), Is.EqualTo(value));
    }

    /// <summary>标准源生成结构内的Variant复用写入器选项，不丢弃结构本身的Value字段。</summary>
    [Test]
    public void StandardStructureKeepsVariantFieldAndOmitsInnerValue()
    {
        var literal = new LiteralOperand { Value = DefaultValue(UaBuiltInType.Guid) };
        var bytes = UaJsonEncoding.EncodeMessage(literal, options: Options);
        AssertJson(bytes, "{\"UaTypeId\":\"i=595\",\"Value\":{\"UaType\":14}}");
        var decoded = (LiteralOperand)UaJsonEncoding.DecodeMessage(bytes);
        Assert.That(decoded.Value, Is.EqualTo(literal.Value));
    }

    /// <summary>生成模型与动态描述器直接消费同一选项，普通字段和Variant身份都保留。</summary>
    [Test]
    public void GeneratedAndDynamicStructuresShareTypedOmission()
    {
        var model = new TypedGraphModel(Namespaces);
        var typed = new TypedGraphModel.EnvelopeValue { Raw = DefaultValue(UaBuiltInType.Guid) };
        var bytes = model.EncodeEnvelopeJson(typed, Context, options: Options);
        using var document = JsonDocument.Parse(bytes);
        Assert.That(document.RootElement.GetProperty("Raw").TryGetProperty("Value", out _), Is.False);
        Assert.That(document.RootElement.GetProperty("Raw").GetProperty("UaType").GetByte(), Is.EqualTo((byte)UaBuiltInType.Guid));
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors.Concat(new BaseLibraryModel(Namespaces).Descriptors)
            .Concat(new FixtureModel(Namespaces).Descriptors).ToArray());
        var dynamic = registry.DecodeJson(model.EnvelopeDataTypeId, bytes, Context);
        Assert.That(dynamic["Raw"], Is.EqualTo(typed.Raw));
        AssertJson(registry.EncodeJson(dynamic, Context, options: Options), Encoding.UTF8.GetString(bytes));
        Assert.That(model.DecodeEnvelopeJson(bytes, Context).Raw, Is.EqualTo(typed.Raw));
    }

    /// <summary>未知扩展对象可以合法包含UaType和Value业务字段，必须原样保留而不按名称删除。</summary>
    [Test]
    public void UnknownExtensionBusinessNamesAreUntouched()
    {
        const string business = "{\"UaTypeId\":\"nsu=urn:test:generated:graph;s=Unknown\",\"UaType\":14,\"Value\":\"00000000-0000-0000-0000-000000000000\"}";
        var id = new UaNodeId("Unknown", 1);
        var extension = new UaExtensionObject(id, (byte)UaExtensionObjectEncodings.Json, Encoding.UTF8.GetBytes(business));
        var bytes = UaJsonEncoding.EncodeVariant(new UaVariant(UaBuiltInType.ExtensionObject, extension), Context, options: Options);
        using var document = JsonDocument.Parse(bytes);
        AssertJson(Encoding.UTF8.GetBytes(document.RootElement.GetProperty("Value").GetRawText()), business);
        Assert.That(extension.Body, Is.EqualTo(Encoding.UTF8.GetBytes(business)));
    }

    /// <summary>省略规则不能绕过错误CLR存储、非法编码、命名空间约束或真实消息字节上限。</summary>
    [Test]
    public void OmissionRetainsStorageValidationAndMessageBudget()
    {
        var invalid = new UaVariant(UaBuiltInType.Guid, null);
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.EncodeVariant(invalid, options: Options))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingError));
        invalid = new UaVariant(UaBuiltInType.ExtensionObject, new UaExtensionObject(default, (byte)UaExtensionObjectEncodings.None, new byte[1]));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.EncodeVariant(invalid, options: Options))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingError));
        invalid = new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(1, null));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.EncodeVariant(invalid, Context, options: Options))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingError));
        var value = DefaultValue(UaBuiltInType.Guid);
        var encoded = UaJsonEncoding.EncodeVariant(value, options: Options);
        Assert.That(UaJsonEncoding.EncodeVariant(value, limits: new UaEncodingLimits(maxMessageLength: encoded.Length,
            maxByteStringLength: encoded.Length), options: Options), Is.EqualTo(encoded));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.EncodeVariant(value,
            limits: new UaEncodingLimits(maxMessageLength: encoded.Length - 1, maxByteStringLength: encoded.Length - 1), options: Options))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>合法非空身份不能被空字符串或零标识的局部外形误判成默认值。</summary>
    [Test]
    public void NamespaceAndLocalePresencePreventOmission()
    {
        var values = new[]
        {
            new UaVariant(UaBuiltInType.NodeId, new UaNodeId(0, 1)),
            new UaVariant(UaBuiltInType.ExpandedNodeId, new UaExpandedNodeId(default, "urn:remote")),
            new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(1, string.Empty)),
            UaVariant.FromLocalizedText(new UaLocalizedText(null, "zh-CN")),
            new UaVariant(UaBuiltInType.String, string.Empty),
            new UaVariant(UaBuiltInType.ByteString, Array.Empty<byte>())
        };
        foreach (var value in values)
        {
            using var document = JsonDocument.Parse(UaJsonEncoding.EncodeVariant(value, Context, options: Options));
            Assert.That(document.RootElement.TryGetProperty("Value", out _), Is.True, value.Type.ToString());
        }
    }

    /// <summary>本地化文本的空字段统一表示JSON null，显式空名同样保留类型并省略Value。</summary>
    [Test]
    public void EmptyLocalizedTextAndQualifiedNameKeepTypedNull()
    {
        var localized = UaVariant.FromLocalizedText(new UaLocalizedText(string.Empty, string.Empty));
        AssertJson(UaJsonEncoding.EncodeVariant(localized, options: Options), "{\"UaType\":21}");
        var qualified = new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(0, string.Empty));
        AssertJson(UaJsonEncoding.EncodeVariant(qualified, options: Options), "{\"UaType\":20}");
    }

    /// <summary>以公开工厂或合法值类型构造对应默认标量，非法存储在单独用例中验证。</summary>
    private static UaVariant DefaultValue(UaBuiltInType type) => type switch
    {
        UaBuiltInType.Boolean => UaVariant.FromBoolean(false),
        UaBuiltInType.Int32 => UaVariant.FromInt32(0),
        UaBuiltInType.Double => UaVariant.FromDouble(0),
        UaBuiltInType.StatusCode => UaVariant.FromStatusCode(UaStatusCodes.Good),
        UaBuiltInType.DateTime => UaVariant.FromDateTime(default),
        UaBuiltInType.Guid => new(type, Guid.Empty),
        UaBuiltInType.NodeId => new(type, default(UaNodeId)),
        UaBuiltInType.ExpandedNodeId => new(type, default(UaExpandedNodeId)),
        UaBuiltInType.QualifiedName => new(type, default(UaQualifiedName)),
        UaBuiltInType.LocalizedText => UaVariant.FromLocalizedText(default),
        UaBuiltInType.ExtensionObject => new(type, default(UaExtensionObject)),
        UaBuiltInType.DataValue => new(type, new UaDataValue()),
        _ => new(type, null)
    };

    /// <summary>黄金文本独立于编码实现，只忽略属性顺序及合法转义表现。</summary>
    private static void AssertJson(byte[] actual, string expected)
    {
        using var left = JsonDocument.Parse(actual);
        using var right = JsonDocument.Parse(expected);
        Assert.That(JsonElement.DeepEquals(left.RootElement, right.RootElement), Is.True, Encoding.UTF8.GetString(actual));
    }
}
