using System;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 实际运行增量生成器并编译产物，验证标准目录的编译期合同与非法输入拒绝。
/// </summary>
public sealed class IdentifierGeneratorTests
{
    /// <summary>
    /// 独立黄金值验证生成的无符号位模式，不从被测目录读取期望结果。
    /// </summary>
    private const uint ExpectedFailureStatus = 0x80340000u;

    /// <summary>
    /// 编译仅消费运行时已经提供的框架程序集和真实 UaNodeId，不反射调用生成代码。
    /// </summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(System.IO.Path.PathSeparator)
        .Append(typeof(UaNodeId).Assembly.Location)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path))
        .ToArray();

    /// <summary>
    /// 位模式、带符号秩、NodeId 与数值目录可以在真实 C# 常量表达式和 switch 中使用。
    /// </summary>
    [Test]
    public void GeneratedIdentifiersCompileAndSupportConstantPatterns()
    {
        const string identifiers = """
            <Identifiers>
              <Group Name="GeneratedStatus" Type="UInt32" Description="测试状态目录。">
                <Identifier Name="Failure" Value="0x80340000" Description="保留无符号状态位。" />
              </Group>
              <Group Name="GeneratedRank" Type="Int32" Description="测试秩目录。">
                <Identifier Name="Scalar" Value="-1" Description="标量秩。" />
              </Group>
              <Group Name="UaNodeIds" Type="NodeId" Description="测试标准节点目录。">
                <Identifier Name="OptionalDescription" Value="131" Description="编码&lt;身份&gt;&amp;说明&#10;class Injected {}" />
              </Group>
            </Identifiers>
            """;
        const string consumer = """
            namespace TGateway.OpcUa;
            public static class Consumer
            {
                public const uint Status = GeneratedStatus.Failure;
                public const int Rank = GeneratedRank.Scalar;
                public static UaNodeId Node => UaNodeIds.OptionalDescription;
                public static bool Match(uint value) => value is UaNodeIdValues.OptionalDescription;
            }
            """;
        var compilation = CSharpCompilation.Create("IdentifierConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) },
            References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("StandardIdentifiers.xml", identifiers) });
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(generated.GetDiagnostics().Where(value => value.Severity == DiagnosticSeverity.Error), Is.Empty);
        var consumerType = generated.GetTypeByMetadataName("TGateway.OpcUa.Consumer")!;
        Assert.That(((IFieldSymbol)consumerType.GetMembers("Status").Single()).ConstantValue, Is.EqualTo(ExpectedFailureStatus));
        Assert.That(((IFieldSymbol)consumerType.GetMembers("Rank").Single()).ConstantValue, Is.EqualTo(-1));
        Assert.That(generated.GetTypeByMetadataName("TGateway.OpcUa.Injected"), Is.Null);
        Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(4));
    }

    /// <summary>
    /// 重复身份、无效数值和 XML 外部实体统一产生错误诊断，不能静默少生成一个目录。
    /// </summary>
    [TestCase("<Identifiers><Group Name='Codes' Type='UInt32' Description='目录'><Identifier Name='Bad' Value='1' Description='甲'/><Identifier Name='Bad' Value='2' Description='乙'/></Group></Identifiers>", TestName = "IdentifierInput_DuplicateName")]
    [TestCase("<Identifiers><Group Name='Codes' Type='UInt32' Description='目录'><Identifier Name='One' Value='1' Description='甲'/><Identifier Name='Two' Value='1' Description='乙'/></Group></Identifiers>", TestName = "IdentifierInput_DuplicateValue")]
    [TestCase("<Identifiers><Group Name='Codes' Type='UInt32' Description='目录'><Identifier Name='Bad' Value='4294967296' Description='溢出'/></Group></Identifiers>", TestName = "IdentifierInput_Overflow")]
    [TestCase("<Identifiers><Group Name='Codes' Type='UInt32' Description='目录'><Identifier Name='Bad' Value='-1' Description='负值'/></Group></Identifiers>", TestName = "IdentifierInput_NegativeUnsigned")]
    [TestCase("<Identifiers><Group Name='UaNodeIds' Type='NodeId' Description='目录'><Identifier Name='Bad' Value='0' Description='空身份'/></Group></Identifiers>", TestName = "IdentifierInput_NullStandardNode")]
    [TestCase("<Identifiers><Group Name='Codes' Type='UInt64' Description='目录'/></Identifiers>", TestName = "IdentifierInput_UnsupportedStorage")]
    [TestCase("<Identifiers><Group Name='Codes' Type='UInt32' Description='甲'/><Group Name='Codes' Type='UInt32' Description='乙'/></Identifiers>", TestName = "IdentifierInput_DuplicateGroup")]
    [TestCase("<Identifiers><Group Name='UaNodeIdValues' Type='UInt32' Description='甲'/><Group Name='UaNodeIds' Type='NodeId' Description='乙'/></Identifiers>", TestName = "IdentifierInput_ReservedCatalogCollision")]
    [TestCase("<Identifiers><Group Name='UaStandardAggregates' Type='UInt32' Description='冲突目录'/><Group Name='UaNodeIds' Type='NodeId' Description='标准节点'><Identifier Name='AggregateFunctionAverage' Value='2342' Description='算术均值'/></Group></Identifiers>", TestName = "IdentifierInput_AggregateCatalogCollisionBeforeNodes")]
    [TestCase("<Identifiers><Group Name='UaNodeIds' Type='NodeId' Description='标准节点'><Identifier Name='AggregateFunctionAverage' Value='2342' Description='算术均值'/></Group><Group Name='UaStandardAggregates' Type='UInt32' Description='冲突目录'/></Identifiers>", TestName = "IdentifierInput_AggregateCatalogCollisionAfterNodes")]
    [TestCase("<Identifiers><Group Name='Codes' Type='UInt32' Description='目录'><Identifier Name='bad-name' Value='1' Description='错误名字'/></Group></Identifiers>", TestName = "IdentifierInput_InvalidName")]
    [TestCase("<Identifiers><Group Name='class' Type='UInt32' Description='目录'><Identifier Name='Value' Value='1' Description='字段'/></Group></Identifiers>", TestName = "IdentifierInput_KeywordGroup")]
    [TestCase("<Identifiers><Group Name='Codes' Type='UInt32' Description='目录'><Identifier Name='class' Value='1' Description='字段'/></Group></Identifiers>", TestName = "IdentifierInput_KeywordMember")]
    [TestCase("<!DOCTYPE Identifiers [<!ENTITY external SYSTEM 'file:///not-readable'>]><Identifiers>&external;</Identifiers>", TestName = "IdentifierInput_ExternalEntity")]
    public void InvalidIdentifierInputsProduceAnError(string identifiers)
    {
        var compilation = CSharpCompilation.Create("InvalidIdentifierConsumer", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("StandardIdentifiers.xml", identifiers) });
        var result = driver.RunGenerators(compilation).GetRunResult();
        Assert.That(result.Diagnostics, Has.Length.EqualTo(1));
        Assert.That(result.Diagnostics[0].Id, Is.EqualTo("TGUA001"));
        Assert.That(result.Diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Error));
        Assert.That(result.Results[0].Exception, Is.Null);
    }
}
