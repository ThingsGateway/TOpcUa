using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 用真实 Roslyn 管线验证位集合元数据边界，错误模型必须给出诊断且不发布部分源码。
/// </summary>
public sealed class OptionSetGenerationTests
{
    /// <summary>
    /// 消费者使用当前产品与运行时引用，编译期检查不能以伪造声明绕过真实 API。
    /// </summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>
    /// 负位、超宽位、重复位及有符号存储不能生成被截断的掩码；Union 与位集合也不能重叠声明。
    /// </summary>
    [TestCase("negative", "bit index", TestName = "OptionSetGeneration_RejectNegativeBit")]
    [TestCase("byteWidth", "bit index", TestName = "OptionSetGeneration_RejectByteBitEight")]
    [TestCase("longWidth", "bit index", TestName = "OptionSetGeneration_RejectUInt64BitSixtyFour")]
    [TestCase("duplicate", "bit index", TestName = "OptionSetGeneration_RejectDuplicateBit")]
    [TestCase("signed", "unsigned", TestName = "OptionSetGeneration_RejectSignedStorage")]
    [TestCase("union", "Union", TestName = "OptionSetGeneration_RejectConflictingUnion")]
    public void InvalidModelsReportTheTargetCauseWithoutGeneratedSources(string scenario, string cause)
    {
        using var stream = typeof(OptionSetGenerationTests).Assembly.GetManifestResourceStream("OptionSets.NodeSet2.xml")!;
        var xml = XDocument.Load(stream);
        var ns = xml.Root!.Name.Namespace;
        var target = xml.Root.Elements(ns + "UADataType").Single(node => (string?)node.Attribute("BrowseName") == (scenario == "longWidth" ? "1:LongFlags" : "1:ByteFlags"));
        var definition = target.Element(ns + "Definition")!;
        var member = definition.Elements(ns + "Field").Last();
        if (scenario == "signed")
        {
            target.Element(ns + "References")!.Element(ns + "Reference")!.Value = "Int32";
        }
        else if (scenario == "union")
        {
            definition.SetAttributeValue("IsUnion", true);
        }
        else
        {
            member.SetAttributeValue("Value", scenario switch { "negative" => -1, "byteWidth" => 8, "longWidth" => 64, _ => 0 });
        }
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("Invalid.NodeSet2.xml", xml.ToString()) });
        driver = driver.RunGenerators(CSharpCompilation.Create("InvalidOptionModel", references: References));
        var result = driver.GetRunResult();
        Assert.That(result.Diagnostics, Has.Length.EqualTo(1));
        Assert.That(result.Diagnostics[0].Id, Is.EqualTo("TGUA002"));
        Assert.That(result.Diagnostics[0].GetMessage(), Does.Contain(cause));
        Assert.That(result.GeneratedTrees, Is.Empty);
    }

    /// <summary>
    /// 结构位元数据允许 NodeSet Int32 的最大索引，生成器只存元数据而不按索引分配位数组。
    /// </summary>
    [Test]
    public void StructureBitIndexSupportsTheNodeSetMaximumWithoutAllocation()
    {
        using var stream = typeof(OptionSetGenerationTests).Assembly.GetManifestResourceStream("OptionSets.NodeSet2.xml")!;
        var xml = XDocument.Load(stream);
        var ns = xml.Root!.Name.Namespace;
        var target = xml.Root.Elements(ns + "UADataType").Single(node => (string?)node.Attribute("BrowseName") == "1:ExtendedFlags");
        target.Element(ns + "Definition")!.Elements(ns + "Field").Last().SetAttributeValue("Value", int.MaxValue);
        var descriptor = new UaTypeDescriptor(new UaNodeId("LargeBit", 1), new UaNodeId("LargeBit.Binary", 1), "LargeBit", UaTypeKind.OptionSet,
            new[] { new UaFieldDescriptor("Value", UaNodeIds.ByteString), new UaFieldDescriptor("ValidBits", UaNodeIds.ByteString) },
            enumMembers: new[] { new UaEnumMember("Last", int.MaxValue) });
        Assert.That(descriptor.EnumMembers[0].Value, Is.EqualTo(int.MaxValue));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("Maximum.NodeSet2.xml", xml.ToString()) });
        driver.RunGeneratorsAndUpdateCompilation(CSharpCompilation.Create("MaximumOptionModel", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)), out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(generated.GetDiagnostics().Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
        var bit = generated.GetTypeByMetadataName("TGateway.OpcUa.Models.MaximumModel+ExtendedFlagsBit")!;
        Assert.That(((IFieldSymbol)bit.GetMembers("Remote").Single()).ConstantValue, Is.EqualTo(int.MaxValue));
    }
}
