using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;
using TGateway.OpcUa.Models;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 位集合由真实生成的业务类型和动态描述器交叉编解码，独立正文覆盖最高位、未知位和空值。
/// </summary>
public sealed class OptionSetTests
{
    /// <summary>
    /// 会话索引刻意偏移，生成模型按 URI 定位而不能沿用源文件的索引一。
    /// </summary>
    private static readonly string[] Namespaces = { UaBinarySchema.UaNamespaceUri, "urn:unrelated", "urn:test:generated:options" };

    /// <summary>
    /// 四种整数、UInt64 数组和两个 ByteString 组成的结构数组的独立小端正文。
    /// </summary>
    private const string PacketBody = "83" + "0380" + "03000080" + "0300000000000080"
        + "02000000" + "0000000000000080" + "0200000000000000"
        + "020000000180" + "FFFFFFFF" + "02000000"
        + "FFFFFFFF00000000" + "000000000100000080";

    /// <summary>
    /// unsigned 掩码包含未命名位，位元数据仍为索引；结构正文不按有效位合并或截断。
    /// </summary>
    [Test]
    public void GeneratedFlagsAndDynamicCodecPreserveEveryWidthAndUnknownBit()
    {
        var model = new OptionSetsModel(Namespaces);
        var value = new OptionSetsModel.PacketValue
        {
            Byte = OptionSetsModel.ByteFlagsValue.Low | OptionSetsModel.ByteFlagsValue.High | (OptionSetsModel.ByteFlagsValue)2,
            Short = OptionSetsModel.ShortFlagsValue.Low | OptionSetsModel.ShortFlagsValue.High | (OptionSetsModel.ShortFlagsValue)2,
            Word = OptionSetsModel.WordFlagsValue.Low | OptionSetsModel.WordFlagsValue.High | (OptionSetsModel.WordFlagsValue)2,
            Long = OptionSetsModel.LongFlagsValue.Low | OptionSetsModel.LongFlagsValue.High | (OptionSetsModel.LongFlagsValue)2,
            Longs = new[] { OptionSetsModel.LongFlagsValue.High, (OptionSetsModel.LongFlagsValue)2 },
            Extended = new OptionSetsModel.ExtendedFlagsValue { Value = new byte[] { 1, 128 }, ValidBits = null },
            Sets = new[] { new OptionSetsModel.ExtendedFlagsValue { Value = null, ValidBits = Array.Empty<byte>() },
                new OptionSetsModel.ExtendedFlagsValue { Value = Array.Empty<byte>(), ValidBits = new byte[] { 128 } } }
        };
        var encoded = model.EncodePacket(value);
        Assert.That(Convert.ToHexString(encoded.Body!), Is.EqualTo(PacketBody));
        Assert.That(encoded.EncodingId.NamespaceIndex, Is.EqualTo(2));
        Assert.That(model.LongFlags.EnumMembers.Select(member => member.Value), Is.EqualTo(new long[] { 0, 63 }));
        Assert.That(model.LongFlags.EnumMembers[1].DisplayName, Is.EqualTo(new UaLocalizedText("最高位", "zh-CN")));
        Assert.That(model.ExtendedFlags.EnumMembers.Select(member => member.Value), Is.EqualTo(new long[] { 0, 71 }));
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors);
        var dynamicValue = registry.Decode(encoded)!;
        Assert.That(dynamicValue["Byte"], Is.EqualTo((byte)131));
        Assert.That(dynamicValue["Short"], Is.EqualTo((ushort)32771));
        Assert.That(dynamicValue["Word"], Is.EqualTo((1u << 31) | 3));
        Assert.That(dynamicValue["Long"], Is.EqualTo((1UL << 63) | 3));
        Assert.That(dynamicValue["Longs"], Is.EqualTo(new[] { 1UL << 63, 2UL }));
        var extended = (UaStructureValue)dynamicValue["Extended"]!;
        Assert.That(extended["Value"], Is.EqualTo(new byte[] { 1, 128 }));
        Assert.That(extended["ValidBits"], Is.Null);
        var decoded = model.DecodePacket(registry.Encode(dynamicValue));
        Assert.That(decoded.Byte, Is.EqualTo(value.Byte));
        Assert.That(decoded.Short, Is.EqualTo(value.Short));
        Assert.That(decoded.Word, Is.EqualTo(value.Word));
        Assert.That(decoded.Long, Is.EqualTo(value.Long));
        Assert.That(decoded.Longs, Is.EqualTo(value.Longs));
        Assert.That(decoded.Sets![0].Value, Is.Null);
        Assert.That(decoded.Sets[0].ValidBits, Is.Empty);
        Assert.That(decoded.Sets[1].Value, Is.Empty);
        Assert.That(decoded.Sets[1].ValidBits, Is.EqualTo(new byte[] { 128 }));
        Assert.That(registry.Encode(dynamicValue).Body, Is.EqualTo(Convert.FromHexString(PacketBody)));
    }

    /// <summary>
    /// 结构位集合保留两个字节串各自的空状态和长度，不能按位宽规范化原始数据。
    /// </summary>
    [TestCase("nulls", "FFFFFFFFFFFFFFFF", TestName = "OptionSet_TwoNullByteStrings")]
    [TestCase("empty", "0000000000000000", TestName = "OptionSet_TwoEmptyByteStrings")]
    [TestCase("different", "0100000080020000000100", TestName = "OptionSet_DifferentByteStringLengths")]
    public void StructureBodyPreservesIndependentByteStrings(string scenario, string expected)
    {
        var model = new OptionSetsModel(Namespaces);
        var value = scenario switch
        {
            "nulls" => new OptionSetsModel.ExtendedFlagsValue(),
            "empty" => new OptionSetsModel.ExtendedFlagsValue { Value = Array.Empty<byte>(), ValidBits = Array.Empty<byte>() },
            _ => new OptionSetsModel.ExtendedFlagsValue { Value = new byte[] { 128 }, ValidBits = new byte[] { 1, 0 } }
        };
        var extension = model.EncodeExtendedFlags(value);
        Assert.That(Convert.ToHexString(extension.Body!), Is.EqualTo(expected));
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors);
        var decoded = model.DecodeExtendedFlags(registry.Encode(registry.Decode(extension)!));
        Assert.That(decoded.Value, Is.EqualTo(value.Value));
        Assert.That(decoded.ValidBits, Is.EqualTo(value.ValidBits));
    }

    /// <summary>
    /// 截断、非法负长度、超限正文和尾部不能绕过生成或动态 codec 的消息边界。
    /// </summary>
    [TestCase("truncated", "0100000080", UaStatusCodes.BadDecodingError, TestName = "OptionSet_TruncatedSecondByteString")]
    [TestCase("negative", "FEFFFFFFFFFFFFFF", UaStatusCodes.BadDecodingError, TestName = "OptionSet_InvalidNegativeLength")]
    [TestCase("trailing", "FFFFFFFFFFFFFFFF00", UaStatusCodes.BadDecodingError, TestName = "OptionSet_UnknownTrailingByte")]
    [TestCase("quota", "02000000018000000000", UaStatusCodes.BadDecodingError, TestName = "OptionSet_ByteStringQuota")]
    public void InvalidStructureBodiesFailWithoutPoisoningLaterCalls(string scenario, string body, uint status)
    {
        var model = new OptionSetsModel(Namespaces);
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors);
        var limits = scenario == "quota" ? new UaEncodingLimits(maxByteStringLength: 1) : null;
        var extension = new UaExtensionObject(model.ExtendedFlagsBinaryEncodingId, (byte)UaExtensionObjectEncodings.Binary, Convert.FromHexString(body));
        Assert.That(Assert.Throws<UaException>(() => model.DecodeExtendedFlags(extension, limits))!.StatusCode, Is.EqualTo(status));
        Assert.That(Assert.Throws<UaException>(() => registry.Decode(extension, limits))!.StatusCode, Is.EqualTo(status));
        var valid = model.EncodeExtendedFlags(new OptionSetsModel.ExtendedFlagsValue { Value = new byte[] { 1 } });
        Assert.That(model.DecodeExtendedFlags(registry.Encode(registry.Decode(valid)!)).Value, Is.EqualTo(new byte[] { 1 }));
    }

    /// <summary>
    /// 无符号整数的宽度和位索引唯一性由描述器强制，结构必须恰有两个按序排列的标量字节串。
    /// </summary>
    [TestCase("signed", TestName = "OptionSet_RejectSignedStorage")]
    [TestCase("byteOverflow", TestName = "OptionSet_RejectByteBitEight")]
    [TestCase("longOverflow", TestName = "OptionSet_RejectUInt64BitSixtyFour")]
    [TestCase("negative", TestName = "OptionSet_RejectNegativeBit")]
    [TestCase("duplicateBit", TestName = "OptionSet_RejectDuplicateBit")]
    [TestCase("duplicateName", TestName = "OptionSet_RejectDuplicateName")]
    [TestCase("missingField", TestName = "OptionSet_RejectMissingValidBits")]
    [TestCase("wrongOrder", TestName = "OptionSet_RejectReversedFields")]
    [TestCase("array", TestName = "OptionSet_RejectByteStringArrayField")]
    public void InvalidDescriptorsAreRejected(string scenario)
    {
        var id = new UaNodeId("Invalid", 2);
        var structured = scenario is "missingField" or "wrongOrder" or "array";
        var fields = scenario switch
        {
            "missingField" => new[] { new UaFieldDescriptor("Value", UaNodeIds.ByteString) },
            "wrongOrder" => new[] { new UaFieldDescriptor("ValidBits", UaNodeIds.ByteString), new UaFieldDescriptor("Value", UaNodeIds.ByteString) },
            "array" => new[] { new UaFieldDescriptor("Value", UaNodeIds.ByteString, IsArray: true), new UaFieldDescriptor("ValidBits", UaNodeIds.ByteString) },
            _ => Array.Empty<UaFieldDescriptor>()
        };
        var members = scenario switch
        {
            "negative" => new[] { new UaEnumMember("Negative", -1) },
            "duplicateBit" => new[] { new UaEnumMember("A", 0), new UaEnumMember("B", 0) },
            "duplicateName" => new[] { new UaEnumMember("A", 0), new UaEnumMember("A", 1) },
            "byteOverflow" => new[] { new UaEnumMember("Overflow", 8) },
            "longOverflow" => new[] { new UaEnumMember("Overflow", 64) },
            _ => Array.Empty<UaEnumMember>()
        };
        var storage = scenario == "signed" ? UaBuiltInType.Int32 : scenario == "byteOverflow" ? UaBuiltInType.Byte : UaBuiltInType.UInt64;
        Assert.Throws<ArgumentException>(() => new UaTypeDescriptor(id, default, "Invalid", structured ? UaTypeKind.OptionSet : UaTypeKind.IntegerOptionSet,
            fields, storage, members));
    }

    /// <summary>
    /// 导出仍写位索引而非掩码，重新编译的业务枚举、数组和两字节串结构可由消费者静态使用。
    /// </summary>
    [Test]
    public void ExportedOptionSetsCompileWithUnsignedEnumsAndStructureMetadata()
    {
        var model = new OptionSetsModel(Namespaces);
        var bytes = UaNodeSetExporter.Export(model.Descriptors, Namespaces);
        var xml = XDocument.Parse(Encoding.UTF8.GetString(bytes));
        var ns = xml.Root!.Name.Namespace;
        var definitions = xml.Root.Elements(ns + "UADataType").ToDictionary(node => (string)node.Attribute("BrowseName")!, node => node.Element(ns + "Definition")!);
        Assert.That((string?)definitions["2:LongFlags"].Attribute("IsOptionSet"), Is.EqualTo("true"));
        Assert.That(definitions["2:LongFlags"].Elements(ns + "Field").Select(field => (string)field.Attribute("Value")!), Is.EqualTo(new[] { "0", "63" }));
        Assert.That(definitions["2:ExtendedFlags"].Elements(ns + "Field").Select(field => (string)field.Attribute("Name")!), Is.EqualTo(new[] { "Low", "Remote" }));
        var source = "using TGateway.OpcUa.Models; public class Consumer { public ulong Read() { var x = ExportedModel.LongFlagsValue.High; return (ulong)x; } }";
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase).Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("OptionExport", new[] { CSharpSyntaxTree.ParseText(source) }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("Exported.NodeSet2.xml", Encoding.UTF8.GetString(bytes)) });
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(generated.GetDiagnostics().Where(item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
        var flags = generated.GetTypeByMetadataName("TGateway.OpcUa.Models.ExportedModel+LongFlagsValue")!;
        Assert.That(flags.EnumUnderlyingType!.SpecialType, Is.EqualTo(SpecialType.System_UInt64));
        Assert.That(((IFieldSymbol)flags.GetMembers("High").Single()).ConstantValue, Is.EqualTo(1UL << 63));
    }
}
