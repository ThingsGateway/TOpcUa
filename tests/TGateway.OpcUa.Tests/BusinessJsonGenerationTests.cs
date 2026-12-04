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
/// 实际Roslyn增量驱动约束业务JSON字段调用目标及成员冲突，不反射执行生成程序集。
/// </summary>
public sealed class BusinessJsonGenerationTests
{
    /// <summary>
    /// 引用当前运行包的真实框架和产品契约，不复制API替身。
    /// </summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>
    /// 别名、矩阵和可选字段共同触发静态JSON发射，身份来自明确的业务模型声明。
    /// </summary>
    private const string Schema = """
        <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
          <NamespaceUris><Uri>urn:test:json:incremental</Uri></NamespaceUris>
          <UADataType NodeId="ns=1;s=Counter" BrowseName="1:Counter">
            <References><Reference ReferenceType="HasSubtype" IsForward="false">UInt64</Reference></References>
          </UADataType>
          <UADataType NodeId="ns=1;s=Packet" BrowseName="1:Packet">
            <References><Reference ReferenceType="HasSubtype" IsForward="false">Structure</Reference>
              <Reference ReferenceType="HasEncoding">ns=1;s=Packet.Binary</Reference></References>
            <Definition Name="Packet"><Field Name="Count" DataType="ns=1;s=Counter" />
              <Field Name="Samples" DataType="Int32" ValueRank="2" />
              <Field Name="Note" DataType="String" IsOptional="true" /></Definition>
          </UADataType>
          <UAObject NodeId="ns=1;s=Packet.Binary" BrowseName="0:Default Binary" />
        </UANodeSet>
        """;

    /// <summary>
    /// 替换同一AdditionalFile后JSON必须切换真实字段类型与形状，恢复输入后可重新编译和Emit。
    /// </summary>
    [Test]
    public void ChangedModelRecompilesDirectJsonFieldsAndMatrixShape()
    {
        var compilation = CSharpCompilation.Create("BusinessJsonConsumer", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var original = new GeneratorInput("Business.NodeSet2.xml", Schema);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }, new[] { original });
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var first, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        AssertCompiles(first);
        var firstSource = driver.GetRunResult().GeneratedTrees.Single().GetRoot();
        var writer = Method(firstSource, "WritePacketJsonBody");
        var reader = Method(firstSource, "ReadPacketJsonBody");
        Assert.That(writer, Does.Contain("writer.WriteUInt64(value.Count)").And.Contain("writer.StartMatrix(source, 2)"));
        Assert.That(reader, Does.Contain("reader.ReadUInt64()").And.Contain("reader.ReadMatrixArray(2,"));
        Assert.That(writer, Does.Not.Contain("UaBinary").And.Not.Contain("UaStructureValue").And.Not.Contain("EncodePacket("));
        Assert.That(reader, Does.Not.Contain("UaBinary").And.Not.Contain("UaStructureValue").And.Not.Contain("DecodePacket("));
        Assert.That(Method(firstSource, "WriteExtensionObject"), Does.Contain("ReadPacketBody(ref reader)")
            .And.Contain("reader.EnsureEnd()").And.Contain("WritePacketJsonBody(writer, decoded, PacketDataTypeId)")
            .And.Not.Contain("UaStructureValue").And.Not.Contain("UaComplexTypeRegistry"));
        Assert.That(Method(firstSource, "ReadExtensionObject"), Does.Contain("ReadPacketJsonBody(ref reader, PacketDataTypeId)")
            .And.Contain("WritePacketBody(ref writer, value)").And.Not.Contain("UaStructureValue")
            .And.Not.Contain("new UaJsonReader").And.Not.Contain("ArrayBufferWriter"));
        var changed = new GeneratorInput("Business.NodeSet2.xml", Schema.Replace(">UInt64</Reference>", ">String</Reference>", StringComparison.Ordinal)
            .Replace("Name=\"Count\"", "Name=\"Label\"", StringComparison.Ordinal).Replace("ValueRank=\"2\"", "ValueRank=\"1\"", StringComparison.Ordinal));
        driver = driver.ReplaceAdditionalText(original, changed).RunGeneratorsAndUpdateCompilation(compilation, out var second, out diagnostics);
        Assert.That(diagnostics, Is.Empty);
        AssertCompiles(second);
        var secondSource = driver.GetRunResult().GeneratedTrees.Single().GetRoot();
        Assert.That(Method(secondSource, "WritePacketJsonBody"), Does.Contain("writer.WriteString(value.Label)")
            .And.Not.Contain("value.Count").And.Not.Contain("StartMatrix"));
        Assert.That(Method(secondSource, "ReadPacketJsonBody"), Does.Contain("value.Label = reader.ReadString()")
            .And.Not.Contain("ReadUInt64").And.Not.Contain("ReadMatrixArray"));
        driver = driver.ReplaceAdditionalText(changed, original).RunGeneratorsAndUpdateCompilation(compilation, out var restored, out diagnostics);
        Assert.That(diagnostics, Is.Empty);
        AssertCompiles(restored);
        Assert.That(Method(driver.GetRunResult().GeneratedTrees.Single().GetRoot(), "WritePacketJsonBody"),
            Is.EqualTo(writer));
    }

    /// <summary>
    /// 新增JSON成员及协议保留字段冲突在整批发布前拒绝，不能输出会遮蔽数据的部分模型。
    /// </summary>
    [TestCase("member", TestName = "BusinessJsonGeneration_RejectsCodecMemberCollision")]
    [TestCase("identity", TestName = "BusinessJsonGeneration_RejectsTypeIdentityFieldCollision")]
    [TestCase("mask", TestName = "BusinessJsonGeneration_RejectsOptionalMaskFieldCollision")]
    [TestCase("encoding", TestName = "BusinessJsonGeneration_RejectsEncodingArtifactFieldCollision")]
    [TestCase("body", TestName = "BusinessJsonGeneration_RejectsOpaqueBodyFieldCollision")]
    public void JsonMemberAndArtifactCollisionsRejectTheBatch(string scenario)
    {
        var source = scenario switch
        {
            "member" => Schema.Replace("BrowseName=\"1:Counter\"", "BrowseName=\"1:EncodePacketJson\"", StringComparison.Ordinal),
            "identity" => Schema.Replace("Name=\"Count\"", "Name=\"UaTypeId\"", StringComparison.Ordinal),
            "mask" => Schema.Replace("Name=\"Count\"", "Name=\"EncodingMask\"", StringComparison.Ordinal),
            "encoding" => Schema.Replace("Name=\"Count\"", "Name=\"UaEncoding\"", StringComparison.Ordinal),
            "body" => Schema.Replace("Name=\"Count\"", "Name=\"UaBody\"", StringComparison.Ordinal),
            _ => throw new InvalidOperationException("Unknown JSON collision scenario.")
        };
        var compilation = CSharpCompilation.Create("InvalidBusinessJsonConsumer", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("Business.NodeSet2.xml", source) });
        var result = driver.RunGenerators(compilation).GetRunResult();
        Assert.That(result.Diagnostics, Has.Length.EqualTo(1));
        Assert.That(result.Diagnostics[0].Id, Is.EqualTo("TGUA002"));
        Assert.That(result.Diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Error));
        Assert.That(result.GeneratedTrees, Is.Empty);
        Assert.That(result.Results.Single().Exception, Is.Null);
    }

    /// <summary>
    /// 只读生成方法语法以定位直接调用合同，运行行为由真实编译期模型测试负责。
    /// </summary>
    private static string Method(SyntaxNode root, string name) => root.DescendantNodes().OfType<MethodDeclarationSyntax>()
        .Single(method => method.Identifier.ValueText == name
            && (method.ExplicitInterfaceSpecifier == null || method.ExplicitInterfaceSpecifier.Name.ToString() == "IUaJsonModelCodec")).ToString();

    /// <summary>
    /// 编译并Emit验证实际生成源码，不加载或反射执行临时程序集。
    /// </summary>
    private static void AssertCompiles(Compilation compilation)
    {
        Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        using var output = new MemoryStream();
        var result = compilation.Emit(output);
        Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.That(output.Length, Is.GreaterThan(0));
    }
}
