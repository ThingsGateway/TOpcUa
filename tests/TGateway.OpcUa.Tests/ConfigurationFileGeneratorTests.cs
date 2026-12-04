using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>真实Roslyn编译验证配置文件完整生成，并验证坏输入不会留下旧目录或半份输出。</summary>
public sealed class ConfigurationFileGeneratorTests
{
    /// <summary>直接使用生产声明，不在测试复制另一套有效模型。</summary>
    private static readonly string Schema = ReadSchema();
    /// <summary>元数据只参与消费者编译，不反射执行被测代码。</summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
        .Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase).Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>独立消费者能静态遍历四级布局、准确类型和两种方法类型。</summary>
    [Test]
    public void CompleteConfigurationFileContractsCompileForAnIndependentConsumer()
    {
        const string consumer = """
            using TGateway.OpcUa.Protocol;
            namespace TGateway.OpcUa;
            /// <summary>独立编译的模型目录消费者。</summary>
            internal readonly record struct UaConfigurationFileLayout(string Name, UaNodeId Id, UaConfigurationFileProperty[] Properties, UaConfigurationFileMethod[] Methods);
            /// <summary>属性别名和数组秩必须完整进入目录。</summary>
            internal readonly record struct UaConfigurationFileProperty(string Name, UaNodeId Id, UaNodeId DataType, int ValueRank);
            /// <summary>输入输出使用静态Argument，不靠反射补齐。</summary>
            internal readonly record struct UaConfigurationFileMethod(string Name, UaNodeId Id, UaNodeId InputId, UaNodeId OutputId, Argument[] Inputs, Argument[] Outputs);
            /// <summary>直接消费全部标准签名。</summary>
            public static class Consumer
            {
                /// <summary>编译器核对目录内每一级的可用字段。</summary>
                public static void Use()
                {
                    foreach (var layout in UaConfigurationFileDeclarations.Layouts)
                    {
                        foreach (var property in layout.Properties) { UaNodeId type = property.DataType; int rank = property.ValueRank; }
                        foreach (var method in layout.Methods) { Argument[] inputs = method.Inputs; Argument[] outputs = method.Outputs; }
                    }
                    foreach (var method in UaConfigurationFileDeclarations.MethodTypes) { UaNodeId output = method.OutputId; }
                    UaNodeId identity = UaConfigurationFileIds.InstanceCloseAndUpdate;
                }
            }
            """;
        var compilation = CSharpCompilation.Create("ConfigurationFileConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = Driver(Schema).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        Assert.That(diagnostics, Is.Empty); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(2));
        Assert.That(output.Emit(Stream.Null).Diagnostics.Where(value => value.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    /// <summary>每个错误代表可破坏运行时线合同或身份的独立分区，全部必须整体撤销输出。</summary>
    [TestCase("missing-method")]
    [TestCase("argument-order")]
    [TestCase("argument-rank")]
    [TestCase("missing-layout")]
    [TestCase("layout-order")]
    [TestCase("property-type")]
    [TestCase("property-order")]
    [TestCase("duplicate-id")]
    [TestCase("zero-id")]
    [TestCase("overflow-id")]
    [TestCase("unknown-attribute")]
    [TestCase("missing-method-type")]
    [TestCase("void-output")]
    [TestCase("unexpected-text")]
    [TestCase("external-entity")]
    public void InvalidConfigurationDeclarationProducesOnlyItsDedicatedDiagnostic(string fault)
    {
        var root = XElement.Parse(Schema); var layout = root.Elements("Layout").First(); var method = root.Elements("Method").Last();
        switch (fault)
        {
            case "missing-method": method.Remove(); break;
            case "argument-order": method.SetAttributeValue("Inputs", "Id.Guid"); break;
            case "argument-rank": method.SetAttributeValue("Inputs", "UpdateId.Guid[]"); break;
            case "missing-layout": layout.Remove(); break;
            case "layout-order": layout.SetAttributeValue("Name", "Instance"); break;
            case "property-type": layout.SetAttributeValue("Properties", layout.Attribute("Properties")!.Value.Replace("VersionTime", "UInt32", StringComparison.Ordinal)); break;
            case "property-order": layout.SetAttributeValue("Properties", string.Join(",", layout.Attribute("Properties")!.Value.Split(',').Reverse())); break;
            case "duplicate-id": layout.SetAttributeValue("Id", root.Elements("Layout").Last().Attribute("Id")!.Value); break;
            case "zero-id": layout.SetAttributeValue("Id", "0"); break;
            case "overflow-id": layout.SetAttributeValue("Id", "4294967296"); break;
            case "unknown-attribute": layout.SetAttributeValue("Unknown", "true"); break;
            case "missing-method-type": root.Element("MethodTypes")!.Remove(); break;
            case "void-output": root.Element("MethodTypes")!.SetAttributeValue("Identities", "CloseAndUpdate:15513:15514:15515,ConfirmUpdate:15516:15536:65535"); break;
            case "unexpected-text": root.Add(new XText("unexpected")); break;
            case "external-entity": break;
            default: throw new InvalidOperationException("Unknown configuration file schema case.");
        }
        var source = fault == "external-entity" ? "<!DOCTYPE ConfigurationFile [<!ENTITY x SYSTEM 'file:///not-readable'>]><ConfigurationFile>&x;</ConfigurationFile>" : root.ToString();
        var result = Driver(source).RunGenerators(CSharpCompilation.Create("InvalidConfigurationFile", references: References)).GetRunResult();
        Assert.That(result.GeneratedTrees, Is.Empty); Assert.That(result.Diagnostics.Select(value => value.Id), Is.EqualTo(new[] { "TGUA071" }));
    }

    /// <summary>同一增量实例必须随替换、修复、重复及删除撤销或恢复输出，不重用陈旧生成结果。</summary>
    [Test]
    public void ReplacementRepairDuplicateAndRemovalInvalidateConfigurationFileOutput()
    {
        var first = new GeneratorInput("ConfigurationFile.xml", Schema); var bad = new GeneratorInput("ConfigurationFile.xml", "<ConfigurationFile/>");
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaConfigurationFileGenerator().AsSourceGenerator() }, new[] { first });
        var compilation = CSharpCompilation.Create("IncrementalConfigurationFile", references: References);
        driver = driver.RunGenerators(compilation); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(2));
        driver = driver.ReplaceAdditionalText(first, bad).RunGenerators(compilation); Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics.Single().Id, Is.EqualTo("TGUA071"));
        driver = driver.ReplaceAdditionalText(bad, first).RunGenerators(compilation); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(2));
        var duplicate = new GeneratorInput("nested/ConfigurationFile.xml", Schema); driver = driver.AddAdditionalTexts(ImmutableArray.Create<AdditionalText>(duplicate)).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics.Single().Id, Is.EqualTo("TGUA071"));
        driver = driver.RemoveAdditionalTexts(ImmutableArray.Create<AdditionalText>(duplicate, first)).RunGenerators(compilation); Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics, Is.Empty);
    }
    /// <summary>每个测试运行真实生产增量生成器。</summary>
    private static GeneratorDriver Driver(string schema) => CSharpGeneratorDriver.Create(new[] { new UaConfigurationFileGenerator().AsSourceGenerator() }, new[] { new GeneratorInput("ConfigurationFile.xml", schema) });
    /// <summary>生产schema作为嵌入资源，文件缺失直接阻止测试而非落入替代数据。</summary>
    private static string ReadSchema()
    { using var stream = typeof(ConfigurationFileGeneratorTests).Assembly.GetManifestResourceStream("ConfigurationFile.xml")!; using var reader = new StreamReader(stream); return reader.ReadToEnd(); }
}
