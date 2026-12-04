using System;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 实际运行增量生成器并编译JSON专用输出，验证输入变更、继承展开与空结构不会产生失效codec。
/// </summary>
public sealed class JsonProtocolGenerationTests
{
    /// <summary>
    /// 编译器使用当前测试运行包的真实框架和驱动引用，不通过反射执行生成模型。
    /// </summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Append(typeof(UaNodeId).Assembly.Location)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path))
        .ToArray();

    /// <summary>
    /// 基类字段、枚举数组和空类型共同覆盖生成输出的非平凡结构，编号只属于本测试的声明图。
    /// </summary>
    private const string Schema = """
        <Protocol>
          <Alias Name="JsonCounter" Type="UInt64" />
          <Enum Name="JsonMode" Storage="UInt16" Flags="true"><Value Name="One" Number="1" /></Enum>
          <Enum Name="JsonWide" Storage="UInt64" Flags="false"><Value Name="Maximum" Number="18446744073709551615" /></Enum>
          <Type Name="JsonBase" Kind="Type" DataTypeId="50001" BinaryId="50002">
            <Field Name="Counter" Type="JsonCounter" Array="false" />
          </Type>
          <Type Name="JsonDerived" Kind="Type" Base="JsonBase" DataTypeId="50003" BinaryId="50004">
            <Field Name="Modes" Type="JsonMode" Array="true" />
            <Field Name="Bodies" Type="ByteString" Array="true" />
            <Field Name="Wide" Type="JsonWide" Array="false" />
          </Type>
          <Type Name="JsonEmpty" Kind="Type" DataTypeId="50005" BinaryId="50006" />
        </Protocol>
        """;

    /// <summary>
    /// 同一个增量驱动替换AdditionalFile后必须重绑字段类型和名称，标准内部codec使用既有友元身份重新通过真实编译。
    /// </summary>
    [Test]
    public void AdditionalFileChangesRecompileInheritedJsonFieldsAndEmptyTypes()
    {
        var compilation = CSharpCompilation.Create("TGateway.OpcUa.Tests", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var original = new GeneratorInput("ProtocolSchema.xml", Schema);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() }, new[] { original });
        driver = driver.RunGenerators(compilation);
        var first = CompileProtocolOutputs(driver, compilation);
        Assert.That(first.GetTypeByMetadataName("TGateway.OpcUa.Protocol.JsonBase")!.GetMembers("Counter").OfType<IPropertySymbol>().Single().Type.SpecialType,
            Is.EqualTo(SpecialType.System_UInt64));
        Assert.That(first.GetTypeByMetadataName("TGateway.OpcUa.Protocol.UaJsonProtocolCodec")!.GetMembers("ReadJsonEmpty").OfType<IMethodSymbol>().Single().ReturnType.Name,
            Is.EqualTo("JsonEmpty"));
        var changed = new GeneratorInput("ProtocolSchema.xml", Schema.Replace("Type=\"UInt64\"", "Type=\"String\"", StringComparison.Ordinal)
            .Replace("Name=\"Counter\"", "Name=\"Label\"", StringComparison.Ordinal));
        driver = driver.ReplaceAdditionalText(original, changed).RunGenerators(compilation);
        var second = CompileProtocolOutputs(driver, compilation);
        var baseType = second.GetTypeByMetadataName("TGateway.OpcUa.Protocol.JsonBase")!;
        Assert.That(baseType.GetMembers("Counter"), Is.Empty);
        Assert.That(baseType.GetMembers("Label").OfType<IPropertySymbol>().Single().Type.SpecialType, Is.EqualTo(SpecialType.System_String));
        Assert.That(second.GetTypeByMetadataName("TGateway.OpcUa.Protocol.JsonDerived")!.BaseType, Is.EqualTo(baseType));
        var firstCodec = driver.GetRunResult().Results.Single().GeneratedSources.Single(source => source.HintName == "UaJsonProtocolCodec.g.cs").SourceText.ToString();
        Assert.That(firstCodec, Does.Contain("writer.WriteString(value.Label)").And.Not.Contain("value.Counter"));
        Assert.That(firstCodec, Does.Contain("reader.ReadUnsignedEnumeration()").And.Contain("writer.WriteUnsignedEnumeration((ulong)value")
            .And.Contain("JsonWide.Maximum => \"Maximum\"").And.Not.Contain("Enum.GetName"));
        var xmlCodec = driver.GetRunResult().Results.Single().GeneratedSources.Single(source => source.HintName == "UaXmlProtocolCodec.g.cs").SourceText.ToString();
        Assert.That(xmlCodec, Does.Contain("writer.WriteString(\"Label\", value.Label)").And.Not.Contain("value.Counter"));
        Assert.That(xmlCodec, Does.Contain("ulong.Parse(reader.ReadEnumeration(name)").And.Contain("JsonWide.Maximum => \"Maximum\"")
            .And.Not.Contain("XmlSerializer").And.Not.Contain("Enum.GetName"));
        driver = driver.ReplaceAdditionalText(changed, original).RunGenerators(compilation);
        var restored = CompileProtocolOutputs(driver, compilation);
        Assert.That(restored.GetTypeByMetadataName("TGateway.OpcUa.Protocol.JsonBase")!.GetMembers("Counter").OfType<IPropertySymbol>().Single().Type.SpecialType,
            Is.EqualTo(SpecialType.System_UInt64));
    }

    /// <summary>
    /// 只编译本次声明拥有的结构与三套协议codec，内置Variant运行行为由真实驱动用例直接验证。
    /// </summary>
    private static Compilation CompileProtocolOutputs(GeneratorDriver driver, CSharpCompilation compilation)
    {
        var result = driver.GetRunResult();
        Assert.That(result.Diagnostics, Is.Empty);
        Assert.That(result.Results.Single().Exception, Is.Null);
        var names = new[] { "JsonBase.g.cs", "JsonDerived.g.cs", "JsonEmpty.g.cs", "JsonMode.g.cs", "JsonWide.g.cs", "UaProtocolCodec.g.cs", "UaJsonProtocolCodec.g.cs", "UaXmlProtocolCodec.g.cs" };
        var outputs = result.Results.Single().GeneratedSources.Where(source => names.Contains(source.HintName, StringComparer.Ordinal)).ToArray();
        Assert.That(outputs.Select(source => source.HintName), Is.EquivalentTo(names));
        var generated = compilation.AddSyntaxTrees(outputs.Select(source => source.SyntaxTree));
        Assert.That(generated.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        using var assembly = new MemoryStream();
        var emitted = generated.Emit(assembly);
        Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
        Assert.That(assembly.Length, Is.GreaterThan(0));
        return generated;
    }
}
