using System;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// TCP增量声明必须真正编译，非法批次整体报错，不能静默生成缺字段或可注入的源码。
/// </summary>
public sealed class TcpProtocolGeneratorTests
{
    /// <summary>
    /// 动态消费者只使用真实Binary读写器和运行时引用，不通过反射执行业务成员。
    /// </summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>
    /// 真实Emit证明生成静态读写方法能被普通C#直接消费，不依赖服务DataType或反射注册。
    /// </summary>
    [Test]
    public void GeneratedTransportFieldsCompileWithDirectBinaryConsumers()
    {
        const string schema = "<TcpMessages><Message Name='Probe'><Field Name='Code' Type='UInt32'/><Field Name='Text' Type='String'/></Message></TcpMessages>";
        const string consumer = """
            using System.Buffers;
            namespace TGateway.OpcUa;
            public static class ProbeConsumer
            {
                public static byte[] Encode(uint code, string text)
                {
                    var buffer = new ArrayBufferWriter<byte>();
                    var writer = new UaBinaryWriter(buffer);
                    UaTcpProtocolCodec.WriteProbe(ref writer, new UaTcpProbe { Code = code, Text = text });
                    return buffer.WrittenSpan.ToArray();
                }
                public static string? Decode(byte[] bytes)
                {
                    var reader = new UaBinaryReader(bytes);
                    var message = UaTcpProtocolCodec.ReadProbe(ref reader);
                    reader.EnsureEnd();
                    return message.Text;
                }
            }
            """;
        var compilation = CSharpCompilation.Create("TcpConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaTcpProtocolGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("TcpMessages.xml", schema) });
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(1));
        Assert.That(generated.Emit(Stream.Null).Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    /// <summary>
    /// 重复声明、非法标识符/字段类型与外部实体都不能产生部分代码。
    /// </summary>
    [TestCase("<TcpMessages/>", TestName = "TcpSchema_Empty")]
    [TestCase("<Other/>", TestName = "TcpSchema_WrongRoot")]
    [TestCase("<TcpMessages><Message Name='A'><Field Name='X' Type='String'/></Message><Message Name='A'><Field Name='Y' Type='UInt32'/></Message></TcpMessages>", TestName = "TcpSchema_DuplicateMessage")]
    [TestCase("<TcpMessages><Message Name='A'><Field Name='X' Type='String'/><Field Name='X' Type='UInt32'/></Message></TcpMessages>", TestName = "TcpSchema_DuplicateField")]
    [TestCase("<TcpMessages><Message Name='class'><Field Name='X' Type='String'/></Message></TcpMessages>", TestName = "TcpSchema_Keyword")]
    [TestCase("<TcpMessages><Message Name='@class'><Field Name='X' Type='String'/></Message></TcpMessages>", TestName = "TcpSchema_EscapedIdentifier")]
    [TestCase("<TcpMessages><Message Name='A'><Field Name='X' Type='ByteString'/></Message></TcpMessages>", TestName = "TcpSchema_UnsupportedType")]
    [TestCase("<TcpMessages><Message Name='ProtocolCodec'><Field Name='X' Type='String'/></Message></TcpMessages>", TestName = "TcpSchema_ReservedCodec")]
    [TestCase("<TcpMessages><Message Name='A'><Field Name='UaTcpA' Type='String'/></Message></TcpMessages>", TestName = "TcpSchema_ContainerCollision")]
    [TestCase("<!DOCTYPE TcpMessages [<!ENTITY external SYSTEM 'file:///no-read'>]><TcpMessages>&external;</TcpMessages>", TestName = "TcpSchema_DtdRejected")]
    public void InvalidTransportDeclarationsFailWithoutPartialOutput(string schema)
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaTcpProtocolGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("TcpMessages.xml", schema) });
        driver = driver.RunGenerators(CSharpCompilation.Create("InvalidTcpConsumer"));
        var result = driver.GetRunResult();
        Assert.That(result.Diagnostics, Has.Length.EqualTo(1));
        Assert.That(result.Diagnostics[0].Id, Is.EqualTo("TGUA050"));
        Assert.That(result.Diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Error));
        Assert.That(result.GeneratedTrees, Is.Empty);
    }
}
