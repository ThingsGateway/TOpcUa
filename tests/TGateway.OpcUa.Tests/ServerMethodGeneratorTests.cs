using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 标准服务器方法必须真正生成可编译的静态绑定，错误声明不能输出半份签名。
/// </summary>
public sealed class ServerMethodGeneratorTests
{
    /// <summary>
    /// 最小合法查询合同包含两个数组输出，防止生成器将非标量参数错误降为标量。
    /// </summary>
    private const string Schema = """
        <ServerMethods>
          <Method Name="GetMonitoredItems" TypeId="ServerTypeGetMonitoredItems" Id="ServerGetMonitoredItems" TypeInputId="ServerTypeGetMonitoredItemsInputArguments" InputId="ServerGetMonitoredItemsInputArguments" TypeOutputId="ServerTypeGetMonitoredItemsOutputArguments" OutputId="ServerGetMonitoredItemsOutputArguments">
            <Input Name="SubscriptionId" Type="UInt32" Rank="Scalar" />
            <Output Name="ServerHandles" Type="UInt32" Rank="OneDimension" />
            <Output Name="ClientHandles" Type="UInt32" Rank="OneDimension" />
          </Method>
        </ServerMethods>
        """;

    /// <summary>
    /// 编译仅使用真实运行时及产品元数据，不反射执行业务代码。
    /// </summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>
    /// 普通消费者可静态绑定委托和生成的两个数组参数，最终Emit检查完整程序集而非字符串片段。
    /// </summary>
    [Test]
    public void GeneratedArraySignaturesAndStronglyTypedHandlersCompile()
    {
        const string consumer = """
            using System.Threading.Tasks;
            using TGateway.OpcUa.Protocol;
            namespace TGateway.OpcUa;
            /// <summary>
            /// 使用普通委托消费生成的服务器方法合同。
            /// </summary>
            internal static class Consumer
            {
                /// <summary>
                /// 静态绑定数组输出，不解析名称或运行时生成委托。
                /// </summary>
                internal static UaMethod Bind()
                {
                    var descriptor = UaServerMethods.Bind(static (context, cancellation) =>
                        ValueTask.FromResult(new CallMethodResult { OutputArguments = new[]
                        {
                            new UaVariant(UaBuiltInType.UInt32, new uint[] { 1 }, true),
                            new UaVariant(UaBuiltInType.UInt32, new uint[] { 2 }, true)
                        } }))[0];
                    return new UaMethod(descriptor.Inputs, descriptor.Outputs, descriptor.Handler);
                }
            }
            """;
        var compilation = CSharpCompilation.Create("ServerMethodConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = Driver(Schema).RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(1));
        Assert.That(generated.Emit(Stream.Null).Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    /// <summary>
    /// 完整声明只按稳定安全名称报告，原始非法XML和注入字符仍作为实际测试数据保留。
    /// </summary>
    private static IEnumerable<TestCaseData> InvalidDeclarations()
    {
        yield return new TestCaseData("<ServerMethods/>").SetName("ServerMethodSchema_Empty");
        yield return new TestCaseData(Schema.Replace("<ServerMethods>", "<ServerMethods Extra='x'>", StringComparison.Ordinal)).SetName("ServerMethodSchema_RootAttribute");
        yield return new TestCaseData(Schema.Replace("<Method Name=", "<Method Extra='x' Name=", StringComparison.Ordinal)).SetName("ServerMethodSchema_MethodAttribute");
        yield return new TestCaseData(Schema.Replace("Rank=\"OneDimension\"", "Rank=\"TwoDimensions\"", StringComparison.Ordinal)).SetName("ServerMethodSchema_Rank");
        yield return new TestCaseData(Schema.Replace("Rank=\"Scalar\"", "", StringComparison.Ordinal)).SetName("ServerMethodSchema_MissingRank");
        yield return new TestCaseData(Schema.Replace("Type=\"UInt32\"", "Type=\"Unsupported\"", StringComparison.Ordinal)).SetName("ServerMethodSchema_Type");
        yield return new TestCaseData(Schema.Replace("Name=\"SubscriptionId\"", "Name=\"class\"", StringComparison.Ordinal)).SetName("ServerMethodSchema_Keyword");
        yield return new TestCaseData(Schema.Replace("Name=\"SubscriptionId\"", "Name=\"x&#34;; throw new System.Exception()\"", StringComparison.Ordinal)).SetName("ServerMethodSchema_Injection");
        yield return new TestCaseData(Schema.Replace("TypeOutputId=\"ServerTypeGetMonitoredItemsOutputArguments\"", "", StringComparison.Ordinal)).SetName("ServerMethodSchema_MissingTypeOutputIdentity");
        yield return new TestCaseData(Schema.Replace("Id=\"ServerGetMonitoredItems\"", "Id=\"ServerTypeGetMonitoredItems\"", StringComparison.Ordinal)).SetName("ServerMethodSchema_InstanceIdentity");
        yield return new TestCaseData(Schema.Replace("Name=\"ClientHandles\"", "Name=\"ServerHandles\"", StringComparison.Ordinal)).SetName("ServerMethodSchema_DuplicateOutput");
        yield return new TestCaseData(Schema.Replace("</Method>", "<Input Name='Late' Type='UInt32' Rank='Scalar'/></Method>", StringComparison.Ordinal)).SetName("ServerMethodSchema_InputAfterOutput");
        yield return new TestCaseData(Schema.Replace("</ServerMethods>", Schema.Replace("<ServerMethods>", "", StringComparison.Ordinal), StringComparison.Ordinal)).SetName("ServerMethodSchema_DuplicateMethod");
        yield return new TestCaseData(Schema.Replace("<ServerMethods>", "<ServerMethods>invalid", StringComparison.Ordinal)).SetName("ServerMethodSchema_Text");
        yield return new TestCaseData("<!DOCTYPE ServerMethods [<!ENTITY probe SYSTEM 'file:///not-readable'>]><ServerMethods>&probe;</ServerMethods>").SetName("ServerMethodSchema_ExternalEntity");
    }

    /// <summary>
    /// 任意非法字段都产生准确诊断并禁止部分源码，不能把编译失败误报为可用标准模型。
    /// </summary>
    [TestCaseSource(nameof(InvalidDeclarations))]
    public void InvalidDeclarationsFailWithoutPartialGeneratedSource(string schema)
    {
        var result = Driver(schema).RunGenerators(CSharpCompilation.Create("InvalidServerMethods", references: References)).GetRunResult();
        Assert.That(result.GeneratedTrees, Is.Empty);
        Assert.That(result.Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA052" }));
        Assert.That(result.Diagnostics.Single().Severity, Is.EqualTo(DiagnosticSeverity.Error));
    }

    /// <summary>
    /// 重名AdditionalFile必须整体拒绝，避免多个生成结果共享文件名或错误覆盖绑定。
    /// </summary>
    [Test]
    public void DuplicateDeclarationFilesFailAsOneSchemaError()
    {
        var driver = CSharpGeneratorDriver.Create(new[] { new UaServerMethodGenerator().AsSourceGenerator() }, new[]
        {
            new GeneratorInput("first/ServerMethods.xml", Schema), new GeneratorInput("second/ServerMethods.xml", Schema)
        });
        var result = driver.RunGenerators(CSharpCompilation.Create("DuplicateServerMethods", references: References)).GetRunResult();
        Assert.That(result.GeneratedTrees, Is.Empty);
        Assert.That(result.Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA052" }));
    }

    /// <summary>
    /// 每次生成使用独立输入，测试不共享可变驱动器或编译状态。
    /// </summary>
    private static GeneratorDriver Driver(string schema) => CSharpGeneratorDriver.Create(new[] { new UaServerMethodGenerator().AsSourceGenerator() },
        new[] { new GeneratorInput("ServerMethods.xml", schema) });
}
