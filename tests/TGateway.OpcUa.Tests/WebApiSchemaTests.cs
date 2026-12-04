using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>独立读取源声明和发布文档，核对完整标准字段、Compact线形状与全部本地schema引用。</summary>
public sealed class WebApiSchemaTests
{
    /// <summary>所有普通结构及枚举都可由扩展对象承载，不能只描述直接可达的Read/Write字段而漏掉历史和安全正文。</summary>
    [Test]
    public void DetailedDocumentContainsEveryStandardStructureFieldAndResolvesAllReferences()
    {
        using var source = typeof(WebApiSchemaTests).Assembly.GetManifestResourceStream("ProtocolSchema.xml")!;
        var model = XDocument.Load(source).Root!;
        using var document = JsonDocument.Parse(UaWebApiCatalog.OpenApiDocumentWithSchemas.ToArray());
        var root = document.RootElement;
        var schemas = root.GetProperty("components").GetProperty("schemas");
        foreach (var type in model.Elements("Type").Where(type => (string?)type.Attribute("Kind") is "Type" or "Union"))
        {
            var name = (string)type.Attribute("Name")!;
            var fields = schemas.GetProperty(name).GetProperty("properties");
            foreach (var field in type.Elements("Field"))
                Assert.That(fields.TryGetProperty((string)field.Attribute("Name")!, out _), Is.True, name + "." + field.Attribute("Name")!.Value);
        }
        foreach (var enumeration in model.Elements("Enum"))
        {
            var value = schemas.GetProperty(enumeration.Attribute("Name")!.Value);
            Assert.That(value.GetProperty("x-enum-varnames").EnumerateArray().Select(item => item.GetString()),
                Is.EqualTo(enumeration.Elements("Value").Select(item => (string?)item.Attribute("Name"))));
            Assert.That(value.TryGetProperty("enum", out _), Is.False);
        }
        var references = LocalReferences(root).ToArray();
        Assert.That(references, Is.Not.Empty);
        foreach (var reference in references)
        {
            Assert.That(reference, Does.StartWith("#/components/schemas/"));
            Assert.That(schemas.TryGetProperty(reference["#/components/schemas/".Length..], out _), Is.True, reference);
        }
        var read = root.GetProperty("paths").GetProperty("/read").GetProperty("post");
        Assert.That(read.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema")
            .GetProperty("$ref").GetString(), Is.EqualTo("#/components/schemas/ReadRequest"));
        Assert.That(read.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema")
            .GetProperty("$ref").GetString(), Is.EqualTo("#/components/schemas/ReadResponse"));
        Assert.That(schemas.GetProperty("ReadRequest").GetProperty("properties").TryGetProperty("UaTypeId", out _), Is.False);
        Assert.That(schemas.TryGetProperty("AddNodesRequest", out _), Is.False);
        using var minimal = JsonDocument.Parse(UaWebApiCatalog.OpenApiDocument.ToArray());
        Assert.That(minimal.RootElement.TryGetProperty("components", out _), Is.False);
    }

    /// <summary>品质、DataValue、Variant、64位字符串和继承字段必须描述实际Compact正文，不能退回普通CLR JSON形状。</summary>
    [Test]
    public void CompactSchemasPreserveWideNumbersFlattenedValuesAndInheritedHistoryFields()
    {
        using var document = JsonDocument.Parse(UaWebApiCatalog.OpenApiDocumentWithSchemas.ToArray());
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        var header = schemas.GetProperty("RequestHeader").GetProperty("properties");
        Assert.That(header.GetProperty("AuthenticationToken").GetProperty("format").GetString(), Is.EqualTo("UaNodeId"));
        Assert.That(header.GetProperty("RequestHandle").GetProperty("maximum").GetUInt64(), Is.EqualTo(uint.MaxValue));
        Assert.That(header.GetProperty("Timestamp").GetProperty("format").GetString(), Is.EqualTo("date-time"));
        var results = schemas.GetProperty("ReadResponse").GetProperty("properties").GetProperty("Results");
        Assert.That(results.GetProperty("type").GetString(), Is.EqualTo("array"));
        Assert.That(results.GetProperty("items").GetProperty("$ref").GetString(), Is.EqualTo("#/components/schemas/DataValue"));
        var value = schemas.GetProperty("DataValue").GetProperty("properties");
        Assert.That(value.GetProperty("UaType").GetProperty("type").GetString(), Is.EqualTo("integer"));
        Assert.That(value.GetProperty("Value").EnumerateObject(), Is.Empty);
        Assert.That(value.GetProperty("Status").GetProperty("$ref").GetString(), Is.EqualTo("#/components/schemas/StatusCode"));
        Assert.That(value.TryGetProperty("StatusCode", out _), Is.False);
        Assert.That(value.GetProperty("SourcePicoseconds").GetProperty("maximum").GetUInt32(), Is.EqualTo(9999));
        Assert.That(schemas.GetProperty("Variant").GetProperty("required").EnumerateArray().Select(item => item.GetString()),
            Is.EqualTo(new[] { "UaType", "Value" }));
        var signed = schemas.GetProperty("EnumValueType").GetProperty("properties").GetProperty("Value");
        Assert.That(signed.GetProperty("type").GetString(), Is.EqualTo("string"));
        Assert.That(signed.GetProperty("format").GetString(), Is.EqualTo("int64"));
        var trace = schemas.GetProperty("TraceContextDataType").GetProperty("properties");
        Assert.That(trace.GetProperty("SpanId").GetProperty("format").GetString(), Is.EqualTo("uint64"));
        Assert.That(trace.GetProperty("ParentSpanId").GetProperty("type").GetString(), Is.EqualTo("string"));
        var history = schemas.GetProperty("HistoryModifiedData").GetProperty("properties");
        Assert.That(history.GetProperty("DataValues").GetProperty("type").GetString(), Is.EqualTo("array"));
        Assert.That(history.GetProperty("ModificationInfos").GetProperty("type").GetString(), Is.EqualTo("array"));
        var extension = schemas.GetProperty("ExtensionObject").GetProperty("properties");
        Assert.That(extension.GetProperty("UaBody").EnumerateObject(), Is.Empty);
        Assert.That(extension.GetProperty("UaEncoding").GetProperty("maximum").GetUInt32(), Is.EqualTo(byte.MaxValue));
    }

    /// <summary>只遍历有限文档树，递归定义通过字符串引用核对存在性，不展开为无限对象或调用反射。</summary>
    private static IEnumerable<string> LocalReferences(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
            foreach (var field in node.EnumerateObject())
            {
                if (field.NameEquals("$ref")) yield return field.Value.GetString()!;
                else foreach (var reference in LocalReferences(field.Value)) yield return reference;
            }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var item in node.EnumerateArray())
                foreach (var reference in LocalReferences(item)) yield return reference;
    }
}
