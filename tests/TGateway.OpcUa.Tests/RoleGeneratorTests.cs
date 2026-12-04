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

/// <summary>角色目录和八个客户端方法必须真正可编译；声明损坏或移除不能遗留上一代生成结果。</summary>
public sealed class RoleGeneratorTests
{
    /// <summary>测试包归档真实生产声明，避免另写一份只对测试成立的模型。</summary>
    private static readonly string Schema = ReadSchema();
    /// <summary>编译仅读取引用元数据，不通过反射执行生成类型。</summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>真实Roslyn编译同时消费完整目录和八个强类型入口，结构参数不能退化为字符串签名。</summary>
    [Test]
    public void GeneratedRoleCatalogAndAllEightClientMethodsCompile()
    {
        const string consumer = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using TGateway.OpcUa.Protocol;
            namespace TGateway.OpcUa;
            /// <summary>仅提供生成客户端的实际静态协作签名，测试不执行编译替身。</summary>
            public sealed partial class UaRoleClient
            {
                /// <summary>编译核对有序参数、输出数量与取消合同。</summary>
                private ValueTask<UaVariant[]> CallAsync(UaNodeId owner, UaNodeId method, UaVariant[] inputs, int count, CancellationToken token)
                    => ValueTask.FromResult(Array.Empty<UaVariant>());
                /// <summary>坏返回值仍须引用正式异常类型。</summary>
                private static UaException InvalidResponse() => new(UaStatusCodes.BadDecodingError, "Invalid role response.");
            }
            /// <summary>外部消费者以准确CLR类型调用全部生成入口。</summary>
            public static class Consumer
            {
                /// <summary>静态使用四套RoleSet方法及完整Owner目录。</summary>
                public static async Task Use(UaRoleClient client, CancellationToken token)
                {
                    var role = await client.AddRoleAsync("Reader", "urn:application", token);
                    await client.AddIdentityAsync(role, new IdentityMappingRuleType(), token);
                    await client.RemoveIdentityAsync(role, new IdentityMappingRuleType(), token);
                    await client.AddApplicationAsync(role, "urn:app", token);
                    await client.RemoveApplicationAsync(role, "urn:app", token);
                    await client.AddEndpointAsync(role, new EndpointType(), token);
                    await client.RemoveEndpointAsync(role, new EndpointType(), token);
                    await client.RemoveRoleAsync(role, token);
                    foreach (var method in UaRoleDeclarations.Methods)
                    {
                        _ = method.ServerDeclarationIds; _ = method.CapabilitiesDeclarationIds;
                        _ = method.Inputs; _ = method.Outputs;
                    }
                    foreach (var owner in UaRoleDeclarations.Owners) { _ = owner.Fields; _ = owner.Methods; _ = owner.Inputs; }
                    _ = UaRoleIds.ServerTypeServerCapabilities; _ = UaRoleIds.ServerTypeRoleSet;
                    _ = UaRoleIds.ServerCapabilitiesTypeRoleSet;
                }
            }
            """;
        var compilation = CSharpCompilation.Create("RoleConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = Driver(Schema).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        Assert.That(diagnostics, Is.Empty); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(3));
        Assert.That(output.Emit(Stream.Null).Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    /// <summary>每种坏输入只改变一个标准合同；报告名称使用固定分区而不包含原始XML或恶意文本。</summary>
    private static IEnumerable<TestCaseData> InvalidSchemas()
    {
        yield return new TestCaseData("<RoleModel/>").SetName("RoleSchema_Empty");
        yield return new TestCaseData(Schema.Replace("RoleSetType=", "Unknown=", StringComparison.Ordinal)).SetName("RoleSchema_MissingRootAttribute");
        yield return new TestCaseData(Schema.Replace("RoleSet=\"15606\"", "RoleSet=\"15607\"", StringComparison.Ordinal)).SetName("RoleSchema_DuplicateIdentity");
        yield return new TestCaseData(Schema.Replace("RoleSet=\"15606\"", "RoleSet=\"0\"", StringComparison.Ordinal)).SetName("RoleSchema_ZeroIdentity");
        yield return new TestCaseData(Schema.Replace("RoleSet=\"15606\"", "RoleSet=\"4294967296\"", StringComparison.Ordinal)).SetName("RoleSchema_IdentityOverflow");
        yield return new TestCaseData(Schema.Replace("Rank=\"OneDimension\"", "Rank=\"Scalar\"", StringComparison.Ordinal)).SetName("RoleSchema_FieldRank");
        yield return new TestCaseData(Schema.Replace("Optional=\"false\"", "Optional=\"true\"", StringComparison.Ordinal)).SetName("RoleSchema_FieldMandatory");
        yield return new TestCaseData(Schema.Replace("Writable=\"true\"", "Writable=\"false\"", StringComparison.Ordinal)).SetName("RoleSchema_FieldWritable");
        yield return new TestCaseData(Schema.Replace("Name=\"RoleName\"", "Name=\"NamespaceUri\"", StringComparison.Ordinal)).SetName("RoleSchema_ArgumentOrder");
        yield return new TestCaseData(Schema.Replace("Type=\"EndpointType\"", "Type=\"String\"", StringComparison.Ordinal)).SetName("RoleSchema_ArgumentType");
        yield return new TestCaseData(Schema.Replace("DeclarationIds=\"15997,15998,15999\"", "DeclarationIds=\"15997,15998\"", StringComparison.Ordinal)).SetName("RoleSchema_IncompleteMethodIds");
        yield return new TestCaseData(Schema.Replace("Name=\"Anonymous\"", "Name=\"Different\"", StringComparison.Ordinal)).SetName("RoleSchema_UnknownOwner");
        yield return new TestCaseData(Schema.Replace("Declaration=\"true\"", "Declaration=\"false\"", StringComparison.Ordinal)).SetName("RoleSchema_DeclarationFlag");
        yield return new TestCaseData(Schema.Replace("Reserved=\"true\"", "Reserved=\"false\"", StringComparison.Ordinal)).SetName("RoleSchema_ReservedFlag");
        yield return new TestCaseData(Schema.Replace("</RoleModel>", "<Unknown/></RoleModel>", StringComparison.Ordinal)).SetName("RoleSchema_UnknownElement");
        yield return new TestCaseData(Schema.Replace("</RoleModel>", "unexpected</RoleModel>", StringComparison.Ordinal)).SetName("RoleSchema_UnexpectedText");
        yield return new TestCaseData("<!DOCTYPE RoleModel [<!ENTITY x SYSTEM 'file:///not-readable'>]><RoleModel>&x;</RoleModel>").SetName("RoleSchema_ExternalEntity");
        yield return new TestCaseData("<RoleModel><Field").SetName("RoleSchema_Truncated");
    }

    /// <summary>非法声明只报告专用错误且不生成任何部分目录，普通编译失败不能冒充拒绝输入。</summary>
    [TestCaseSource(nameof(InvalidSchemas))]
    public void InvalidRoleDeclarationsProduceOnlyTheDedicatedDiagnostic(string schema)
    {
        var result = Driver(schema).RunGenerators(CSharpCompilation.Create("InvalidRole", references: References)).GetRunResult();
        Assert.That(result.GeneratedTrees, Is.Empty); Assert.That(result.Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA067" }));
    }

    /// <summary>同一个增量驱动经历损坏、修复、重复及删除，每步都核对实际输出，拒绝复用过期角色模型。</summary>
    [Test]
    public void RoleInputReplacementDuplicationRemovalAndRepairDoNotReuseStaleOutput()
    {
        var first = new GeneratorInput("RoleModel.xml", Schema); var bad = new GeneratorInput("RoleModel.xml", "<RoleModel/>");
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaRoleModelGenerator().AsSourceGenerator() }, new[] { first });
        var compilation = CSharpCompilation.Create("RoleIncremental", references: References);
        driver = driver.RunGenerators(compilation); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(3));
        driver = driver.ReplaceAdditionalText(first, bad).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics.Single().Id, Is.EqualTo("TGUA067"));
        driver = driver.ReplaceAdditionalText(bad, first).RunGenerators(compilation); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(3));
        var duplicate = new GeneratorInput("other/ROLEMODEL.XML", Schema);
        driver = driver.AddAdditionalTexts(ImmutableArray.Create<AdditionalText>(duplicate)).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics.Single().Id, Is.EqualTo("TGUA067"));
        driver = driver.RemoveAdditionalTexts(ImmutableArray.Create<AdditionalText>(duplicate, first)).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics, Is.Empty);
    }

    /// <summary>生成器只读取具名AdditionalText，普通引用不会隐式生成第二份标准角色类型。</summary>
    private static GeneratorDriver Driver(string schema) => CSharpGeneratorDriver.Create(new[] { new UaRoleModelGenerator().AsSourceGenerator() },
        new[] { new GeneratorInput("RoleModel.xml", schema) });
    /// <summary>资源缺失直接失败，不能以本地另一份测试模型作为后备。</summary>
    private static string ReadSchema()
    {
        using var stream = typeof(RoleGeneratorTests).Assembly.GetManifestResourceStream("RoleModel.xml")!;
        using var reader = new StreamReader(stream); return reader.ReadToEnd();
    }
}
