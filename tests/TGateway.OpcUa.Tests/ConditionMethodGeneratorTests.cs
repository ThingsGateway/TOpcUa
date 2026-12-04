using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>条件方法生成必须产生真正可消费的完整客户端，并对不安全或残缺合同整体失败。</summary>
public sealed class ConditionMethodGeneratorTests
{
    /// <summary>同时覆盖无输入、事件身份、固定类型刷新和组数组输出，避免只验证单一签名。</summary>
    private const string Schema = """
        <ConditionMethods>
          <Method Owner="ConditionType" Name="Enable" Description="启用条件。" />
          <Method Owner="ConditionType" Name="AddComment" Description="为事件添加注释。">
            <Input Name="EventId" Type="ByteString" Rank="Scalar" />
            <Input Name="Comment" Type="LocalizedText" Rank="Scalar" />
          </Method>
          <Method Owner="ConditionType" Name="ConditionRefresh" Description="刷新订阅。">
            <Input Name="SubscriptionId" Type="UInt32" Rank="Scalar" />
          </Method>
          <Method Owner="AlarmConditionType" Name="GetGroupMemberships" Description="读取组。">
            <Output Name="Groups" Type="NodeId" Rank="OneDimension" />
          </Method>
        </ConditionMethods>
        """;

    /// <summary>动态编译仅引用实际运行时与产品元数据，不反射执行生成客户端。</summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>普通C#消费者同时绑定生成目录和全部签名形态，最终Emit检查实际编译结果。</summary>
    [Test]
    public void GeneratedClientAndCatalogCompileTogetherForAllSignatureShapes()
    {
        const string consumer = """
            using System;
            using System.Threading.Tasks;
            namespace TGateway.OpcUa;
            /// <summary>静态消费条件客户端及服务器安装合同。</summary>
            internal static class Consumer
            {
                /// <summary>调用无需运行时查找的强类型方法，输出保持节点数组形状。</summary>
                internal static async Task<ReadOnlyMemory<UaNodeId>> Use(IUaServiceTransport transport, UaNodeId condition)
                {
                    var catalog = UaConditionMethods.Create();
                    var method = new UaMethod(catalog[0].Inputs, catalog[0].Outputs,
                        static (_, _) => ValueTask.FromResult(new Protocol.CallMethodResult()));
                    var client = new UaConditionClient(transport);
                    await client.EnableAsync(condition);
                    await client.AddCommentAsync(condition, new byte[] { 1 }, new UaLocalizedText("ok"));
                    await client.ConditionRefreshAsync(7);
                    return await client.GetGroupMembershipsAsync(condition);
                }
            }
            """;
        var compilation = CSharpCompilation.Create("ConditionConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = Driver(Schema).RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(2));
        Assert.That(generated.Emit(Stream.Null).Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    /// <summary>告警Reset与指标Reset具有相同浏览名但不同静态客户端入口，两份合同必须可被同一真实消费者编译使用。</summary>
    [Test]
    public void AlarmAndMetricsResetGenerateDistinctCompilableClients()
    {
        const string schema = """
            <ConditionMethods>
              <Method Owner="AlarmConditionType" Name="Reset" Description="复位已完成确认的锁存告警。" />
              <Method Owner="AlarmMetricsType" Name="Reset" Description="复位指标并重新建立当前状态基线。" />
            </ConditionMethods>
            """;
        const string consumer = """
            using System.Threading.Tasks;
            namespace TGateway.OpcUa;
            /// <summary>两个同名标准方法分别静态绑定，不能靠运行时反射区分。</summary>
            internal static class Consumer
            {
                /// <summary>分别消费告警和指标对象，方法重名不得使任一入口缺失。</summary>
                internal static async Task Use(IUaServiceTransport transport, UaNodeId alarm, UaNodeId metrics)
                {
                    var client = new UaConditionClient(transport);
                    await client.ResetAsync(alarm);
                    await client.ResetMetricsAsync(metrics);
                    _ = UaConditionMethods.Create();
                }
            }
            """;
        var compilation = CSharpCompilation.Create("MetricsConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = Driver(schema).RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(2));
        Assert.That(generated.Emit(Stream.Null).Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    /// <summary>非法数据保留实际原文，报告只使用稳定名称，覆盖静默丢字段和源码注入边界。</summary>
    private static IEnumerable<TestCaseData> InvalidSchemas()
    {
        yield return new TestCaseData("<ConditionMethods/>").SetName("ConditionSchema_Empty");
        yield return new TestCaseData(Schema.Replace("<ConditionMethods>", "<ConditionMethods Extra='x'>", StringComparison.Ordinal)).SetName("ConditionSchema_RootAttribute");
        yield return new TestCaseData(Schema.Replace("Name=\"Enable\"", "Name=\"Enable\" Extra='x'", StringComparison.Ordinal)).SetName("ConditionSchema_MethodAttribute");
        yield return new TestCaseData(Schema.Replace("Owner=\"AlarmConditionType\"", "Owner=\"BaseObjectType\"", StringComparison.Ordinal)).SetName("ConditionSchema_Owner");
        yield return new TestCaseData(Schema.Replace("Name=\"Enable\"", "Name=\"AddComment\"", StringComparison.Ordinal)).SetName("ConditionSchema_DuplicateMethod");
        yield return new TestCaseData(Schema.Replace("Name=\"Comment\"", "Name=\"EventId\"", StringComparison.Ordinal)).SetName("ConditionSchema_DuplicateInput");
        yield return new TestCaseData(Schema.Replace("Name=\"Comment\"", "Name=\"eventId\"", StringComparison.Ordinal)).SetName("ConditionSchema_NormalizedParameterCollision");
        yield return new TestCaseData(Schema.Replace("Name=\"EventId\"", "Name=\"class\"", StringComparison.Ordinal)).SetName("ConditionSchema_Keyword");
        yield return new TestCaseData(Schema.Replace("Name=\"EventId\"", "Name=\"x&#34;; throw new Exception()\"", StringComparison.Ordinal)).SetName("ConditionSchema_Injection");
        yield return new TestCaseData(Schema.Replace("Rank=\"Scalar\"", "Rank=\"OneDimension\"", StringComparison.Ordinal)).SetName("ConditionSchema_InputRank");
        yield return new TestCaseData(Schema.Replace("Type=\"ByteString\"", "Type=\"String\"", StringComparison.Ordinal)).SetName("ConditionSchema_InputType");
        yield return new TestCaseData(Schema.Replace("Rank=\"OneDimension\"", "Rank=\"Scalar\"", StringComparison.Ordinal)).SetName("ConditionSchema_OutputRank");
        yield return new TestCaseData(Schema.Replace("Type=\"NodeId\"", "Type=\"UInt32\"", StringComparison.Ordinal)).SetName("ConditionSchema_OutputType");
        yield return new TestCaseData(Schema.Replace("Name=\"EventId\"", "Name=\"CancellationToken\"", StringComparison.Ordinal)).SetName("ConditionSchema_ParameterCollision");
        yield return new TestCaseData(Schema.Replace("</ConditionMethods>", "invalid</ConditionMethods>", StringComparison.Ordinal)).SetName("ConditionSchema_Text");
        yield return new TestCaseData(Schema.Replace("Name=\"Groups\"", "Name=\"Groups\" Unknown='true'", StringComparison.Ordinal)).SetName("ConditionSchema_ArgumentAttribute");
        yield return new TestCaseData(Schema.Replace("</Method>\n</ConditionMethods>", "<Input Name='Late' Type='UInt32' Rank='Scalar'/></Method>\n</ConditionMethods>", StringComparison.Ordinal)).SetName("ConditionSchema_InputAfterOutput");
        yield return new TestCaseData("<!DOCTYPE ConditionMethods [<!ENTITY probe SYSTEM 'file:///not-readable'>]><ConditionMethods>&probe;</ConditionMethods>").SetName("ConditionSchema_ExternalEntity");
        yield return new TestCaseData("<ConditionMethods><Method Owner='AlarmMetricsType' Name='Enable' Description='非法指标方法。'/></ConditionMethods>").SetName("ConditionSchema_MetricsWrongName");
        yield return new TestCaseData("<ConditionMethods><Method Owner='AlarmMetricsType' Name='Reset' Description='非法指标输入。'><Input Name='Value' Type='UInt32' Rank='Scalar'/></Method></ConditionMethods>").SetName("ConditionSchema_MetricsInput");
        yield return new TestCaseData("<ConditionMethods><Method Owner='AlarmMetricsType' Name='Reset' Description='非法指标输出。'><Output Name='Groups' Type='NodeId' Rank='OneDimension'/></Method></ConditionMethods>").SetName("ConditionSchema_MetricsOutput");
        yield return new TestCaseData("<ConditionMethods><Method Owner='AlarmMetricsType' Name='Reset' Description='标准指标复位。'/><Method Owner='ConditionType' Name='ResetMetrics' Description='客户端名称冲突。'/></ConditionMethods>").SetName("ConditionSchema_MetricsClientCollision");
    }

    /// <summary>任何错误只能产生同一个明确诊断，不得残留可编译的客户端或目录片段。</summary>
    [TestCaseSource(nameof(InvalidSchemas))]
    public void InvalidSchemaProducesNoPartialClientOrCatalog(string schema)
    {
        var result = Driver(schema).RunGenerators(CSharpCompilation.Create("InvalidConditions", references: References)).GetRunResult();
        Assert.That(result.GeneratedTrees, Is.Empty);
        Assert.That(result.Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA053" }));
    }

    /// <summary>重复声明文件必须在产生任意输出之前失败，不依赖文件枚举顺序。</summary>
    [Test]
    public void DuplicateFilesRejectBothGeneratedContracts()
    {
        var driver = CSharpGeneratorDriver.Create(new[] { new UaConditionMethodGenerator().AsSourceGenerator() }, new[]
        {
            new GeneratorInput("first/ConditionMethods.xml", Schema), new GeneratorInput("second/ConditionMethods.xml", Schema)
        });
        var result = driver.RunGenerators(CSharpCompilation.Create("DuplicateConditions", references: References)).GetRunResult();
        Assert.That(result.GeneratedTrees, Is.Empty);
        Assert.That(result.Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA053" }));
    }

    /// <summary>每个用例创建独立增量驱动器，输入文件和生成状态互不复用。</summary>
    private static GeneratorDriver Driver(string schema) => CSharpGeneratorDriver.Create(new[] { new UaConditionMethodGenerator().AsSourceGenerator() },
        new[] { new GeneratorInput("ConditionMethods.xml", schema) });
}
