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

/// <summary>真实Roslyn编译验证应用及用户信任目录、四个独立方法类型及坏输入的增量失效。</summary>
public sealed class TrustListGeneratorTests
{
    /// <summary>成功输入只使用生产嵌入声明，避免测试复制一套碰巧一致的合同。</summary>
    private static readonly string Schema = ReadSchema();
    /// <summary>编译只读取平台和协议元数据，不反射执行生成目录。</summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>独立消费者必须能静态遍历层级、属性及全部方法签名，缺失协作者会直接编译失败。</summary>
    [Test]
    public void AllTrustLayoutsAndMethodTypesCompileForAnIndependentConsumer()
    {
        const string consumer = """
            using TGateway.OpcUa.Protocol;
            namespace TGateway.OpcUa;
            /// <summary>生成目录消费的完整层级合同。</summary>
            internal readonly record struct UaTrustListLayout(string Name, UaNodeId Id, UaTrustListProperty[] Properties, UaTrustListMethod[] Methods);
            /// <summary>属性身份与准确声明类型共同参与编译。</summary>
            internal readonly record struct UaTrustListProperty(string Name, UaNodeId Id, UaNodeId DataType);
            /// <summary>方法参数不得由运行时反射补齐。</summary>
            internal readonly record struct UaTrustListMethod(string Name, UaNodeId Id, UaNodeId InputId, UaNodeId OutputId, Argument[] Inputs, Argument[] Outputs);
            /// <summary>独立消费方沿真实静态字段访问每个声明成员。</summary>
            public static class Consumer
            {
                /// <summary>保留所有布局、独立方法和标准身份的编译使用点。</summary>
                public static void Use()
                {
                    foreach (var layout in UaTrustListDeclarations.Layouts)
                    {
                        UaNodeId root = layout.Id;
                        foreach (var property in layout.Properties) { UaNodeId type = property.DataType; }
                        foreach (var method in layout.Methods) { Argument[] inputs = method.Inputs; Argument[] outputs = method.Outputs; }
                    }
                    foreach (var method in UaTrustListDeclarations.MethodTypes) { UaNodeId input = method.InputId; UaNodeId output = method.OutputId; }
                    UaNodeId folder = UaTrustListIds.Folder;
                    UaNodeId userFolder = UaTrustListIds.UserFolder;
                    UaNodeId userDeclaration = UaTrustListIds.UserDeclaration;
                    UaNodeId userInstance = UaTrustListIds.UserInstance;
                    UaNodeId userCommit = UaTrustListIds.UserInstanceCloseAndUpdate;
                    UaNodeId httpsFolder = UaTrustListIds.HttpsFolder;
                    UaNodeId httpsDeclaration = UaTrustListIds.HttpsDeclaration;
                    UaNodeId httpsInstance = UaTrustListIds.HttpsInstance;
                    UaNodeId httpsCommit = UaTrustListIds.HttpsInstanceCloseAndUpdate;
                    UaNodeId typeMethod = UaTrustListIds.CloseAndUpdateMethodType;
                }
            }
            """;
        var compilation = CSharpCompilation.Create("TrustListConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = Driver(Schema).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        Assert.That(diagnostics, Is.Empty); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(2));
        Assert.That(output.Emit(Stream.Null).Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    /// <summary>坏声明必须整体撤销输出并产生专用诊断，不能依赖消费者编译错误发现半份合同。</summary>
    [TestCase("missing-method")]
    [TestCase("argument-order")]
    [TestCase("argument-type")]
    [TestCase("unknown-attribute")]
    [TestCase("missing-layout")]
    [TestCase("layout-order")]
    [TestCase("duplicate-id")]
    [TestCase("zero-id")]
    [TestCase("overflow-id")]
    [TestCase("missing-property-id")]
    [TestCase("missing-instance-method")]
    [TestCase("missing-user-layout")]
    [TestCase("missing-user-property")]
    [TestCase("missing-user-method")]
    [TestCase("missing-https-layout")]
    [TestCase("missing-https-property")]
    [TestCase("missing-https-method")]
    [TestCase("void-output-id")]
    [TestCase("missing-method-types")]
    [TestCase("method-type-order")]
    [TestCase("unexpected-text")]
    [TestCase("external-entity")]
    public void InvalidTrustDeclarationHasOnlyTheDedicatedDiagnostic(string fault)
    {
        var root = XElement.Parse(Schema); var first = root.Elements("Layout").First();
        var instance = root.Elements("Layout").Single(item => item.Attribute("Name")!.Value == "Instance");
        var user = root.Elements("Layout").Single(item => item.Attribute("Name")!.Value == "UserInstance");
        var https = root.Elements("Layout").Single(item => item.Attribute("Name")!.Value == "HttpsInstance");
        switch (fault)
        {
            case "missing-method": root.Elements("Method").First().Remove(); break;
            case "argument-order": root.Elements("Method").First(item => item.Attribute("Name")!.Value == "Read").SetAttributeValue("Inputs", "Length.Int32,FileHandle.UInt32"); break;
            case "argument-type": root.Elements("Method").First().SetAttributeValue("Inputs", "Mode.UInt32"); break;
            case "unknown-attribute": first.SetAttributeValue("Extra", "true"); break;
            case "missing-layout": first.Remove(); break;
            case "layout-order": instance.SetAttributeValue("Name", "Group"); break;
            case "duplicate-id": instance.SetAttributeValue("Id", first.Attribute("Id")!.Value); break;
            case "zero-id": instance.SetAttributeValue("Id", "0"); break;
            case "overflow-id": instance.SetAttributeValue("Id", (ulong.MaxValue).ToString(System.Globalization.CultureInfo.InvariantCulture)); break;
            case "missing-property-id": instance.SetAttributeValue("Properties", "Size"); break;
            case "missing-instance-method": instance.SetAttributeValue("Methods", string.Join(',', instance.Attribute("Methods")!.Value.Split(',').Skip(1))); break;
            case "missing-user-layout": user.Remove(); break;
            case "missing-user-property": user.SetAttributeValue("Properties", string.Join(',', user.Attribute("Properties")!.Value.Split(',').Skip(1))); break;
            case "missing-user-method": user.SetAttributeValue("Methods", string.Join(',', user.Attribute("Methods")!.Value.Split(',').Skip(1))); break;
            case "missing-https-layout": https.Remove(); break;
            case "missing-https-property": https.SetAttributeValue("Properties", string.Join(',', https.Attribute("Properties")!.Value.Split(',').Skip(1))); break;
            case "missing-https-method": https.SetAttributeValue("Methods", string.Join(',', https.Attribute("Methods")!.Value.Split(',').Skip(1))); break;
            case "void-output-id": instance.SetAttributeValue("Methods", instance.Attribute("Methods")!.Value.Replace(":0,", ":" + uint.MaxValue + ",", StringComparison.Ordinal)); break;
            case "missing-method-types": root.Element("MethodTypes")!.Remove(); break;
            case "method-type-order": root.Element("MethodTypes")!.SetAttributeValue("Identities", string.Join(',', root.Element("MethodTypes")!.Attribute("Identities")!.Value.Split(',').Reverse())); break;
            case "unexpected-text": root.Add(new XText("unexpected")); break;
            case "external-entity": break;
            default: throw new InvalidOperationException("Unknown trust list declaration fault.");
        }
        var schema = fault == "external-entity" ? "<!DOCTYPE TrustList [<!ENTITY x SYSTEM 'file:///not-readable'>]><TrustList>&x;</TrustList>" : root.ToString();
        var result = Driver(schema).RunGenerators(CSharpCompilation.Create("InvalidTrustList", references: References)).GetRunResult();
        Assert.That(result.GeneratedTrees, Is.Empty); Assert.That(result.Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA070" }));
    }

    /// <summary>同一增量驱动经历合法替换、坏输入、修复、重复及删除，输出必须仅由当前输入决定。</summary>
    [Test]
    public void TrustReplacementRepairDuplicationAndRemovalNeverReuseStaleOutput()
    {
        var original = new GeneratorInput("TrustList.xml", Schema); var replacement = XElement.Parse(Schema);
        replacement.Elements("Layout").Last().SetAttributeValue("Id", uint.MaxValue);
        var changed = new GeneratorInput("TrustList.xml", replacement.ToString()); var bad = new GeneratorInput("TrustList.xml", "<TrustList/>");
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaTrustListGenerator().AsSourceGenerator() }, new[] { original });
        var compilation = CSharpCompilation.Create("IncrementalTrustList", references: References);
        driver = driver.RunGenerators(compilation);
        var expected = driver.GetRunResult().GeneratedTrees.Select(tree => tree.GetText().ToString()).ToArray();
        Assert.That(expected, Has.Length.EqualTo(2));
        driver = driver.ReplaceAdditionalText(original, changed).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().Diagnostics, Is.Empty);
        Assert.That(driver.GetRunResult().GeneratedTrees.First().GetText().ToString(), Does.Contain("= new(" + uint.MaxValue + "u)"));
        driver = driver.ReplaceAdditionalText(changed, bad).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics.Single().Id, Is.EqualTo("TGUA070"));
        driver = driver.ReplaceAdditionalText(bad, original).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees.Select(tree => tree.GetText().ToString()), Is.EqualTo(expected));
        var duplicate = new GeneratorInput("other/TRUSTLIST.XML", Schema);
        driver = driver.AddAdditionalTexts(ImmutableArray.Create<AdditionalText>(duplicate)).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics.Single().Id, Is.EqualTo("TGUA070"));
        driver = driver.RemoveAdditionalTexts(ImmutableArray.Create<AdditionalText>(original, duplicate)).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics, Is.Empty);
    }

    /// <summary>唯一声明驱动只执行目标生成器，不能让其它模型输出掩盖诊断。</summary>
    private static GeneratorDriver Driver(string schema) => CSharpGeneratorDriver.Create(new[] { new UaTrustListGenerator().AsSourceGenerator() },
        new[] { new GeneratorInput("TrustList.xml", schema) });

    /// <summary>资源缺失直接失败，不从当前工作目录读取另一份输入。</summary>
    private static string ReadSchema()
    {
        using var stream = typeof(TrustListGeneratorTests).Assembly.GetManifestResourceStream("TrustList.xml")!;
        using var reader = new StreamReader(stream); return reader.ReadToEnd();
    }
}
