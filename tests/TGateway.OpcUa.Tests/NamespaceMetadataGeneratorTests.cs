using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>Part5声明必须生成可编译配置及准确字段投影，坏输入和增量删除不能遗留旧模型。</summary>
public sealed class NamespaceMetadataGeneratorTests
{
    /// <summary>原始生产声明随测试包归档，使用者不需要访问仓库工作目录。</summary>
    private static readonly string Schema = ReadSchema();
    /// <summary>只读取编译引用元数据，不通过反射执行生成模型或生产业务成员。</summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>配置和双向投影经过真实Roslyn编译，简单源码名称搜索不能代替可消费的字段合同。</summary>
    [Test]
    public void GeneratedConfigurationAndProjectionCompileWithoutRuntimeReflection()
    {
        const string consumer = """
            using System;
            using TGateway.OpcUa.Protocol;
            namespace TGateway.OpcUa;
            /// <summary>编译边界仅承载生成投影所需的稳定配置和权限。</summary>
            internal sealed class UaNamespaceMetadataSnapshot
            {
                /// <summary>生成器定义的配置必须能直接作为内部快照。</summary>
                internal UaNamespaceMetadata Metadata => new() { NamespaceUri = "urn:consumer" };
                /// <summary>投影借用编译权限而不反射可变DTO。</summary>
                internal UaRolePermissions? RolePermissions => null;
                /// <summary>用户层权限使用相同静态结构。</summary>
                internal UaRolePermissions? UserRolePermissions => null;
            }
            /// <summary>固定返回类型核对生成权限数组的线形状。</summary>
            internal sealed class UaRolePermissions
            {
                /// <summary>仅编译时核对扩展对象数组，无运行时行为。</summary>
                internal UaExtensionObject[] Encode() => Array.Empty<UaExtensionObject>();
            }
            /// <summary>编译时共享读取边界的签名，测试不执行替身来冒充值校验。</summary>
            internal static class UaNamespaceMetadataClient
            {
                /// <summary>精确静态标量入口。</summary>
                internal static T Scalar<T>(UaVariant value, UaBuiltInType type) => default!;
                /// <summary>精确静态数组入口。</summary>
                internal static T[] Array<T>(UaVariant value, UaBuiltInType type) => System.Array.Empty<T>();
                /// <summary>标准枚举线数组入口。</summary>
                internal static IdType[] Kinds(UaVariant value) => System.Array.Empty<IdType>();
                /// <summary>标准角色结构入口。</summary>
                internal static RolePermissionType[] Roles(UaVariant value) => System.Array.Empty<RolePermissionType>();
            }
            /// <summary>消费者同时使用完整配置、目录和双向静态投影。</summary>
            public static class Consumer
            {
                /// <summary>编译检查全部可选值及静态字段合同。</summary>
                public static UaNamespaceMetadata Read(UaVariant[] values, bool[] present)
                {
                    var data = new UaNamespaceMetadata { NamespaceUri = "urn:consumer", NamespaceVersion = "v1", NamespacePublicationDate = DateTime.UtcNow,
                        IsNamespaceSubset = true, StaticNodeIdTypes = new[] { IdType.Numeric }, StaticNumericNodeIdRange = new[] { "0:4294967295" },
                        StaticStringNodeIdPattern = "^value", DefaultRolePermissions = System.Array.Empty<RolePermissionType>(),
                        DefaultUserRolePermissions = System.Array.Empty<RolePermissionType>(), DefaultAccessRestrictions = 0, ConfigurationVersion = uint.MaxValue, ModelVersion = "1.2.3" };
                    foreach (var field in UaNamespaceMetadataLayout.Fields)
                        if (UaNamespaceMetadataLayout.IsPresent(data, field.Name)) _ = UaNamespaceMetadataLayout.Read(new UaNamespaceMetadataSnapshot(), field.Name);
                    return UaNamespaceMetadataLayout.Decode(values, present);
                }
            }
            """;
        var compilation = CSharpCompilation.Create("NamespaceConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = Driver(Schema).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        Assert.That(diagnostics, Is.Empty); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(2));
        Assert.That(output.Emit(Stream.Null).Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    /// <summary>每个错误分区改变一个实际标准合同，中文说明的换行和源码注入也必须整体拒绝。</summary>
    private static IEnumerable<TestCaseData> InvalidSchemas()
    {
        yield return new TestCaseData("<NamespaceMetadata/>").SetName("NamespaceSchema_Empty");
        yield return new TestCaseData(Schema.Replace("<NamespaceMetadata>", "<NamespaceMetadata Extra='x'>", StringComparison.Ordinal)).SetName("NamespaceSchema_RootAttribute");
        yield return new TestCaseData(Schema.Replace("Name=\"NamespaceVersion\"", "Name=\"NamespaceUri\"", StringComparison.Ordinal)).SetName("NamespaceSchema_Duplicate");
        yield return new TestCaseData(Schema.Replace("Type=\"IdType\"", "Type=\"String\"", StringComparison.Ordinal)).SetName("NamespaceSchema_Type");
        yield return new TestCaseData(Schema.Replace("Rank=\"OneDimension\"", "Rank=\"Scalar\"", StringComparison.Ordinal)).SetName("NamespaceSchema_Rank");
        yield return new TestCaseData(Schema.Replace("Optional=\"false\"", "Optional=\"true\"", StringComparison.Ordinal)).SetName("NamespaceSchema_Required");
        yield return new TestCaseData(Schema.Replace("Description=\"本对象", "Extra='x' Description=\"本对象", StringComparison.Ordinal)).SetName("NamespaceSchema_Attribute");
        yield return new TestCaseData(Schema.Replace("本对象描述", "首行&#10;次行", StringComparison.Ordinal)).SetName("NamespaceSchema_Newline");
        yield return new TestCaseData(Schema.Replace("本对象描述", "首行&#x2028;次行", StringComparison.Ordinal)).SetName("NamespaceSchema_LineSeparator");
        yield return new TestCaseData(Schema.Replace("本对象描述", "首行&#x2029;次行", StringComparison.Ordinal)).SetName("NamespaceSchema_ParagraphSeparator");
        yield return new TestCaseData(Schema.Replace("</NamespaceMetadata>", "unexpected</NamespaceMetadata>", StringComparison.Ordinal)).SetName("NamespaceSchema_Text");
        yield return new TestCaseData(Schema.Replace("</NamespaceMetadata>", "<Unknown/></NamespaceMetadata>", StringComparison.Ordinal)).SetName("NamespaceSchema_UnknownElement");
        yield return new TestCaseData("<!DOCTYPE NamespaceMetadata [<!ENTITY value SYSTEM 'file:///not-readable'>]><NamespaceMetadata>&value;</NamespaceMetadata>").SetName("NamespaceSchema_ExternalEntity");
        yield return new TestCaseData("<NamespaceMetadata><Field").SetName("NamespaceSchema_Truncated");
    }

    /// <summary>非法输入仅有专用错误且没有部分输出，错误诊断不被普通编译失败伪装成验证通过。</summary>
    [TestCaseSource(nameof(InvalidSchemas))]
    public void InvalidNamespaceDeclarationsProduceOnlyTheDedicatedDiagnostic(string schema)
    {
        var result = Driver(schema).RunGenerators(CSharpCompilation.Create("InvalidNamespace", references: References)).GetRunResult();
        Assert.That(result.GeneratedTrees, Is.Empty); Assert.That(result.Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA066" }));
    }

    /// <summary>增量替换、修复、重复和删除均核对输出集合，不能继续使用上一轮有效目录。</summary>
    [Test]
    public void NamespaceInputRemovalDuplicationAndRepairDoNotReuseStaleFields()
    {
        var first = new GeneratorInput("NamespaceMetadata.xml", Schema);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaNamespaceMetadataGenerator().AsSourceGenerator() }, new[] { first });
        var compilation = CSharpCompilation.Create("NamespaceIncremental", references: References);
        driver = driver.RunGenerators(compilation); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(2));
        var bad = new GeneratorInput("NamespaceMetadata.xml", "<NamespaceMetadata/>");
        driver = driver.ReplaceAdditionalText(first, bad).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics.Single().Id, Is.EqualTo("TGUA066"));
        driver = driver.ReplaceAdditionalText(bad, first).RunGenerators(compilation); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(2));
        var duplicate = new GeneratorInput("other/NamespaceMetadata.xml", Schema);
        driver = driver.AddAdditionalTexts(ImmutableArray.Create<AdditionalText>(duplicate)).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics.Single().Id, Is.EqualTo("TGUA066"));
        driver = driver.RemoveAdditionalTexts(ImmutableArray.Create<AdditionalText>(duplicate, first)).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics, Is.Empty);
    }

    /// <summary>生成器只消费实际命名的AdditionalText，普通项目不会因为引用驱动而自动生成另一套标准模型。</summary>
    private static GeneratorDriver Driver(string schema) => CSharpGeneratorDriver.Create(new[] { new UaNamespaceMetadataGenerator().AsSourceGenerator() },
        new[] { new GeneratorInput("NamespaceMetadata.xml", schema) });
    /// <summary>缺失正式声明资源直接失败，不使用测试另写的后备标准合同。</summary>
    private static string ReadSchema()
    {
        using var stream = typeof(NamespaceMetadataGeneratorTests).Assembly.GetManifestResourceStream("NamespaceMetadata.xml")!;
        using var reader = new StreamReader(stream); return reader.ReadToEnd();
    }
}
