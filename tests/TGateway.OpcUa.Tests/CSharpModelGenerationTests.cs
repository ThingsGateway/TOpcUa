using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;
using TGateway.OpcUa.Models;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 使用实际编译的 C# 声明生成类型验证线布局，并用独立 Roslyn 编译约束诊断和增量失效。
/// </summary>
public sealed class CSharpModelGenerationTests
{
    /// <summary>
    /// 当前 URI 表与声明顺序不同，绑定不能沿用源 namespace 索引。
    /// </summary>
    private static readonly string[] Namespaces = { UaBinarySchema.UaNamespaceUri, CSharpSchema.ExternalUri, CSharpSchema.NamespaceUri };

    /// <summary>
    /// 编译使用真实运行时特性和 codec 类型，不以测试自造声明替代产品合同。
    /// </summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>
    /// 独立编译输入由常量特性控制合同，不依赖当前测试程序集中的业务声明。
    /// </summary>
    private const string Source = """
        using TGateway.OpcUa;
        namespace Consumer;
        /// <summary>
        /// 编译期协议声明，运行时使用生成值。
        /// </summary>
        [UaDataType("urn:test:csharp:consumer", "s=Packet", BinaryEncodingId = "s=Packet.Binary",
            ModelNamespace = "Consumer.Generated", ModelName = "ConsumerModel")]
        public sealed class Packet
        {
            /// <summary>
            /// 显式线顺序的原始计数值。
            /// </summary>
            [UaField(0)]
            public int Counter { get; set; }
        }
        """;

    /// <summary>
    /// 预编译生成值执行独立黄金正文，四种枚举宽度、继承和跨 URI 引用逐项保持。
    /// </summary>
    [Test]
    public void CompiledDeclarationsPreserveGoldenLayoutAndLocalizedEnumAliases()
    {
        var model = new CSharpModel(Namespaces);
        var external = new CSharpExternalModel(Namespaces);
        var value = new CSharpModel.FrameValue
        {
            Sequence = ulong.MaxValue, TinyCode = (CSharpModel.TinyValue)(-1), ShortCode = (CSharpModel.ShortValue)(-2),
            StateCode = (CSharpModel.StateValue)(-3), WideCode = CSharpModel.WideValue.Minimum,
            Nested = new CSharpExternalModel.ExternalValue { Counter = 42 }, Blobs = new byte[]?[] { null, Array.Empty<byte>() },
            HasLabel = true, Label = null, HasMode = false
        };
        const string golden = "01000000FFFFFFFFFFFFFFFFFFFEFFFDFFFFFF00000000000000802A00000002000000FFFFFFFF00000000FFFFFFFF";
        var encoded = model.EncodeFrame(value);
        Assert.That(encoded.EncodingId, Is.EqualTo(new UaNodeId("CSharp.Frame.Binary", 2)));
        Assert.That(encoded.Body, Is.EqualTo(Convert.FromHexString(golden)));
        var decoded = model.DecodeFrame(encoded);
        Assert.That(decoded.ContentEquals(value), Is.True);
        Assert.That(decoded.HasMode, Is.False);
        Assert.That(decoded.HasLabel, Is.True);
        Assert.That(decoded.Label, Is.Null);
        Assert.That(decoded.Blobs, Is.EqualTo(new byte[]?[] { null, Array.Empty<byte>() }));
        var clone = decoded.DeepClone();
        clone.Nested!.Counter++;
        Assert.That(decoded.Nested!.Counter, Is.EqualTo(42));
        Assert.That(clone.ContentEquals(decoded), Is.False);
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors.Concat(external.Descriptors));
        var dynamic = registry.Decode(encoded)!;
        Assert.That(dynamic["TinyCode"], Is.EqualTo((sbyte)(-1)));
        Assert.That(dynamic["ShortCode"], Is.EqualTo((short)(-2)));
        Assert.That(dynamic["StateCode"], Is.EqualTo(-3));
        Assert.That(dynamic["WideCode"], Is.EqualTo(long.MinValue));
        Assert.That(((UaStructureValue)dynamic["Nested"]!)["Counter"], Is.EqualTo(42));
        Assert.That(registry.Encode(dynamic).Body, Is.EqualTo(Convert.FromHexString(golden)));
        Assert.That(model.Tiny.EnumStorage, Is.EqualTo(UaBuiltInType.SByte));
        Assert.That(model.Short.EnumStorage, Is.EqualTo(UaBuiltInType.Int16));
        Assert.That(model.State.EnumStorage, Is.EqualTo(UaBuiltInType.Int32));
        Assert.That(model.Wide.EnumStorage, Is.EqualTo(UaBuiltInType.Int64));
        Assert.That(model.Wide.EnumMembers.Select(member => member.Value), Is.EqualTo(new[] { long.MinValue, long.MaxValue }));
        Assert.That(model.Tiny.EnumMembers.Select(member => member.Value), Is.EqualTo(new long[] { sbyte.MinValue, sbyte.MinValue }));
        Assert.That(model.Tiny.EnumMembers[0].DisplayName, Is.EqualTo(new UaLocalizedText("最低", "zh-CN")));
        Assert.That(model.Tiny.EnumMembers[0].Description, Is.EqualTo(new UaLocalizedText("", "")));
        Assert.That(model.Tiny.EnumMembers[1].DisplayName, Is.EqualTo(new UaLocalizedText("", null)));
        Assert.That(model.Tiny.EnumMembers[1].Description, Is.EqualTo(new UaLocalizedText(null, "en")));
    }

    /// <summary>
    /// Union、矩阵、派生 ExtensionObject 和两类 OptionSet 复用实际生成 codec 与值操作。
    /// </summary>
    [Test]
    public void CompiledUnionsMatricesAndOptionSetsUseTheSameWireContracts()
    {
        var model = new CSharpModel(Namespaces);
        var choice = new CSharpModel.ChoiceValue { Selection = CSharpModel.ChoiceSelection.Numbers, Numbers = new[] { long.MinValue, long.MaxValue }, Text = "dormant" };
        const string golden = "02000000020000000000000000000080FFFFFFFFFFFFFF7F";
        Assert.That(model.EncodeChoice(choice).Body, Is.EqualTo(Convert.FromHexString(golden)));
        var clone = choice.DeepClone();
        Assert.That(clone.Text, Is.Null);
        clone.Numbers![0] = 0;
        Assert.That(choice.Numbers![0], Is.EqualTo(long.MinValue));
        Assert.That(choice.ContentEquals(clone), Is.False);
        var child = model.EncodeFrame(new CSharpModel.FrameValue { Nested = new CSharpExternalModel.ExternalValue() });
        var matrix = new CSharpModel.MatrixValue { Grid = new UaMatrix(new[] { 1.0, -2.0, double.NaN, 0.0 }, new[] { 2, 2 }), Child = child };
        var returned = model.DecodeMatrix(model.EncodeMatrix(matrix));
        Assert.That(returned.Grid!.Dimensions.ToArray(), Is.EqualTo(new[] { 2, 2 }));
        Assert.That(returned.Grid.Values, Is.EqualTo(matrix.Grid.Values));
        Assert.That(returned.Child.EncodingId, Is.EqualTo(child.EncodingId));
        Assert.That(returned.Child.Encoding, Is.EqualTo(child.Encoding));
        Assert.That(returned.Child.Body, Is.EqualTo(child.Body));
        var matrixClone = returned.DeepClone();
        Assert.That(matrixClone.Grid!.Values, Is.Not.SameAs(returned.Grid.Values));
        Assert.That(matrixClone.Child.Body, Is.Not.SameAs(returned.Child.Body));
        Assert.That((ulong)CSharpModel.FlagsValue.High, Is.EqualTo(1UL << (sizeof(ulong) * 8 - 1)));
        Assert.That(model.Flags.EnumMembers.Select(member => member.Value), Is.EqualTo(new long[] { 0, sizeof(ulong) * 8 - 1 }));
        Assert.That(model.Flags.EnumMembers[1].DisplayName, Is.EqualTo(new UaLocalizedText(null, "zh-CN")));
        Assert.That(model.Flags.EnumMembers[1].Description, Is.EqualTo(new UaLocalizedText("", "en")));
        Assert.That(model.Features.EnumMembers[1].DisplayName, Is.EqualTo(new UaLocalizedText("", null)));
        Assert.That(model.Features.EnumMembers[1].Description, Is.EqualTo(new UaLocalizedText(null, "en")));
        var features = new CSharpModel.FeaturesValue();
        features.SetBit(CSharpModel.FeaturesBit.Extended, true);
        Assert.That(features.GetBit(CSharpModel.FeaturesBit.Extended), Is.True);
        Assert.That(features.Value, Is.EqualTo(new byte[] { 0, 2 }));
        Assert.That(features.ValidBits, Is.EqualTo(new byte[] { 0, 2 }));
        var roundTrip = model.DecodeFeatures(model.EncodeFeatures(features));
        Assert.That(roundTrip.ContentEquals(features), Is.True);
        roundTrip.SetBit(CSharpModel.FeaturesBit.Extended, null);
        Assert.That(features.GetBit(CSharpModel.FeaturesBit.Extended), Is.True);
        Assert.That(roundTrip.GetBit(CSharpModel.FeaturesBit.Extended), Is.Null);
    }

    /// <summary>
    /// 业务 URI 中的四种零或空身份仍然独立；字节串、Byte 数组与协议别名不能被 CLR 存储形状混淆。
    /// </summary>
    [Test]
    public void LocalIdentityFormsAndExplicitStorageRemainDistinctAfterBinding()
    {
        var model = new CSharpModel(Namespaces);
        var identities = new[] { model.ZeroNumericDataTypeId, model.EmptyTextDataTypeId, model.EmptyGuidDataTypeId, model.EmptyOpaqueDataTypeId };
        Assert.That(identities.Select(id => id.ToString()), Is.EqualTo(new[]
        {
            "ns=2;i=0", "ns=2;s=", "ns=2;g=00000000-0000-0000-0000-000000000000", "ns=2;b="
        }));
        Assert.That(identities.Select(id => id.IsNull), Is.All.False);
        Assert.That(identities.Distinct().Count(), Is.EqualTo(identities.Length));
        Assert.That(model.Storage.Fields.Select(field => field.DataTypeId), Is.EqualTo(new[]
        {
            UaNodeIds.ByteString, UaNodeIds.Byte, UaNodeIds.StatusCode, UaNodeIds.XmlElement, UaNodeIds.Double, model.ZeroNumericDataTypeId
        }));
        Assert.That(model.Storage.Fields.Select(field => field.IsArray), Is.EqualTo(new[] { false, true, false, false, true, false }));
        Assert.That(model.Storage.Fields[4].ArrayRank, Is.EqualTo(2));
        var original = new CSharpModel.StorageValue
        {
            Bytes = null, ByteArray = Array.Empty<byte>(), Status = UaStatusCodes.BadNodeIdUnknown, Xml = "<值 />",
            Grid = new UaMatrix(new[] { 1.0, -2.0 }, new[] { 1, 2 }), Alias = uint.MaxValue
        };
        var body = model.EncodeStorage(original);
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors.Concat(new CSharpExternalModel(Namespaces).Descriptors));
        var dynamic = registry.Decode(body)!;
        Assert.That(dynamic["Bytes"], Is.Null);
        Assert.That(dynamic["ByteArray"], Is.EqualTo(Array.Empty<byte>()));
        Assert.That(dynamic["Status"], Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(dynamic["Xml"], Is.EqualTo("<值 />"));
        Assert.That(dynamic["Alias"], Is.EqualTo(uint.MaxValue));
        Assert.That(((UaMatrix)dynamic["Grid"]!).Values, Is.EqualTo(new[] { 1.0, -2.0 }));
        Assert.That(model.DecodeStorage(registry.Encode(dynamic)).ContentEquals(original), Is.True);
    }

    /// <summary>
    /// C# 与 XML 的父类型和双向字段依赖进入同一图，生成类型引用必须绑定真实所属模型。
    /// </summary>
    [Test]
    public void CSharpAndNodeSetShareInheritanceAndRecursiveFieldDependencies()
    {
        const string nodeSet = """
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
              <NamespaceUris><Uri>urn:test:csharp:xml</Uri><Uri>urn:test:csharp:consumer</Uri></NamespaceUris>
              <UADataType NodeId="ns=1;s=XmlBase" BrowseName="1:XmlBase" IsAbstract="true">
                <References><Reference ReferenceType="HasSubtype" IsForward="false">Structure</Reference></References>
                <Definition Name="XmlBase"><Field Name="Sequence" DataType="UInt64" /></Definition>
              </UADataType>
              <UADataType NodeId="ns=1;s=XmlNested" BrowseName="1:XmlNested">
                <References><Reference ReferenceType="HasSubtype" IsForward="false">Structure</Reference>
                  <Reference ReferenceType="HasEncoding">ns=1;s=XmlNested.Binary</Reference></References>
                <Definition Name="XmlNested"><Field Name="Packet" DataType="ns=2;s=Packet" IsOptional="true" /></Definition>
              </UADataType>
              <UAObject NodeId="ns=1;s=XmlNested.Binary" BrowseName="Default Binary" />
            </UANodeSet>
            """;
        var source = Source.Replace("ModelName = \"ConsumerModel\"", "ModelName = \"ConsumerModel\", BaseDataTypeId = \"s=XmlBase\", BaseNamespaceUri = \"urn:test:csharp:xml\"")
            .Replace("[UaField(0)]", "[UaField(0, DataTypeId = \"s=XmlNested\", NamespaceUri = \"urn:test:csharp:xml\")]")
            .Replace("public int Counter", "public UaStructureValue? Counter");
        var input = new GeneratorInput("Mixed.NodeSet2.xml", nodeSet);
        var compilation = Compile(source, out var driver, input);
        Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(2));
        var packet = compilation.GetTypeByMetadataName("Consumer.Generated.ConsumerModel+PacketValue")!;
        Assert.That(((IPropertySymbol)packet.GetMembers("Sequence").Single()).Type.SpecialType, Is.EqualTo(SpecialType.System_UInt64));
        Assert.That(((IPropertySymbol)packet.GetMembers("Counter").Single()).Type.ToDisplayString(),
            Is.EqualTo("TGateway.OpcUa.Models.MixedModel.XmlNestedValue?"));
        var nested = compilation.GetTypeByMetadataName("TGateway.OpcUa.Models.MixedModel+XmlNestedValue")!;
        Assert.That(((IPropertySymbol)nested.GetMembers("Packet").Single()).Type.ToDisplayString(),
            Is.EqualTo("Consumer.Generated.ConsumerModel.PacketValue?"));
        driver = driver.RemoveAdditionalTexts(ImmutableArray.Create<AdditionalText>(input)).RunGenerators(CreateCompilation(source));
        Assert.That(driver.GetRunResult().Diagnostics.Single().Id, Is.EqualTo("TGUA002"));
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty);
        driver = driver.AddAdditionalTexts(ImmutableArray.Create<AdditionalText>(input))
            .RunGeneratorsAndUpdateCompilation(CreateCompilation(source), out var recovered, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(recovered.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(2));
    }

    /// <summary>
    /// 同一增量 driver 必须替换真实字段类型，并在特性删除后移除整个输出，不保留旧模型。
    /// </summary>
    [Test]
    public void DeclarationChangesAndRemovalInvalidateIncrementalOutput()
    {
        var first = Compile(Source, out var driver);
        Assert.That(((IPropertySymbol)first.GetTypeByMetadataName("Consumer.Generated.ConsumerModel+PacketValue")!
            .GetMembers("Counter").Single()).Type.SpecialType, Is.EqualTo(SpecialType.System_Int32));
        var changed = CreateCompilation(Source.Replace("public int Counter", "public long Counter"));
        driver = driver.RunGeneratorsAndUpdateCompilation(changed, out var updated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(updated.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(((IPropertySymbol)updated.GetTypeByMetadataName("Consumer.Generated.ConsumerModel+PacketValue")!
            .GetMembers("Counter").Single()).Type.SpecialType, Is.EqualTo(SpecialType.System_Int64));
        var removed = CreateCompilation(Source.Replace("[UaDataType(", "[System.Obsolete(")
            .Replace("\"urn:test:csharp:consumer\", \"s=Packet\", BinaryEncodingId = \"s=Packet.Binary\",\n    ModelNamespace = \"Consumer.Generated\", ModelName = \"ConsumerModel\"", "\"Declaration no longer participates in generation.\""));
        driver = driver.RunGeneratorsAndUpdateCompilation(removed, out var withoutModel, out diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(withoutModel.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty);
        Assert.That(withoutModel.GetTypeByMetadataName("Consumer.Generated.ConsumerModel"), Is.Null);
    }

    /// <summary>
    /// 特性所在文件未变时，另一 partial 的字段修改或移除仍必须使生成模型更新。
    /// </summary>
    [Test]
    public void PartialMemberChangesAreTrackedWithoutDuplicatingTheDeclaration()
    {
        var declaration = CSharpSyntaxTree.ParseText(Source.Replace("sealed class Packet", "sealed partial class Packet"));
        const string part = """
            using TGateway.OpcUa;
            namespace Consumer;
            /// <summary>
            /// 独立 partial 文件提供第二个线字段。
            /// </summary>
            public sealed partial class Packet
            {
                /// <summary>
                /// 变更该字段不触碰数据类型特性所在文件。
                /// </summary>
                [UaField(1)]
                public string? Note { get; set; }
            }
            """;
        var partial = CSharpSyntaxTree.ParseText(part);
        var compilation = CSharpCompilation.Create("PartialModelConsumer", new[] { declaration, partial }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() });
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(generated.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(1));
        Assert.That(generated.GetTypeByMetadataName("Consumer.Generated.ConsumerModel+PacketValue")!.GetMembers("Note"), Has.Length.EqualTo(1));
        var changed = compilation.ReplaceSyntaxTree(partial, CSharpSyntaxTree.ParseText(part.Replace("UaField(1)", "UaField(2)")));
        driver = driver.RunGenerators(changed);
        Assert.That(driver.GetRunResult().Diagnostics.Single().Id, Is.EqualTo("TGUA002"));
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation.RemoveSyntaxTrees(partial), out var removed, out diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(removed.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(removed.GetTypeByMetadataName("Consumer.Generated.ConsumerModel+PacketValue")!.GetMembers("Note"), Is.Empty);
        Assert.That(removed.GetTypeByMetadataName("Consumer.Generated.ConsumerModel+PacketValue")!.GetMembers("Counter"), Has.Length.EqualTo(1));
    }

    /// <summary>原始class绑定由显式特性控制，同一增量driver撤销后移除全部入口，再启用仍可编译真实消费者。</summary>
    [Test]
    public void OriginalClassBindingOptInTracksIncrementalChangesAndRemoval()
    {
        var source = Source.Replace("ModelName = \"ConsumerModel\"", "ModelName = \"ConsumerModel\", GenerateClassBinding = true");
        var compilation = Compile(source, out var driver);
        var model = compilation.GetTypeByMetadataName("Consumer.Generated.ConsumerModel")!;
        var binding = (IMethodSymbol)model.GetMembers("CreatePacketClassBinding").Single();
        Assert.That(binding.ReturnType.ToDisplayString(), Is.EqualTo("TGateway.OpcUa.UaNodeValueBinding<Consumer.Packet>"));
        var consumer = source + """

            /// <summary>真实消费者把原始class直接交给节点初始化和更新，无反射调用。</summary>
            public static class NodeConsumer
            {
                /// <summary>绑定实例固定目录并复用于后继更新。</summary>
                public static UaNode Build(Packet initial, Packet next)
                {
                    var model = new Consumer.Generated.ConsumerModel(new[] { "http://opcfoundation.org/UA/", "urn:test:csharp:consumer" });
                    var binding = model.CreatePacketClassBinding();
                    var node = UaNode.CreateVariable(new UaNodeId("Current", 1), new UaQualifiedName(1, "Current"), default, initial, binding);
                    node.UpdateValue(next, binding);
                    return node;
                }
            }
            """;
        Compile(consumer, out _);
        driver = driver.RunGeneratorsAndUpdateCompilation(CreateCompilation(Source), out var disabled, out var diagnostics);
        Assert.That(diagnostics, Is.Empty); Assert.That(disabled.GetDiagnostics().Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(disabled.GetTypeByMetadataName("Consumer.Generated.ConsumerModel")!.GetMembers("CreatePacketClassBinding"), Is.Empty);
        driver = driver.RunGeneratorsAndUpdateCompilation(CreateCompilation(source.Replace("public int Counter", "public long Counter")), out var changed, out diagnostics);
        Assert.That(diagnostics, Is.Empty); Assert.That(changed.GetDiagnostics().Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(((IPropertySymbol)changed.GetTypeByMetadataName("Consumer.Generated.ConsumerModel+PacketValue")!.GetMembers("Counter").Single()).Type.SpecialType,
            Is.EqualTo(SpecialType.System_Int64));
        driver = driver.RunGenerators(CreateCompilation("namespace Consumer; public sealed class Empty { }"));
        Assert.That(driver.GetRunResult().GeneratedTrees, Is.Empty);
    }

    /// <summary>错误getter、存在位、Union控制和不具备静态表示的成员统一给生成诊断，不能留下编译失败的部分模型。</summary>
    [TestCase("private-getter")]
    [TestCase("missing-presence")]
    [TestCase("wrong-presence")]
    [TestCase("required-presence")]
    [TestCase("missing-selector")]
    [TestCase("wrong-selector")]
    [TestCase("object-field")]
    [TestCase("file-local-type")]
    public void InvalidOriginalClassBindingsRejectTheCompleteOutput(string fault)
    {
        var source = Source.Replace("ModelName = \"ConsumerModel\"", "ModelName = \"ConsumerModel\", GenerateClassBinding = true");
        source = fault switch
        {
            "private-getter" => source.Replace("{ get; set; }", "{ private get; set; }"),
            "missing-presence" => source.Replace("UaField(0)", "UaField(0, IsOptional = true, PresenceMember = \"Absent\")"),
            "wrong-presence" => source.Replace("UaField(0)", "UaField(0, IsOptional = true, PresenceMember = \"Counter\")"),
            "required-presence" => source.Replace("UaField(0)", "UaField(0, PresenceMember = \"Absent\")"),
            "missing-selector" => source.Replace("GenerateClassBinding = true", "GenerateClassBinding = true, Kind = UaTypeKind.Union"),
            "wrong-selector" => source.Replace("GenerateClassBinding = true", "GenerateClassBinding = true, Kind = UaTypeKind.Union, UnionSelectorMember = \"Counter\""),
            "object-field" => source.Replace("public int Counter", "public object? Counter"),
            _ => source.Replace("public sealed class Packet", "file sealed class Packet")
        };
        var result = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }).RunGenerators(CreateCompilation(source)).GetRunResult();
        Assert.That(result.Diagnostics, Has.Length.EqualTo(1)); Assert.That(result.Diagnostics[0].Id, Is.EqualTo("TGUA002"));
        Assert.That(result.Diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Error)); Assert.That(result.GeneratedTrees, Is.Empty);
        Assert.That(Compile(Source.Replace("ModelName = \"ConsumerModel\"", "ModelName = \"ConsumerModel\", GenerateClassBinding = true"), out _)
            .GetTypeByMetadataName("Consumer.Generated.ConsumerModel")!.GetMembers("CreatePacketClassBinding"), Has.Length.EqualTo(1));
    }

    /// <summary>
    /// 声明身份、字段合同和生成名称的损坏必须拒绝整批，不能把错误字段默默跳过。
    /// </summary>
    [TestCase("RelativeUri")]
    [TestCase("StandardUri")]
    [TestCase("IndexedId")]
    [TestCase("BadId")]
    [TestCase("GenericType")]
    [TestCase("MissingEncoding")]
    [TestCase("OverlappingEncoding")]
    [TestCase("InvalidModelName")]
    [TestCase("InvalidNamespace")]
    [TestCase("KeywordNamespace")]
    [TestCase("KeywordType")]
    [TestCase("KeywordField")]
    [TestCase("MissingFieldAttribute")]
    [TestCase("PrivateFieldAttribute")]
    [TestCase("StaticFieldAttribute")]
    [TestCase("OrderGap")]
    [TestCase("NullableRequired")]
    [TestCase("RankMismatch")]
    [TestCase("StorageMismatch")]
    [TestCase("UnknownClrType")]
    [TestCase("MatrixMissingType")]
    [TestCase("MatrixRankOne")]
    [TestCase("MissingBase")]
    [TestCase("InvalidClassKind")]
    [TestCase("DuplicateIdentity")]
    [TestCase("CrossInputNodeIdentity")]
    [TestCase("DuplicateOrder")]
    [TestCase("ConflictingFieldTypes")]
    [TestCase("NamespaceWithoutIdentity")]
    [TestCase("AutoFieldTarget")]
    [TestCase("OptionalUnion")]
    public void InvalidDeclarationsNeverPublishPartialModels(string scenario)
    {
        var source = scenario switch
        {
            "RelativeUri" => Source.Replace("urn:test:csharp:consumer", "relative"),
            "StandardUri" => Source.Replace("urn:test:csharp:consumer", UaBinarySchema.UaNamespaceUri),
            "IndexedId" => Source.Replace("\"s=Packet\"", "\"ns=1;s=Packet\""),
            "BadId" => Source.Replace("\"s=Packet\"", "\"b=not-base64\""),
            "GenericType" => Source.Replace("class Packet", "class Packet<T>"),
            "MissingEncoding" => Source.Replace(", BinaryEncodingId = \"s=Packet.Binary\"", ""),
            "OverlappingEncoding" => Source.Replace("s=Packet.Binary", "s=Packet"),
            "InvalidModelName" => Source.Replace("\"ConsumerModel\"", "\"class\""),
            "InvalidNamespace" => Source.Replace("Consumer.Generated", "Consumer..Generated"),
            "KeywordNamespace" => Source.Replace("Consumer.Generated", "Consumer.class"),
            "KeywordType" => Source.Replace("ModelName = \"ConsumerModel\"", "ModelName = \"ConsumerModel\", Name = \"class\""),
            "KeywordField" => Source.Replace("UaField(0)", "UaField(0, Name = \"class\")"),
            "MissingFieldAttribute" => Source.Replace("[UaField(0)]", ""),
            "PrivateFieldAttribute" => Source.Replace("public int Counter", "private int Counter"),
            "StaticFieldAttribute" => Source.Replace("public int Counter", "public static int Counter"),
            "OrderGap" => Source.Replace("UaField(0)", "UaField(1)"),
            "NullableRequired" => Source.Replace("public int Counter", "public int? Counter"),
            "RankMismatch" => Source.Replace("UaField(0)", "UaField(0, ValueRank = 2)"),
            "StorageMismatch" => Source.Replace("UaField(0)", "UaField(0, BuiltInType = UaBuiltInType.String)"),
            "UnknownClrType" => Source.Replace("public int Counter", "public System.DateTimeOffset Counter"),
            "MatrixMissingType" => Source.Replace("public int Counter", "public UaMatrix? Counter"),
            "MatrixRankOne" => Source.Replace("public int Counter", "public UaMatrix? Counter")
                .Replace("UaField(0)", "UaField(0, DataType = typeof(double), ValueRank = 1)"),
            "MissingBase" => Source.Replace("ModelName = \"ConsumerModel\"", "ModelName = \"ConsumerModel\", BaseDataTypeId = \"s=Missing\""),
            "InvalidClassKind" => Source.Replace("ModelName = \"ConsumerModel\"", "ModelName = \"ConsumerModel\", Kind = UaTypeKind.Enumeration"),
            "DuplicateIdentity" => Source + "\n" + Source.Substring(Source.IndexOf("/// <summary>", StringComparison.Ordinal)).Replace("class Packet", "class AnotherPacket"),
            "CrossInputNodeIdentity" => Source,
            "DuplicateOrder" => Source.Replace("public int Counter { get; set; }", "public int Counter { get; set; }\n    /// <summary>\n    /// 独立数据成员故意重复线顺序。\n    /// </summary>\n    [UaField(0)]\n    public int Another { get; set; }"),
            "ConflictingFieldTypes" => Source.Replace("UaField(0)", "UaField(0, DataType = typeof(int), BuiltInType = UaBuiltInType.Int32)"),
            "NamespaceWithoutIdentity" => Source.Replace("UaField(0)", "UaField(0, NamespaceUri = \"urn:ambiguous\")"),
            "AutoFieldTarget" => Source.Replace("[UaField(0)]", "[field: UaField(0)]"),
            "OptionalUnion" => Source.Replace("ModelName = \"ConsumerModel\"", "ModelName = \"ConsumerModel\", Kind = UaTypeKind.Union")
                .Replace("UaField(0)", "UaField(0, IsOptional = true)"),
            _ => throw new InvalidOperationException("Unknown C# declaration corruption scenario.")
        };
        const string conflict = """
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
              <NamespaceUris><Uri>urn:test:csharp:consumer</Uri></NamespaceUris>
              <UADataType NodeId="ns=1;s=Packet.Binary" BrowseName="1:Other" IsAbstract="true">
                <References><Reference ReferenceType="HasSubtype" IsForward="false">Structure</Reference></References>
                <Definition Name="Other" />
              </UADataType>
            </UANodeSet>
            """;
        var additional = scenario == "CrossInputNodeIdentity" ? new[] { new GeneratorInput("Conflict.NodeSet2.xml", conflict) } : Array.Empty<GeneratorInput>();
        var driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }, additional)
            .RunGenerators(CreateCompilation(source));
        var result = driver.GetRunResult();
        Assert.That(result.Diagnostics, Has.Length.EqualTo(1));
        Assert.That(result.Diagnostics[0].Id, Is.EqualTo("TGUA002"));
        Assert.That(result.Diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Error));
        Assert.That(result.GeneratedTrees, Is.Empty);
        Assert.That(Compile(Source, out _).GetTypeByMetadataName("Consumer.Generated.ConsumerModel+PacketValue"), Is.Not.Null);
    }

    /// <summary>
    /// 每种 unsigned 位集合存储都按位索引生成真实掩码，最大位不能因 signed 转换或错误宽度被截断。
    /// </summary>
    [TestCase("byte", sizeof(byte) * 8)]
    [TestCase("ushort", sizeof(ushort) * 8)]
    [TestCase("uint", sizeof(uint) * 8)]
    [TestCase("ulong", sizeof(ulong) * 8)]
    public void EveryUnsignedOptionSetStorageGeneratesItsHighestMask(string storage, int width)
    {
        var source = EnumSource(storage, "UaTypeKind.IntegerOptionSet", "High = " + (width - 1));
        var generated = Compile(source, out _).GetTypeByMetadataName("Consumer.Generated.ConsumerModel+PacketValue")!;
        var mask = ((IFieldSymbol)generated.GetMembers("High").Single()).ConstantValue;
        Assert.That(Convert.ToUInt64(mask), Is.EqualTo(1UL << (width - 1)));
        Assert.That(generated.EnumUnderlyingType!.SpecialType, Is.EqualTo(storage switch
        {
            "byte" => SpecialType.System_Byte, "ushort" => SpecialType.System_UInt16,
            "uint" => SpecialType.System_UInt32, _ => SpecialType.System_UInt64
        }));
    }

    /// <summary>
    /// 同一 URI 可由文件字典与多个 C# 绑定类共同提供不同枚举，自动宽度声明不能误判成重复外部字典。
    /// </summary>
    [Test]
    public void CSharpEnumGroupsShareNamespaceWithAnExplicitFileDictionary()
    {
        const string nodeSet = """
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
              <NamespaceUris><Uri>urn:test:csharp:consumer</Uri></NamespaceUris>
              <UADataType NodeId="ns=1;s=FileEnum" BrowseName="1:FileEnum">
                <References><Reference ReferenceType="HasSubtype" IsForward="false">Enumeration</Reference></References>
              </UADataType>
            </UANodeSet>
            """;
        const string bsd = """
            <opc:TypeDictionary xmlns:opc="http://opcfoundation.org/BinarySchema/" TargetNamespace="urn:test:csharp:consumer">
              <opc:EnumeratedType Name="FileEnum" LengthInBits="16"><opc:EnumeratedValue Name="Maximum" Value="32767" /></opc:EnumeratedType>
            </opc:TypeDictionary>
            """;
        var source = EnumSource("long", "UaTypeKind.Enumeration", "Minimum = long.MinValue");
        var other = EnumSource("sbyte", "UaTypeKind.Enumeration", "Minimum = sbyte.MinValue");
        source += "\n" + other.Substring(other.IndexOf("/// <summary>", StringComparison.Ordinal))
            .Replace("Packet", "OtherEnum").Replace("ConsumerModel", "OtherModel");
        var compilation = Compile(source, out var driver, new GeneratorInput("Shared.NodeSet2.xml", nodeSet), new GeneratorInput("Shared.bsd", bsd));
        Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(3));
        var wide = compilation.GetTypeByMetadataName("Consumer.Generated.ConsumerModel+PacketValue")!;
        var tiny = compilation.GetTypeByMetadataName("Consumer.Generated.OtherModel+OtherEnumValue")!;
        var file = compilation.GetTypeByMetadataName("TGateway.OpcUa.Models.SharedModel+FileEnumValue")!;
        Assert.That(((IFieldSymbol)wide.GetMembers("Minimum").Single()).ConstantValue, Is.EqualTo(long.MinValue));
        Assert.That(((IFieldSymbol)tiny.GetMembers("Minimum").Single()).ConstantValue, Is.EqualTo(sbyte.MinValue));
        Assert.That(((IFieldSymbol)file.GetMembers("Maximum").Single()).ConstantValue, Is.EqualTo(short.MaxValue));
    }

    /// <summary>
    /// signed/unsigned、位索引上下界、重复位和元数据冲突不能被转换为另一种枚举语义。
    /// </summary>
    [TestCase("UnsignedOrdinary")]
    [TestCase("WrongBitStorage")]
    [TestCase("BitAtWidth")]
    [TestCase("NegativeBit")]
    [TestCase("DuplicateBit")]
    [TestCase("OverflowBit")]
    [TestCase("DuplicateSymbol")]
    [TestCase("KeywordSymbol")]
    [TestCase("FlagsMasks")]
    public void InvalidEnumDeclarationsRejectTheWholeBatch(string scenario)
    {
        var source = scenario switch
        {
            "UnsignedOrdinary" => EnumSource("byte", "UaTypeKind.Enumeration", "Value = 0"),
            "WrongBitStorage" => EnumSource("int", "UaTypeKind.IntegerOptionSet", "Value = 0"),
            "BitAtWidth" => EnumSource("ulong", "UaTypeKind.IntegerOptionSet", "Value = 64"),
            "NegativeBit" => EnumSource("int", "UaTypeKind.OptionSet", "Value = -1", true),
            "DuplicateBit" => EnumSource("ushort", "UaTypeKind.IntegerOptionSet", "One = 5, Other = 5"),
            "OverflowBit" => EnumSource("ulong", "UaTypeKind.IntegerOptionSet", "Value = ulong.MaxValue"),
            "DuplicateSymbol" => EnumSource("long", "UaTypeKind.Enumeration", "[UaEnumValue(Name = \"Same\")] One = 1, [UaEnumValue(Name = \"Same\")] Other = 2"),
            "KeywordSymbol" => EnumSource("int", "UaTypeKind.Enumeration", "[UaEnumValue(Name = \"class\")] One = 1"),
            "FlagsMasks" => EnumSource("uint", "UaTypeKind.IntegerOptionSet", "Value = 1").Replace("public enum", "[System.Flags]\npublic enum"),
            _ => throw new InvalidOperationException("Unknown C# enum corruption scenario.")
        };
        var result = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() })
            .RunGenerators(CreateCompilation(source)).GetRunResult();
        Assert.That(result.Diagnostics.Single().Id, Is.EqualTo("TGUA002"));
        Assert.That(result.Diagnostics.Single().Severity, Is.EqualTo(DiagnosticSeverity.Error));
        Assert.That(result.GeneratedTrees, Is.Empty);
    }

    /// <summary>
    /// 枚举夹具共用真实特性，但成员值由每个边界用例独立提供。
    /// </summary>
    private static string EnumSource(string storage, string kind, string members, bool encoding = false)
    {
        return Source.Substring(0, Source.IndexOf("public sealed class", StringComparison.Ordinal))
            .Replace(", BinaryEncodingId = \"s=Packet.Binary\"", encoding ? ", BinaryEncodingId = \"s=Packet.Binary\"" : "")
            .Replace("ModelName = \"ConsumerModel\"", "ModelName = \"ConsumerModel\", Kind = " + kind)
            + "public enum Packet : " + storage + "\n{\n    /// <summary>\n    /// 独立数值边界和元数据输入。\n    /// </summary>\n    " + members + "\n}";
    }

    /// <summary>
    /// 声明文本只由测试编译器消费，公开模型输出必须通过真实语义编译后才能核对。
    /// </summary>
    private static CSharpCompilation Compile(string source, out GeneratorDriver driver, params GeneratorInput[] additional)
    {
        var compilation = CreateCompilation(source);
        driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }, additional)
            .RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(generated.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        return (CSharpCompilation)generated;
    }

    /// <summary>
    /// 每次输入都是干净消费者编译，增量 driver 不能从已生成程序集读取旧声明。
    /// </summary>
    private static CSharpCompilation CreateCompilation(string source) => CSharpCompilation.Create("CSharpModelConsumer",
        new[] { CSharpSyntaxTree.ParseText(source) }, References,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
}
