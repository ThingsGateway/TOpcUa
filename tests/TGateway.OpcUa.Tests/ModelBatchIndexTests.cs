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

    /// <summary>每次驱动使用公开生成器入口，不调用编译器私有状态或执行反射业务方法。</summary>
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
