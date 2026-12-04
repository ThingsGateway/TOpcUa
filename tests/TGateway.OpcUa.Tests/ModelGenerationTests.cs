using System;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;
using TGateway.OpcUa.Models;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 业务模型同时通过真实 Roslyn 编译和编译期消费执行验证，禁止反射加载或调用生成程序集。
/// </summary>
public sealed class ModelGenerationTests
{
    /// <summary>
    /// 夹具业务类型的数值身份，不与标准 NodeId 裸值混用。
    /// </summary>
    private const uint FrameIdentifier = 1001;

    /// <summary>
    /// 编译生成模型时使用真实产品和当前运行时引用，不复制产品 API 声明作为替身。
    /// </summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>
    /// 预编译模型按 URI 重映射四种身份，继承/可选/Union/枚举/别名共享独立黄金正文。
    /// </summary>
    [Test]
    public void CompiledModelBindsUrisAndPreservesGoldenWireValues()
    {
        var model = new FixtureModel(new[] { UaBinarySchema.UaNamespaceUri, "urn:unrelated",
            "urn:test:generated:metadata", "urn:test:generated:main" });
        Assert.That(model.FrameDataTypeId, Is.EqualTo(new UaNodeId(FrameIdentifier, 3)));
        Assert.That(model.BaseDataTypeId, Is.EqualTo(new UaNodeId("Base", 3)));
        Assert.That(model.ModeDataTypeId, Is.EqualTo(new UaNodeId(Guid.Parse("14c56ce3-061d-4fa8-b68e-ffac67d7c967"), 2)));
        Assert.That(model.ChoiceDataTypeId, Is.EqualTo(new UaNodeId(new byte[] { 1, 2, 3 }, 3)));
        Assert.That(model.FrameBinaryEncodingId, Is.EqualTo(new UaNodeId(Guid.Parse("8b947bcc-621d-4289-8875-7f57cbb84355"), 3)));
        Assert.That(model.Frame.Kind, Is.EqualTo(UaTypeKind.OptionalStructure));
        Assert.That(model.Frame.Fields.Select(field => field.Name), Is.EqualTo(new[] { "Sequence", "State", "Choice", "Counter", "Samples", "Note" }));
        Assert.That(model.Mode.EnumMembers[1].DisplayName, Is.EqualTo(new UaLocalizedText("故障", "zh-CN")));
        Assert.That(model.Mode.EnumMembers[1].Description.Text, Is.EqualTo("Faulted state"));
        Assert.That(model.Counter.EnumStorage, Is.EqualTo(UaBuiltInType.UInt64));
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors);
        var value = new UaStructureValue(model.Frame)
        {
            ["Sequence"] = (ushort)258,
            ["State"] = -2,
            ["Choice"] = new UaStructureValue(model.Choice) { ["Values"] = new[] { 42 } },
            ["Counter"] = ulong.MaxValue,
            ["Samples"] = Array.Empty<int>(),
            ["Note"] = null
        };
        const string golden = "010000000201FEFFFFFF02000000010000002A000000FFFFFFFFFFFFFFFF00000000FFFFFFFF";
        var encoded = registry.Encode(value);
        Assert.That(encoded.EncodingId, Is.EqualTo(model.FrameBinaryEncodingId));
        Assert.That(Convert.ToHexString(encoded.Body!), Is.EqualTo(golden));
        var decoded = registry.Decode(new UaExtensionObject(model.FrameBinaryEncodingId,
            (byte)UaExtensionObjectEncodings.Binary, Convert.FromHexString(golden)))!;
        Assert.That(decoded["Sequence"], Is.EqualTo((ushort)258));
        Assert.That(decoded["State"], Is.EqualTo(-2));
        Assert.That(((UaStructureValue)decoded["Choice"]!)["Values"], Is.EqualTo(new[] { 42 }));
        Assert.That(decoded["Counter"], Is.EqualTo(ulong.MaxValue));
        Assert.That(decoded["Samples"], Is.Empty);
        Assert.That(decoded.IsPresent(model.Frame.GetFieldIndex("Note")), Is.True);
        Assert.That(decoded["Note"], Is.Null);
    }

    /// <summary>
    /// 会话缺 URI、重复 URI 和错误标准索引不能静默沿用模型源索引；重新绑定生成独立计划。
    /// </summary>
    [Test]
    public void BindingRejectsInvalidTablesAndKeepsModelInstancesIndependent()
    {
        Assert.Throws<ArgumentException>(() => new FixtureModel(new[] { UaBinarySchema.UaNamespaceUri, "urn:test:generated:main" }));
        Assert.Throws<ArgumentException>(() => new FixtureModel(new[] { "urn:wrong", "urn:test:generated:main", "urn:test:generated:metadata" }));
        Assert.Throws<ArgumentException>(() => new FixtureModel(new[] { UaBinarySchema.UaNamespaceUri,
            "urn:test:generated:main", "urn:test:generated:metadata", "urn:test:generated:main" }));
        var first = new FixtureModel(new[] { UaBinarySchema.UaNamespaceUri, "urn:test:generated:main", "urn:test:generated:metadata" });
        var second = new FixtureModel(new[] { UaBinarySchema.UaNamespaceUri, "urn:test:generated:metadata", "urn:test:generated:main" });
        Assert.That(first.FrameDataTypeId.NamespaceIndex, Is.EqualTo(1));
        Assert.That(second.FrameDataTypeId.NamespaceIndex, Is.EqualTo(2));
        Assert.That(first.Frame, Is.Not.SameAs(second.Frame));
        Assert.That(first.Frame.Fields.Single(field => field.Name == "State").DataTypeId.NamespaceIndex, Is.EqualTo(2));
        Assert.That(second.Frame.Fields.Single(field => field.Name == "State").DataTypeId.NamespaceIndex, Is.EqualTo(1));
        Assert.That(first.FrameDataTypeId.NamespaceIndex, Is.EqualTo(1));
        Assert.That(first.Descriptors, Has.Count.EqualTo(5));
    }

    /// <summary>
    /// 跨 NodeSet 父类的原始 namespace 索引不同，继承字段仍按 URI 绑定且可整批注册编码。
    /// </summary>
    [Test]
    public void CrossModelInheritanceBindsFieldUrisAcrossDifferentSourceIndexes()
    {
        var namespaces = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:generated:base", "urn:test:generated:derived" };
        var parent = new BaseLibraryModel(namespaces);
        var derived = new DerivedLibraryModel(namespaces);
        Assert.That(derived.DerivedVectorDataTypeId, Is.EqualTo(new UaNodeId("DerivedVector", 2)));
        Assert.That(derived.DerivedVector.Fields.Select(field => field.Name), Is.EqualTo(new[] { "Counter", "Note" }));
        Assert.That(derived.DerivedVector.Fields[0].DataTypeId, Is.EqualTo(new UaNodeId("BaseCounter", 1)));
        var registry = new UaComplexTypeRegistry();
        registry.Register(parent.Descriptors.Concat(derived.Descriptors));
        var value = new UaStructureValue(derived.DerivedVector) { ["Counter"] = 7UL, ["Note"] = null };
        Assert.That(Convert.ToHexString(registry.Encode(value).Body!), Is.EqualTo("010000000700000000000000FFFFFFFF"));
        Assert.That(registry.Decode(registry.Encode(value))!["Counter"], Is.EqualTo(7UL));
        var compilation = CSharpCompilation.Create("MissingBaseConsumer", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("Derived.NodeSet2.xml", Fixture("DerivedLibrary.NodeSet2.xml")) });
        var result = driver.RunGenerators(compilation).GetRunResult();
        Assert.That(result.Diagnostics.Single().Id, Is.EqualTo("TGUA002"));
        Assert.That(result.Diagnostics.Single().GetMessage(), Does.Contain("base model is missing"));
        Assert.That(result.GeneratedTrees, Is.Empty);
    }

    /// <summary>
    /// 增量驱动生成的业务模型可由普通 C# 消费，不包含 XML 解析、反射或运行时文件读取入口。
    /// </summary>
    [Test]
    public void GeneratorOutputsCompileAndInputChangesProduceNewPlans()
    {
        var input = Fixture();
        var compilation = CSharpCompilation.Create("ModelConsumer", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var original = new GeneratorInput("Plant.NodeSet2.xml", input);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }, new[] { original });
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(generated.GetDiagnostics().Where(value => value.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(generated.GetTypeByMetadataName("TGateway.OpcUa.Models.PlantModel")!.GetMembers("Frame"), Has.Length.EqualTo(1));
        var before = driver.GetRunResult().GeneratedTrees.Single().ToString();
        Assert.That(before, Does.Not.Contain("System.Xml.XmlReader").And.Not.Contain("XmlReader.Create")
            .And.Not.Contain("Reflection").And.Not.Contain("ReadAllText"));
        driver = driver.ReplaceAdditionalText(original,
            new GeneratorInput("Plant.NodeSet2.xml", input.Replace("Name=\"Note\"", "Name=\"UpdatedNote\"", StringComparison.Ordinal)));
        var after = driver.RunGenerators(compilation).GetRunResult();
        Assert.That(after.Diagnostics, Is.Empty);
        Assert.That(after.GeneratedTrees.Single().ToString(), Does.Contain("UpdatedNote").And.Not.Contain("new(\"Note\""));
        Assert.That(before, Does.Contain("new(\"Note\""));
    }

    /// <summary>
    /// 命名元数据和后继配置更新都进入增量输入，错误命名不会留下旧名称或部分源码。
    /// </summary>
    [Test]
    public void ModelMetadataRenamesTheGeneratedApiAndInvalidatesIncrementalOutput()
    {
        var compilation = CSharpCompilation.Create("ConfiguredConsumer", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("Plant.NodeSet2.xml", Fixture()) },
            optionsProvider: new GeneratorOptionsProvider("Plant.Protocol.Models", "PlantBindings"));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(generated.GetDiagnostics().Where(value => value.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(generated.GetTypeByMetadataName("Plant.Protocol.Models.PlantBindings")!.GetMembers("EncodeFrame"), Has.Length.EqualTo(1));
        Assert.That(generated.GetTypeByMetadataName("Plant.Protocol.Models.PlantBindings+FrameValue"), Is.Not.Null);
        Assert.That(generated.GetTypeByMetadataName("TGateway.OpcUa.Models.PlantModel"), Is.Null);
        driver = driver.WithUpdatedAnalyzerConfigOptions(new GeneratorOptionsProvider("Plant.Protocol.Changed", "OtherBindings"));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var changed, out diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(changed.GetTypeByMetadataName("Plant.Protocol.Changed.OtherBindings"), Is.Not.Null);
        Assert.That(changed.GetTypeByMetadataName("Plant.Protocol.Models.PlantBindings"), Is.Null);
        driver = driver.WithUpdatedAnalyzerConfigOptions(new GeneratorOptionsProvider("Plant.Invalid-Namespace", "OtherBindings"));
        var invalid = driver.RunGenerators(compilation).GetRunResult();
        Assert.That(invalid.Diagnostics.Single().Id, Is.EqualTo("TGUA002"));
        Assert.That(invalid.Diagnostics.Single().GetMessage(), Does.Contain("Invalid generated UA model identifier"));
        Assert.That(invalid.GeneratedTrees, Is.Empty);
    }

    /// <summary>
    /// 不同 NodeSet 的类型身份各不相同，但编码身份相同仍必须在整批发布前拒绝。
    /// </summary>
    [Test]
    public void EncodingCollisionAcrossFilesIsRejectedBeforePublishingAnyModel()
    {
        var first = Fixture();
        var second = first.Replace("urn:test:generated:main", "urn:test:other:main", StringComparison.Ordinal)
            .Replace("urn:test:generated:metadata", "urn:test:other:metadata", StringComparison.Ordinal)
            .Replace("</NamespaceUris>", "<Uri>urn:test:generated:main</Uri></NamespaceUris>", StringComparison.Ordinal)
            .Replace("ns=1;s=Base.Binary", "ns=3;s=Base.Binary", StringComparison.Ordinal);
        var compilation = CSharpCompilation.Create("EncodingCollisionConsumer", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("First.NodeSet2.xml", first), new GeneratorInput("Second.NodeSet2.xml", second) });
        var result = driver.RunGenerators(compilation).GetRunResult();
        Assert.That(result.Diagnostics.Single().Id, Is.EqualTo("TGUA002"));
        Assert.That(result.Diagnostics.Single().GetMessage(), Does.Contain("Binary encoding identity"));
        Assert.That(result.GeneratedTrees, Is.Empty);
    }

    /// <summary>
    /// 非法模型必须报告 TGUA002 且不输出部分代码，完整正常模型在下一次独立编译中仍可生成。
    /// </summary>
    [TestCase("alias", TestName = "ModelGeneration_AliasCycle")]
    [TestCase("namespace", TestName = "ModelGeneration_UnknownNamespaceIndex")]
    [TestCase("duplicate", TestName = "ModelGeneration_DuplicateNodeIdentity")]
    [TestCase("parent", TestName = "ModelGeneration_InheritanceCycle")]
    [TestCase("field", TestName = "ModelGeneration_DuplicateInheritedField")]
    [TestCase("encoding", TestName = "ModelGeneration_MissingBinaryEncoding")]
    [TestCase("rank", TestName = "ModelGeneration_IndefiniteFieldRank")]
    [TestCase("union", TestName = "ModelGeneration_OptionalUnionField")]
    [TestCase("name", TestName = "ModelGeneration_InvalidMemberName")]
    [TestCase("dtd", TestName = "ModelGeneration_ExternalEntity")]
    [TestCase("dependency", TestName = "ModelGeneration_MissingFieldDependency")]
    [TestCase("encodingClass", TestName = "ModelGeneration_EncodingIsNotAnObject")]
    [TestCase("fieldName", TestName = "ModelGeneration_InvalidTypedFieldName")]
    [TestCase("presence", TestName = "ModelGeneration_PresenceMemberCollision")]
    [TestCase("depth", TestName = "ModelGeneration_XmlDepthBudget")]
    [TestCase("nodeBudget", TestName = "ModelGeneration_XmlNodeBudget")]
    public void InvalidModelsReportAnErrorWithoutPublishingCode(string scenario)
    {
        var input = Fixture();
        input = scenario switch
        {
            "alias" => input.Replace("<Alias Alias=\"FrameBase\">ns=1;s=Base</Alias>", "<Alias Alias=\"FrameBase\">FrameBase</Alias>", StringComparison.Ordinal),
            "namespace" => input.Replace("ns=2;s=Counter", "ns=9;s=Counter", StringComparison.Ordinal),
            "duplicate" => input.Replace("ns=1;b=AQID", "ns=1;i=1001", StringComparison.Ordinal),
            "parent" => input.Replace(">Structure</Reference>", ">ns=1;i=1001</Reference>", StringComparison.Ordinal),
            "field" => input.Replace("Name=\"Samples\"", "Name=\"Sequence\"", StringComparison.Ordinal),
            "encoding" => input.Replace("BrowseName=\"0:Default Binary\"", "BrowseName=\"0:Vendor Binary\"", StringComparison.Ordinal),
            "rank" => input.Replace("ValueRank=\"1\"", "ValueRank=\"0\"", StringComparison.Ordinal),
            "union" => input.Replace("<Field Name=\"Text\" DataType=\"String\"", "<Field Name=\"Text\" IsOptional=\"true\" DataType=\"String\"", StringComparison.Ordinal),
            "name" => input.Replace("Name=\"Frame\"", "Name=\"Invalid-Frame\"", StringComparison.Ordinal),
            "dtd" => input.Replace("<UANodeSet", "<!DOCTYPE UANodeSet [<!ENTITY external SYSTEM 'file:///never-read'>]><UANodeSet", StringComparison.Ordinal),
            "dependency" => input.Replace("DataType=\"String\"", "DataType=\"ns=1;s=Missing\"", StringComparison.Ordinal),
            "encodingClass" => input.Replace("<UAObject NodeId=\"ns=1;s=Base.Binary\"", "<UAVariable NodeId=\"ns=1;s=Base.Binary\"", StringComparison.Ordinal),
            "fieldName" => input.Replace("Name=\"Note\"", "Name=\"Invalid-Note\"", StringComparison.Ordinal),
            "presence" => input.Replace("Name=\"Samples\"", "Name=\"HasNote\"", StringComparison.Ordinal),
            "depth" => input.Replace("</UANodeSet>", string.Concat(Enumerable.Repeat("<Extensions>", 100))
                + string.Concat(Enumerable.Repeat("</Extensions>", 100)) + "</UANodeSet>", StringComparison.Ordinal),
            "nodeBudget" => input.Replace("</UANodeSet>", string.Concat(Enumerable.Repeat("<UAObject NodeId=\"ns=1;s=Bulk\" BrowseName=\"1:Bulk\" />", 100_001))
                + "</UANodeSet>", StringComparison.Ordinal),
            _ => throw new InvalidOperationException("Unknown invalid model case.")
        };
        var compilation = CSharpCompilation.Create("InvalidModelConsumer", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("Bad.NodeSet2.xml", input), new GeneratorInput("Good.NodeSet2.xml", Fixture()
                .Replace("urn:test:generated:main", "urn:test:other:main", StringComparison.Ordinal)
                .Replace("urn:test:generated:metadata", "urn:test:other:metadata", StringComparison.Ordinal)) });
        var result = driver.RunGenerators(compilation).GetRunResult();
        Assert.That(result.Diagnostics, Has.Length.EqualTo(1));
        Assert.That(result.Diagnostics[0].Id, Is.EqualTo("TGUA002"));
        Assert.That(result.Diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Error));
        var expected = scenario switch
        {
            "alias" => "Cyclic NodeSet alias",
            "namespace" => "Invalid or unmapped NodeSet node identity",
            "duplicate" => "Duplicate NodeSet node identity",
            "parent" => "Cyclic NodeSet inheritance",
            "field" => "Duplicate NodeSet structure field",
            "encoding" => "no Default Binary encoding",
            "rank" => "fixed scalar or array rank",
            "union" => "Invalid NodeSet optional mask",
            "name" => "Invalid generated UA model identifier",
            "dtd" => "DTD",
            "dependency" => "field dependency is missing",
            "encodingClass" => "encoding identity must reference a UAObject",
            "fieldName" => "Invalid generated UA field or enumeration identifier",
            "presence" => "field or presence member name collision",
            "depth" => "XML depth exceeds",
            "nodeBudget" => "node count exceeds",
            _ => throw new InvalidOperationException("Unknown invalid model case.")
        };
        Assert.That(result.Diagnostics[0].GetMessage(), Does.Contain(expected));
        Assert.That(result.GeneratedTrees, Is.Empty);
        Assert.That(result.Results[0].Exception, Is.Null);
    }

    /// <summary>
    /// 读取同一份编译期 AdditionalFile 的嵌入副本，以真实 NodeSet 数据驱动 Roslyn 输入。
    /// </summary>
    private static string Fixture(string name = "Fixture.NodeSet2.xml")
    {
        using var stream = typeof(ModelGenerationTests).Assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
