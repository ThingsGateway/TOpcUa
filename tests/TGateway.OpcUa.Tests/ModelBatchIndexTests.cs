using System;
using System.Linq;
using System.Text;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>批次索引保持跨模型身份和增量重建语义，宽批次不会逐模型重复建立完整类型目录。</summary>
[NonParallelizable]
public sealed class ModelBatchIndexTests
{
    /// <summary>真实生成全部64个互相依赖的模型，计量仅包含生成阶段并保留必要源码输出。</summary>
    [Test]
    public void WideBatchKeepsCompleteOutputWithinAllocationBudget()
    {
        var inputs = Enumerable.Range(0, 64).Select(static index => Input(index, 8)).ToArray();
        var compilation = CSharpCompilation.Create("BatchIndexBudget",
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        _ = Generate(compilation, inputs);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = Generate(compilation, inputs);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(result.Diagnostics, Is.Empty);
        var sources = result.Results.Single().GeneratedSources;
        Assert.That(sources, Has.Length.EqualTo(inputs.Length));
        Assert.That(sources.Select(static source => source.HintName), Is.Unique);
        for (var index = 0; index < sources.Length; index++)
        {
            Assert.That(sources[index].HintName, Is.EqualTo(index + ".Model" + index + "Model.g.cs"));
            Assert.That(sources[index].SourceText.ToString(), Does.Contain("EncodeType7"));
        }
        Assert.That(allocated, Is.LessThanOrEqualTo(50L * 1024 * 1024));
    }

    /// <summary>同一驱动中修改根模型后，跨文件的子类型闭包重新计算，不沿用前一批状态。</summary>
    [Test]
    public void ReplacedRootRebuildsTransitiveSubtypeRequirements()
    {
        var inputs = Enumerable.Range(0, 3).Select(static index => Input(index, 1)).ToArray();
        var original = inputs[0];
        inputs[0] = new GeneratorInput(original.Path, original.GetText().ToString()
            .Replace("Name=\"Counter\" DataType=\"Int32\"", "Name=\"Counter\" DataType=\"Structure\" AllowSubTypes=\"true\"", StringComparison.Ordinal));
        var compilation = CSharpCompilation.Create("BatchIndexReplacement",
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }, inputs);
        driver = driver.RunGenerators(compilation);
        var initial = driver.GetRunResult();
        Assert.That(initial.Diagnostics, Is.Empty);
        Assert.That(initial.Results.Single().GeneratedSources.Select(static source => source.SourceText.ToString()),
            Is.All.Contains("ValidateType0Subtypes"));
        driver = driver.ReplaceAdditionalText(inputs[0], original).RunGenerators(compilation);
        var updated = driver.GetRunResult();
        Assert.That(updated.Diagnostics, Is.Empty);
        Assert.That(updated.Results.Single().GeneratedSources, Has.Length.EqualTo(3));
        Assert.That(updated.Results.Single().GeneratedSources.Select(static source => source.SourceText.ToString()),
            Is.All.Not.Contains("ValidateType0Subtypes"));
        Assert.That(updated.Results.Single().GeneratedSources.Select(static source => source.SourceText.ToString()),
            Is.EqualTo(Generate(compilation, new[] { original, inputs[1], inputs[2] }).Results.Single().GeneratedSources
                .Select(static source => source.SourceText.ToString())));
    }

    /// <summary>叶模型的字段存储发生改变时，重用既有驱动只生成受影响正文，并交付与完整生成一致的所有文件。</summary>
    [Test]
    public void LeafEditKeepsUnchangedOutputsWithinAllocationBudget()
    {
        var inputs = Enumerable.Range(0, 16).Select(static i => Input(i, 8)).ToArray();
        var original = inputs[^1];
        var replacement = new GeneratorInput(original.Path, original.GetText().ToString().Replace(
            "Name=\"Counter\" DataType=\"Int32\"", "Name=\"Counter\" DataType=\"Int64\"", StringComparison.Ordinal));
        var compilation = CSharpCompilation.Create("LeafEdit");
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }, inputs);
        driver = driver.RunGenerators(compilation);
        var before = GC.GetAllocatedBytesForCurrentThread();
        driver = driver.ReplaceAdditionalText(original, replacement).RunGenerators(compilation);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        inputs[^1] = replacement;
        var actual = driver.GetRunResult();
        var expected = Generate(compilation, inputs);
        Assert.That(actual.Diagnostics, Is.Empty);
        Assert.That(actual.Results.Single().GeneratedSources.Select(static s => (s.HintName, s.SourceText.ToString())),
            Is.EqualTo(expected.Results.Single().GeneratedSources.Select(static s => (s.HintName, s.SourceText.ToString()))));
        Assert.That(allocated, Is.LessThan(1800L * 1024));
    }

    /// <summary>后段模型在解析或生成阶段出错时整批撤回，修复同一输入后恢复全部原文。</summary>
    [TestCase(false, TestName = "InvalidEditedCodecWithdrawsEveryOutputAndRecovers")]
    [TestCase(true, TestName = "InvalidEditedXmlWithdrawsEveryOutputAndRecovers")]
    public void InvalidEditWithdrawsEveryOutputAndRecovers(bool malformedXml)
    {
        var inputs = Enumerable.Range(0, 3).Select(static i => Input(i, 1)).ToArray();
        var original = inputs[^1];
        var text = original.GetText().ToString();
        var invalid = new GeneratorInput(original.Path, malformedXml ? text.TrimEnd('>')
            : text.Replace("Name=\"Counter\"", "Name=\"UaBody\"", StringComparison.Ordinal));
        var compilation = CSharpCompilation.Create("InvalidEdit");
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }, inputs);
        driver = driver.RunGenerators(compilation);
        var expected = driver.GetRunResult().Results.Single().GeneratedSources;
        driver = driver.ReplaceAdditionalText(original, invalid).RunGenerators(compilation);
        var error = driver.GetRunResult();
        Assert.That(error.Diagnostics.Select(static d => d.Id), Is.EqualTo(new[] { "TGUA002" }));
        Assert.That(error.Results.Single().GeneratedSources, Is.Empty);
        driver = driver.ReplaceAdditionalText(invalid, original).RunGenerators(compilation);
        var restored = driver.GetRunResult();
        Assert.That(restored.Diagnostics, Is.Empty);
        Assert.That(restored.Results.Single().GeneratedSources.Select(static s => (s.HintName, s.SourceText.ToString())),
            Is.EqualTo(expected.Select(static s => (s.HintName, s.SourceText.ToString()))));
    }

    /// <summary>批次超出字符预算时先拒绝解析；移除额外文件后，同一驱动可再次发布原模型。</summary>
    [Test]
    public void RemovingInputsOverTheCombinedCharacterBudgetRestoresTheModel()
    {
        var model = Input(0, 1);
        var compilation = CSharpCompilation.Create("BatchCharacterBudget");
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }, new[] { model });
        driver = driver.RunGenerators(compilation);
        var expected = driver.GetRunResult().Results.Single().GeneratedSources.Single();
        var shared = new string('x', 1024 * 1024);
        var extra = System.Collections.Immutable.ImmutableArray.CreateRange(
            Enumerable.Range(0, 64).Select(i => (AdditionalText)new GeneratorInput("Extra" + i + ".NodeSet2.xml", shared)));
        driver = driver.AddAdditionalTexts(extra).RunGenerators(compilation);
        var rejected = driver.GetRunResult();
        Assert.That(rejected.Diagnostics.Single().Id, Is.EqualTo("TGUA002"));
        Assert.That(rejected.Diagnostics.Single().GetMessage(), Does.Contain("character budget"));
        Assert.That(rejected.Results.Single().GeneratedSources, Is.Empty);
        var recovered = driver.RemoveAdditionalTexts(extra).RunGenerators(compilation).GetRunResult();
        Assert.That(recovered.Diagnostics, Is.Empty);
        var actual = recovered.Results.Single().GeneratedSources.Single();
        Assert.That((actual.HintName, actual.SourceText.ToString()), Is.EqualTo((expected.HintName, expected.SourceText.ToString())));
    }

    /// <summary>为整批输入新建生成器驱动，取得可与增量更新对照的完整结果。</summary>
    private static GeneratorDriverRunResult Generate(CSharpCompilation compilation, AdditionalText[] inputs)
        => CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }, inputs)
            .RunGenerators(compilation).GetRunResult();

    /// <summary>重复局部名称但不同URI的有效类型批次，后续模型引用前一模型的结构。</summary>
    private static GeneratorInput Input(int index, int types)
    {
        var xml = new StringBuilder("<UANodeSet xmlns=\"http://opcfoundation.org/UA/2011/03/UANodeSet.xsd\"><NamespaceUris><Uri>urn:batch:")
            .Append(index).Append("</Uri>");
        if (index != 0) xml.Append("<Uri>urn:batch:").Append(index - 1).Append("</Uri>");
        xml.Append("</NamespaceUris>");
        for (var type = 0; type < types; type++)
        {
            xml.Append("<UADataType NodeId=\"ns=1;s=Type").Append(type).Append("\" BrowseName=\"1:Type").Append(type)
                .Append("\"><References><Reference ReferenceType=\"HasSubtype\" IsForward=\"false\">Structure</Reference>")
                .Append("<Reference ReferenceType=\"HasEncoding\">ns=1;s=Type").Append(type).Append(".Binary</Reference></References>")
                .Append("<Definition Name=\"Type").Append(type).Append("\"><Field Name=\"Counter\" DataType=\"Int32\"/>");
            if (type == 0 && index != 0) xml.Append("<Field Name=\"Parent\" DataType=\"ns=2;s=Type0\"/>");
            xml.Append("</Definition></UADataType><UAObject NodeId=\"ns=1;s=Type").Append(type)
                .Append(".Binary\" BrowseName=\"0:Default Binary\"/>");
        }
        return new GeneratorInput("Model" + index + ".NodeSet2.xml", xml.Append("</UANodeSet>").ToString());
    }
}
