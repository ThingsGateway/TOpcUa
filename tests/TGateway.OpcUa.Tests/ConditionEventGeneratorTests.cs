using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>客户端事件布局必须真正可编译，路径和索引错误不能留下部分输出供运行时误解字段。</summary>
public sealed class ConditionEventGeneratorTests
{
    /// <summary>包含标准事件类型、空路径ConditionId及嵌套布尔状态的最小实际布局。</summary>
    private const string Schema = """
        <ConditionEvents>
          <Column Name="EventType" Owner="BaseEventType" Path="EventType" Attribute="Value" Type="NodeId" />
          <Column Name="ConditionId" Owner="ConditionType" Path="" Attribute="NodeId" Type="NodeId" />
          <Column Name="Enabled" Owner="ConditionType" Path="EnabledState/Id" Attribute="Value" Type="Boolean" />
        </ConditionEvents>
        """;
    /// <summary>编译只引用框架及正式产品元数据，不反射执行生成源码。</summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>实际消费者以固定索引解析服务器选择结果，最终Emit能捕获生成路径、类型和声明错误。</summary>
    [Test]
    public void GeneratedLayoutCompilesWithItsActualProtocolConsumer()
    {
        const string consumer = """
            using TGateway.OpcUa.Protocol;
            namespace TGateway.OpcUa;
            /// <summary>直接消费生成的索引和过滤子句。</summary>
            internal static class Consumer
            {
                /// <summary>生成器必须同时提供字段索引、完整列数和独占选择子句。</summary>
                internal static bool Read(UaVariant[] values) => values.Length == UaConditionEventLayout.Count
                    && UaConditionEventLayout.CreateClauses().Length == values.Length
                    && values[UaConditionEventLayout.Enabled].GetBoolean();
            }
            """;
        var compilation = CSharpCompilation.Create("ConditionEventConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = Driver(Schema).RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(1));
        Assert.That(generated.Emit(Stream.Null).Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    /// <summary>报告名保持安全稳定，实际非法XML和源码注入内容仍完整作为测试输入。</summary>
    private static IEnumerable<TestCaseData> InvalidSchemas()
    {
        yield return new TestCaseData("<ConditionEvents/>").SetName("ConditionEventSchema_Empty");
        yield return new TestCaseData(Schema.Replace("<ConditionEvents>", "<ConditionEvents Unknown='true'>", StringComparison.Ordinal)).SetName("ConditionEventSchema_RootAttribute");
        yield return new TestCaseData(Schema.Replace("Name=\"Enabled\"", "Name=\"ConditionId\"", StringComparison.Ordinal)).SetName("ConditionEventSchema_DuplicateName");
        yield return new TestCaseData(Schema.Replace("Name=\"Enabled\"", "Name=\"Count\"", StringComparison.Ordinal)).SetName("ConditionEventSchema_ReservedName");
        yield return new TestCaseData(Schema.Replace("Owner=\"ConditionType\"", "Owner=\"BaseObjectType\"", StringComparison.Ordinal)).SetName("ConditionEventSchema_InvalidOwner");
        yield return new TestCaseData(Schema.Replace("Path=\"EnabledState/Id\"", "Path=\"EnabledState//Id\"", StringComparison.Ordinal)).SetName("ConditionEventSchema_EmptyPathSegment");
        yield return new TestCaseData(Schema.Replace("Path=\"EnabledState/Id\"", "Path=\"x&#34;;throw new Exception()\"", StringComparison.Ordinal)).SetName("ConditionEventSchema_PathInjection");
        yield return new TestCaseData(Schema.Replace("Type=\"Boolean\"", "Type=\"String\"", StringComparison.Ordinal)).SetName("ConditionEventSchema_UnsupportedType");
        yield return new TestCaseData(Schema.Replace("Attribute=\"NodeId\"", "Attribute=\"Value\"", StringComparison.Ordinal)).SetName("ConditionEventSchema_EmptyValuePath");
        yield return new TestCaseData(Schema.Replace("Name=\"EventType\"", "Name=\"Other\"", StringComparison.Ordinal)).SetName("ConditionEventSchema_InvalidFirstColumn");
        yield return new TestCaseData(Schema.Replace("</ConditionEvents>", "text</ConditionEvents>", StringComparison.Ordinal)).SetName("ConditionEventSchema_Text");
        yield return new TestCaseData("<!DOCTYPE ConditionEvents [<!ENTITY probe SYSTEM 'file:///not-readable'>]><ConditionEvents>&probe;</ConditionEvents>").SetName("ConditionEventSchema_ExternalEntity");
    }

    /// <summary>非法选择必须整体拒绝，不能生成一个索引可用但子句缺失的残缺类。</summary>
    [TestCaseSource(nameof(InvalidSchemas))]
    public void InvalidLayoutProducesNoPartialIndicesOrClauses(string schema)
    {
        var result = Driver(schema).RunGenerators(CSharpCompilation.Create("InvalidConditionEvents", references: References)).GetRunResult();
        Assert.That(result.GeneratedTrees, Is.Empty);
        Assert.That(result.Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA055" }));
    }

    /// <summary>每例使用独立不可变声明，不复用其他用例的增量执行状态。</summary>
    private static GeneratorDriver Driver(string schema) => CSharpGeneratorDriver.Create(new[] { new UaConditionEventGenerator().AsSourceGenerator() },
        new[] { new GeneratorInput("ConditionEvents.xml", schema) });
}
