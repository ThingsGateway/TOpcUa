using System;
using System.Buffers;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;
using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 数组正文的生成入口须展开继承字段、保持线格式，并在失败后正确退出编码深度。
/// </summary>
public sealed class ProtocolSequenceGenerationTests
{
    /// <summary>
    /// 两层声明共同决定派生正文的数组顺序，编号仅属于测试声明。
    /// </summary>
    private const string Schema = """
        <Protocol>
          <Type Name="SequenceBase" Kind="Type" DataTypeId="50001" BinaryId="50002" SequenceEncoding="true">
            <Field Name="Values" Type="UInt32" Array="true" />
          </Type>
          <Type Name="SequenceDerived" Kind="Type" Base="SequenceBase" DataTypeId="50003" BinaryId="50004" SequenceEncoding="true">
            <Field Name="Names" Type="String" Array="true" />
          </Type>
        </Protocol>
        """;

    /// <summary>
    /// 用真实运行包引用编译生成源码，不通过反射执行临时程序集。
    /// </summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(static path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>
    /// 基类数组类型变更后，派生序列编码的参数与实际编译结果必须同步更新。
    /// </summary>
    [Test]
    public void IncrementalGenerationRebindsInheritedSequenceFields()
    {
        var compilation = CSharpCompilation.Create("TGateway.OpcUa.Tests", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var input = new GeneratorInput("ProtocolSchema.xml", Schema);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() }, new[] { input });
        driver = driver.RunGenerators(compilation);
        var first = Compile(driver, compilation);
        var firstSource = first.GetTypeByMetadataName("TGateway.OpcUa.Protocol.UaProtocolCodec")!
            .GetMembers("WriteSequenceDerivedSequence").OfType<IMethodSymbol>().Single(static method => !method.IsGenericMethod).Parameters[2].Type;
        Assert.That(((INamedTypeSymbol)firstSource).TypeArguments[1].SpecialType, Is.EqualTo(SpecialType.System_UInt32));
        var changed = new GeneratorInput("ProtocolSchema.xml", Schema.Replace("Type=\"UInt32\"", "Type=\"ByteString\"", StringComparison.Ordinal));
        driver = driver.ReplaceAdditionalText(input, changed).RunGenerators(compilation);
        var second = Compile(driver, compilation);
        var secondSource = second.GetTypeByMetadataName("TGateway.OpcUa.Protocol.UaProtocolCodec")!
            .GetMembers("WriteSequenceDerivedSequence").OfType<IMethodSymbol>().Single(static method => !method.IsGenericMethod).Parameters[2].Type;
        Assert.That(((INamedTypeSymbol)secondSource).TypeArguments[1], Is.InstanceOf<IArrayTypeSymbol>());
    }

    /// <summary>
    /// 已编码单值入口的参数随继承字段类型和顺序更新，避免持久化另存一套字段配方。
    /// </summary>
    [Test]
    public void EncodedDataValueWriterTracksInheritedFields()
    {
        var schema = Schema.Replace(" SequenceEncoding=\"true\"", string.Empty, StringComparison.Ordinal)
            .Replace("Type=\"UInt32\"", "Type=\"DataValue\"", StringComparison.Ordinal)
            .Replace("Type=\"String\" Array=\"true\"", "Type=\"String\" Array=\"false\"", StringComparison.Ordinal);
        var compilation = CSharpCompilation.Create("TGateway.OpcUa.Tests", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var input = new GeneratorInput("ProtocolSchema.xml", schema);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() }, new[] { input });
        driver = driver.RunGenerators(compilation);
        var first = Compile(driver, compilation);
        var parameters = first.GetTypeByMetadataName("TGateway.OpcUa.Protocol.UaProtocolCodec")!
            .GetMembers("WriteSequenceDerivedEncodedDataValue").OfType<IMethodSymbol>().Single().Parameters;
        Assert.That(parameters[1].Type.Name, Is.EqualTo("ReadOnlySpan"));
        Assert.That(parameters[2].Type.SpecialType, Is.EqualTo(SpecialType.System_String));
        var changed = new GeneratorInput("ProtocolSchema.xml", schema.Replace("Type=\"String\"", "Type=\"Guid\"", StringComparison.Ordinal));
        driver = driver.ReplaceAdditionalText(input, changed).RunGenerators(compilation);
        var second = Compile(driver, compilation);
        var updated = second.GetTypeByMetadataName("TGateway.OpcUa.Protocol.UaProtocolCodec")!
            .GetMembers("WriteSequenceDerivedEncodedDataValue").OfType<IMethodSymbol>().Single().Parameters;
        Assert.That(updated[1].Type.Name, Is.EqualTo("ReadOnlySpan"));
        Assert.That(updated[2].Type.Name, Is.EqualTo("Guid"));
    }

    /// <summary>
    /// 不满足逐项数组合同的声明必须产生生成诊断，不能静默丢失掩码、标量或非法属性值。
    /// </summary>
    [TestCase("Array=\"true\"", "Array=\"false\"")]
    [TestCase("Array=\"true\"", "Array=\"true\" Optional=\"true\"")]
    [TestCase("SequenceEncoding=\"true\"", "SequenceEncoding=\"invalid\"")]
    public void InvalidSequenceDeclarationsFailGeneration(string original, string replacement)
    {
        var compilation = CSharpCompilation.Create("SequenceDiagnostics");
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("ProtocolSchema.xml", Schema.Replace(original, replacement, StringComparison.Ordinal)) });
        driver = driver.RunGenerators(compilation);
        var result = driver.GetRunResult();
        Assert.That(result.Diagnostics, Has.Length.EqualTo(1));
        Assert.That(result.Diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Error));
        Assert.That(result.Results.Single().Exception, Is.Null);
        Assert.That(result.Results.Single().GeneratedSources.Any(static source => source.HintName == "UaProtocolCodec.g.cs"), Is.False);
    }

    /// <summary>行字段类型变化必须重建回调的泛型参数，编译产物同时包含完整模型与逐行入口。</summary>
    [Test]
    public void SequenceReaderFollowsDeclaredRowType()
    {
        const string schema = """
            <Protocol>
              <Type Name="SequenceBase" Kind="Type" DataTypeId="50001" BinaryId="50002">
                <Field Name="Values" Type="UInt32" Array="true" />
              </Type>
              <Type Name="SequenceDerived" Kind="Type" DataTypeId="50003" BinaryId="50004" SequenceDecoding="true">
                <Field Name="Rows" Type="SequenceBase" Array="true" />
              </Type>
            </Protocol>
            """;
        var compilation = CSharpCompilation.Create("TGateway.OpcUa.Tests", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var input = new GeneratorInput("ProtocolSchema.xml", schema);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() }, new[] { input });
        driver = driver.RunGenerators(compilation);
        var first = Compile(driver, compilation);
        var callback = first.GetTypeByMetadataName("TGateway.OpcUa.Protocol.UaProtocolCodec")!
            .GetMembers("ReadSequenceDerivedSequence").OfType<IMethodSymbol>().First().Parameters[1].Type;
        Assert.That(((INamedTypeSymbol)callback).TypeArguments[0].SpecialType, Is.EqualTo(SpecialType.System_UInt32));
        var changed = new GeneratorInput("ProtocolSchema.xml", schema.Replace("Type=\"UInt32\"", "Type=\"ByteString\"", StringComparison.Ordinal));
        driver = driver.ReplaceAdditionalText(input, changed).RunGenerators(compilation);
        var second = Compile(driver, compilation);
        callback = second.GetTypeByMetadataName("TGateway.OpcUa.Protocol.UaProtocolCodec")!
            .GetMembers("ReadSequenceDerivedSequence").OfType<IMethodSymbol>().First().Parameters[1].Type;
        Assert.That(((INamedTypeSymbol)callback).TypeArguments[0], Is.InstanceOf<IArrayTypeSymbol>());
    }

    /// <summary>可选外层、非数组正文和非法生成选项必须在生成阶段拒绝，避免悄悄改变线格式。</summary>
    [TestCase("Array=\"true\"", "Array=\"false\"")]
    [TestCase("Array=\"true\"", "Array=\"true\" Optional=\"true\"")]
    [TestCase("SequenceDecoding=\"true\"", "SequenceDecoding=\"invalid\"")]
    public void InvalidSequenceReaderDeclarationFails(string before, string after)
    {
        const string schema = """
            <Protocol>
              <Type Name="SequenceRow" Kind="Type" DataTypeId="50001" BinaryId="50002">
                <Field Name="Values" Type="UInt32" Array="true" />
              </Type>
              <Type Name="SequenceBody" Kind="Type" DataTypeId="50003" BinaryId="50004" SequenceDecoding="true">
                <Field Name="Rows" Type="SequenceRow" Array="true" />
              </Type>
            </Protocol>
            """;
        var compilation = CSharpCompilation.Create("SequenceDiagnostics");
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("ProtocolSchema.xml", schema.Replace(before, after, StringComparison.Ordinal)) });
        var result = driver.RunGenerators(compilation).GetRunResult();
        Assert.That(result.Diagnostics, Has.Length.EqualTo(1));
        Assert.That(result.Diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Error));
        Assert.That(result.Results.Single().Exception, Is.Null);
        Assert.That(result.Results.Single().GeneratedSources.Any(static source => source.HintName == "UaProtocolCodec.g.cs"), Is.False);
    }

    /// <summary>继承数组和标量记录共同生成回调，修改声明后返回长度及回调字段同步重新绑定。</summary>
    [Test]
    public void MultipleSequenceFieldsFollowScalarRecordDeclarations()
    {
        const string schema = """
            <Protocol>
              <Type Name="SequenceBase" Kind="Type" DataTypeId="50001" BinaryId="50002" SequenceDecoding="true">
                <Field Name="Values" Type="UInt32" Array="true" />
              </Type>
              <Type Name="SequenceRecord" Kind="Type" DataTypeId="50005" BinaryId="50006">
                <Field Name="Time" Type="DateTime" />
                <Field Name="Name" Type="String" />
              </Type>
              <Type Name="SequenceDerived" Base="SequenceBase" Kind="Type" DataTypeId="50003" BinaryId="50004" SequenceDecoding="true">
                <Field Name="Records" Type="SequenceRecord" Array="true" />
              </Type>
            </Protocol>
            """;
        var compilation = CSharpCompilation.Create("TGateway.OpcUa.Tests", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var input = new GeneratorInput("ProtocolSchema.xml", schema);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() }, new[] { input });
        driver = driver.RunGenerators(compilation);
        var first = Compile(driver, compilation);
        var method = first.GetTypeByMetadataName("TGateway.OpcUa.Protocol.UaProtocolCodec")!
            .GetMembers("ReadSequenceDerivedSequence").OfType<IMethodSymbol>().First();
        Assert.That(((INamedTypeSymbol)method.ReturnType).TupleElements.Select(static value => value.Name),
            Is.EqualTo(new[] { "Values", "Records" }));
        var callback = (INamedTypeSymbol)method.Parameters[2].Type;
        Assert.That(callback.DelegateInvokeMethod!.Parameters.Select(static value => value.Name),
            Is.EqualTo(new[] { "index", "valueTime", "valueName" }));
        Assert.That(callback.DelegateInvokeMethod.Parameters[2].Type.SpecialType, Is.EqualTo(SpecialType.System_String));
        var changed = new GeneratorInput("ProtocolSchema.xml", schema.Replace("Name=\"Name\" Type=\"String\"",
            "Name=\"Code\" Type=\"UInt64\"", StringComparison.Ordinal));
        driver = driver.ReplaceAdditionalText(input, changed).RunGenerators(compilation);
        var second = Compile(driver, compilation);
        callback = second.GetTypeByMetadataName("TGateway.OpcUa.Protocol.SequenceRecordValueConsumer")!;
        Assert.That(callback.DelegateInvokeMethod!.Parameters[2].Name, Is.EqualTo("valueCode"));
        Assert.That(callback.DelegateInvokeMethod.Parameters[2].Type.SpecialType, Is.EqualTo(SpecialType.System_UInt64));
    }

    /// <summary>多数组混合行、可选标量记录、嵌套模型记录和空记录没有确定逐项合同，生成时明确拒绝。</summary>
    [TestCase("<Field Name=\"A\" Type=\"UInt32\" Array=\"true\" /><Field Name=\"B\" Type=\"String\" />")]
    [TestCase("<Field Name=\"A\" Type=\"UInt32\" Optional=\"true\" />")]
    [TestCase("<Field Name=\"A\" Type=\"SequenceBody\" />")]
    [TestCase("")]
    public void UnsupportedSequenceRecordShapesFail(string fields)
    {
        var schema = "<Protocol><Type Name=\"SequenceRow\" Kind=\"Type\" DataTypeId=\"50001\" BinaryId=\"50002\">"
            + fields + "</Type><Type Name=\"SequenceBody\" Kind=\"Type\" DataTypeId=\"50003\" BinaryId=\"50004\" SequenceDecoding=\"true\">"
            + "<Field Name=\"Rows\" Type=\"SequenceRow\" Array=\"true\" /></Type></Protocol>";
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("ProtocolSchema.xml", schema) });
        var result = driver.RunGenerators(CSharpCompilation.Create("SequenceDiagnostics")).GetRunResult();
        Assert.That(result.Diagnostics, Has.Length.EqualTo(1));
        Assert.That(result.Diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Error));
        Assert.That(result.Results.Single().Exception, Is.Null);
        Assert.That(result.Results.Single().GeneratedSources.Any(static source => source.HintName == "UaProtocolCodec.g.cs"), Is.False);
    }

    /// <summary>响应序列允许标量头，生成参数顺序随声明变化，非法请求与可选字段仍在编译期拒绝。</summary>
    [Test]
    public void ResponseSequenceRebindsScalarFieldsAndRejectsOptionalOrRequestContracts()
    {
        const string schema = """
            <Protocol>
              <Type Name="ResponseHeader" Kind="Type" DataTypeId="50021" BinaryId="50022">
                <Field Name="RequestHandle" Type="UInt32" />
              </Type>
              <Type Name="SequenceResponse" Kind="Response" DataTypeId="50011" BinaryId="50012" SequenceEncoding="true">
                <Field Name="ResponseHeader" Type="ResponseHeader" />
                <Field Name="Revision" Type="UInt32" />
                <Field Name="Values" Type="UInt32" Array="true" />
              </Type>
            </Protocol>
            """;
        var compilation = CSharpCompilation.Create("TGateway.OpcUa.Tests", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var input = new GeneratorInput("ProtocolSchema.xml", schema);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() }, new[] { input });
        driver = driver.RunGenerators(compilation);
        var sources = driver.GetRunResult().Results.Single().GeneratedSources
            .Where(static value => value.HintName is "SequenceResponse.g.cs" or "UaProtocolCodec.g.cs");
        var generated = compilation.AddSyntaxTrees(sources.Select(static source => source.SyntaxTree));
        using var output = new MemoryStream();
        var compiled = generated.Emit(output);
        Assert.That(compiled.Success, Is.True, string.Join(Environment.NewLine, compiled.Diagnostics));
        var method = generated.GetTypeByMetadataName("TGateway.OpcUa.Protocol.UaProtocolCodec")!
            .GetMembers("WriteSequenceResponseSequence").OfType<IMethodSymbol>().Single(static method => !method.IsGenericMethod);
        Assert.That(method.Parameters.Select(static parameter => parameter.Name), Is.EqualTo(new[] { "writer", "field0", "field1", "count2", "source2" }));
        Assert.That(method.Parameters[2].Type.SpecialType, Is.EqualTo(SpecialType.System_UInt32));
        Assert.That(driver.GetRunResult().Diagnostics, Is.Empty);
        var changed = new GeneratorInput("ProtocolSchema.xml", schema.Replace("Name=\"Revision\" Type=\"UInt32\"", "Name=\"Revision\" Type=\"ByteString\"", StringComparison.Ordinal));
        driver = driver.ReplaceAdditionalText(input, changed).RunGenerators(compilation);
        var revised = compilation.AddSyntaxTrees(driver.GetRunResult().Results.Single().GeneratedSources
            .Where(static value => value.HintName is "SequenceResponse.g.cs" or "UaProtocolCodec.g.cs")
            .Select(static source => source.SyntaxTree));
        using var revisedOutput = new MemoryStream();
        var revisedResult = revised.Emit(revisedOutput);
        Assert.That(revisedResult.Success, Is.True, string.Join(Environment.NewLine, revisedResult.Diagnostics));
        Assert.That(revised.GetTypeByMetadataName("TGateway.OpcUa.Protocol.UaProtocolCodec")!
            .GetMembers("WriteSequenceResponseSequence").OfType<IMethodSymbol>().Single(static method => !method.IsGenericMethod).Parameters[2].Type, Is.InstanceOf<IArrayTypeSymbol>());
        foreach (var invalid in new[]
        {
            schema.Replace("Kind=\"Response\"", "Kind=\"Request\"", StringComparison.Ordinal),
            schema.Replace("Name=\"Values\"", "Name=\"Values\" Optional=\"true\"", StringComparison.Ordinal)
        })
        {
            driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() },
                new[] { new GeneratorInput("ProtocolSchema.xml", invalid) }).RunGenerators(compilation);
            var result = driver.GetRunResult();
            Assert.That(result.Diagnostics, Has.Length.EqualTo(1));
            Assert.That(result.Diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Error));
            Assert.That(result.Results.Single().Exception, Is.Null);
        }
    }

    /// <summary>
    /// 复用单行对象的同步回调须保持普通模型的数组顺序，以及空数组和空引用的不同线表示。
    /// </summary>
    [TestCase(-1, -1)]
    [TestCase(0, 0)]
    [TestCase(2, 2)]
    [TestCase(2, 0)]
    public void ReusedRowsMatchOrdinaryModifiedEventEncoding(int eventCount, int changeCount)
    {
        var events = eventCount < 0 ? null : Enumerable.Range(0, eventCount)
            .Select(static index => HistoryEventTests.Row((byte)(index + 1), index, (ushort)(500 + index), "事件 " + index)).ToArray();
        var changes = changeCount < 0 ? null : Enumerable.Range(0, changeCount).Select(static index => new ModificationInfo
        {
            ModificationTime = HistoryStoreTests.Origin.AddSeconds(index), UserName = "user " + index, UpdateType = HistoryUpdateType.Replace
        }).ToArray();
        var expected = UaMessageEncoding.EncodeExtension(new HistoryModifiedEvent { Events = events, ModificationInfos = changes });
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        var row = new HistoryEventFieldList();
        var change = new ModificationInfo();
        UaProtocolCodec.WriteHistoryModifiedEventSequence(ref writer, eventCount, index =>
        {
            row.EventFields = events![index].EventFields;
            return row;
        }, changeCount, index =>
        {
            change.ModificationTime = changes![index].ModificationTime;
            change.UserName = changes[index].UserName;
            change.UpdateType = changes[index].UpdateType;
            return change;
        });
        Assert.That(output.WrittenSpan.ToArray(), Is.EqualTo(expected.Body));
    }

    /// <summary>
    /// 回调取消、数组配额与嵌套拒绝后必须恢复深度，同一writer仍能写出下一段合法正文。
    /// </summary>
    [TestCase("Callback")]
    [TestCase("Length")]
    [TestCase("Depth")]
    public void SequenceFailureLeavesWriterDepthUsable(string failure)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output, new UaEncodingLimits(maxArrayLength: 1, maxDepth: 1));
        Exception? rejected = null;
        try
        {
            UaProtocolCodec.WriteHistoryEventSequence(ref writer, failure == "Length" ? 2 : 1,
                _ => failure == "Callback" ? throw new OperationCanceledException() : new HistoryEventFieldList());
        }
        catch (Exception exception) when (exception is UaException or OperationCanceledException)
        {
            rejected = exception;
        }
        Assert.That(rejected, Is.Not.Null);
        if (failure == "Callback") Assert.That(rejected, Is.TypeOf<OperationCanceledException>());
        else Assert.That(((UaException)rejected!).StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        UaProtocolCodec.WriteHistoryEventSequence(ref writer, 0, static _ => throw new InvalidOperationException("An empty sequence has no rows."));
        Assert.That(output.WrittenSpan[^sizeof(int)..].ToArray(), Is.EqualTo(new byte[sizeof(int)]));
    }

    /// <summary>
    /// 只编译本次声明拥有的模型与Binary编码器，并要求真正完成程序集输出。
    /// </summary>
    private static Compilation Compile(GeneratorDriver driver, CSharpCompilation compilation)
    {
        var result = driver.GetRunResult();
        Assert.That(result.Diagnostics, Is.Empty);
        var names = new[] { "SequenceBase.g.cs", "SequenceDerived.g.cs", "UaProtocolCodec.g.cs", "UaProtocolIds.g.cs" };
        var sources = result.Results.Single().GeneratedSources.Where(source => names.Contains(source.HintName, StringComparer.Ordinal)
            || source.HintName is "SequenceRecord.g.cs" or "SequenceRecordValueConsumer.g.cs").ToArray();
        Assert.That(sources.Count(source => names.Contains(source.HintName, StringComparer.Ordinal)), Is.EqualTo(names.Length));
        var generated = compilation.AddSyntaxTrees(sources.Select(static source => source.SyntaxTree));
        using var stream = new MemoryStream();
        var emitted = generated.Emit(stream);
        Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
        return generated;
    }
}
