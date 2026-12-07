using System;
using System.Buffers;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

using TouchSocket.Core;

namespace TGateway.OpcUa.Tests;

/// <summary>GUID 数组预留保持混合字节序、结果所有权和顺序失败边界。</summary>
public sealed class BinaryGuidArrayTests
{
    /// <summary>固定 GUID 的四部分字节顺序由独立黄金字节验证。</summary>
    private static readonly Guid Identifier = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");

    /// <summary>大数组直接经过公开 Variant 入口，避免只验证未被生成器调用的辅助方法。</summary>
    [TestCase(-1, false)]
    [TestCase(0, false)]
    [TestCase(1, false)]
    [TestCase(31, false)]
    [TestCase(32, false)]
    [TestCase(1024, false)]
    [TestCase(16384, true)]
    public void VariantArrayPreservesValuesDimensionsAndOwnership(int count, bool matrix)
    {
        var values = count < 0 ? null : new Guid[count];
        if (values != null) Array.Fill(values, Identifier);
        var dimensions = matrix ? new[] { count / 32, 32 } : null;
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteVariant(new UaVariant(UaBuiltInType.Guid, values, true, dimensions));
        if (values != null) Array.Fill(values, Guid.Empty);
        var reader = new UaBinaryReader(output.WrittenSpan);
        var decoded = reader.ReadVariant();
        reader.EnsureEnd();
        Assert.That(decoded.Type, Is.EqualTo(UaBuiltInType.Guid));
        Assert.That(decoded.IsArray, Is.True);
        Assert.That(decoded.Dimensions, Is.EqualTo(dimensions));
        if (count < 0) Assert.That(decoded.Value, Is.Null);
        else
        {
            var actual = (Guid[])decoded.Value!;
            Assert.That(actual, Has.Length.EqualTo(count));
            Assert.That(actual, Is.All.EqualTo(Identifier));
        }
    }

    /// <summary>完整大数组按独立黄金序列编码，避免用同一个标量实现产生期望结果。</summary>
    [Test]
    public void GuidArrayMatchesMixedEndianGoldenBytes()
    {
        const int count = 32;
        var values = new Guid[count];
        Array.Fill(values, Identifier);
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteGuidArray(values);
        var element = Convert.FromHexString("33221100554477668899AABBCCDDEEFF");
        var expected = new byte[sizeof(int) + count * element.Length];
        expected[0] = count;
        for (var index = 0; index < count; index++) element.CopyTo(expected, sizeof(int) + index * element.Length);
        Assert.That(output.WrittenSpan.ToArray(), Is.EqualTo(expected));
    }

    /// <summary>数组和消息配额错误仍发生在原始顺序位置，失败后的已提交正文必须保持一致。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void LimitFailuresPreserveTheSequentialPrefix(bool arrayLimit)
    {
        var values = new Guid[64];
        Array.Fill(values, Identifier);
        var messageLimit = arrayLimit ? 4096 : 147;
        var limits = new UaEncodingLimits(maxMessageLength: messageLimit, maxByteStringLength: messageLimit,
            maxArrayLength: arrayLimit ? 32 : 128);
        var output = new ArrayBufferWriter<byte>();
        var baseline = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output, limits);
        var sequential = new UaBinaryWriter(baseline, limits);
        UaException? actual = null;
        UaException? expected = null;
        try { writer.WriteGuidArray(values); }
        catch (UaException exception) { actual = exception; }
        try
        {
            sequential.WriteArrayLength(values.Length);
            foreach (var value in values) sequential.WriteGuid(value);
        }
        catch (UaException exception) { expected = exception; }
        Assert.That(actual, Is.Not.Null);
        Assert.That(expected, Is.Not.Null);
        Assert.That(actual!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(actual.StatusCode, Is.EqualTo(expected!.StatusCode));
        Assert.That(writer.WrittenCount, Is.EqualTo(sequential.WrittenCount));
        Assert.That(output.WrittenSpan.ToArray(), Is.EqualTo(baseline.WrittenSpan.ToArray()));
    }

    /// <summary>固定 ByteBlock 的容量不足不能提前失败，也不能丢失原本可写的 GUID。</summary>
    [Test]
    public void FixedOutputKeepsOriginalFailurePosition()
    {
        var values = new Guid[64];
        Array.Fill(values, Identifier);
        using var output = new ByteBlock(new byte[147]);
        using var baseline = new ByteBlock(new byte[147]);
        output.Reset();
        baseline.Reset();
        var writer = new UaBinaryWriter(output);
        var sequential = new UaBinaryWriter(baseline);
        Exception? actual = null;
        Exception? expected = null;
        try { writer.WriteGuidArray(values); }
        catch (Exception exception) { actual = exception; }
        try
        {
            sequential.WriteArrayLength(values.Length);
            foreach (var value in values) sequential.WriteGuid(value);
        }
        catch (Exception exception) { expected = exception; }
        Assert.That(actual, Is.TypeOf<NotSupportedException>());
        Assert.That(expected, Is.TypeOf<NotSupportedException>());
        Assert.That(writer.WrittenCount, Is.EqualTo(sequential.WrittenCount));
        Assert.That(output.Span.ToArray(), Is.EqualTo(baseline.Span.ToArray()));
    }

    /// <summary>每次提交后旧区域立即失效的输出器仍只借用当前区域。</summary>
    [Test]
    public void SegmentedOutputKeepsPerValueOwnership()
    {
        var values = new Guid[64];
        Array.Fill(values, Identifier);
        using var output = new SegmentedByteWriter();
        var baseline = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        var sequential = new UaBinaryWriter(baseline);
        writer.WriteGuidArray(values);
        sequential.WriteArrayLength(values.Length);
        foreach (var value in values) sequential.WriteGuid(value);
        Assert.That(output.ToArray(), Is.EqualTo(baseline.WrittenSpan.ToArray()));
    }

    /// <summary>用真实生成器编译声明模型，确认协议数组分派与公开 Variant 分派使用同一入口。</summary>
    [Test]
    public void GeneratedGuidArrayUsesTheVerifiedWriter()
    {
        const string schema = """
            <Protocol>
              <Type Name="GuidArrayModel" Kind="Type" DataTypeId="50001" BinaryId="50002">
                <Field Name="Values" Type="Guid" Array="true" />
              </Type>
            </Protocol>
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(static path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("TGateway.OpcUa.Tests", references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("ProtocolSchema.xml", schema) });
        driver = driver.RunGenerators(compilation);
        var result = driver.GetRunResult();
        Assert.That(result.Diagnostics, Is.Empty);
        Assert.That(result.Results.Single().Exception, Is.Null);
        var names = new[] { "GuidArrayModel.g.cs", "UaProtocolCodec.g.cs", "UaJsonProtocolCodec.g.cs", "UaXmlProtocolCodec.g.cs" };
        var selected = result.Results.Single().GeneratedSources.Where(source => names.Contains(source.HintName, StringComparer.Ordinal)).ToArray();
        Assert.That(selected.Select(static source => source.HintName), Is.EquivalentTo(names));
        var generated = selected
            .Select(static source => CSharpSyntaxTree.ParseText(source.SourceText));
        using var image = new MemoryStream();
        var emitted = compilation.AddSyntaxTrees(generated).Emit(image);
        Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
        Assert.That(emitted.Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var text = string.Join("\n", result.Results.SelectMany(static item => item.GeneratedSources)
            .Select(static source => source.SourceText.ToString()));
        Assert.That(text, Does.Contain("writer.WriteGuidArray(value.Values)"));
    }
}
