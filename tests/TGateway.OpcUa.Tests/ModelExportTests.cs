using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using NUnit.Framework;

using TGateway.OpcUa.Generators;
using TGateway.OpcUa.Models;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 运行时元数据导出后进入真实业务源生成编译，验证身份、布局、错误拒绝与实际 UTF-8 输出预算。
/// </summary>
public sealed class ModelExportTests
{
    /// <summary>
    /// 夹具模型源索引与当前会话索引不同，导出必须保留可重新解释的 URI 表。
    /// </summary>
    private static readonly string[] Namespaces = { UaBinarySchema.UaNamespaceUri, "urn:test:generated:metadata",
        "urn:test:generated:base", "urn:test:generated:main", "urn:test:generated:graph" };

    /// <summary>
    /// 导出的继承关系、Union、枚举、别名及跨模型结构由 Roslyn 重新生成可编译的直接 codec。
    /// </summary>
    [Test]
    public void ExportedDescriptorGraphCompilesIntoTypedModelsWithoutLosingLayout()
    {
        var fixture = new FixtureModel(Namespaces);
        var descriptors = fixture.Descriptors.Concat(new BaseLibraryModel(Namespaces).Descriptors)
            .Concat(new TypedGraphModel(Namespaces).Descriptors).ToArray();
        var bytes = UaNodeSetExporter.Export(descriptors, Namespaces);
        var xml = XDocument.Parse(Encoding.UTF8.GetString(bytes));
        var ns = xml.Root!.Name.Namespace;
        Assert.That(xml.Root.Element(ns + "NamespaceUris")!.Elements(ns + "Uri").Select(element => element.Value), Is.EqualTo(Namespaces.Skip(1)));
        var types = xml.Root.Elements(ns + "UADataType").ToDictionary(element => (string)element.Attribute("NodeId")!);
        Assert.That(types.Keys, Is.EquivalentTo(descriptors.Select(descriptor => descriptor.DataTypeId.ToString())));
        var frame = types[fixture.FrameDataTypeId.ToString()];
        Assert.That(frame.Element(ns + "Definition")!.Elements(ns + "Field").Select(field => (string)field.Attribute("Name")!),
            Is.EqualTo(new[] { "State", "Choice", "Counter", "Samples", "Note" }));
        Assert.That(frame.Element(ns + "References")!.Elements(ns + "Reference")
            .Single(reference => (string?)reference.Attribute("ReferenceType") == UaNodeIds.HasSubtype.ToString()).Value, Is.EqualTo(fixture.BaseDataTypeId.ToString()));
        var mode = types[fixture.ModeDataTypeId.ToString()].Element(ns + "Definition")!.Elements(ns + "Field").Last();
        Assert.That((string?)mode.Attribute("Value"), Is.EqualTo("-2"));
        Assert.That(mode.Element(ns + "DisplayName")!.Value, Is.EqualTo("故障"));
        Assert.That((string?)mode.Element(ns + "DisplayName")!.Attribute("Locale"), Is.EqualTo("zh-CN"));
        Assert.That(mode.Element(ns + "Description")!.Value, Is.EqualTo("Faulted state"));
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase).Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("ExportedModelConsumer", references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("Exported.NodeSet2.xml", Encoding.UTF8.GetString(bytes)) });
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(generated.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var model = generated.GetTypeByMetadataName("TGateway.OpcUa.Models.ExportedModel")!;
        Assert.That(model.GetMembers("EncodeFrame"), Has.Length.EqualTo(1));
        var value = generated.GetTypeByMetadataName("TGateway.OpcUa.Models.ExportedModel+FrameValue")!;
        Assert.That(((IPropertySymbol)value.GetMembers("Sequence").Single()).Type.SpecialType, Is.EqualTo(SpecialType.System_UInt16));
        Assert.That(value.GetMembers("HasNote"), Has.Length.EqualTo(1));
        Assert.That(driver.GetRunResult().GeneratedTrees.Single().ToString(), Does.Not.Contain("System.Xml.XmlReader").And.Not.Contain("XmlReader.Create").And.Not.Contain("Reflection"));
    }

    /// <summary>
    /// 导出后重新编译的字段计划必须保留父层 XML 命名空间，不允许用展平后的派生命名空间覆盖。
    /// </summary>
    [TestCase(false, TestName = "ModelExport_NodeSetKeepsInheritedXmlNamespaces")]
    [TestCase(true, TestName = "ModelExport_BsdPackageKeepsInheritedXmlNamespaces")]
    public void RecompiledExportsKeepInheritedXmlNamespaces(bool binary)
    {
        var namespaces = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:generated:derived", "urn:test:generated:base" };
        var model = new DerivedLibraryModel(namespaces);
        var descriptors = model.Descriptors.Concat(new BaseLibraryModel(namespaces).Descriptors).ToArray();
        var inputs = binary ? UaBinaryModelExporter.Export(descriptors, namespaces).NodeSets.Values.Select((bytes, index) =>
                new GeneratorInput("Export" + index + ".NodeSet2.xml", Encoding.UTF8.GetString(bytes.Span))).Cast<AdditionalText>().ToList()
            : new System.Collections.Generic.List<AdditionalText> { new GeneratorInput("Export.NodeSet2.xml",
                Encoding.UTF8.GetString(UaNodeSetExporter.Export(descriptors, namespaces))) };
        if (binary)
            inputs.AddRange(UaBinaryModelExporter.Export(descriptors, namespaces).Dictionaries.Values.Select((bytes, index) =>
                new GeneratorInput("Export" + index + ".bsd", Encoding.UTF8.GetString(bytes.Span))));
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase).Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("InheritedXmlExport", references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }, inputs);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        using var output = new MemoryStream();
        var emitted = generated.Emit(output);
        Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
        var fields = generated.SyntaxTrees.SelectMany(tree => tree.GetRoot().DescendantNodes().OfType<ImplicitObjectCreationExpressionSyntax>())
            .Where(node => generated.GetSemanticModel(node.SyntaxTree).GetTypeInfo(node).Type?.Name == nameof(UaFieldDescriptor)).ToArray();
        var counters = fields.Where(node => (string?)generated.GetSemanticModel(node.SyntaxTree).GetConstantValue(node.ArgumentList.Arguments[0].Expression).Value == "Counter").ToArray();
        Assert.That(counters, Has.Length.EqualTo(2));
        foreach (var field in counters)
            Assert.That(generated.GetSemanticModel(field.SyntaxTree).GetConstantValue(field.ArgumentList.Arguments
                .Single(argument => argument.NameColon?.Name.Identifier.ValueText == "XmlNamespaceUri").Expression).Value, Is.EqualTo(namespaces[2]));
    }

    /// <summary>
    /// 缺父类、父字段被改写和继承环均阻止注册及导出，不能发布部分模型或生成错误 XML 合同。
    /// </summary>
    [TestCase("missing", TestName = "ModelExport_RejectsMissingBase")]
    [TestCase("prefix", TestName = "ModelExport_RejectsChangedInheritedField")]
    [TestCase("cycle", TestName = "ModelExport_RejectsInheritanceCycle")]
    public void InvalidInheritanceRejectsWithoutPublishing(string scenario)
    {
        var baseId = new UaNodeId("Base", 1);
        var derivedId = new UaNodeId("Derived", 1);
        var parent = new UaTypeDescriptor(baseId, default, "Base", UaTypeKind.Structure,
            scenario == "cycle" ? null : new[] { new UaFieldDescriptor("Counter", UaNodeIds.UInt32) },
            baseDataTypeId: scenario == "cycle" ? derivedId : default, isAbstract: true);
        var child = new UaTypeDescriptor(derivedId, new UaNodeId("Derived.Binary", 1), "Derived", UaTypeKind.Structure,
            scenario == "cycle" ? null : new[] { new UaFieldDescriptor("Counter", scenario == "prefix" ? UaNodeIds.Int32 : UaNodeIds.UInt32) },
            baseDataTypeId: baseId, inheritedFieldCount: scenario == "cycle" ? 0 : 1);
        var types = scenario == "missing" ? new[] { child } : new[] { parent, child };
        Assert.That(Assert.Throws<UaException>(() => UaNodeSetExporter.Export(types, Namespaces))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var registry = new UaComplexTypeRegistry();
        Assert.That(Assert.Throws<UaException>(() => registry.Register(types))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(registry.GetDescriptors(), Is.Empty);
        Assert.Throws<ArgumentException>(() => new UaStructureValue(parent));
    }

    /// <summary>
    /// 标准 NodeId、缺依赖、重复编码及 URI 不一致不能生成看似成功的错误业务模型。
    /// </summary>
    [TestCase("duplicate", UaStatusCodes.BadDataTypeIdUnknown, TestName = "ModelExport_DuplicateType")]
    [TestCase("encoding", UaStatusCodes.BadTypeMismatch, TestName = "ModelExport_DuplicateEncoding")]
    [TestCase("overlap", UaStatusCodes.BadTypeMismatch, TestName = "ModelExport_EncodingOverlapsType")]
    [TestCase("dependency", UaStatusCodes.BadDataTypeIdUnknown, TestName = "ModelExport_MissingDependency")]
    [TestCase("uri", UaStatusCodes.BadTypeMismatch, TestName = "ModelExport_MismatchedUri")]
    [TestCase("index", UaStatusCodes.BadNodeIdInvalid, TestName = "ModelExport_UnknownNamespaceIndex")]
    [TestCase("standard", UaStatusCodes.BadNodeIdInvalid, TestName = "ModelExport_StandardTypeOwnership")]
    [TestCase("missingEncoding", UaStatusCodes.BadDataEncodingUnsupported, TestName = "ModelExport_MissingBinaryEncoding")]
    [TestCase("storage", UaStatusCodes.BadDataEncodingUnsupported, TestName = "ModelExport_UnsupportedEnumWidth")]
    [TestCase("enumValue", UaStatusCodes.BadOutOfRange, TestName = "ModelExport_EnumValueOverflow")]
    public void InvalidExportGraphsAreRejectedAndDoNotPoisonLaterExports(string scenario, uint expected)
    {
        var typeId = new UaNodeId("ExportType", 1);
        var encodingId = new UaNodeId("ExportType.Binary", 1);
        var valid = new UaTypeDescriptor(typeId, encodingId, "ExportType", UaTypeKind.Structure);
        var types = scenario switch
        {
            "duplicate" => new[] { valid, valid },
            "encoding" => new[] { valid, new UaTypeDescriptor(new UaNodeId("Other", 1), encodingId, "Other", UaTypeKind.Structure) },
            "overlap" => new[] { new UaTypeDescriptor(typeId, typeId, "ExportType", UaTypeKind.Structure) },
            "dependency" => new[] { new UaTypeDescriptor(typeId, encodingId, "ExportType", UaTypeKind.Structure,
                new[] { new UaFieldDescriptor("Missing", new UaNodeId("Missing", 1)) }) },
            "uri" => new[] { new UaTypeDescriptor(typeId, encodingId, "ExportType", UaTypeKind.Structure, namespaceUri: "urn:mismatched") },
            "index" => new[] { new UaTypeDescriptor(new UaNodeId("ExportType", 9), encodingId, "ExportType", UaTypeKind.Structure) },
            "standard" => new[] { new UaTypeDescriptor(UaNodeIds.Int32, encodingId, "ExportType", UaTypeKind.Structure) },
            "missingEncoding" => new[] { new UaTypeDescriptor(typeId, default, "ExportType", UaTypeKind.Structure) },
            "storage" => new[] { new UaTypeDescriptor(typeId, default, "ExportType", UaTypeKind.Enumeration, enumStorage: UaBuiltInType.Int64) },
            "enumValue" => new[] { new UaTypeDescriptor(typeId, default, "ExportType", UaTypeKind.Enumeration,
                enumMembers: new[] { new UaEnumMember("Overflow", long.MaxValue) }) },
            _ => throw new InvalidOperationException("Unknown model export scenario.")
        };
        Assert.That(Assert.Throws<UaException>(() => UaNodeSetExporter.Export(types, Namespaces))!.StatusCode, Is.EqualTo(expected));
        var exported = UaNodeSetExporter.Export(new[] { valid }, Namespaces);
        Assert.That(XDocument.Parse(Encoding.UTF8.GetString(exported)).Root, Is.Not.Null);
    }

    /// <summary>
    /// 精确输出字节上限包含多字节文本和 XML 转义；空输入、坏目录和取消均明确拒绝。
    /// </summary>
    [Test]
    public void ExportByteQuotaIncludesEscapingAndExactBoundary()
    {
        var descriptor = new UaTypeDescriptor(new UaNodeId("模型<&>", 1), new UaNodeId("Binary<&>", 1), "模型", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("文本", UaNodeIds.String) });
        var descriptors = new[] { descriptor };
        var bytes = UaNodeSetExporter.Export(descriptors, Namespaces);
        Assert.That(Encoding.UTF8.GetString(bytes), Does.Contain("&lt;&amp;&gt;").And.Contain("模型"));
        var exact = new UaEncodingLimits(maxMessageLength: bytes.Length, maxByteStringLength: bytes.Length);
        Assert.That(UaNodeSetExporter.Export(descriptors, Namespaces, exact), Is.EqualTo(bytes));
        var shortBudget = new UaEncodingLimits(maxMessageLength: bytes.Length - 1, maxByteStringLength: bytes.Length - 1);
        Assert.That(Assert.Throws<UaException>(() => UaNodeSetExporter.Export(descriptors, Namespaces, shortBudget))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.Throws<ArgumentException>(() => UaNodeSetExporter.Export(Array.Empty<UaTypeDescriptor>(), Namespaces));
        Assert.Throws<ArgumentException>(() => UaNodeSetExporter.Export(descriptors, new[] { "urn:wrong" }));
        Assert.Throws<ArgumentException>(() => UaNodeSetExporter.Export(descriptors, new[] { UaBinarySchema.UaNamespaceUri, "urn:duplicate", "urn:duplicate" }));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => UaNodeSetExporter.Export(descriptors, Namespaces, cancellationToken: cancellation.Token));
        Assert.That(UaNodeSetExporter.Export(descriptors, Namespaces), Is.EqualTo(bytes));
    }
}
