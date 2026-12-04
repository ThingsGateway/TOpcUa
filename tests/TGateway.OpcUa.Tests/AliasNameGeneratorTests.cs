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
/// Part17声明通过真实Roslyn编译生成的客户端和模型；错误或删除的增量输入不得留下旧方法。
/// </summary>
public sealed class AliasNameGeneratorTests
{
    /// <summary>
    /// 嵌入实际生产声明，测试不依赖仓库工作目录，也不另维护一份容易漂移的合法合同。
    /// </summary>
    private static readonly string Schema = ReadSchema();

    /// <summary>
    /// 仅获取只读编译引用，不通过反射执行任何业务或生成成员。
    /// </summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>
    /// 普通消费者编译全部四入口、静态方法元数据和占位绑定，不能只用源码包含名称证明可调用。
    /// </summary>
    [Test]
    public void GeneratedClientAndStandardCatalogCompileForAnOrdinaryConsumer()
    {
        const string consumer = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using TGateway.OpcUa.Protocol;
            namespace TGateway.OpcUa;
            /// <summary>提供与生产相同的共享调用边界以编译实际生成入口。</summary>
            public sealed partial class UaAliasNamesClient
            {
                /// <summary>仅供编译的服务边界，不执行任何反射或业务成员。</summary>
                private ValueTask<UaVariant> CallAsync(UaNodeId category, UaNodeId method, UaVariant[] inputs, CancellationToken token) => default;
                /// <summary>编译检查强类型结构输出的约束。</summary>
                private static T[] Structures<T>(UaVariant value) where T : class, IUaEncodable => Array.Empty<T>();
                /// <summary>编译检查状态仍为标准UInt32。</summary>
                private static uint[] Statuses(UaVariant value) => Array.Empty<uint>();
                /// <summary>生成入口共享明确的解码失败。</summary>
                private static UaException InvalidResponse() => new(UaStatusCodes.BadDecodingError, "Invalid response.");
                /// <summary>全部四方法与模型目录均须能被真实消费者绑定。</summary>
                public async Task Consume(UaNodeId category)
                {
                    AliasNameDataType[] simple = await FindAliasAsync(category, "%", default);
                    AliasNameVerboseDataType[] verbose = await FindAliasVerboseAsync(category, "%", default);
                    uint[] added = await AddAliasesToCategoryAsync(category, new[] { "name" }, new[] { new UaExpandedNodeId(category) }, Array.Empty<string>(), UaNodeIds.AliasFor);
                    uint[] deleted = await DeleteAliasesFromCategoryAsync(category, new[] { "name" }, new[] { new UaExpandedNodeId(category) });
                    foreach (var declaration in UaAliasDeclarations.Methods) _ = declaration.Inputs.Length;
                    foreach (var declaration in UaAliasDeclarations.Categories) _ = declaration.Methods.Length;
                    foreach (var declaration in UaAliasDeclarations.PlaceholderMethods) _ = declaration.DeclarationId;
                }
            }
            """;
        var compilation = CSharpCompilation.Create("AliasConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = Driver(Schema).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        Assert.That(diagnostics, Is.Empty); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(2));
        Assert.That(output.Emit(Stream.Null).Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    /// <summary>
    /// 每种非法声明代表一个可导致错误线签名或源码注入的独立分区，报告使用稳定名称。
    /// </summary>
    private static IEnumerable<TestCaseData> InvalidSchemas()
    {
        yield return new TestCaseData("<AliasNames/>").SetName("AliasSchema_Empty");
        yield return new TestCaseData(Schema.Replace("<AliasNames>", "<AliasNames Extra='x'>", StringComparison.Ordinal)).SetName("AliasSchema_RootAttribute");
        yield return new TestCaseData(Schema.Replace("Name=\"FindAliasVerbose\"", "Name=\"FindAlias\"", StringComparison.Ordinal)).SetName("AliasSchema_DuplicateMethod");
        yield return new TestCaseData(Schema.Replace("Result=\"AliasNameDataType\"", "Result=\"StatusCode\"", StringComparison.Ordinal)).SetName("AliasSchema_WrongResult");
        yield return new TestCaseData(Schema.Replace("Name=\"ReferenceTypeFilter\"", "Name=\"WrongName\"", StringComparison.Ordinal)).SetName("AliasSchema_ParameterName");
        yield return new TestCaseData(Schema.Replace("Type=\"ExpandedNodeId\"", "Type=\"String\"", StringComparison.Ordinal)).SetName("AliasSchema_ParameterType");
        yield return new TestCaseData(Schema.Replace("Name=\"AliasNames\" Type=\"String\" Rank=\"OneDimension\"", "Name=\"AliasNames\" Type=\"String\" Rank=\"Scalar\"", StringComparison.Ordinal)).SetName("AliasSchema_ParameterRank");
        yield return new TestCaseData(Schema.Replace("<Category Name=\"Topics\" Parent=\"Aliases\" />", "", StringComparison.Ordinal)).SetName("AliasSchema_MissingCategory");
        yield return new TestCaseData(Schema.Replace("Name=\"Topics\"", "Name=\"TagVariables\"", StringComparison.Ordinal)).SetName("AliasSchema_DuplicateCategory");
        yield return new TestCaseData(Schema.Replace("Name=\"Topics\" Parent=\"Aliases\"", "Name=\"Topics\" Parent=\"ObjectsFolder\"", StringComparison.Ordinal)).SetName("AliasSchema_CategoryParent");
        yield return new TestCaseData(Schema.Replace("</AliasNames>", "<Unknown/></AliasNames>", StringComparison.Ordinal)).SetName("AliasSchema_UnknownDeclaration");
        yield return new TestCaseData(Schema.Replace("</AliasNames>", "unexpected</AliasNames>", StringComparison.Ordinal)).SetName("AliasSchema_Text");
        yield return new TestCaseData(Schema.Replace("Description=\"递归", "Extra='x' Description=\"递归", StringComparison.Ordinal)).SetName("AliasSchema_UnknownAttribute");
        yield return new TestCaseData(Schema.Replace("Name=\"FindAlias\"", "Name=\"x&#34;;throw new Exception()\"", StringComparison.Ordinal)).SetName("AliasSchema_IdentifierInjection");
        yield return new TestCaseData(Schema.Replace("递归查找名称", "首行&#10;次行", StringComparison.Ordinal)).SetName("AliasSchema_DescriptionNewline");
        yield return new TestCaseData(Schema.Replace("递归查找名称", "首行&#x2028;次行", StringComparison.Ordinal)).SetName("AliasSchema_DescriptionLineSeparator");
        yield return new TestCaseData(Schema.Replace("递归查找名称", "首行&#x2029;次行", StringComparison.Ordinal)).SetName("AliasSchema_DescriptionParagraphSeparator");
        yield return new TestCaseData("<!DOCTYPE AliasNames [<!ENTITY probe SYSTEM 'file:///not-readable'>]><AliasNames>&probe;</AliasNames>").SetName("AliasSchema_ExternalEntity");
        yield return new TestCaseData("<AliasNames><Method").SetName("AliasSchema_Truncated");
    }

    /// <summary>
    /// 整份声明拒绝时两个输出都必须消失，不能留下可编译却签名错误的半份客户端。
    /// </summary>
    [TestCaseSource(nameof(InvalidSchemas))]
    public void InvalidDeclarationsProduceOnlyTheDedicatedDiagnostic(string schema)
    {
        var result = Driver(schema).RunGenerators(CSharpCompilation.Create("InvalidAliases", references: References)).GetRunResult();
        Assert.That(result.GeneratedTrees, Is.Empty); Assert.That(result.Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA065" }));
    }

    /// <summary>
    /// 重复输入不依赖枚举顺序，删除输入和坏输入不复用上一轮合法输出，修复后能重新生成。
    /// </summary>
    [Test]
    public void DuplicateRemovedAndRepairedInputsNeverReuseAStaleContract()
    {
        var first = new GeneratorInput("AliasNames.xml", Schema);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaAliasNamesGenerator().AsSourceGenerator() }, new[] { first });
        var compilation = CSharpCompilation.Create("AliasIncremental", references: References);
        driver = driver.RunGenerators(compilation); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(2));
        var invalid = new GeneratorInput("AliasNames.xml", "<AliasNames/>");
        driver = driver.ReplaceAdditionalText(first, invalid).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty);
        Assert.That(driver.GetRunResult().Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA065" }));
        driver = driver.ReplaceAdditionalText(invalid, first).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(2)); Assert.That(driver.GetRunResult().Diagnostics, Is.Empty);
        var second = new GeneratorInput("other/AliasNames.xml", Schema);
        driver = driver.AddAdditionalTexts(System.Collections.Immutable.ImmutableArray.Create<AdditionalText>(second)).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty);
        Assert.That(driver.GetRunResult().Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA065" }));
        driver = driver.RemoveAdditionalTexts(System.Collections.Immutable.ImmutableArray.Create<AdditionalText>(first, second)).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics, Is.Empty);
    }

    /// <summary>
    /// 每个非法声明用独立增量状态，跨用例不得共享上一次输出。
    /// </summary>
    private static GeneratorDriver Driver(string schema) => CSharpGeneratorDriver.Create(new[] { new UaAliasNamesGenerator().AsSourceGenerator() }, new[] { new GeneratorInput("AliasNames.xml", schema) });

    /// <summary>
    /// 嵌入资源随测试运行包归档，原始标准输入缺失时直接失败而不使用硬编码后备。
    /// </summary>
    private static string ReadSchema()
    {
        using var stream = typeof(AliasNameGeneratorTests).Assembly.GetManifestResourceStream("AliasNames.xml")!;
        using var reader = new StreamReader(stream); return reader.ReadToEnd();
    }
}
