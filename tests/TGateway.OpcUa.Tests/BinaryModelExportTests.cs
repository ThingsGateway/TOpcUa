using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using NUnit.Framework;

using TGateway.OpcUa.Generators;
using TGateway.OpcUa.Models;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 模型包导出后分别由运行时字典解析器和真实 Roslyn 编译消费，约束身份、布局、元数据及整包失败边界。
/// </summary>
public sealed class BinaryModelExportTests
{
    /// <summary>
    /// 明确重排两个业务 URI，源生成的固定索引不能代替当前目录。
    /// </summary>
    private static readonly string[] Namespaces = { UaBinarySchema.UaNamespaceUri, "urn:test:bsd:external", "urn:test:bsd:main" };

    /// <summary>
    /// 消费实际产品程序集和当前框架引用，生成后的编译不使用测试自造运行时类型。
    /// </summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>
    /// 导出的全部旧版布局重新解析后仍能独立解码黄金正文，枚举宽度、数组及跨 URI 引用逐项不变。
    /// </summary>
    [Test]
    public void ExportedBsdGraphPreservesWidthsUrisAndWireFields()
    {
        var model = new BsdLibraryModel(Namespaces);
        var descriptors = model.Descriptors.Concat(new BsdExternalModel(Namespaces).Descriptors).ToArray();
        var package = UaBinaryModelExporter.Export(descriptors, Namespaces);
        Assert.That(package.NodeSets.Keys, Is.EquivalentTo(Namespaces.Skip(1)));
        Assert.That(package.Dictionaries.Keys, Is.EquivalentTo(Namespaces.Skip(1)));
        var parsed = UaBinarySchema.Parse(package.Dictionaries.Values.Select(document => document.ToArray()),
            descriptors.Select(type => new UaBinaryTypeBinding(Namespaces[type.DataTypeId.NamespaceIndex], type.Name,
                type.DataTypeId, type.BinaryEncodingId)));
        foreach (var expected in descriptors)
        {
            var actual = parsed.Single(type => type.DataTypeId == expected.DataTypeId);
            Assert.That(actual.BinaryEncodingId, Is.EqualTo(expected.BinaryEncodingId));
            Assert.That(actual.Kind, Is.EqualTo(expected.Kind));
            Assert.That(actual.EnumStorage, Is.EqualTo(expected.EnumStorage));
            Assert.That(actual.Name, Is.EqualTo(expected.Name));
            Assert.That(actual.NamespaceUri, Is.EqualTo(expected.NamespaceUri));
            Assert.That(actual.Fields, Is.EqualTo(expected.Fields));
            Assert.That(actual.EnumMembers, Is.Empty);
        }
        const string golden = "0201F9FFFFFF2EFBF900000000000000800200000001000000FFFFFFFF"
            + "03000000FFFFFFFF0000000002000000123403000000E99BAA";
        var registry = new UaComplexTypeRegistry();
        registry.Register(parsed);
        var body = new UaExtensionObject(model.DerivedBinaryEncodingId, (byte)UaExtensionObjectEncodings.Binary, Convert.FromHexString(golden));
        var value = registry.Decode(body)!;
        Assert.That(value["TinyCode"], Is.EqualTo((sbyte)(-7)));
        Assert.That(value["WideCode"], Is.EqualTo(long.MinValue));
        Assert.That(((UaStructureValue)value["External"]!)["Label"], Is.EqualTo("雪"));
        Assert.That(registry.Encode(value).Body, Is.EqualTo(Convert.FromHexString(golden)));
        var compilation = Compile(package);
        var generated = compilation.GetTypeByMetadataName("TGateway.OpcUa.Models.Export0Model+WideValue")!;
        Assert.That(generated.EnumUnderlyingType!.SpecialType, Is.EqualTo(SpecialType.System_Int64));
        Assert.That(((IFieldSymbol)generated.GetMembers("Minimum").Single()).ConstantValue, Is.EqualTo(long.MinValue));
        Assert.That(((IFieldSymbol)generated.GetMembers("Maximum").Single()).ConstantValue, Is.EqualTo(long.MaxValue));
    }

    /// <summary>
    /// 同值别名、本地化 null 与空值以及属性节点身份碰撞都不能丢失，业务字段可占用默认控制名前缀。
    /// </summary>
    [Test]
    public void ExportedEnumsRetainLocalizedAliasesAndAvoidPropertyIdentityCollisions()
    {
        var enumId = new UaNodeId("Wide", 1);
        var members = new[]
        {
            new UaEnumMember("Minimum", long.MinValue, new UaLocalizedText("显示<&>", "zh-CN"), new UaLocalizedText("", "")),
            new UaEnumMember("Maximum", long.MaxValue),
            new UaEnumMember("Alias", long.MaxValue, new UaLocalizedText("", null), new UaLocalizedText(null, "en"))
        };
        var enumeration = new UaTypeDescriptor(enumId, default, "Wide", UaTypeKind.Enumeration,
            enumStorage: UaBuiltInType.Int64, enumMembers: members);
        var collision = new UaTypeDescriptor(new UaNodeId(enumId + ".EnumValues", 1), default, "AliasType", UaTypeKind.ScalarAlias,
            enumStorage: UaBuiltInType.Int32);
        var root = new UaTypeDescriptor(new UaNodeId("Packet", 1), new UaNodeId("Packet.Binary", 1), "Packet", UaTypeKind.OptionalStructure,
            new[] { new UaFieldDescriptor("_UaPresent0", enumId), new UaFieldDescriptor("_UaLength1", UaNodeIds.Int32, true, true) });
        var package = UaBinaryModelExporter.Export(new[] { enumeration, root, collision }, Namespaces);
        var document = XDocument.Parse(Encoding.UTF8.GetString(package.NodeSets[Namespaces[1]].Span));
        XNamespace ns = UaNodeSetExporter.NodeSetNamespace;
        XNamespace types = UaNodeSetExporter.TypesNamespace;
        var property = document.Root!.Elements(ns + "UAVariable").Single();
        Assert.That((string?)property.Attribute("NodeId"), Is.EqualTo(new UaNodeId(enumId + ".EnumValues.1", 1).ToString()));
        var entries = property.Descendants(types + "EnumField").ToArray();
        Assert.That(entries.Select(entry => entry.Element(types + "Name")!.Value), Is.EqualTo(new[] { "Minimum", "Maximum", "Alias" }));
        Assert.That(entries.Select(entry => (string)entry.Element(types + "Value")!),
            Is.EqualTo(new[] { long.MinValue.ToString(), long.MaxValue.ToString(), long.MaxValue.ToString() }));
        Assert.That(entries[0].Element(types + "DisplayName")!.Element(types + "Text")!.Value, Is.EqualTo("显示<&>"));
        Assert.That(entries[0].Element(types + "Description")!.Element(types + "Text")!.Value, Is.Empty);
        Assert.That(entries[1].Element(types + "DisplayName")!.Elements(), Is.Empty);
        Assert.That(entries[2].Element(types + "DisplayName")!.Element(types + "Text")!.Value, Is.Empty);
        Assert.That(entries[2].Element(types + "Description")!.Element(types + "Text"), Is.Null);
        Assert.That(entries[2].Element(types + "Description")!.Element(types + "Locale")!.Value, Is.EqualTo("en"));
        var compilation = Compile(package);
        var enumType = compilation.GetTypeByMetadataName("TGateway.OpcUa.Models.Export0Model+WideValue")!;
        Assert.That(((IFieldSymbol)enumType.GetMembers("Alias").Single()).ConstantValue, Is.EqualTo(long.MaxValue));
        var createdMembers = compilation.SyntaxTrees.SelectMany(tree => tree.GetRoot().DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
            .Where(node => compilation.GetSemanticModel(node.SyntaxTree).GetTypeInfo(node).Type?.Name == nameof(UaEnumMember)).ToArray();
        Assert.That(createdMembers, Has.Length.EqualTo(members.Length));
        for (var index = 0; index < members.Length; index++)
        {
            var creation = createdMembers[index];
            var semantic = compilation.GetSemanticModel(creation.SyntaxTree);
            var arguments = creation.ArgumentList!.Arguments;
            Assert.That(semantic.GetConstantValue(arguments[0].Expression).Value, Is.EqualTo(members[index].Name));
            Assert.That(semantic.GetConstantValue(arguments[1].Expression).Value, Is.EqualTo(members[index].Value));
            var display = (ObjectCreationExpressionSyntax)arguments[2].Expression;
            var description = (ObjectCreationExpressionSyntax)arguments[3].Expression;
            Assert.That(semantic.GetConstantValue(display.ArgumentList!.Arguments[0].Expression).Value, Is.EqualTo(members[index].DisplayName.Text));
            Assert.That(semantic.GetConstantValue(display.ArgumentList.Arguments[1].Expression).Value, Is.EqualTo(members[index].DisplayName.Locale));
            Assert.That(semantic.GetConstantValue(description.ArgumentList!.Arguments[0].Expression).Value, Is.EqualTo(members[index].Description.Text));
            Assert.That(semantic.GetConstantValue(description.ArgumentList.Arguments[1].Expression).Value, Is.EqualTo(members[index].Description.Locale));
        }
        var fields = XDocument.Parse(Encoding.UTF8.GetString(package.Dictionaries[Namespaces[1]].Span)).Descendants()
            .Where(element => element.Name.LocalName == "Field").Select(element => (string)element.Attribute("Name")!).ToArray();
        Assert.That(fields.Distinct(StringComparer.Ordinal).Count(), Is.EqualTo(fields.Length));
        Assert.That(fields, Does.Contain("_UaPresent0").And.Contain("_UaLength1"));
        Assert.That(compilation.GetTypeByMetadataName("TGateway.OpcUa.Models.Export0Model+PacketValue")!.GetMembers("Has_UaLength1"), Has.Length.EqualTo(1));
    }

    /// <summary>
    /// 每 URI 单独生成模型类，两个同名结构通过实际数据类型身份区分；矩阵和位集合继续使用现代定义。
    /// </summary>
    [Test]
    public void SameNamesAcrossUrisAndMixedModernLayoutsCompileTogether()
    {
        var left = new UaTypeDescriptor(new UaNodeId("Payload", 1), new UaNodeId("Payload.Binary", 1), "Payload", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Nested", new UaNodeId("Payload", 2)) });
        var right = new UaTypeDescriptor(new UaNodeId("Payload", 2), new UaNodeId("Payload.Binary", 2), "Payload", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Label", UaNodeIds.String) });
        var matrix = new UaTypeDescriptor(new UaNodeId("Matrix", 1), new UaNodeId("Matrix.Binary", 1), "Matrix", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Values", UaNodeIds.Double, true, ArrayRank: UaValueRanks.TwoDimensions) });
        var flags = new UaTypeDescriptor(new UaNodeId("Flags", 2), default, "Flags", UaTypeKind.IntegerOptionSet,
            enumStorage: UaBuiltInType.UInt64, enumMembers: new[] { new UaEnumMember("High", sizeof(ulong) * 8 - 1) });
        var emptyUnion = new UaTypeDescriptor(new UaNodeId("EmptyUnion", 1), new UaNodeId("EmptyUnion.Binary", 1), "EmptyUnion", UaTypeKind.Union);
        var emptyOptional = new UaTypeDescriptor(new UaNodeId("EmptyOptional", 1), new UaNodeId("EmptyOptional.Binary", 1), "EmptyOptional", UaTypeKind.OptionalStructure);
        var package = UaBinaryModelExporter.Export(new[] { left, right, matrix, flags, emptyUnion, emptyOptional }, Namespaces);
        var compilation = Compile(package);
        var value = compilation.GetTypeByMetadataName("TGateway.OpcUa.Models.Export0Model+PayloadValue")!;
        Assert.That(((IPropertySymbol)value.GetMembers("Nested").Single()).Type.ToDisplayString(),
            Is.EqualTo("TGateway.OpcUa.Models.Export1Model.PayloadValue?"));
        var first = XDocument.Parse(Encoding.UTF8.GetString(package.NodeSets[Namespaces[1]].Span));
        XNamespace ns = UaNodeSetExporter.NodeSetNamespace;
        var definitions = first.Root!.Elements(ns + "UADataType").Where(node => node.Element(ns + "Definition") != null)
            .Select(node => (string)node.Attribute("BrowseName")!).ToArray();
        Assert.That(definitions, Is.EquivalentTo(new[] { "1:Matrix", "1:EmptyUnion" }));
        var mask = XDocument.Parse(Encoding.UTF8.GetString(package.Dictionaries[Namespaces[1]].Span)).Descendants()
            .Single(element => element.Name.LocalName == "StructuredType" && (string?)element.Attribute("Name") == "EmptyOptional")
            .Elements().Single();
        Assert.That((string?)mask.Attribute("TypeName"), Is.EqualTo("opc:Bit"));
        Assert.That((string?)mask.Attribute("Length"), Is.EqualTo("32"));
        var high = compilation.GetTypeByMetadataName("TGateway.OpcUa.Models.Export1Model+FlagsValue")!;
        Assert.That(((IFieldSymbol)high.GetMembers("High").Single()).ConstantValue, Is.EqualTo(1UL << (sizeof(ulong) * 8 - 1)));
    }

    /// <summary>
    /// 输出预算按整个包累计 UTF-8 字节，并验证精确边界、少一字节、开始前取消及枚举中取消。
    /// </summary>
    [Test]
    public void PackageQuotaAndCancellationAreAtomicAndRecoverable()
    {
        var descriptors = new BsdLibraryModel(Namespaces).Descriptors.Concat(new BsdExternalModel(Namespaces).Descriptors).ToArray();
        var package = UaBinaryModelExporter.Export(descriptors, Namespaces);
        var total = package.NodeSets.Values.Sum(value => value.Length) + package.Dictionaries.Values.Sum(value => value.Length);
        var exact = UaBinaryModelExporter.Export(descriptors, Namespaces, new UaEncodingLimits(maxMessageLength: total, maxByteStringLength: total));
        Assert.That(exact.NodeSets.Values.Select(value => value.ToArray()), Is.EqualTo(package.NodeSets.Values.Select(value => value.ToArray())));
        Assert.That(exact.Dictionaries.Values.Select(value => value.ToArray()), Is.EqualTo(package.Dictionaries.Values.Select(value => value.ToArray())));
        Assert.That(Assert.Throws<UaException>(() => UaBinaryModelExporter.Export(descriptors, Namespaces,
            new UaEncodingLimits(maxMessageLength: total - 1, maxByteStringLength: total - 1)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        using var before = new CancellationTokenSource();
        before.Cancel();
        Assert.Throws<OperationCanceledException>(() => UaBinaryModelExporter.Export(descriptors, Namespaces, cancellationToken: before.Token));
        using var during = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => UaBinaryModelExporter.Export(CancelDuringEnumeration(descriptors, during), Namespaces,
            cancellationToken: during.Token));
        Assert.Throws<ArgumentException>(() => UaBinaryModelExporter.Export(Array.Empty<UaTypeDescriptor>(), Namespaces));
        Assert.Throws<ArgumentException>(() => UaBinaryModelExporter.Export(descriptors, new[] { "urn:wrong" }));
        var recovered = UaBinaryModelExporter.Export(descriptors, Namespaces);
        Assert.That(recovered.NodeSets.Values.Select(value => value.ToArray()), Is.EqualTo(package.NodeSets.Values.Select(value => value.ToArray())));
    }

    /// <summary>
    /// 完全由现代定义组成的包无需创建空 BSD 输入，结构和整数位集合仍生成可消费的类型及最高位。
    /// </summary>
    [Test]
    public void EntirelyModernPackageDoesNotRequireEmptyDictionaries()
    {
        var flags = new UaTypeDescriptor(new UaNodeId("Features", 1), default, "Features", UaTypeKind.IntegerOptionSet,
            enumStorage: UaBuiltInType.Byte, enumMembers: new[] { new UaEnumMember("High", sizeof(byte) * 8 - 1) });
        var option = new UaTypeDescriptor(new UaNodeId("Extended", 1), new UaNodeId("Extended.Binary", 1), "Extended", UaTypeKind.OptionSet,
            new[] { new UaFieldDescriptor("Value", UaNodeIds.ByteString), new UaFieldDescriptor("ValidBits", UaNodeIds.ByteString) });
        var package = UaBinaryModelExporter.Export(new[] { flags, option }, Namespaces);
        Assert.That(package.Dictionaries, Is.Empty);
        var compiled = Compile(package);
        var generated = compiled.GetTypeByMetadataName("TGateway.OpcUa.Models.Export0Model+FeaturesValue")!;
        Assert.That(generated.EnumUnderlyingType!.SpecialType, Is.EqualTo(SpecialType.System_Byte));
        Assert.That(((IFieldSymbol)generated.GetMembers("High").Single()).ConstantValue, Is.EqualTo((byte)(1 << (sizeof(byte) * 8 - 1))));
        Assert.That(compiled.GetTypeByMetadataName("TGateway.OpcUa.Models.Export0Model+ExtendedValue")!.GetMembers("ValidBits"), Has.Length.EqualTo(1));
    }

    /// <summary>
    /// 输出容器与字典逐份交给冻结参考的真实 XSD 校验，负值和宽枚举元数据不写入有冲突的 BSD 数值属性。
    /// </summary>
    [Test]
    public void ExportedPackagePassesFrozenNodeSetAndBsdSchemas()
    {
        var descriptors = new BsdLibraryModel(Namespaces).Descriptors.Concat(new BsdExternalModel(Namespaces).Descriptors).ToArray();
        var package = UaBinaryModelExporter.Export(descriptors, Namespaces);
        foreach (var document in package.NodeSets.Values)
        {
            ValidateSchema(document, "UANodeSet.xsd");
        }
        foreach (var document in package.Dictionaries.Values)
        {
            ValidateSchema(document, "OPCBinarySchema.xsd");
            var xml = XDocument.Parse(Encoding.UTF8.GetString(document.Span));
            XNamespace ns = UaBinarySchema.NamespaceUri;
            Assert.That(xml.Descendants(ns + "EnumeratedValue").Attributes("Value"), Is.Empty);
        }
        var compilation = Compile(package);
        Assert.That(((IFieldSymbol)compilation.GetTypeByMetadataName("TGateway.OpcUa.Models.Export0Model+WideValue")!
            .GetMembers("Minimum").Single()).ConstantValue, Is.EqualTo(long.MinValue));
    }

    /// <summary>
    /// 宽度越界、无符号普通枚举和重复元数据不能被伪装成可生成的 BSD 包；失败后正确包仍可编译。
    /// </summary>
    [TestCase("SByteRange", UaStatusCodes.BadOutOfRange)]
    [TestCase("Int16Range", UaStatusCodes.BadOutOfRange)]
    [TestCase("Int32Range", UaStatusCodes.BadOutOfRange)]
    [TestCase("Unsigned", UaStatusCodes.BadDataEncodingUnsupported)]
    [TestCase("MemberName", UaStatusCodes.BadTypeMismatch)]
    [TestCase("TypeName", UaStatusCodes.BadTypeMismatch)]
    [TestCase("MissingDependency", UaStatusCodes.BadDataTypeIdUnknown)]
    [TestCase("EncodingOverlap", UaStatusCodes.BadTypeMismatch)]
    public void InvalidPackagesDoNotPublishPartialModels(string scenario, uint status)
    {
        var id = new UaNodeId("Bad", 1);
        var storage = scenario switch { "SByteRange" => UaBuiltInType.SByte, "Int16Range" => UaBuiltInType.Int16,
            "Unsigned" => UaBuiltInType.UInt64, _ => UaBuiltInType.Int32 };
        var number = scenario switch { "SByteRange" => (long)sbyte.MinValue - 1, "Int16Range" => (long)short.MaxValue + 1,
            "Int32Range" => long.MaxValue, _ => 1L };
        var members = scenario == "MemberName" ? new[] { new UaEnumMember("Duplicate", 1), new UaEnumMember("Duplicate", 2) }
            : new[] { new UaEnumMember("Value", number) };
        var types = new[] { new UaTypeDescriptor(id, default, "Bad", UaTypeKind.Enumeration, enumStorage: storage, enumMembers: members) };
        if (scenario == "TypeName")
        {
            types = new[] { types[0], new UaTypeDescriptor(new UaNodeId("Other", 1), default, "Bad", UaTypeKind.Enumeration) };
        }
        if (scenario == "MissingDependency" || scenario == "EncodingOverlap")
        {
            types = new[] { new UaTypeDescriptor(id, scenario == "EncodingOverlap" ? id : new UaNodeId("Bad.Binary", 1), "Bad", UaTypeKind.Structure,
                new[] { new UaFieldDescriptor("Nested", new UaNodeId("Missing", 1)) }) };
        }
        Assert.That(Assert.Throws<UaException>(() => UaBinaryModelExporter.Export(types, Namespaces))!.StatusCode, Is.EqualTo(status));
        var recovered = UaBinaryModelExporter.Export(new BsdExternalModel(Namespaces).Descriptors, Namespaces);
        Assert.That(Compile(recovered).GetTypeByMetadataName("TGateway.OpcUa.Models.Export0Model+ExternalValue"), Is.Not.Null);
    }

    /// <summary>
    /// 属性的错误编码、数值或本地化歧义必须使整批源生成失败，不能只丢弃损坏成员的元数据。
    /// </summary>
    [TestCase("Encoding")]
    [TestCase("DataType")]
    [TestCase("Rank")]
    [TestCase("Count")]
    [TestCase("Value")]
    [TestCase("Text")]
    [TestCase("DuplicateProperty")]
    [TestCase("DuplicateTypeId")]
    [TestCase("DuplicateBody")]
    [TestCase("ForeignLocalizedText")]
    [TestCase("DuplicateValueContainer")]
    [TestCase("MissingName")]
    [TestCase("ConflictWithBsd")]
    public void InvalidEnumValuesNeverPublishPartialGeneratedModels(string scenario)
    {
        var enumeration = new UaTypeDescriptor(new UaNodeId("Wide", 1), default, "Wide", UaTypeKind.Enumeration,
            enumStorage: UaBuiltInType.Int64, enumMembers: new[] { new UaEnumMember("Maximum", long.MaxValue) });
        var package = UaBinaryModelExporter.Export(new[] { enumeration }, Namespaces);
        var document = XDocument.Parse(Encoding.UTF8.GetString(package.NodeSets[Namespaces[1]].Span));
        XNamespace ns = UaNodeSetExporter.NodeSetNamespace;
        XNamespace types = UaNodeSetExporter.TypesNamespace;
        var property = document.Root!.Element(ns + "UAVariable")!;
        switch (scenario)
        {
            case "Encoding": property.Descendants(types + "Identifier").Single().Value = UaNodeIds.EnumValueType.ToString(); break;
            case "DataType": property.SetAttributeValue("DataType", UaNodeIds.Int64.ToString()); break;
            case "Rank": property.SetAttributeValue("ValueRank", UaValueRanks.Scalar); break;
            case "Count": property.Descendants(types + "ExtensionObject").Single().Remove(); break;
            case "Value": property.Descendants(types + "EnumField").Single().Element(types + "Value")!.Value = "9223372036854775808"; break;
            case "Text": property.Descendants(types + "DisplayName").Single().Add(new XElement(types + "Text", "first"), new XElement(types + "Text", "second")); break;
            case "DuplicateTypeId": property.Descendants(types + "ExtensionObject").Single().Add(new XElement(property.Descendants(types + "TypeId").Single())); break;
            case "DuplicateBody": property.Descendants(types + "Body").Single().Add(new XElement(property.Descendants(types + "EnumField").Single())); break;
            case "ForeignLocalizedText": property.Descendants(types + "DisplayName").Single().Add(new XElement("Text", "wrong namespace")); break;
            case "DuplicateValueContainer": property.Add(new XElement(property.Element(ns + "Value")!)); break;
            case "MissingName": property.Descendants(types + "EnumField").Single().Element(types + "Name")!.Value = ""; break;
            case "ConflictWithBsd": property.Descendants(types + "EnumField").Single().Element(types + "Value")!.Value = "0"; break;
            case "DuplicateProperty":
                var duplicate = new XElement(property);
                duplicate.SetAttributeValue("NodeId", new UaNodeId("AnotherProperty", 1));
                document.Root.Add(duplicate);
                break;
            default: throw new InvalidOperationException("Unknown EnumValues corruption scenario.");
        }
        var inputs = Inputs(package);
        inputs[0] = new GeneratorInput("Export0.NodeSet2.xml", document.ToString());
        if (scenario == "ConflictWithBsd")
        {
            var dictionary = XDocument.Parse(Encoding.UTF8.GetString(package.Dictionaries.Values.Single().Span));
            var item = dictionary.Descendants(XName.Get("EnumeratedValue", UaBinarySchema.NamespaceUri)).Single();
            item.SetAttributeValue("Name", "Maximum");
            item.SetAttributeValue("Value", long.MaxValue.ToString());
            inputs[1] = new GeneratorInput("Export0.bsd", dictionary.ToString());
        }
        var compilation = CSharpCompilation.Create("InvalidEnumConsumer", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }, inputs).RunGenerators(compilation);
        var result = driver.GetRunResult();
        Assert.That(result.Diagnostics.Single().Id, Is.EqualTo("TGUA002"));
        Assert.That(result.Diagnostics.Single().Severity, Is.EqualTo(DiagnosticSeverity.Error));
        Assert.That(result.GeneratedTrees, Is.Empty);
    }

    /// <summary>
    /// 每个 URI 的文档具有独立生成类名，字典文件只提供布局而不决定节点身份。
    /// </summary>
    private static GeneratorInput[] Inputs(UaBinaryModelPackage package)
    {
        return package.NodeSets.Values.Select((value, index) => new GeneratorInput("Export" + index + ".NodeSet2.xml", Encoding.UTF8.GetString(value.Span)))
            .Concat(package.Dictionaries.Values.Select((value, index) => new GeneratorInput("Export" + index + ".bsd", Encoding.UTF8.GetString(value.Span)))).ToArray();
    }

    /// <summary>
    /// 整包经过真实编译与错误诊断检查；返回编译语义供只读核对常量和生成字段，不反射执行业务。
    /// </summary>
    private static CSharpCompilation Compile(UaBinaryModelPackage package)
    {
        var compilation = CSharpCompilation.Create("ExportedBsdConsumer", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() }, Inputs(package));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(generated.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(package.NodeSets.Count));
        return (CSharpCompilation)generated;
    }

    /// <summary>
    /// 取消发生在首次描述器已进入校验之后，确保验证部分闭包不会意外返回成功包。
    /// </summary>
    private static IEnumerable<UaTypeDescriptor> CancelDuringEnumeration(UaTypeDescriptor[] types, CancellationTokenSource cancellation)
    {
        yield return types[0];
        cancellation.Cancel();
        yield return types[1];
    }

    /// <summary>
    /// 只读取本工作区冻结标准声明，不构建或加载官方 SDK；禁止 XML 实体与外部 schema 解析。
    /// </summary>
    private static void ValidateSchema(ReadOnlyMemory<byte> document, string schemaName, [CallerFilePath] string testFile = "")
    {
        var workspace = new DirectoryInfo(Path.GetDirectoryName(testFile)!).Parent!.Parent!.Parent!.FullName;
        var schemaPath = Path.Combine(workspace, "opencode", "UA-.NETStandard", "src", "Opc.Ua.Types", "Schema", schemaName);
        Assert.That(File.Exists(schemaPath), Is.True, "Frozen standard schema input is required for this validation.");
        var schemas = new XmlSchemaSet { XmlResolver = null };
        using (var schema = XmlReader.Create(schemaPath, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
        {
            schemas.Add(null, schema);
        }
        schemas.Compile();
        var errors = new List<string>();
        var settings = new XmlReaderSettings { Schemas = schemas, ValidationType = ValidationType.Schema,
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        settings.ValidationEventHandler += (_, args) =>
        {
            if (args.Severity == XmlSeverityType.Error)
            {
                errors.Add(args.Message);
            }
        };
        using var stream = new MemoryStream(document.ToArray(), false);
        using var reader = XmlReader.Create(stream, settings);
        while (reader.Read())
        {
        }
        Assert.That(errors, Is.Empty, schemaName);
    }
}
