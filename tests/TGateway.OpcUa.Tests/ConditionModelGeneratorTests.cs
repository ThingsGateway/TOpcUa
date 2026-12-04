using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>源生成标准模型必须能真正安装嵌套字段，并拒绝类型环、类错配及重复身份。</summary>
public sealed class ConditionModelGeneratorTests
{
    /// <summary>双态嵌套路径和派生字段同时参与静态生成，避免只验证空类型目录。</summary>
    private const string Schema = """
        <ConditionModel>
          <Type Name="StateVariableType" Class="VariableType" Base="BaseDataVariableType" DataType="LocalizedText" Abstract="false" />
          <Type Name="TwoStateVariableType" Class="VariableType" Base="StateVariableType" DataType="LocalizedText" Abstract="false" />
          <Type Name="ConditionType" Class="ObjectType" Base="BaseEventType" DataType="BaseDataType" Abstract="true">
            <Field Name="EnabledState" Type="LocalizedText" TypeDefinition="TwoStateVariableType"><Field Name="Id" Type="Boolean" /></Field>
          </Type>
        </ConditionModel>
        """;
    /// <summary>有限状态机图故意只含一条转换，错误端点、数值及原因均需阻止整份源输出。</summary>
    private const string GraphSchema = """
        <ConditionModel>
          <Type Name="StateMachineType" Class="ObjectType" Base="BaseObjectType" DataType="BaseDataType" Abstract="false" />
          <Type Name="FiniteStateMachineType" Class="ObjectType" Base="StateMachineType" DataType="BaseDataType" Abstract="true" />
          <Type Name="ShelvedStateMachineType" Class="ObjectType" Base="FiniteStateMachineType" DataType="BaseDataType" Abstract="false">
            <State Name="Unshelved" Number="1" /><State Name="TimedShelved" Number="2" />
            <Transition Name="UnshelvedToTimedShelved" Number="12" From="Unshelved" To="TimedShelved" Causes="TimedShelve TimedShelve2" />
          </Type>
        </ConditionModel>
        """;
    /// <summary>程序转换的专属事件和方法原因不同于告警状态机，生成器必须完整保留两种效果。</summary>
    private const string ProgramGraphSchema = """
        <ConditionModel>
          <Type Name="StateMachineType" Class="ObjectType" Base="BaseObjectType" DataType="BaseDataType" Abstract="false" />
          <Type Name="FiniteStateMachineType" Class="ObjectType" Base="StateMachineType" DataType="BaseDataType" Abstract="true" />
          <Type Name="ProgramStateMachineType" Class="ObjectType" Base="FiniteStateMachineType" DataType="BaseDataType" Abstract="false">
            <State Name="Ready" Number="12" /><State Name="Running" Number="13" />
            <Transition Name="ReadyToRunning" Number="2" From="Ready" To="Running" Causes="Start" Effects="ProgramTransitionEventType AuditProgramTransitionEventType" />
          </Type>
        </ConditionModel>
        """;
    /// <summary>仅使用框架与实际产品元数据进行编译，不通过反射执行生成代码。</summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>消费者按生成的父子关系创建真实模型节点，最终Emit核对类型、秩和限定路径都能编译。</summary>
    [Test]
    public void NestedDeclarationsCompileAsOrdinaryStaticModelConstruction()
        => AssertCompiles(Schema);

    /// <summary>真实消费者同时消费程序原因和事件数组，不能生成后退回统一AlarmConditionType的合同。</summary>
    [Test]
    public void ProgramTransitionCausesAndSpecializedEventEffectsCompileTogether()
        => AssertCompiles(ProgramGraphSchema);

    /// <summary>声音数据类型复用协议目录的ByteString别名，条件目录只生成变量及属性，不能重复安装数据类型。</summary>
    [Test]
    public void AudioVariableDeclarationsCompileAgainstTheSharedProtocolAlias()
        => AssertCompiles("""
            <ConditionModel>
              <Type Name="AudioVariableType" Class="VariableType" Base="BaseDataVariableType" DataType="AudioDataType" Abstract="false">
                <Field Name="ListId" Type="String" /><Field Name="AgencyId" Type="String" /><Field Name="VersionId" Type="String" />
              </Type>
              <Type Name="AlarmConditionType" Class="ObjectType" Base="BaseEventType" DataType="BaseDataType" Abstract="false">
                <Field Name="AudibleSound" Type="AudioDataType" TypeDefinition="AudioVariableType" />
              </Type>
            </ConditionModel>
            """);

    /// <summary>汇总变量和过滤属性必须消费协议已有的名义数据类型，真实消费者Emit能检出遗漏的具名标识。</summary>
    [Test]
    public void AlarmSummaryDeclarationsCompileAgainstSharedMaskAndContentFilterTypes()
        => AssertCompiles("""
            <ConditionModel>
              <Type Name="AlarmStateVariableType" Class="VariableType" Base="BaseDataVariableType" DataType="AlarmMask" Abstract="false">
                <Field Name="HighestActiveSeverity" Type="UInt16" /><Field Name="HighestUnackSeverity" Type="UInt16" />
                <Field Name="ActiveCount" Type="UInt32" /><Field Name="UnacknowledgedCount" Type="UInt32" />
                <Field Name="UnconfirmedCount" Type="UInt32" /><Field Name="Filter" Type="ContentFilter" />
              </Type>
            </ConditionModel>
            """);

    /// <summary>使用实际生成源和普通消费者Emit，不能只检查生成文本中出现了某个字段名。</summary>
    private static void AssertCompiles(string schema)
    {
        const string consumer = """
            using TGateway.OpcUa.Protocol;
            namespace TGateway.OpcUa;
            /// <summary>静态消费完整条件字段声明。</summary>
            internal static class Consumer
            {
                /// <summary>父节点和标准路径都来自编译期目录。</summary>
                internal static void Install(UaAddressSpace space)
                {
                    foreach (var field in UaConditionDeclarations.Fields)
                    {
                        space.AddNode(new UaNode(field.Id, field.Class, new UaQualifiedName(0, field.Name), default,
                            field.DataType, valueRank: field.Rank, typeDefinition: field.TypeDefinition));
                        space.AddReference(field.Parent, field.Reference, field.Id);
                    }
                    foreach (var transition in UaConditionGraphs.Transitions)
                    {
                        foreach (var cause in transition.Causes) space.AddReference(transition.Id, UaNodeIds.HasCause, cause);
                        foreach (var effect in transition.Effects) space.AddReference(transition.Id, UaNodeIds.HasEffect, effect);
                    }
                }
            }
            """;
        var compilation = CSharpCompilation.Create("ConditionModelConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = Driver(schema).RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(1));
        Assert.That(generated.Emit(Stream.Null).Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    /// <summary>数据保留真正的非法正文，报告名称只使用稳定安全标签。</summary>
    private static IEnumerable<TestCaseData> InvalidSchemas()
    {
        yield return new TestCaseData("<ConditionModel/>").SetName("ConditionModel_Empty");
        yield return new TestCaseData(ProgramGraphSchema.Replace("ProgramTransitionEventType AuditProgramTransitionEventType", "AlarmConditionType", StringComparison.Ordinal)).SetName("ConditionModel_WrongProgramEffect");
        yield return new TestCaseData(ProgramGraphSchema.Replace("ProgramTransitionEventType AuditProgramTransitionEventType", "ProgramTransitionEventType ProgramTransitionEventType", StringComparison.Ordinal)).SetName("ConditionModel_DuplicateProgramEffect");
        yield return new TestCaseData(ProgramGraphSchema.Replace("ProgramTransitionEventType AuditProgramTransitionEventType", "", StringComparison.Ordinal)).SetName("ConditionModel_EmptyProgramEffect");
        yield return new TestCaseData(Schema.Replace("<ConditionModel>", "<ConditionModel Unknown='true'>", StringComparison.Ordinal)).SetName("ConditionModel_RootAttribute");
        yield return new TestCaseData(Schema.Replace("Name=\"ConditionType\"", "Name=\"ConditionType\" Extra='x'", StringComparison.Ordinal)).SetName("ConditionModel_TypeAttribute");
        yield return new TestCaseData(Schema.Replace("Base=\"BaseEventType\"", "Base=\"MissingType\"", StringComparison.Ordinal)).SetName("ConditionModel_UnknownBase");
        yield return new TestCaseData(Schema.Replace("Base=\"BaseEventType\"", "Base=\"ConditionType\"", StringComparison.Ordinal)).SetName("ConditionModel_InheritanceCycle");
        yield return new TestCaseData(Schema.Replace("Base=\"BaseEventType\"", "Base=\"StateVariableType\"", StringComparison.Ordinal)).SetName("ConditionModel_NodeClassMismatch");
        yield return new TestCaseData(Schema.Replace("Abstract=\"true\"", "Abstract=\"maybe\"", StringComparison.Ordinal)).SetName("ConditionModel_AbstractFlag");
        yield return new TestCaseData(Schema.Replace("Name=\"Id\"", "Name=\"class\"", StringComparison.Ordinal)).SetName("ConditionModel_FieldKeyword");
        yield return new TestCaseData(Schema.Replace("Type=\"Boolean\"", "Type=\"UnknownType\"", StringComparison.Ordinal)).SetName("ConditionModel_FieldDataType");
        yield return new TestCaseData(Schema.Replace("Type=\"Boolean\"", "Type=\"Boolean\" Extra='true'", StringComparison.Ordinal)).SetName("ConditionModel_FieldAttribute");
        yield return new TestCaseData(Schema.Replace("Type=\"Boolean\"", "Type=\"Boolean\" TypeOnly='maybe'", StringComparison.Ordinal)).SetName("ConditionModel_InvalidTypeOnlyFlag");
        yield return new TestCaseData(Schema.Replace("Type=\"Boolean\"", "Type=\"Boolean\" TypeOnly='true'", StringComparison.Ordinal)).SetName("ConditionModel_NestedTypeOnlyFlag");
        yield return new TestCaseData(Schema.Replace("Name=\"EnabledState\"", "Name=\"EnabledState\" TypeOnly='true'", StringComparison.Ordinal)).SetName("ConditionModel_TypeOnlyWithChildren");
        yield return new TestCaseData(Schema.Replace("Type=\"Boolean\"", "Type=\"Boolean\" Rank='TwoDimensions'", StringComparison.Ordinal)).SetName("ConditionModel_FieldRank");
        yield return new TestCaseData(Schema.Replace("TypeDefinition=\"TwoStateVariableType\"", "TypeDefinition=\"ConditionType\"", StringComparison.Ordinal)).SetName("ConditionModel_FieldTypeClass");
        yield return new TestCaseData(Schema.Replace("<Field Name=\"Id\" Type=\"Boolean\" />", "<Field Name=\"Id\" Type=\"Boolean\" /><Field Name=\"Id\" Type=\"Boolean\" />", StringComparison.Ordinal)).SetName("ConditionModel_DuplicateFieldIdentity");
        yield return new TestCaseData(Schema.Replace("</ConditionModel>", "text</ConditionModel>", StringComparison.Ordinal)).SetName("ConditionModel_Text");
        yield return new TestCaseData("<!DOCTYPE ConditionModel [<!ENTITY probe SYSTEM 'file:///not-readable'>]><ConditionModel>&probe;</ConditionModel>").SetName("ConditionModel_ExternalEntity");
        yield return new TestCaseData(GraphSchema.Replace("To=\"TimedShelved\"", "To=\"Missing\"", StringComparison.Ordinal)).SetName("ConditionModel_MissingTransitionEndpoint");
        yield return new TestCaseData(GraphSchema.Replace("To=\"TimedShelved\"", "To=\"Unshelved\"", StringComparison.Ordinal)).SetName("ConditionModel_SelfTransition");
        yield return new TestCaseData(GraphSchema.Replace("Number=\"2\"", "Number=\"1\"", StringComparison.Ordinal)).SetName("ConditionModel_DuplicateStateNumber");
        yield return new TestCaseData(GraphSchema.Replace("Number=\"12\"", "Number=\"0\"", StringComparison.Ordinal)).SetName("ConditionModel_ZeroTransitionNumber");
        yield return new TestCaseData(GraphSchema.Replace("Number=\"12\"", "Number=\"4294967296\"", StringComparison.Ordinal)).SetName("ConditionModel_TransitionNumberOverflow");
        yield return new TestCaseData(GraphSchema.Replace("TimedShelve TimedShelve2", "TimedShelve TimedShelve", StringComparison.Ordinal)).SetName("ConditionModel_DuplicateTransitionCause");
        yield return new TestCaseData(GraphSchema.Replace("TimedShelve TimedShelve2", "UnknownMethod", StringComparison.Ordinal)).SetName("ConditionModel_UnknownTransitionCause");
        yield return new TestCaseData(GraphSchema.Replace("Number=\"1\"", "Number=\"1\" Extra='true'", StringComparison.Ordinal)).SetName("ConditionModel_UnknownStateAttribute");
    }

    /// <summary>无效类型图不能生成任何可被误用的部分字段目录。</summary>
    [TestCaseSource(nameof(InvalidSchemas))]
    public void InvalidTypeGraphsAndFieldContractsProduceNoPartialSource(string schema)
    {
        var result = Driver(schema).RunGenerators(CSharpCompilation.Create("InvalidConditionModel", references: References)).GetRunResult();
        Assert.That(result.GeneratedTrees, Is.Empty);
        Assert.That(result.Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA054" }));
    }

    /// <summary>多个声明文件不能争用同一生成目录，即使内容相同也整体失败。</summary>
    [Test]
    public void DuplicateFilesDoNotSelectAnArbitraryModel()
    {
        var driver = CSharpGeneratorDriver.Create(new[] { new UaConditionModelGenerator().AsSourceGenerator() }, new[]
        {
            new GeneratorInput("a/ConditionModel.xml", Schema), new GeneratorInput("b/ConditionModel.xml", Schema)
        });
        var result = driver.RunGenerators(CSharpCompilation.Create("DuplicateConditionModel", references: References)).GetRunResult();
        Assert.That(result.GeneratedTrees, Is.Empty);
        Assert.That(result.Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA054" }));
    }

    /// <summary>每例使用独立不可变AdditionalText，不共享增量驱动器的可变执行状态。</summary>
    private static GeneratorDriver Driver(string schema) => CSharpGeneratorDriver.Create(new[] { new UaConditionModelGenerator().AsSourceGenerator() },
        new[] { new GeneratorInput("ConditionModel.xml", schema) });
}
