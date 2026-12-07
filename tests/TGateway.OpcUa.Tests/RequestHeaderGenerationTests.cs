using System;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>请求头字段和内部值快照必须随同一协议输入重新生成，并在真实编译中绑定到同一类型。</summary>
public sealed class RequestHeaderGenerationTests
{
    /// <summary>使用当前运行包引用编译测试声明，不加载或反射执行临时程序集。</summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(static path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>非标准字段用于证明快照依赖声明而非手写的一组固定属性名。</summary>
    private const string Schema = """
        <Protocol>
          <Type Name="RequestHeader" Kind="Type" DataTypeId="50001" BinaryId="50002">
            <Field Name="AuditLabel" Type="String" Array="false" />
          </Type>
        </Protocol>
        """;

    /// <summary>字段改名与类型变更同时更新模型、快照和编码器，生成入口可直接编译。</summary>
    [Test]
    public void HeaderSchemaChangesRecompileSnapshotAndCodec()
    {
        var compilation = CSharpCompilation.Create("TGateway.OpcUa.Tests", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var original = new GeneratorInput("ProtocolSchema.xml", Schema);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() }, new[] { original });
        driver = driver.RunGenerators(compilation);
        var first = Compile(driver, compilation);
        var firstSnapshot = first.GetTypeByMetadataName("TGateway.OpcUa.Protocol.UaRequestHeaderSnapshot")!;
        Assert.That(firstSnapshot.GetMembers("AuditLabel").OfType<IPropertySymbol>().Single().Type.SpecialType,
            Is.EqualTo(SpecialType.System_String));
        var changed = new GeneratorInput("ProtocolSchema.xml", Schema.Replace("Name=\"AuditLabel\" Type=\"String\"",
            "Name=\"Sequence\" Type=\"UInt64\"", StringComparison.Ordinal));
        driver = driver.ReplaceAdditionalText(original, changed).RunGenerators(compilation);
        var second = Compile(driver, compilation);
        var secondSnapshot = second.GetTypeByMetadataName("TGateway.OpcUa.Protocol.UaRequestHeaderSnapshot")!;
        Assert.That(secondSnapshot.GetMembers("AuditLabel"), Is.Empty);
        Assert.That(secondSnapshot.GetMembers("Sequence").OfType<IPropertySymbol>().Single().Type.SpecialType,
            Is.EqualTo(SpecialType.System_UInt64));
    }

    /// <summary>只编译本声明的实际模型与Binary调用链，同时核对快照参数保持引用传递。</summary>
    private static Compilation Compile(GeneratorDriver driver, CSharpCompilation compilation)
    {
        var result = driver.GetRunResult();
        Assert.That(result.Diagnostics, Is.Empty);
        Assert.That(result.Results.Single().Exception, Is.Null);
        var names = new[] { "RequestHeader.g.cs", "UaRequestHeaderSnapshot.g.cs", "IUaBinaryRequest.g.cs", "UaProtocolCodec.g.cs" };
        var sources = result.Results.Single().GeneratedSources.Where(source => names.Contains(source.HintName, StringComparer.Ordinal)).ToArray();
        Assert.That(sources.Select(static source => source.HintName), Is.EquivalentTo(names));
        var generated = compilation.AddSyntaxTrees(sources.Select(static source => source.SyntaxTree));
        Assert.That(generated.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var snapshot = generated.GetTypeByMetadataName("TGateway.OpcUa.Protocol.UaRequestHeaderSnapshot")!;
        var contract = generated.GetTypeByMetadataName("TGateway.OpcUa.IUaBinaryRequest")!;
        var header = contract.GetMembers("Encode").OfType<IMethodSymbol>().Single().Parameters[1];
        Assert.That(header.Type, Is.EqualTo(snapshot));
        Assert.That(header.RefKind, Is.EqualTo(RefKind.In));
        using var assembly = new MemoryStream();
        var emitted = generated.Emit(assembly);
        Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
        Assert.That(assembly.Length, Is.GreaterThan(0));
        return generated;
    }
}
