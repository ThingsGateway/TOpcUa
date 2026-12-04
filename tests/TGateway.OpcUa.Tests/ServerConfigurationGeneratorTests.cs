using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>真实Roslyn编译核对完整配置入口，坏声明、重复和删除不得留下旧的生成合同。</summary>
public sealed class ServerConfigurationGeneratorTests
{
    /// <summary>与生产相同的AdditionalFile作为唯一声明来源，不在测试另造成功合同。</summary>
    private static readonly string Schema = ReadSchema();
    /// <summary>静态编译引用当前协议程序集，只读取元数据且不反射执行生成的业务。</summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>独立消费者逐项调用完整参数，证明生成API、目录及手写协作者具有相同静态合同。</summary>
    [Test]
    public void GeneratedConfigurationAndAllMethodsCompileForAnIndependentConsumer()
    {
        const string consumer = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using TGateway.OpcUa.Protocol;
            namespace TGateway.OpcUa;
            /// <summary>生成字段的静态协作合同。</summary>
            internal readonly record struct UaServerConfigurationField(string Name, UaNodeId DeclarationId, UaNodeId InstanceId, Argument Argument, bool Optional);
            /// <summary>事务诊断的三个布局在消费者中也具有静态字段类型。</summary>
            internal readonly record struct UaServerConfigurationDiagnosticLayout(string Name, UaNodeId Id, UaServerConfigurationField[] Fields);
            /// <summary>组方法的静态所有者和输出合同。</summary>
            internal readonly record struct UaServerConfigurationGroupRejectedMethod(string Name, UaNodeId Owner, UaNodeId MethodId, UaNodeId OutputId, Argument[] Outputs);
            /// <summary>生成方法的完整输入输出和身份合同。</summary>
            internal readonly record struct UaServerConfigurationMethod(string Name, UaNodeId TypeId, UaNodeId InputTypeId, UaNodeId OutputTypeId, UaNodeId DeclarationId, UaNodeId InputDeclarationId, UaNodeId OutputDeclarationId,
                UaNodeId InstanceId, UaNodeId InputInstanceId, UaNodeId OutputInstanceId, Argument[] Inputs, Argument[] Outputs, bool Encrypted);
            /// <summary>与正式客户端相同的静态入口，不提供动态执行。</summary>
            public sealed partial class UaServerConfigurationClient
            {
                /// <summary>生成入口消费的手写发送边界。</summary>
                private ValueTask<UaVariant[]> CallAsync(UaServerConfigurationMethod method, UaVariant[] input, CancellationToken token) => default;
                /// <summary>坏响应仍由手写客户端统一拒绝。</summary>
                private static Exception InvalidResponse() => new InvalidOperationException();
            }
            /// <summary>消费者不能依靠反射调用缺失或错误签名的方法。</summary>
            public static class Consumer
            {
                /// <summary>完整方法及标准身份共同进入编译检查。</summary>
                public static async Task Use(UaServerConfigurationClient client, CancellationToken token)
                {
                    bool changed = await client.UpdateCertificateAsync(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, null, null, null, null, token);
                    byte[] request = await client.CreateSigningRequestAsync(default, default, null, false, null, token);
                    await client.ApplyChangesAsync(token);
                    byte[][] rejected = await client.GetRejectedListAsync(token);
                    UaConfiguredCertificates certificates = await client.GetCertificatesAsync(default, token);
                    await client.CancelChangesAsync(token);
                    await client.ResetToServerDefaultsAsync(token);
                    byte[] created = await client.CreateSelfSignedCertificateAsync(default, default, null, new[] { "localhost" }, null, 0, 0, token);
                    await client.DeleteCertificateAsync(default, default, token);
                    foreach (var field in UaServerConfigurationDeclarations.Fields) _ = field.Argument;
                    foreach (var group in UaServerConfigurationDeclarations.GroupRejected) _ = group.Outputs;
                    UaNodeId userGroup = UaServerConfigurationIds.DefaultUserTokenGroup;
                    UaNodeId userPurpose = UaServerConfigurationIds.UserCertificateType;
                    UaNodeId userRejected = UaServerConfigurationIds.UserInstanceGetRejectedListId;
                    UaNodeId httpsGroup = UaServerConfigurationIds.DefaultHttpsGroup;
                    UaNodeId httpsPurpose = UaServerConfigurationIds.HttpsCertificateType;
                    UaNodeId httpsRejected = UaServerConfigurationIds.HttpsInstanceGetRejectedListId;
                }
            }
            """;
        var compilation = CSharpCompilation.Create("ConfigurationConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = Driver(Schema).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        Assert.That(diagnostics, Is.Empty); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(3));
        Assert.That(output.Emit(Stream.Null).Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    /// <summary>每个坏分区必须产生专用诊断，不能由生成代码的编译失败间接发现缺项。</summary>
    [TestCase("missing-identifier")]
    [TestCase("extra-identifier")]
    [TestCase("renamed-identifier")]
    [TestCase("duplicate-identity")]
    [TestCase("zero-identity")]
    [TestCase("field-array")]
    [TestCase("missing-method")]
    [TestCase("argument-order")]
    [TestCase("missing-diagnostics")]
    [TestCase("diagnostics-field")]
    [TestCase("missing-group-method")]
    [TestCase("group-owner")]
    [TestCase("group-duplicate")]
    [TestCase("group-output")]
    [TestCase("missing-user-group")]
    [TestCase("missing-user-purpose")]
    [TestCase("missing-https-group")]
    [TestCase("missing-https-purpose")]
    [TestCase("field-optionality")]
    [TestCase("unknown-attribute")]
    [TestCase("unexpected-text")]
    [TestCase("external-entity")]
    public void InvalidConfigurationDeclarationHasOnlyTheDedicatedDiagnostic(string fault)
    {
        var root = XElement.Parse(Schema); var method = root.Elements("Method").First();
        switch (fault)
        {
            case "missing-identifier": root.Elements("Identifier").First().Remove(); break;
            case "extra-identifier": root.Add(new XElement("Identifier", new XAttribute("Name", "Extra"), new XAttribute("Value", uint.MaxValue))); break;
            case "renamed-identifier": root.Elements("Identifier").First().SetAttributeValue("Name", "Renamed"); break;
            case "duplicate-identity": root.SetAttributeValue("InstanceId", root.Attribute("TypeId")!.Value); break;
            case "zero-identity": root.SetAttributeValue("InstanceId", "0"); break;
            case "field-array": root.Elements("Field").First().SetAttributeValue("Array", "false"); break;
            case "missing-method": method.Remove(); break;
            case "argument-order": method.Elements("Input").First().SetAttributeValue("Name", "CertificateTypeId"); break;
            case "missing-diagnostics": root.Elements("Diagnostics").Last().Remove(); break;
            case "diagnostics-field": root.Elements("Diagnostics").Last().Attribute("Errors")!.Remove(); break;
            case "missing-group-method": root.Elements("GroupRejected").Last().Remove(); break;
            case "group-owner": root.Elements("GroupRejected").Last().SetAttributeValue("Owner", "InstanceId"); break;
            case "group-duplicate": root.Elements("GroupRejected").Last().SetAttributeValue("MethodId", root.Elements("GroupRejected").First().Attribute("MethodId")!.Value); break;
            case "group-output": root.Elements("GroupRejected").Last().Attribute("OutputId")!.Remove(); break;
            case "missing-user-group": root.Elements("Identifier").Single(item => item.Attribute("Name")!.Value == "DefaultUserTokenGroup").Remove(); break;
            case "missing-user-purpose": root.Elements("Identifier").Single(item => item.Attribute("Name")!.Value == "UserCertificateType").Remove(); break;
            case "missing-https-group": root.Elements("Identifier").Single(item => item.Attribute("Name")!.Value == "DefaultHttpsGroup").Remove(); break;
            case "missing-https-purpose": root.Elements("Identifier").Single(item => item.Attribute("Name")!.Value == "HttpsCertificateType").Remove(); break;
            case "field-optionality": root.Elements("Field").First().SetAttributeValue("Optional", "true"); break;
            case "unknown-attribute": method.SetAttributeValue("Extra", "true"); break;
            case "unexpected-text": root.Add(new XText("unexpected")); break;
            case "external-entity": break;
            default: throw new InvalidOperationException("Unknown configuration schema test.");
        }
        var schema = fault == "external-entity" ? "<!DOCTYPE ServerConfiguration [<!ENTITY x SYSTEM 'file:///not-readable'>]><ServerConfiguration>&x;</ServerConfiguration>" : root.ToString();
        var result = Driver(schema).RunGenerators(CSharpCompilation.Create("InvalidConfiguration", references: References)).GetRunResult();
        Assert.That(result.GeneratedTrees, Is.Empty); Assert.That(result.Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA069" }));
    }

    /// <summary>同一增量实例经历替换、修复、重复和删除，全部新输出均由当前输入决定。</summary>
    [Test]
    public void ConfigurationReplacementRepairDuplicationAndRemovalNeverReuseStaleOutput()
    {
        var first = new GeneratorInput("ServerConfiguration.xml", Schema); var bad = new GeneratorInput("ServerConfiguration.xml", "<ServerConfiguration/>");
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaServerConfigurationGenerator().AsSourceGenerator() }, new[] { first });
        var compilation = CSharpCompilation.Create("IncrementalConfiguration", references: References);
        driver = driver.RunGenerators(compilation); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(3));
        driver = driver.ReplaceAdditionalText(first, bad).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics.Single().Id, Is.EqualTo("TGUA069"));
        driver = driver.ReplaceAdditionalText(bad, first).RunGenerators(compilation); Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(3));
        var duplicate = new GeneratorInput("other/SERVERCONFIGURATION.XML", Schema);
        driver = driver.AddAdditionalTexts(ImmutableArray.Create<AdditionalText>(duplicate)).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics.Single().Id, Is.EqualTo("TGUA069"));
        driver = driver.RemoveAdditionalTexts(ImmutableArray.Create<AdditionalText>(first, duplicate)).RunGenerators(compilation);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty); Assert.That(driver.GetRunResult().Diagnostics, Is.Empty);
    }

    /// <summary>真实生产生成器只接收该文件，不额外执行其它模型生成器掩盖诊断。</summary>
    private static GeneratorDriver Driver(string schema) => CSharpGeneratorDriver.Create(new[] { new UaServerConfigurationGenerator().AsSourceGenerator() },
        new[] { new GeneratorInput("ServerConfiguration.xml", schema) });
    /// <summary>资源必须存在，失败不回退到当前目录的另一份声明。</summary>
    private static string ReadSchema()
    {
        using var stream = typeof(ServerConfigurationGeneratorTests).Assembly.GetManifestResourceStream("ServerConfiguration.xml")!;
        using var reader = new StreamReader(stream); return reader.ReadToEnd();
    }
}
