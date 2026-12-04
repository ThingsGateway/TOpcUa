using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>程序源生成合同必须可被真实C#消费者编译，非法声明不得残留部分控制入口。</summary>
public sealed class ProgramMethodGeneratorTests
{
    /// <summary>五种控制保留标准原因映射，暂停Reset与Halt使用不同的明确边沿。</summary>
    private const string Schema = """
        <ProgramMethods>
          <Method Name="Start" Transitions="ReadyToRunning" Description="开始程序。" />
          <Method Name="Suspend" Transitions="RunningToSuspended" Description="暂停程序。" />
          <Method Name="Resume" Transitions="SuspendedToRunning" Description="恢复程序。" />
          <Method Name="Halt" Transitions="RunningToHalted SuspendedToHalted ReadyToHalted" Description="停止程序。" />
          <Method Name="Reset" Transitions="HaltedToReady SuspendedToReady" Description="复位程序。" />
        </ProgramMethods>
        """;

    /// <summary>只读编译器元数据引用，不通过反射加载执行生成产物。</summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>普通消费者直接绑定五个生成方法与目录，Emit暴露缺失类型或错误静态成员。</summary>
    [Test]
    public void GeneratedControlsAndCauseCatalogCompileForAnOrdinaryConsumer()
    {
        const string consumer = """
            using System.Threading;
            using System.Threading.Tasks;
            using TGateway.OpcUa.Protocol;
            namespace TGateway.OpcUa;
            /// <summary>编译期验证生成入口与人工维护的共享调用边界能共同消费。</summary>
            public sealed partial class UaProgramClient
            {
                /// <summary>消费者只需提供实际生产中的共享调用签名。</summary>
                private ValueTask<CallMethodResult> InvokeAsync(UaNodeId program, UaNodeId method, UaVariant[]? inputs, CancellationToken cancellation)
                    => ValueTask.FromResult(new CallMethodResult());
                /// <summary>五入口必须同时可用，不以生成文本片段包含某个名称代替编译。</summary>
                public async Task Consume(UaNodeId program)
                {
                    await StartAsync(program);
                    await SuspendAsync(program);
                    await ResumeAsync(program);
                    await HaltAsync(program);
                    await ResetAsync(program);
                    foreach (var entry in UaProgramMethods.Declarations) _ = entry.Transitions.Length;
                }
            }
            """;
        var compilation = CSharpCompilation.Create("ProgramConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = Driver(Schema).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(1));
        Assert.That(output.Emit(Stream.Null).Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    /// <summary>错误输入保持原始正文，报告使用稳定名称，覆盖实体注入和静默丢弃字段。</summary>
    private static IEnumerable<TestCaseData> InvalidSchemas()
    {
        yield return new TestCaseData("<ProgramMethods/>").SetName("ProgramSchema_Empty");
        yield return new TestCaseData(Schema.Replace("<ProgramMethods>", "<ProgramMethods Extra='x'>", StringComparison.Ordinal)).SetName("ProgramSchema_RootAttribute");
        yield return new TestCaseData(Schema.Replace("Name=\"Start\"", "Name=\"Start\" Unknown='x'", StringComparison.Ordinal)).SetName("ProgramSchema_UnknownAttribute");
        yield return new TestCaseData(Schema.Replace("Name=\"Suspend\"", "Name=\"Start\"", StringComparison.Ordinal)).SetName("ProgramSchema_DuplicateControl");
        yield return new TestCaseData(Schema.Replace("ReadyToRunning", "SuspendedToRunning", StringComparison.Ordinal)).SetName("ProgramSchema_WrongCause");
        yield return new TestCaseData(Schema.Replace("HaltedToReady SuspendedToReady", "HaltedToReady SuspendedToHalted", StringComparison.Ordinal)).SetName("ProgramSchema_AmbiguousReset");
        yield return new TestCaseData(Schema.Replace("Name=\"Start\"", "Name=\"x&#34;;throw new Exception()\"", StringComparison.Ordinal)).SetName("ProgramSchema_NameInjection");
        yield return new TestCaseData(Schema.Replace("开始程序。", "&#60;/summary&#62;注入", StringComparison.Ordinal)).SetName("ProgramSchema_CommentInjection");
        yield return new TestCaseData(Schema.Replace("开始程序。", "首行&#10;第二行", StringComparison.Ordinal)).SetName("ProgramSchema_CommentNewline");
        yield return new TestCaseData(Schema.Replace("开始程序。", "首行&#x85;第二行", StringComparison.Ordinal)).SetName("ProgramSchema_CommentNextLine");
        yield return new TestCaseData(Schema.Replace("开始程序。", "首行&#x2028;第二行", StringComparison.Ordinal)).SetName("ProgramSchema_CommentLineSeparator");
        yield return new TestCaseData(Schema.Replace("开始程序。", "首行&#x2029;第二行", StringComparison.Ordinal)).SetName("ProgramSchema_CommentParagraphSeparator");
        yield return new TestCaseData(Schema.Replace("</ProgramMethods>", "invalid</ProgramMethods>", StringComparison.Ordinal)).SetName("ProgramSchema_Text");
        yield return new TestCaseData(Schema.Replace("<Method Name=\"Start\"", "<Unknown Name=\"Start\"", StringComparison.Ordinal)).SetName("ProgramSchema_UnknownElement");
        yield return new TestCaseData("<!DOCTYPE ProgramMethods [<!ENTITY probe SYSTEM 'file:///not-readable'>]><ProgramMethods>&probe;</ProgramMethods>").SetName("ProgramSchema_ExternalEntity");
        yield return new TestCaseData("<ProgramMethods><Method").SetName("ProgramSchema_TruncatedXml");
    }

    /// <summary>所有非法声明都只输出TGUA056且没有任何生成源码，避免误用半份客户端。</summary>
    [TestCaseSource(nameof(InvalidSchemas))]
    public void InvalidDeclarationRejectsTheEntireGeneratedContract(string schema)
    {
        var result = Driver(schema).RunGenerators(CSharpCompilation.Create("InvalidPrograms", references: References)).GetRunResult();
        Assert.That(result.GeneratedTrees, Is.Empty);
        Assert.That(result.Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA056" }));
    }

    /// <summary>重复声明文件在产生客户端或运行原因表之前拒绝，不依赖文件枚举先后。</summary>
    [Test]
    public void DuplicateInputsProduceNoControlMethodsOrCauseCatalog()
    {
        var driver = CSharpGeneratorDriver.Create(new[] { new UaProgramMethodGenerator().AsSourceGenerator() }, new[]
        { new GeneratorInput("first/ProgramMethods.xml", Schema), new GeneratorInput("second/ProgramMethods.xml", Schema) });
        var result = driver.RunGenerators(CSharpCompilation.Create("DuplicatePrograms", references: References)).GetRunResult();
        Assert.That(result.GeneratedTrees, Is.Empty);
        Assert.That(result.Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA056" }));
    }

    /// <summary>每例拥有全新的增量生成状态，不能从前一个合法输入复用残留源码。</summary>
    private static GeneratorDriver Driver(string schema) => CSharpGeneratorDriver.Create(new[] { new UaProgramMethodGenerator().AsSourceGenerator() },
        new[] { new GeneratorInput("ProgramMethods.xml", schema) });
}
