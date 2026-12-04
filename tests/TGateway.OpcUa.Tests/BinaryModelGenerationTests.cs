using System;
using System.IO;
using System.Linq;
using System.Threading;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;
using TGateway.OpcUa.Models;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 同时执行编译期 BSD 模型和真实 Roslyn 增量驱动，独立字节向量约束实际 codec，错误输入不能生成部分模型。
/// </summary>
public sealed class BinaryModelGenerationTests
{
    /// <summary>
    /// 本轮生成器消费当前产品及真实运行时引用，不复制运行时类型声明作为测试替身。
    /// </summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>
    /// BSD 与 NodeSet 的源索引和会话索引不同，生成器必须按 URI 绑定实际身份及跨文件内联结构。
    /// </summary>
    [Test]
    public void CompiledBsdModelOwnsGoldenValuesAcrossUrisAndIntegerWidths()
    {
        var uris = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:bsd:external", "urn:unrelated", "urn:test:bsd:main" };
        var model = new BsdLibraryModel(uris);
        var external = new BsdExternalModel(uris);
        Assert.That(model.DerivedDataTypeId, Is.EqualTo(new UaNodeId("Derived", 3)));
        Assert.That(model.DerivedBinaryEncodingId, Is.EqualTo(new UaNodeId("Derived.Binary", 3)));
        Assert.That(model.Derived.Fields.Select(field => field.Name), Is.EqualTo(new[]
            { "Sequence", "State", "SmallCode", "TinyCode", "WideCode", "Samples", "Blocks", "External" }));
        Assert.That(model.Derived.Fields[^1].DataTypeId, Is.EqualTo(new UaNodeId("External", 1)));
        Assert.That(new[] { model.Tiny.EnumStorage, model.Small.EnumStorage, model.Mode.EnumStorage, model.Wide.EnumStorage },
            Is.EqualTo(new[] { UaBuiltInType.SByte, UaBuiltInType.Int16, UaBuiltInType.Int32, UaBuiltInType.Int64 }));
        Assert.That(model.Wide.EnumMembers.Select(member => member.Value), Is.EqualTo(new[] { long.MinValue, long.MaxValue }));
        var value = new BsdLibraryModel.DerivedValue
        {
            Sequence = 258,
            State = (BsdLibraryModel.ModeValue)(-7),
            SmallCode = (BsdLibraryModel.SmallValue)(-1234),
            TinyCode = (BsdLibraryModel.TinyValue)(-7),
            WideCode = BsdLibraryModel.WideValue.Minimum,
            Samples = new[] { 1, -1 },
            Blocks = new byte[]?[] { null, Array.Empty<byte>(), new byte[] { 18, 52 } },
            External = new BsdExternalModel.ExternalValue { Label = "雪" }
        };
        const string golden = "0201F9FFFFFF2EFBF900000000000000800200000001000000FFFFFFFF"
            + "03000000FFFFFFFF0000000002000000123403000000E99BAA";
        var encoded = model.EncodeDerived(value);
        Assert.That(Convert.ToHexString(encoded.Body!), Is.EqualTo(golden));
        var decoded = model.DecodeDerived(new UaExtensionObject(model.DerivedBinaryEncodingId,
            (byte)UaExtensionObjectEncodings.Binary, Convert.FromHexString(golden)));
        Assert.That(decoded.Sequence, Is.EqualTo(258));
        Assert.That((int)decoded.State, Is.EqualTo(-7));
        Assert.That((short)decoded.SmallCode, Is.EqualTo(-1234));
        Assert.That((sbyte)decoded.TinyCode, Is.EqualTo(-7));
        Assert.That((long)decoded.WideCode, Is.EqualTo(long.MinValue));
        Assert.That(decoded.Samples, Is.EqualTo(new[] { 1, -1 }));
        Assert.That(decoded.Blocks![0], Is.Null);
        Assert.That(decoded.Blocks[1], Is.Empty);
        Assert.That(decoded.Blocks[2], Is.EqualTo(new byte[] { 18, 52 }));
        Assert.That(decoded.External!.Label, Is.EqualTo("雪"));
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors.Concat(external.Descriptors));
        var dynamicValue = registry.Decode(encoded)!;
        Assert.That(dynamicValue["TinyCode"], Is.EqualTo((sbyte)(-7)));
        Assert.That(dynamicValue["WideCode"], Is.EqualTo(long.MinValue));
        Assert.That(((UaStructureValue)dynamicValue["External"]!)["Label"], Is.EqualTo("雪"));
        Assert.That(registry.Encode(dynamicValue).Body, Is.EqualTo(Convert.FromHexString(golden)));
        var clone = decoded.DeepClone();
        Assert.That(decoded.ContentEquals(clone), Is.True);
        clone.Blocks![2]![0] = 99;
        clone.External!.Label = "changed";
        Assert.That(decoded.Blocks[2]![0], Is.EqualTo(18));
        Assert.That(decoded.External.Label, Is.EqualTo("雪"));
        Assert.That(decoded.ContentEquals(clone), Is.False);
    }

    /// <summary>
    /// 可选 null、空数组、缺失字段和 Union 空分支按各自线合同保存，不把控制字段重复写入正文。
    /// </summary>
    [Test]
    public void CompiledBsdOptionalAndUnionPreservePresenceAndExclusiveArrays()
    {
        var model = new BsdLibraryModel(new[] { UaBinarySchema.UaNamespaceUri, "urn:test:bsd:main", "urn:test:bsd:external" });
        var optional = new BsdLibraryModel.OptionalValue { Counter = 42, HasNote = true, Note = null,
            HasSamples = true, Samples = Array.Empty<double>() };
        Assert.That(Convert.ToHexString(model.EncodeOptional(optional).Body!), Is.EqualTo("030000002A000000FFFFFFFF00000000"));
        var decoded = model.DecodeOptional(model.EncodeOptional(optional));
        Assert.That(decoded.HasNote, Is.True);
        Assert.That(decoded.Note, Is.Null);
        Assert.That(decoded.HasSamples, Is.True);
        Assert.That(decoded.Samples, Is.Empty);
        optional.HasNote = false;
        optional.HasSamples = false;
        Assert.That(Convert.ToHexString(model.EncodeOptional(optional).Body!), Is.EqualTo("000000002A000000"));
        Assert.That(optional.ContentEquals(decoded), Is.False);
        var choice = new BsdLibraryModel.ChoiceValue { Selection = BsdLibraryModel.ChoiceSelection.Values,
            Values = new[] { long.MaxValue, long.MinValue }, Text = "inactive" };
        const string golden = "0200000002000000FFFFFFFFFFFFFF7F0000000000000080";
        Assert.That(Convert.ToHexString(model.EncodeChoice(choice).Body!), Is.EqualTo(golden));
        var copy = model.DecodeChoice(new UaExtensionObject(model.ChoiceBinaryEncodingId,
            (byte)UaExtensionObjectEncodings.Binary, Convert.FromHexString(golden)));
        Assert.That(copy.Selection, Is.EqualTo(BsdLibraryModel.ChoiceSelection.Values));
        Assert.That(copy.Values, Is.EqualTo(new[] { long.MaxValue, long.MinValue }));
        Assert.That(copy.Text, Is.Null);
        var cloned = copy.DeepClone();
        cloned.Values![0] = 1;
        Assert.That(copy.Values![0], Is.EqualTo(long.MaxValue));
        choice.Selection = BsdLibraryModel.ChoiceSelection.None;
        Assert.That(Convert.ToHexString(model.EncodeChoice(choice).Body!), Is.EqualTo("00000000"));
    }

    /// <summary>
    /// 增量管线同时跟踪字典和模型身份；修改字段后重新输出计划，删除依赖使整批输出失效。
    /// </summary>
    [Test]
    public void BsdInputsParticipateInIncrementalCompilationAndDependencyRemoval()
    {
        var inputs = Inputs();
        var compilation = Compilation();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }, inputs);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(generated.GetDiagnostics().Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(generated.GetTypeByMetadataName("TGateway.OpcUa.Models.BsdLibraryModel+DerivedValue")!.GetMembers("External"), Has.Length.EqualTo(1));
        var before = string.Join("\n", driver.GetRunResult().GeneratedTrees);
        Assert.That(before, Does.Not.Contain("System.Xml.XmlReader").And.Not.Contain("XmlReader.Create")
            .And.Not.Contain("Reflection").And.Not.Contain("ReadAllText"));
        driver = driver.ReplaceAdditionalText(inputs[1], new GeneratorInput("BsdLibrary.bsd",
            Fixture("BsdLibrary.bsd").Replace("Name=\"Note\"", "Name=\"Caption\"", StringComparison.Ordinal)));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out generated, out diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(generated.GetDiagnostics().Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(generated.GetTypeByMetadataName("TGateway.OpcUa.Models.BsdLibraryModel+OptionalValue")!.GetMembers("Caption"), Has.Length.EqualTo(1));
        Assert.That(generated.GetTypeByMetadataName("TGateway.OpcUa.Models.BsdLibraryModel+OptionalValue")!.GetMembers("Note"), Is.Empty);
        driver = driver.RemoveAdditionalTexts(System.Collections.Immutable.ImmutableArray.Create<AdditionalText>(inputs[3]));
        var missing = driver.RunGenerators(compilation).GetRunResult();
        Assert.That(missing.Diagnostics.Single().Id, Is.EqualTo("TGUA002"));
        Assert.That(missing.GeneratedTrees, Is.Empty);
    }

    /// <summary>
    /// 现代定义与 BSD 一致时保留显示元数据，不一致时禁止任一来源悄悄覆盖另一种线布局。
    /// </summary>
    [Test]
    public void ModernDefinitionAndBsdRequireTheSameWireContract()
    {
        var inputs = Inputs();
        inputs[2] = new GeneratorInput("BsdExternal.NodeSet2.xml", Fixture("BsdExternal.NodeSet2.xml")
            .Replace("</UADataType>", "<Definition Name=\"External\"><Field Name=\"Label\" DataType=\"String\" /></Definition></UADataType>", StringComparison.Ordinal));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }, inputs);
        driver = driver.RunGeneratorsAndUpdateCompilation(Compilation(), out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(generated.GetDiagnostics().Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
        driver = driver.ReplaceAdditionalText(inputs[3], new GeneratorInput("BsdExternal.bsd",
            Fixture("BsdExternal.bsd").Replace("TypeName=\"bs:String\"", "TypeName=\"bs:Int32\"", StringComparison.Ordinal)));
        var mismatch = driver.RunGenerators(Compilation()).GetRunResult();
        Assert.That(mismatch.Diagnostics.Single().Id, Is.EqualTo("TGUA002"));
        Assert.That(mismatch.Diagnostics.Single().GetMessage(), Does.Contain("different structure fields"));
        Assert.That(mismatch.GeneratedTrees, Is.Empty);
    }

    /// <summary>
    /// 具有不同错误根因的线布局、身份及 XML 分区必须在生成阶段拒绝，不能生成可编译但线格式错误的模型。
    /// </summary>
    [TestCase("MaskWidth")]
    [TestCase("OptionalOrder")]
    [TestCase("UnionGap")]
    [TestCase("UnionSelectorWidth")]
    [TestCase("ArrayLengthType")]
    [TestCase("ArrayNotAdjacent")]
    [TestCase("ArraySelectorMismatch")]
    [TestCase("FixedLength")]
    [TestCase("ByteOrder")]
    [TestCase("ConflictingByteOrders")]
    [TestCase("MissingImport")]
    [TestCase("MissingBinding")]
    [TestCase("UndefinedPrefix")]
    [TestCase("WrongBase")]
    [TestCase("DuplicateType")]
    [TestCase("DuplicateField")]
    [TestCase("DuplicateNamespace")]
    [TestCase("EnumerationOverflow")]
    [TestCase("EnumerationWidth")]
    [TestCase("EnumerationOptionSet")]
    [TestCase("Dtd")]
    [TestCase("XmlDepth")]
    public void InvalidBsdNeverPublishesPartialModels(string scenario)
    {
        var inputs = Inputs();
        var main = Fixture("BsdLibrary.bsd");
        main = scenario switch
        {
            "MaskWidth" => main.Replace("Length=\"30\"", "Length=\"29\"", StringComparison.Ordinal),
            "OptionalOrder" => main.Replace("Name=\"Note\" TypeName=\"opc:CharArray\" SwitchField=\"NoteSpecified\"",
                "Name=\"Note\" TypeName=\"opc:CharArray\" SwitchField=\"SamplesSpecified\"", StringComparison.Ordinal),
            "UnionGap" => main.Replace("SwitchValue=\"2\"", "SwitchValue=\"3\"", StringComparison.Ordinal),
            "UnionSelectorWidth" => main.Replace("Name=\"SwitchField\" TypeName=\"opc:UInt32\"", "Name=\"SwitchField\" TypeName=\"opc:UInt32\" Length=\"2\"", StringComparison.Ordinal),
            "ArrayLengthType" => main.Replace("Name=\"NoOfBlocks\" TypeName=\"opc:Int32\"", "Name=\"NoOfBlocks\" TypeName=\"opc:UInt32\"", StringComparison.Ordinal),
            "ArrayNotAdjacent" => main.Replace("Name=\"Blocks\" TypeName=\"opc:ByteString\" LengthField=\"NoOfBlocks\"", "Name=\"Blocks\" TypeName=\"opc:ByteString\" LengthField=\"NoOfSamples\"", StringComparison.Ordinal),
            "ArraySelectorMismatch" => main.Replace("Name=\"NoOfSamples\" TypeName=\"opc:Int32\" SwitchField=\"SamplesSpecified\"", "Name=\"NoOfSamples\" TypeName=\"opc:Int32\" SwitchField=\"NoteSpecified\"", StringComparison.Ordinal),
            "FixedLength" => main.Replace("Name=\"Sequence\" TypeName=\"opc:UInt16\"", "Name=\"Sequence\" TypeName=\"opc:UInt16\" Length=\"2\"", StringComparison.Ordinal),
            "ByteOrder" => main.Replace("LittleEndian", "BigEndian", StringComparison.Ordinal),
            "ConflictingByteOrders" => main.Replace("DefaultByteOrder=\"LittleEndian\"", "DefaultByteOrder=\"BigEndian\" ByteOrder=\"LittleEndian\"", StringComparison.Ordinal),
            "MissingImport" => main.Replace("Namespace=\"urn:test:bsd:external\"", "Namespace=\"urn:test:bsd:missing\"", StringComparison.Ordinal),
            "MissingBinding" => main.Replace("Name=\"Tiny\"", "Name=\"Unbound\"", StringComparison.Ordinal),
            "UndefinedPrefix" => main.Replace("TypeName=\"e:External\"", "TypeName=\"missing:External\"", StringComparison.Ordinal),
            "WrongBase" => main.Replace("BaseType=\"m:Base\"", "BaseType=\"ua:ExtensionObject\"", StringComparison.Ordinal),
            "DuplicateType" => main.Replace("Name=\"Small\" LengthInBits", "Name=\"Tiny\" LengthInBits", StringComparison.Ordinal),
            "DuplicateField" => main.Replace("Name=\"WideCode\"", "Name=\"TinyCode\"", StringComparison.Ordinal),
            "EnumerationOverflow" => main.Replace("Value=\"127\"", "Value=\"128\"", StringComparison.Ordinal),
            "EnumerationWidth" => main.Replace("LengthInBits=\"64\"", "LengthInBits=\"24\"", StringComparison.Ordinal),
            "EnumerationOptionSet" => main.Replace("Name=\"Mode\" LengthInBits=\"32\"", "Name=\"Mode\" LengthInBits=\"32\" IsOptionSet=\"true\"", StringComparison.Ordinal),
            "Dtd" => main.Replace("<opc:TypeDictionary", "<!DOCTYPE illegal [<!ENTITY injected 'data'>]><opc:TypeDictionary", StringComparison.Ordinal),
            "XmlDepth" => main.Replace("<opc:Import", string.Concat(Enumerable.Repeat("<x>", 101))
                + string.Concat(Enumerable.Repeat("</x>", 101)) + "<opc:Import", StringComparison.Ordinal),
            _ => main
        };
        inputs[1] = new GeneratorInput("BsdLibrary.bsd", main);
        if (scenario == "DuplicateNamespace")
        {
            inputs[3] = new GeneratorInput("BsdExternal.bsd", main);
        }
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }, inputs);
        var result = driver.RunGenerators(Compilation()).GetRunResult();
        Assert.That(result.Diagnostics.Single().Id, Is.EqualTo("TGUA002"));
        Assert.That(result.Diagnostics.Single().Severity, Is.EqualTo(DiagnosticSeverity.Error));
        Assert.That(result.GeneratedTrees, Is.Empty);
    }

    /// <summary>
    /// 真实编译引用固定当前运行时和产品，生成阶段不能因为测试源为空而跳过业务模型输出检查。
    /// </summary>
    private static CSharpCompilation Compilation()
    {
        return CSharpCompilation.Create("BsdConsumer", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    /// <summary>
    /// 每次驱动拥有独立输入集合，文件顺序不能代替 QName 的 URI 绑定。
    /// </summary>
    private static GeneratorInput[] Inputs()
    {
        return new[] { "BsdLibrary.NodeSet2.xml", "BsdLibrary.bsd", "BsdExternal.NodeSet2.xml", "BsdExternal.bsd" }
            .Select(name => new GeneratorInput(name, Fixture(name))).ToArray();
    }

    /// <summary>
    /// 使用本轮编译嵌入的原始夹具，不读取可能已在运行中修改的源码文件。
    /// </summary>
    private static string Fixture(string name)
    {
        using var stream = typeof(BinaryModelGenerationTests).Assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
