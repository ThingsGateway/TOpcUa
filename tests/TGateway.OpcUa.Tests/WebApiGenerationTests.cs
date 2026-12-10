using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>真实运行增量生成器并编译独立WebApi目录，验证源模型变更、未知服务和空服务集的静态边界。</summary>
public sealed class WebApiGenerationTests
{
    /// <summary>测试声明的厂商探针身份只用于验证未知服务不会自动进入标准路由。</summary>
    private const uint ProbeRequestDataType = 500001, ProbeRequestEncoding = 500002, ProbeResponseDataType = 500003, ProbeResponseEncoding = 500004;

    /// <summary>独立结构的身份与服务探针分离，只作为增量schema模型的合法自有编号。</summary>
    private const uint ProbeStructureDataType = 500005, ProbeStructureEncoding = 500006;

    /// <summary>完整标准目录可以独立静态消费；新增厂商服务不能变成公开路径，删除标准服务立即移除其路由和常量使用。</summary>
    [Test]
    public void IncrementalProtocolChangesRecompileTheExactStandardRouteSubset()
    {
        using var input = typeof(WebApiGenerationTests).Assembly.GetManifestResourceStream("ProtocolSchema.xml")!;
        var schema = XDocument.Load(input);
        var original = new GeneratorInput("ProtocolSchema.xml", schema.ToString());
        var compilation = CSharpCompilation.Create("WebApiConsumer", references: GeneratorTestReferences.WithSdk,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() }, new[] { original });
        driver = driver.RunGenerators(compilation);
        AssertCatalogCompiles(driver, compilation, 28);
        schema.Root!.Add(new XElement("Type", new XAttribute("Name", "VendorProbeRequest"), new XAttribute("Kind", "Request"),
            new XAttribute("DataTypeId", ProbeRequestDataType), new XAttribute("BinaryId", ProbeRequestEncoding)),
            new XElement("Type", new XAttribute("Name", "VendorProbeResponse"), new XAttribute("Kind", "Response"),
            new XAttribute("DataTypeId", ProbeResponseDataType), new XAttribute("BinaryId", ProbeResponseEncoding)),
            new XElement("Service", new XAttribute("Name", "VendorProbe")));
        var vendor = new GeneratorInput("ProtocolSchema.xml", schema.ToString());
        driver = driver.ReplaceAdditionalText(original, vendor).RunGenerators(compilation);
        var source = AssertCatalogCompiles(driver, compilation, 28);
        Assert.That(source, Does.Not.Contain("VendorProbe"));
        schema.Root.Elements("Service").Single(node => (string?)node.Attribute("Name") == "Read").Remove();
        schema.Root.Elements("Type").Single(node => (string?)node.Attribute("Name") == "SessionDiagnosticsDataType")
            .Elements("Field").Single(node => (string?)node.Attribute("Name") == "ReadCount").Remove();
        var removed = new GeneratorInput("ProtocolSchema.xml", schema.ToString());
        driver = driver.ReplaceAdditionalText(vendor, removed).RunGenerators(compilation);
        source = AssertCatalogCompiles(driver, compilation, 27);
        Assert.That(source, Does.Not.Contain("UaBinaryEncodingIds.ReadRequest"));
        driver = driver.ReplaceAdditionalText(removed, original).RunGenerators(compilation);
        source = AssertCatalogCompiles(driver, compilation, 28);
        Assert.That(source, Does.Contain("UaBinaryEncodingIds.ReadRequest"));
        Assert.That(source, Does.Not.Contain("Activator").And.Not.Contain("typeof(").And.Not.Contain("GetType("));
    }

    /// <summary>没有服务的模型仍能生成可编译的空目录，不从已加载生产程序集偷偷补全标准服务。</summary>
    [Test]
    public void AnEmptyProtocolServiceSetCompilesWithoutPhantomRoutes()
    {
        var compilation = CSharpCompilation.Create("EmptyWebApiConsumer", references: GeneratorTestReferences.WithSdk,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("ProtocolSchema.xml", "<Protocol />") });
        driver = driver.RunGenerators(compilation);
        var source = AssertCatalogCompiles(driver, compilation, 0);
        Assert.That(source, Does.Not.Contain("UaBinaryEncodingIds.ReadRequest"));
    }

    /// <summary>普通结构即使不直接出现在服务字段也可作为ExtensionObject，字段增删必须立即反映到源生成文档。</summary>
    [Test]
    public void IncrementalSchemaChangesFollowAliasesArraysAndOptionalMasks()
    {
        var model = new XDocument(new XElement("Protocol", new XElement("Alias", new XAttribute("Name", "Temperature"), new XAttribute("Type", "Double")),
            new XElement("Type", new XAttribute("Name", "SchemaProbe"), new XAttribute("Kind", "Type"),
                new XAttribute("DataTypeId", ProbeStructureDataType), new XAttribute("BinaryId", ProbeStructureEncoding),
                new XElement("Field", new XAttribute("Name", "Samples"), new XAttribute("Type", "Temperature"), new XAttribute("Array", true), new XAttribute("Optional", true)))));
        var original = new GeneratorInput("ProtocolSchema.xml", model.ToString());
        var compilation = CSharpCompilation.Create("SchemaConsumer", references: GeneratorTestReferences.WithSdk,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() }, new[] { original });
        driver = driver.RunGenerators(compilation);
        AssertCatalogCompiles(driver, compilation, 0);
        using (var document = GeneratedDocument(driver))
        {
            var properties = document.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("SchemaProbe").GetProperty("properties");
            Assert.That(properties.TryGetProperty("EncodingMask", out _), Is.True);
            Assert.That(properties.GetProperty("Samples").GetProperty("type").GetString(), Is.EqualTo("array"));
            Assert.That(properties.GetProperty("Samples").GetProperty("items").GetProperty("oneOf")[0].GetProperty("format").GetString(), Is.EqualTo("double"));
        }
        model.Root!.Element("Type")!.Elements("Field").Remove();
        var removed = new GeneratorInput("ProtocolSchema.xml", model.ToString());
        driver = driver.ReplaceAdditionalText(original, removed).RunGenerators(compilation);
        AssertCatalogCompiles(driver, compilation, 0);
        using var updated = GeneratedDocument(driver);
        var fields = updated.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("SchemaProbe").GetProperty("properties");
        Assert.That(fields.TryGetProperty("Samples", out _), Is.False);
        Assert.That(fields.TryGetProperty("EncodingMask", out _), Is.False);
    }

    /// <summary>从生成目录取出 UTF-8 字面量并解析其中的 JSON 文档。</summary>
    private static JsonDocument GeneratedDocument(GeneratorDriver driver)
    {
        var output = driver.GetRunResult().Results.Single().GeneratedSources.Single(source => source.HintName == "UaWebApiCatalog.g.cs");
        var property = output.SyntaxTree.GetRoot().DescendantNodes().OfType<PropertyDeclarationSyntax>()
            .Single(node => node.Identifier.ValueText == "OpenApiDocumentWithSchemas");
        return JsonDocument.Parse(((LiteralExpressionSyntax)property.ExpressionBody!.Expression).Token.ValueText);
    }

    /// <summary>编译目录及其引用的具名标识，核对生成的路由数量。</summary>
    private static string AssertCatalogCompiles(GeneratorDriver driver, CSharpCompilation compilation, int routeCount)
    {
        var result = driver.GetRunResult();
        Assert.That(result.Diagnostics, Is.Empty);
        Assert.That(result.Results.Single().Exception, Is.Null);
        var outputs = result.Results.Single().GeneratedSources.Where(source => source.HintName is "UaWebApiCatalog.g.cs" or "UaProtocolIds.g.cs").ToArray();
        Assert.That(outputs.Select(source => source.HintName), Is.EquivalentTo(new[] { "UaWebApiCatalog.g.cs", "UaProtocolIds.g.cs" }));
        var catalog = outputs.Single(source => source.HintName == "UaWebApiCatalog.g.cs");
        var entries = catalog.SyntaxTree.GetRoot().DescendantNodes().OfType<VariableDeclaratorSyntax>().Single(node => node.Identifier.ValueText == "Entries");
        Assert.That(((CollectionExpressionSyntax)entries.Initializer!.Value).Elements, Has.Count.EqualTo(routeCount));
        var generated = compilation.AddSyntaxTrees(outputs.Select(source => source.SyntaxTree));
        using var assembly = new MemoryStream();
        var emitted = generated.Emit(assembly);
        Assert.That(emitted.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(emitted.Success, Is.True);
        Assert.That(assembly.Length, Is.GreaterThan(0));
        return catalog.SourceText.ToString();
    }
}
