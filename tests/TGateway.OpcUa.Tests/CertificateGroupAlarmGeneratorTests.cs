using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>标准告警布局必须整体生成，列错位、路径破坏或重复身份均不得产出部分模型。</summary>
public sealed class CertificateGroupAlarmGeneratorTests
{
    /// <summary>真实模型产生十级双告警和全部具名身份，完整路径不能在生成阶段丢失。</summary>
    [Test]
    public void CompleteManifestGeneratesAllLayoutsAndNamedIdentitiesDeterministically()
    {
        var first = Run(Schema()); var second = Run(Schema());
        Assert.That(first.Diagnostics, Is.Empty); Assert.That(first.GeneratedTrees, Has.Length.EqualTo(2));
        Assert.That(first.GeneratedTrees.Select(tree => tree.ToString()), Is.EqualTo(second.GeneratedTrees.Select(tree => tree.ToString())));
        var identities = first.GeneratedTrees.Single(tree => tree.FilePath.EndsWith("UaCertificateGroupAlarmIds.g.cs", StringComparison.Ordinal)).ToString();
        Assert.That(identities.Split("public static readonly UaNodeId", StringSplitOptions.None), Has.Length.EqualTo(3311));
        Assert.That(identities, Does.Contain("ApplicationCertificateExpiredExpirationLimit"));
        Assert.That(identities, Does.Contain("UserTrustListOutOfDateGetGroupMembershipsOutputArguments"));
    }

    /// <summary>每个负例破坏不同不变量，诊断必须唯一且两个生成输出都为空。</summary>
    [TestCase("DuplicateId")]
    [TestCase("MissingLayout")]
    [TestCase("WrongOwner")]
    [TestCase("WrongKind")]
    [TestCase("MissingMember")]
    [TestCase("MissingParent")]
    [TestCase("WrongColumns")]
    [TestCase("DuplicateSymbol")]
    public void InvalidManifestNeverGeneratesAPartialDirectory(string fault)
    {
        var root = XElement.Parse(Schema()); var alarm = root.Elements("Alarm").First(); var nodes = alarm.Elements("Node").ToArray();
        switch (fault)
        {
            case "DuplicateId": nodes[1].SetAttributeValue("Ids", nodes[0].Attribute("Ids")!.Value); break;
            case "MissingLayout": root.Elements("Layout").First().Remove(); break;
            case "WrongOwner": root.Elements("Layout").First().SetAttributeValue("Owner", "DefaultHttpsGroup"); break;
            case "WrongKind": nodes[1].SetAttributeValue("Class", "ObjectType"); break;
            case "MissingMember": nodes.Single(node => (string?)node.Attribute("Path") == "ExpirationLimit").Remove(); break;
            case "MissingParent": nodes.Single(node => (string?)node.Attribute("Path") == "EnabledState").SetAttributeValue("Path", "Unrelated"); break;
            case "WrongColumns": nodes[1].SetAttributeValue("Ids", "1,2"); break;
            case "DuplicateSymbol": nodes.Single(node => (string?)node.Attribute("Path") == "LocalTime").SetAttributeValue("Path", "EnabledStateId"); break;
        }
        var result = Run(root.ToString());
        Assert.That(result.Diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "TGUA072" })); Assert.That(result.GeneratedTrees, Is.Empty);
    }

    /// <summary>DTD禁止外部实体，多个清单也不能任意选择一份继续生成。</summary>
    [Test]
    public void ExternalEntitiesAndDuplicateInputsAreRejected()
    {
        var external = Run("<!DOCTYPE CertificateGroupAlarms [<!ENTITY x SYSTEM 'file:///not-allowed'>]><CertificateGroupAlarms>&x;</CertificateGroupAlarms>");
        Assert.That(external.GeneratedTrees, Is.Empty); Assert.That(external.Diagnostics.Single().Id, Is.EqualTo("TGUA072"));
        var duplicate = CSharpGeneratorDriver.Create(new[] { new UaCertificateGroupAlarmGenerator().AsSourceGenerator() }, new[] {
            new GeneratorInput("a/CertificateGroupAlarms.xml", Schema()), new GeneratorInput("b/CertificateGroupAlarms.xml", Schema()) })
            .RunGenerators(CSharpCompilation.Create("DuplicateAlarmManifest")).GetRunResult();
        Assert.That(duplicate.GeneratedTrees, Is.Empty); Assert.That(duplicate.Diagnostics.Single().Id, Is.EqualTo("TGUA072"));
    }

    /// <summary>独立驱动器只执行本生成器，其他生成器不能掩盖此清单的错误。</summary>
    private static GeneratorDriverRunResult Run(string schema) => CSharpGeneratorDriver.Create(new[] { new UaCertificateGroupAlarmGenerator().AsSourceGenerator() },
        new[] { new GeneratorInput("CertificateGroupAlarms.xml", schema) }).RunGenerators(CSharpCompilation.Create("AlarmManifestConsumer")).GetRunResult();
    /// <summary>生产清单以嵌入资源进入测试，避免读取工作目录中的过时副本。</summary>
    private static string Schema()
    {
        using var stream = typeof(CertificateGroupAlarmGeneratorTests).Assembly.GetManifestResourceStream("CertificateGroupAlarms.xml")!;
        using var reader = new StreamReader(stream); return reader.ReadToEnd();
    }
}
