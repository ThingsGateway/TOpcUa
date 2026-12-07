using System;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>生成存储成员必须服从输入声明，处理继承、别名、可选字段和人工成员名冲突。</summary>
public sealed class InlineProtocolGenerationTests
{
    /// <summary>真实运行包作为编译引用，临时生成程序集只编译而不反射执行业务。</summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(static path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>字段故意占用默认存储名，派生类再使用同名模式，不能让自动布局限定合法协议字段。</summary>
    private const string Schema = """
        <Protocol>
          <Alias Name="TargetAlias" Type="ExpandedNodeId" />
          <Type Name="InlineBase" Kind="Type" DataTypeId="50001" BinaryId="50002">
            <Field Name="_targetNodeId" Type="UInt32" Array="false" />
            <Field Name="Target" Type="TargetAlias" Array="false" Optional="true" />
            <Field Name="Name" Type="QualifiedName" Array="false" />
          </Type>
          <Type Name="InlineDerived" Kind="Type" Base="InlineBase" DataTypeId="50003" BinaryId="50004">
            <Field Name="_nameNamespaceIndex" Type="String" Array="false" />
            <Field Name="Other" Type="ExpandedNodeId" Array="false" />
            <Field Name="Names" Type="QualifiedName" Array="true" />
          </Type>
        </Protocol>
        """;

    /// <summary>实际编译三套 codec，增量切换字段类型后仍保持合法的模型成员和继承关系。</summary>
    [Test]
    public void InlineStorageNamesDoNotCollideWithSchemaMembers()
    {
        var compilation = CSharpCompilation.Create("TGateway.OpcUa.Tests", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var input = new GeneratorInput("ProtocolSchema.xml", Schema);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() }, new[] { input });
        driver = driver.RunGenerators(compilation);
        Compile(driver, compilation);
        var changed = new GeneratorInput("ProtocolSchema.xml", Schema.Replace("Type=\"TargetAlias\"", "Type=\"QualifiedName\"", StringComparison.Ordinal));
        driver = driver.ReplaceAdditionalText(input, changed).RunGenerators(compilation);
        Compile(driver, compilation);
    }

    /// <summary>只编译当前声明的完整模型及其 codec，防止字符串断言遗漏类型绑定或继承编译错误。</summary>
    private static void Compile(GeneratorDriver driver, CSharpCompilation compilation)
    {
        var result = driver.GetRunResult();
        Assert.That(result.Diagnostics, Is.Empty);
        Assert.That(result.Results.Single().Exception, Is.Null);
        var names = new[] { "InlineBase.g.cs", "InlineDerived.g.cs", "UaProtocolCodec.g.cs", "UaJsonProtocolCodec.g.cs", "UaXmlProtocolCodec.g.cs" };
        var output = result.Results.Single().GeneratedSources.Where(source => names.Contains(source.HintName, StringComparer.Ordinal)).ToArray();
        Assert.That(output.Select(static source => source.HintName), Is.EquivalentTo(names));
        var generated = compilation.AddSyntaxTrees(output.Select(static source => source.SyntaxTree));
        using var assembly = new MemoryStream();
        var emitted = generated.Emit(assembly);
        Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
        Assert.That(assembly.Length, Is.GreaterThan(0));
    }
}
