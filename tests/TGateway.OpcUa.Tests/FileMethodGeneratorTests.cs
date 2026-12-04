using System;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 文件标准方法声明必须真正编译并严格拒绝错误签名，不能因非法输入输出部分可调用模型。
/// </summary>
public sealed class FileMethodGeneratorTests
{
    /// <summary>临时传输的BaseDataType参数保持Variant原值，生成的三输出签名可由普通强类型消费者编译。</summary>
    [Test]
    public void GeneratedTemporarySignaturesCompileWithVariantOptionsAndNullableCompletion()
    {
        const string schema = "<FileMethods><Method Type='TemporaryFileTransferType' Id='TemporaryFileTransferTypeGenerateFileForRead' Name='GenerateFileForRead' InputId='TemporaryFileTransferTypeGenerateFileForReadInputArguments' OutputId='TemporaryFileTransferTypeGenerateFileForReadOutputArguments'><Input Name='GenerateOptions' Type='BaseDataType'/><Output Name='FileNodeId' Type='NodeId'/><Output Name='FileHandle' Type='UInt32'/><Output Name='CompletionStateMachine' Type='NodeId'/></Method></FileMethods>";
        const string consumer = """
            using System.Threading.Tasks;
            using TGateway.OpcUa.Protocol;
            namespace TGateway.OpcUa;
            /// <summary>以普通强类型消费者验证临时文件生成签名可编译。</summary>
            public static class TemporaryConsumer
            {
                /// <summary>绑定静态参数合同，不执行反射或运行时类型生成。</summary>
                public static UaMethod Bind()
                {
                    var descriptor = UaFileMethods.All[0];
                    return new UaMethod(descriptor.Inputs, descriptor.Outputs, (context, cancellation) =>
                        ValueTask.FromResult(new CallMethodResult { OutputArguments = new[]
                        {
                            new UaVariant(UaBuiltInType.NodeId, new UaNodeId("Generated", 1)),
                            UaVariant.FromUInt32(0), new UaVariant(UaBuiltInType.NodeId, default(UaNodeId))
                        } }));
                }
            }
            """;
        var compilation = CSharpCompilation.Create("TemporaryConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaFileMethodGenerator().AsSourceGenerator() }, new[] { new GeneratorInput("FileMethods.xml", schema) });
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        var source = driver.GetRunResult().GeneratedTrees[0].ToString();
        Assert.That(source, Does.Contain("DataType = UaNodeIds.BaseDataType"));
        Assert.That(generated.Emit(Stream.Null).Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    /// <summary>只用当前运行时及真实产品引用进行Emit，不反射执行生成类型。</summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>生成的标准签名可由普通强类型消费者绑定handler，类型身份与Byte模式保持真实合同。</summary>
    [Test]
    public void GeneratedFileSignaturesCompileWithOrdinaryMethodBindings()
    {
        const string schema = "<FileMethods><Method Type='FileType' Id='FileTypeOpen' Name='Open' InputId='FileTypeOpenInputArguments' OutputId='FileTypeOpenOutputArguments'><Input Name='Mode' Type='Byte'/><Output Name='FileHandle' Type='UInt32'/></Method></FileMethods>";
        const string consumer = """
            using System.Threading.Tasks;
            using TGateway.OpcUa.Protocol;
            namespace TGateway.OpcUa;
            public static class FileConsumer
            {
                public static UaMethod Bind()
                {
                    var descriptor = UaFileMethods.All[0];
                    return new UaMethod(descriptor.Inputs, descriptor.Outputs, (context, cancellation) =>
                        ValueTask.FromResult(new CallMethodResult { OutputArguments = new[] { UaVariant.FromUInt32(context.InputArguments.Span[0].GetByte()) } }));
                }
            }
            """;
        var compilation = CSharpCompilation.Create("FileConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaFileMethodGenerator().AsSourceGenerator() }, new[] { new GeneratorInput("FileMethods.xml", schema) });
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(1));
        Assert.That(generated.Emit(Stream.Null).Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    /// <summary>无效字段、模式、身份、顺序和实体声明统一报TGUA051且不产生源码。</summary>
    [TestCase("<FileMethods/>", TestName = "FileMethodSchema_Empty")]
    [TestCase("<FileMethods Extra='x'/>", TestName = "FileMethodSchema_UnknownRootAttribute")]
    [TestCase("<FileMethods><Method Type='Other' Id='OtherOpen' Name='Open' InputId='OtherInput'><Input Name='Mode' Type='Byte'/></Method></FileMethods>", TestName = "FileMethodSchema_UnknownOwner")]
    [TestCase("<FileMethods><Method Type='FileType' Id='FileTypeOpen' Name='Open' InputId='FileTypeOpenInputArguments'><Input Name='Mode' Type='Byte'/><Output Name='FileHandle' Type='UInt32'/></Method></FileMethods>", TestName = "FileMethodSchema_MissingOutputIdentity")]
    [TestCase("<FileMethods><Method Type='FileType' Id='FileTypeOpen' Name='Open' InputId='FileTypeOpenInputArguments'><Input Name='Mode' Type='Double'/></Method></FileMethods>", TestName = "FileMethodSchema_UnsupportedParameter")]
    [TestCase("<FileMethods><Method Type='FileType' Id='FileTypeOpen' Name='Open' InputId='FileTypeOpenInputArguments'><Input Name='Mode' Type='Byte'/><Input Name='Mode' Type='Byte'/></Method></FileMethods>", TestName = "FileMethodSchema_DuplicateInput")]
    [TestCase("<FileMethods><Method Type='FileType' Id='FileTypeOpen' Name='Open' InputId='FileTypeOpen'><Input Name='Mode' Type='Byte'/></Method></FileMethods>", TestName = "FileMethodSchema_CollidingIdentity")]
    [TestCase("<FileMethods><Method Type='FileType' Id='FileTypeOpen' Name='class' InputId='FileTypeOpenInputArguments'><Input Name='Mode' Type='Byte'/></Method></FileMethods>", TestName = "FileMethodSchema_Keyword")]
    [TestCase("<FileMethods><Method Type='FileType' Id='FileTypeOpen' Name='Open' InputId='FileTypeOpenInputArguments' OutputId='FileTypeOpenOutputArguments'><Output Name='FileHandle' Type='UInt32'/><Input Name='Mode' Type='Byte'/></Method></FileMethods>", TestName = "FileMethodSchema_InputAfterOutput")]
    [TestCase("<!DOCTYPE FileMethods [<!ENTITY probe SYSTEM 'file:///not-readable'>]><FileMethods>&probe;</FileMethods>", TestName = "FileMethodSchema_ExternalEntity")]
    public void InvalidFileDeclarationsFailWithoutPartialSource(string schema)
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaFileMethodGenerator().AsSourceGenerator() }, new[] { new GeneratorInput("FileMethods.xml", schema) });
        driver = driver.RunGenerators(CSharpCompilation.Create("InvalidFiles", references: References));
        var result = driver.GetRunResult();
        Assert.That(result.GeneratedTrees, Is.Empty);
        Assert.That(result.Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA051" }));
        Assert.That(result.Diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Error));
    }
}
