using System;
using System.Linq;
using System.Text;
using System.Threading;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 使用独立字段布局和黄金字节验证旧版字典，避免仅以自身编解码往返制造一致性假象。
/// </summary>
public sealed class BinarySchemaTests
{
    /// <summary>
    /// 主字典包含继承、数组、枚举、跨 URI 依赖、可选字段与 Union。
    /// </summary>
    private const string MainDictionary = """
        <b:TypeDictionary xmlns:b="http://opcfoundation.org/BinarySchema/"
            xmlns:t="urn:legacy:main" xmlns:p="urn:legacy:payload" xmlns:u="http://opcfoundation.org/UA/"
            TargetNamespace="urn:legacy:main" DefaultByteOrder="LittleEndian">
          <b:Import Namespace="urn:legacy:payload" Location="https://must-not-be-fetched.invalid/schema.bsd" />
          <b:StructuredType Name="Base" BaseType="u:ExtensionObject">
            <b:Field Name="Sequence" TypeName="b:UInt16" />
          </b:StructuredType>
          <b:StructuredType Name="Frame" BaseType="t:Base">
            <b:Field Name="NoOfValues" TypeName="b:Int32" />
            <b:Field Name="Values" TypeName="b:Int32" LengthField="NoOfValues" />
            <b:Field Name="State" TypeName="t:Mode" />
            <b:Field Name="Child" TypeName="p:Payload" />
          </b:StructuredType>
          <b:EnumeratedType Name="Mode" LengthInBits="32">
            <b:EnumeratedValue Name="Ready" Value="1" />
            <b:EnumeratedValue Name="Failed" Value="-2" />
          </b:EnumeratedType>
          <b:StructuredType Name="Optional">
            <b:Field Name="HasNote" TypeName="b:Bit" />
            <b:Field Name="HasValues" TypeName="b:Bit" />
            <b:Field Name="Reserved" TypeName="b:Bit" Length="30" />
            <b:Field Name="Sequence" TypeName="b:UInt16" />
            <b:Field Name="Note" TypeName="b:String" SwitchField="HasNote" />
            <b:Field Name="NoOfValues" TypeName="b:Int32" SwitchField="HasValues" />
            <b:Field Name="Values" TypeName="b:Int32" LengthField="NoOfValues" SwitchField="HasValues" />
          </b:StructuredType>
          <b:StructuredType Name="Choice">
            <b:Field Name="Selector" TypeName="b:UInt32" />
            <b:Field Name="Text" TypeName="b:String" SwitchField="Selector" SwitchValue="1" />
            <b:Field Name="NoOfValues" TypeName="b:Int32" SwitchField="Selector" SwitchValue="2" />
            <b:Field Name="Values" TypeName="b:Int32" LengthField="NoOfValues" SwitchField="Selector" SwitchValue="2" />
          </b:StructuredType>
        </b:TypeDictionary>
        """;

    /// <summary>
    /// 同名 XML 前缀可以绑定不同 URI，模型身份必须沿 URI 而不是前缀解析。
    /// </summary>
    private const string PayloadDictionary = """
        <t:TypeDictionary xmlns:t="http://opcfoundation.org/BinarySchema/" TargetNamespace="urn:legacy:payload">
          <t:StructuredType Name="Payload">
            <t:Field Name="Text" TypeName="t:String" />
          </t:StructuredType>
        </t:TypeDictionary>
        """;

    /// <summary>
    /// 使用字符串业务标识，数据类型身份和编码身份互不混用。
    /// </summary>
    private static readonly UaBinaryTypeBinding[] Bindings =
    {
        Binding("Base"), Binding("Frame"), Binding("Mode", false), Binding("Optional"), Binding("Choice"),
        new("urn:legacy:payload", "Payload", new UaNodeId("Payload", 2), new UaNodeId("Payload.Binary", 2))
    };

    /// <summary>
    /// 数组长度只在线上出现一次，基础字段先行，枚举保留负值并解析跨命名空间嵌套结构。
    /// </summary>
    [Test]
    public void InheritanceArraysEnumsAndImportsMatchIndependentWireBytes()
    {
        var plans = Parse();
        var registry = new UaComplexTypeRegistry();
        registry.Register(plans);
        var frame = plans.Single(plan => plan.Name == "Frame");
        var payload = plans.Single(plan => plan.Name == "Payload");
        var value = new UaStructureValue(frame)
        {
            ["Sequence"] = (ushort)258,
            ["Values"] = new[] { -7, int.MaxValue },
            ["State"] = -2,
            ["Child"] = new UaStructureValue(payload) { ["Text"] = "中" }
        };
        const string expected = "020102000000F9FFFFFFFFFFFF7FFEFFFFFF03000000E4B8AD";
        var encoded = registry.Encode(value);
        Assert.That(encoded.EncodingId, Is.EqualTo(new UaNodeId("Frame.Binary", 1)));
        Assert.That(Convert.ToHexString(encoded.Body!), Is.EqualTo(expected));
        var decoded = registry.Decode(new UaExtensionObject(encoded.EncodingId, (byte)UaExtensionObjectEncodings.Binary,
            Convert.FromHexString(expected)))!;
        Assert.That(decoded["Sequence"], Is.EqualTo((ushort)258));
        Assert.That(decoded["Values"], Is.EqualTo(new[] { -7, int.MaxValue }));
        Assert.That(decoded["State"], Is.EqualTo(-2));
        Assert.That(((UaStructureValue)decoded["Child"]!)["Text"], Is.EqualTo("中"));
        Assert.That(plans.Single(plan => plan.Name == "Mode").EnumMembers.Select(member => member.Value), Is.EqualTo(new long[] { 1, -2 }));
        Assert.That(frame.Fields.Select(field => field.Name), Is.EqualTo(new[] { "Sequence", "Values", "State", "Child" }));
    }

    /// <summary>
    /// 可选的缺失和显式 null 保持不同存在位，空数组与 null 数组也使用不同线值。
    /// </summary>
    [Test]
    public void OptionalPresenceNullAndEmptyArraysRemainDistinct()
    {
        var registry = new UaComplexTypeRegistry();
        var plans = Parse();
        registry.Register(plans);
        var optional = plans.Single(plan => plan.Name == "Optional");
        var value = new UaStructureValue(optional) { ["Sequence"] = (ushort)9, ["Note"] = null };
        Assert.That(Convert.ToHexString(registry.Encode(value).Body!), Is.EqualTo("010000000900FFFFFFFF"));
        var decoded = registry.Decode(registry.Encode(value))!;
        Assert.That(decoded.IsPresent(optional.GetFieldIndex("Note")), Is.True);
        Assert.That(decoded["Note"], Is.Null);
        Assert.That(decoded.IsPresent(optional.GetFieldIndex("Values")), Is.False);
        value.Unset("Note");
        value["Values"] = Array.Empty<int>();
        Assert.That(Convert.ToHexString(registry.Encode(value).Body!), Is.EqualTo("02000000090000000000"));
        value["Values"] = null;
        Assert.That(Convert.ToHexString(registry.Encode(value).Body!), Is.EqualTo("020000000900FFFFFFFF"));
    }

    /// <summary>
    /// Union 数组只编码一次分支号与一次长度，切换分支后原引用不参与后续编码。
    /// </summary>
    [Test]
    public void UnionUsesOneDiscriminatorAndRejectsUnknownBranches()
    {
        var registry = new UaComplexTypeRegistry();
        var plans = Parse();
        registry.Register(plans);
        var value = new UaStructureValue(plans.Single(plan => plan.Name == "Choice"));
        Assert.That(Convert.ToHexString(registry.Encode(value).Body!), Is.EqualTo("00000000"));
        value["Text"] = "old";
        value["Values"] = new[] { -9 };
        var encoded = registry.Encode(value);
        Assert.That(Convert.ToHexString(encoded.Body!), Is.EqualTo("0200000001000000F7FFFFFF"));
        Assert.That(value["Text"], Is.Null);
        var decoded = registry.Decode(encoded)!;
        Assert.That(decoded.UnionSwitch, Is.EqualTo(2u));
        Assert.That(decoded["Values"], Is.EqualTo(new[] { -9 }));
        var error = Assert.Throws<UaException>(() => registry.Decode(new UaExtensionObject(encoded.EncodingId,
            (byte)UaExtensionObjectEncodings.Binary, Convert.FromHexString("03000000"))));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>
    /// 协议布局、身份、XML 与预算错误均必须明确失败，不能返回缺字段或部分类型集合。
    /// </summary>
    [TestCase("length", TestName = "BinarySchema_InvalidAdjacentLength")]
    [TestCase("prefix", TestName = "BinarySchema_UndefinedPrefix")]
    [TestCase("mask", TestName = "BinarySchema_IncompleteMask")]
    [TestCase("bitOrder", TestName = "BinarySchema_ReorderedMask")]
    [TestCase("union", TestName = "BinarySchema_NoncontiguousUnion")]
    [TestCase("cycle", TestName = "BinarySchema_InheritanceCycle")]
    [TestCase("missing", TestName = "BinarySchema_MissingBinding")]
    [TestCase("duplicate", TestName = "BinarySchema_DuplicateDefinition")]
    [TestCase("duplicateId", TestName = "BinarySchema_DuplicateTypeIdentity")]
    [TestCase("duplicateEncoding", TestName = "BinarySchema_DuplicateEncodingIdentity")]
    [TestCase("enumRange", TestName = "BinarySchema_EnumerationOverflow")]
    [TestCase("optionSet", TestName = "BinarySchema_OptionSetDoesNotBecomeSignedEnum")]
    [TestCase("dtd", TestName = "BinarySchema_ExternalEntity")]
    public void InvalidModelsFailWithoutReturningPartialPlans(string scenario)
    {
        var main = scenario switch
        {
            "length" => MainDictionary.Replace("LengthField=\"NoOfValues\"", "LengthField=\"Missing\"", StringComparison.Ordinal),
            "prefix" => MainDictionary.Replace("TypeName=\"p:Payload\"", "TypeName=\"undefined:Payload\"", StringComparison.Ordinal),
            "mask" => MainDictionary.Replace("Length=\"30\"", "Length=\"29\"", StringComparison.Ordinal),
            "bitOrder" => MainDictionary.Replace("SwitchField=\"HasNote\"", "SwitchField=\"HasValues\"", StringComparison.Ordinal),
            "union" => MainDictionary.Replace("SwitchValue=\"2\"", "SwitchValue=\"3\"", StringComparison.Ordinal),
            "cycle" => MainDictionary.Replace("BaseType=\"u:ExtensionObject\"", "BaseType=\"t:Frame\"", StringComparison.Ordinal),
            "duplicate" => MainDictionary.Replace("Name=\"Frame\"", "Name=\"Base\"", StringComparison.Ordinal),
            "enumRange" => MainDictionary.Replace("Value=\"-2\"", "Value=\"2147483648\"", StringComparison.Ordinal),
            "optionSet" => MainDictionary.Replace("LengthInBits=\"32\"", "LengthInBits=\"32\" IsOptionSet=\"true\"", StringComparison.Ordinal),
            "dtd" => "<!DOCTYPE dictionary [<!ENTITY external SYSTEM 'file:///never-read'>]>" + MainDictionary,
            _ => MainDictionary
        };
        var bindings = Bindings.ToArray();
        if (scenario == "missing")
        {
            bindings = bindings.Where(binding => binding.Name != "Payload").ToArray();
        }
        if (scenario == "duplicateId")
        {
            bindings[1] = bindings[1] with { DataTypeId = bindings[0].DataTypeId };
        }
        if (scenario == "duplicateEncoding")
        {
            bindings[1] = bindings[1] with { BinaryEncodingId = bindings[0].BinaryEncodingId };
        }
        var error = Assert.Throws<UaException>(() => UaBinarySchema.Parse(
            new[] { Encoding.UTF8.GetBytes(main), Encoding.UTF8.GetBytes(PayloadDictionary) }, bindings));
        Assert.That(error!.StatusCode, Is.EqualTo(scenario == "optionSet" ? UaStatusCodes.BadNotSupported : UaStatusCodes.BadDecodingError));
        Assert.That(Parse(), Has.Count.EqualTo(Bindings.Length));
    }

    /// <summary>
    /// 字典大小、累计大小、XML 深度、类型容量及取消分别受限，之后正常解析仍能完成。
    /// </summary>
    [Test]
    public void QuotasAndCancellationDoNotPoisonSubsequentParsing()
    {
        var documents = new[] { Encoding.UTF8.GetBytes(MainDictionary), Encoding.UTF8.GetBytes(PayloadDictionary) };
        var tooSmall = new UaEncodingLimits(maxMessageLength: documents[0].Length, maxByteStringLength: documents[0].Length);
        var sizeError = Assert.Throws<UaException>(() => UaBinarySchema.Parse(documents, Bindings, tooSmall));
        Assert.That(sizeError!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var depthError = Assert.Throws<UaException>(() => UaBinarySchema.Parse(documents, Bindings, new UaEncodingLimits(maxDepth: 2)));
        Assert.That(depthError!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.Throws<UaException>(() => UaBinarySchema.Parse(documents, Bindings, maximumTypes: Bindings.Length - 1));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => UaBinarySchema.Parse(documents, Bindings, cancellationToken: cancelled.Token));
        Assert.That(Parse(), Has.Count.EqualTo(Bindings.Length));
    }

    /// <summary>
    /// 为主字典创建清晰的字符串身份，枚举没有 ExtensionObject 编码节点。
    /// </summary>
    private static UaBinaryTypeBinding Binding(string name, bool hasEncoding = true)
    {
        return new UaBinaryTypeBinding("urn:legacy:main", name, new UaNodeId(name, 1),
            hasEncoding ? new UaNodeId(name + ".Binary", 1) : default);
    }

    /// <summary>
    /// 每次从相同独立输入构造计划，不依赖前次解析器或注册表状态。
    /// </summary>
    private static System.Collections.ObjectModel.ReadOnlyCollection<UaTypeDescriptor> Parse()
    {
        return UaBinarySchema.Parse(new[] { Encoding.UTF8.GetBytes(MainDictionary), Encoding.UTF8.GetBytes(PayloadDictionary) }, Bindings);
    }
}
