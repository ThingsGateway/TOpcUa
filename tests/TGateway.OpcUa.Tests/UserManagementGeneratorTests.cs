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

/// <summary>真实Roslyn编译核对源生成目录及四个客户端入口，并验证坏声明与增量换代不会留下旧输出。</summary>
public sealed class UserManagementGeneratorTests
{
    /// <summary>测试消费生产AdditionalFile原文，不另造一份只为测试成立的标准声明。</summary>
    private static readonly string Schema = ReadSchema();
    /// <summary>编译仅借用正式程序集元数据，不反射执行业务或生成代码。</summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>四方法完整选择位和准确CLR参数必须可静态编译，目录中的属性/参数类型也同时参与编译。</summary>
    [Test]
    public void GeneratedUserCatalogAndAllFourClientMethodsCompileAgainstThePublicProtocolTypes()
    {
        const string consumer = """
            using System.Threading;
            using System.Threading.Tasks;
            using TGateway.OpcUa.Protocol;
            namespace TGateway.OpcUa;
            /// <summary>生成目录协作合同以编译静态检查，不执行测试替身。</summary>
            internal readonly record struct UaUserManagementField(string Name, UaNodeId DeclarationId, UaNodeId InstanceId, UaNodeId DataType, int Rank, bool Optional);
            /// <summary>方法目录必须保留三组身份及完整输入。</summary>
            internal readonly record struct UaUserManagementMethod(string Name, UaNodeId TypeId, UaNodeId InputTypeId, UaNodeId DeclarationId,
                UaNodeId InputDeclarationId, UaNodeId InstanceId, UaNodeId InputInstanceId, Argument[] Inputs);
            /// <summary>手写协作方法与生成代码共享同一静态类型。</summary>
            public sealed partial class UaUserManagementClient
            {
                /// <summary>不产生动态代码的正式协作签名。</summary>
                private ValueTask CallAsync(UaUserManagementMethod method, UaVariant[] inputs, CancellationToken token) => default;
            }
            /// <summary>外部使用方必须能用准确标准参数调用所有方法。</summary>
            public static class Consumer
            {
                /// <summary>消费完整标准目录，方法不能退化为object或反射分派。</summary>
                public static async Task Use(UaUserManagementClient client, CancellationToken token)
                {
                    await client.AddUserAsync("operator", "Initial123!", UserConfigurationMask.MustChangePassword, "description", token);
                    await client.ModifyUserAsync("operator", false, null, true, UserConfigurationMask.Disabled, false, null, token);
                    await client.ChangePasswordAsync("Initial123!", "Changed456!", token);
                    await client.RemoveUserAsync("operator", token);
                    _ = UaUserManagementIds.ConfigurationId;
                    foreach (var field in UaUserManagementDeclarations.Fields) { _ = field.DataType; _ = field.Optional; }
                    foreach (var method in UaUserManagementDeclarations.Methods) { _ = method.Inputs; _ = method.InputTypeId; }
                }
            }
            """;
        var compilation = CSharpCompilation.Create("UserConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = Driver(Schema).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        Assert.That(diagnostics, Is.Empty); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(3));
        Assert.That(output.Emit(Stream.Null).Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    /// <summary>覆盖来源身份、字段线形状、方法顺序、扩展文本和XML安全边界，每项拥有稳定测试身份。</summary>
    private static IEnumerable<TestCaseData> InvalidSchemas()
    {
        yield return new TestCaseData("<UserManagement/>").SetName("UserManagementSchema_Empty");
        yield return new TestCaseData(Schema.Replace("TypeId=\"24264\"", "Unknown=\"24264\"", StringComparison.Ordinal)).SetName("UserManagementSchema_MissingRootAttribute");
        yield return new TestCaseData(Schema.Replace("InstanceId=\"24290\"", "InstanceId=\"24264\"", StringComparison.Ordinal)).SetName("UserManagementSchema_DuplicateIdentity");
        yield return new TestCaseData(Schema.Replace("InstanceId=\"24290\"", "InstanceId=\"0\"", StringComparison.Ordinal)).SetName("UserManagementSchema_ZeroIdentity");
        yield return new TestCaseData(Schema.Replace("InstanceId=\"24290\"", "InstanceId=\"4294967296\"", StringComparison.Ordinal)).SetName("UserManagementSchema_OverflowIdentity");
        yield return new TestCaseData(Schema.Replace("Rank=\"OneDimension\"", "Rank=\"Scalar\"", StringComparison.Ordinal)).SetName("UserManagementSchema_FieldRank");
        yield return new TestCaseData(Schema.Replace("Optional=\"false\"", "Optional=\"true\"", StringComparison.Ordinal)).SetName("UserManagementSchema_FieldMandatory");
        yield return new TestCaseData(Schema.Replace("Name=\"ModifyPassword\"", "Name=\"ModifyDescription\"", StringComparison.Ordinal)).SetName("UserManagementSchema_ArgumentOrder");
        yield return new TestCaseData(Schema.Replace("Type=\"Boolean\"", "Type=\"String\"", StringComparison.Ordinal)).SetName("UserManagementSchema_ArgumentType");
        yield return new TestCaseData(Schema.Replace("<Input Name=\"UserName\" Type=\"String\" />", string.Empty, StringComparison.Ordinal)).SetName("UserManagementSchema_MissingArgument");
        yield return new TestCaseData(Schema.Replace("InputInstanceId=\"24305\"", "InputInstanceId=\"24305\" Extra=\"true\"", StringComparison.Ordinal)).SetName("UserManagementSchema_UnknownAttribute");
        yield return new TestCaseData(Schema.Replace("</UserManagement>", "<Unknown/></UserManagement>", StringComparison.Ordinal)).SetName("UserManagementSchema_UnknownElement");
        yield return new TestCaseData(Schema.Replace("</UserManagement>", "unexpected</UserManagement>", StringComparison.Ordinal)).SetName("UserManagementSchema_Text");
        yield return new TestCaseData("<!DOCTYPE UserManagement [<!ENTITY x SYSTEM 'file:///not-readable'>]><UserManagement>&x;</UserManagement>").SetName("UserManagementSchema_ExternalEntity");
        yield return new TestCaseData("<UserManagement><Field").SetName("UserManagementSchema_Truncated");
    }

    /// <summary>只有专用TGUA068算作有效拒绝，崩溃诊断或部分输出不能替代完整输入验证。</summary>
    [TestCaseSource(nameof(InvalidSchemas))]
    public void InvalidDeclarationsProduceOnlyTheDedicatedUserManagementDiagnostic(string schema)
    {
        var result = Driver(schema).RunGenerators(CSharpCompilation.Create("InvalidUsers", references: References)).GetRunResult();
        Assert.That(result.GeneratedTrees, Is.Empty); Assert.That(result.Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA068" }));
    }

    /// <summary>同一增量驱动依次经历坏输入、修复、重复和删除，每次都核对新的实际输出。</summary>
    [Test]
    public void ReplacementRepairDuplicationAndRemovalNeverReuseStaleUserManagementOutput()
    {
        var first = new GeneratorInput("UserManagement.xml", Schema); var bad = new GeneratorInput("UserManagement.xml", "<UserManagement/>");
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaUserManagementGenerator().AsSourceGenerator() }, new[] { first });
        var compilation = CSharpCompilation.Create("IncrementalUsers", references: References);
        driver = driver.RunGenerators(compilation); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(3));
        driver = driver.ReplaceAdditionalText(first, bad).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics.Single().Id, Is.EqualTo("TGUA068"));
        driver = driver.ReplaceAdditionalText(bad, first).RunGenerators(compilation); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(3));
        var duplicate = new GeneratorInput("other/USERMANAGEMENT.XML", Schema);
        driver = driver.AddAdditionalTexts(ImmutableArray.Create<AdditionalText>(duplicate)).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics.Single().Id, Is.EqualTo("TGUA068"));
        driver = driver.RemoveAdditionalTexts(ImmutableArray.Create<AdditionalText>(first, duplicate)).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics, Is.Empty);
    }

    /// <summary>具名声明之外不隐式生成第二份模型或客户端类型。</summary>
    private static GeneratorDriver Driver(string schema) => CSharpGeneratorDriver.Create(new[] { new UaUserManagementGenerator().AsSourceGenerator() }, new[] { new GeneratorInput("UserManagement.xml", schema) });
    /// <summary>资源缺失直接使测试失败，不回退到另一份手写标准声明。</summary>
    private static string ReadSchema()
    {
        using var stream = typeof(UserManagementGeneratorTests).Assembly.GetManifestResourceStream("UserManagement.xml")!;
        using var reader = new StreamReader(stream); return reader.ReadToEnd();
    }
}
