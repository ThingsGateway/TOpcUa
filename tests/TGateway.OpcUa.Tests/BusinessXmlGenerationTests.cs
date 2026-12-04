using System;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 实际 Roslyn 增量输入约束业务 XML 字段、注册身份和 schema URI，不通过反射执行临时程序集。
/// </summary>
public sealed class BusinessXmlGenerationTests
{
    /// <summary>
    /// 生成代码编译到当前真实产品契约，避免测试内的 API 替身掩盖签名错误。
    /// </summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>
    /// 节点 URI 和 XML schema URI 分开，字段直接调用及 Default XML 节点均依赖真实声明。
    /// </summary>
    private const string Schema = """
        <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
          <NamespaceUris><Uri>urn:test:xml:incremental</Uri></NamespaceUris>
          <Models><Model ModelUri="urn:test:xml:incremental" XmlSchemaUri="urn:test:xml:incremental:schema"/></Models>
          <UADataType NodeId="ns=1;s=Packet" BrowseName="1:Packet">
            <References><Reference ReferenceType="HasSubtype" IsForward="false">Structure</Reference>
              <Reference ReferenceType="HasEncoding">ns=1;s=Packet.Binary</Reference>
              <Reference ReferenceType="HasEncoding">ns=1;s=Packet.Xml</Reference></References>
            <Definition Name="Packet"><Field Name="Counter" DataType="UInt32"/></Definition>
          </UADataType>
          <UAObject NodeId="ns=1;s=Packet.Binary" BrowseName="0:Default Binary"/>
          <UAObject NodeId="ns=1;s=Packet.Xml" BrowseName="0:Default XML"/>
        </UANodeSet>
        """;

    /// <summary>
    /// 改动类型宽度和 schema URI 后 codec 实际调用必须变化；恢复和移除输入不会留下过期生成树。
    /// </summary>
    [Test]
    public void XmlChangesRecompileDirectFieldsNamespacesAndRemoveRetiredOutput()
    {
        var compilation = CSharpCompilation.Create("BusinessXmlConsumer", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var original = new GeneratorInput("Business.NodeSet2.xml", Schema);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }, new[] { original });
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var first, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        AssertCompiles(first);
        var firstRoot = driver.GetRunResult().GeneratedTrees.Single().GetRoot();
        var writer = Method(firstRoot, "WritePacketXmlBody");
        Assert.That(writer, Does.Contain("writer.WriteUInt32(").And.Contain("urn:test:xml:incremental:schema")
            .And.Not.Contain("UaStructureValue").And.Not.Contain("UaComplexTypeRegistry").And.Not.Contain("UaBinary"));
        Assert.That(Method(firstRoot, "ReadPacketXmlBody"), Does.Contain("reader.ReadUInt32(").And.Not.Contain("UaBinary"));
        Assert.That(Method(firstRoot, "WriteExtensionObject"), Does.Contain("ReadPacketBody(ref reader)")
            .And.Contain("WritePacketXmlBody(").And.Not.Contain("UaStructureValue"));
        var replacement = new GeneratorInput(original.Path, Schema.Replace("DataType=\"UInt32\"", "DataType=\"UInt64\"", StringComparison.Ordinal)
            .Replace("incremental:schema", "incremental:changed", StringComparison.Ordinal));
        driver = driver.ReplaceAdditionalText(original, replacement).RunGeneratorsAndUpdateCompilation(compilation, out var changed, out diagnostics);
        Assert.That(diagnostics, Is.Empty);
        AssertCompiles(changed);
        var changedRoot = driver.GetRunResult().GeneratedTrees.Single().GetRoot();
        Assert.That(Method(changedRoot, "WritePacketXmlBody"), Does.Contain("writer.WriteUInt64(").And.Contain("urn:test:xml:incremental:changed"));
        Assert.That(Method(changedRoot, "ReadPacketXmlBody"), Does.Contain("reader.ReadUInt64("));
        driver = driver.ReplaceAdditionalText(replacement, original).RunGeneratorsAndUpdateCompilation(compilation, out var restored, out diagnostics);
        Assert.That(diagnostics, Is.Empty);
        AssertCompiles(restored);
        Assert.That(Method(driver.GetRunResult().GeneratedTrees.Single().GetRoot(), "WritePacketXmlBody"), Is.EqualTo(writer));
        driver = driver.RemoveAdditionalTexts(System.Collections.Immutable.ImmutableArray.Create<AdditionalText>(original)).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty);
        Assert.That(driver.GetRunResult().Diagnostics, Is.Empty);
    }

    /// <summary>
    /// 同一个 XML 编码被复用、生成成员冲突和同模型 URI 的 schema 声明冲突均在发布整批之前拒绝。
    /// </summary>
    [TestCase("encoding", TestName = "BusinessXmlGeneration_RejectsSharedXmlEncoding")]
    [TestCase("member", TestName = "BusinessXmlGeneration_RejectsXmlCodecMemberCollision")]
    [TestCase("namespace", TestName = "BusinessXmlGeneration_RejectsConflictingSchemaNamespaces")]
    public void XmlIdentityAndNamespaceConflictsNeverPublishPartialModels(string scenario)
    {
        var inputs = new System.Collections.Generic.List<AdditionalText>();
        var text = Schema;
        if (scenario == "encoding")
            text = text.Replace("</UANodeSet>", """
                <UADataType NodeId="ns=1;s=Other" BrowseName="1:Other"><References>
                  <Reference ReferenceType="HasSubtype" IsForward="false">Structure</Reference>
                  <Reference ReferenceType="HasEncoding">ns=1;s=Other.Binary</Reference>
                  <Reference ReferenceType="HasEncoding">ns=1;s=Packet.Xml</Reference></References><Definition Name="Other"/></UADataType>
                <UAObject NodeId="ns=1;s=Other.Binary" BrowseName="0:Default Binary"/></UANodeSet>
                """, StringComparison.Ordinal);
        else if (scenario == "member")
            text = text.Replace("</UANodeSet>", """
                <UADataType NodeId="ns=1;s=Collision" BrowseName="1:EncodePacketXml"><References>
                  <Reference ReferenceType="HasSubtype" IsForward="false">UInt64</Reference></References></UADataType></UANodeSet>
                """, StringComparison.Ordinal);
        else
            inputs.Add(new GeneratorInput("Conflicting.NodeSet2.xml", Schema.Replace("Packet", "Other", StringComparison.Ordinal)
                .Replace("incremental:schema", "incremental:conflict", StringComparison.Ordinal)));
        inputs.Add(new GeneratorInput("Business.NodeSet2.xml", text));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }, inputs);
        var result = driver.RunGenerators(CSharpCompilation.Create("InvalidBusinessXml", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))).GetRunResult();
        Assert.That(result.Diagnostics, Has.Length.EqualTo(1));
        Assert.That(result.Diagnostics[0].Id, Is.EqualTo("TGUA002"));
        Assert.That(result.Diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Error));
        Assert.That(result.GeneratedTrees, Is.Empty);
        Assert.That(result.Results.Single().Exception, Is.Null);
    }

    /// <summary>
    /// 同名接口方法分别选择 XML 实现，只读语法不会执行生成成员或读取反射状态。
    /// </summary>
    private static string Method(SyntaxNode root, string name) => root.DescendantNodes().OfType<MethodDeclarationSyntax>()
        .Single(method => method.Identifier.ValueText == name && (method.ExplicitInterfaceSpecifier == null
            || method.ExplicitInterfaceSpecifier.Name.ToString() == "IUaXmlModelCodec")).ToString();

    /// <summary>
    /// 实际 Emit 校验全部生成体，未绑定的方法和仅语法合法的错误输出不能计为通过。
    /// </summary>
    private static void AssertCompiles(Compilation compilation)
    {
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.That(stream.Length, Is.GreaterThan(0));
    }
}
