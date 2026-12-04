using System;
using System.Linq;
using System.Text;
using System.Text.Json;

using NUnit.Framework;

using TGateway.OpcUa.Models;
using TGateway.OpcUa.Protocol;

using UaRange = TGateway.OpcUa.Protocol.Range;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 通过通用 ExtensionObject、Variant 和服务入口验证业务 JSON 注册，黄金文本独立于 Binary 和生成器输出。
/// </summary>
public sealed class BusinessJsonExtensionTests
{
    /// <summary>
    /// 会话索引刻意与源模型不同，跨模型引用必须按 URI 绑定。
    /// </summary>
    private static readonly string[] Namespaces = { UaBinarySchema.UaNamespaceUri, "urn:test:generated:graph",
        "urn:test:generated:metadata", "urn:test:generated:base", "urn:test:generated:main" };

    /// <summary>
    /// 同一业务正文同时覆盖继承、宽整数、Union、数组和显式可选空值，身份字段故意放在末尾。
    /// </summary>
    private const string FrameJson = """
        {"Sequence":258,"State":-2,"Counter":"18446744073709551615","Samples":[1,-1],
         "Choice":{"SwitchField":2,"Values":[42]},"EncodingMask":1,"Note":null,
         "UaTypeId":"nsu=urn:test:generated:main;i=1001"}
        """;

    /// <summary>
    /// 两种注册分别经独立文本解码与重新输出，Binary 身份和独占正文不能只靠自我往返证明。
    /// </summary>
    [TestCase(false, TestName = "BusinessExtension_GeneratedMatchesGoldenAndOwnsBody")]
    [TestCase(true, TestName = "BusinessExtension_DynamicMatchesGoldenAndOwnsBody")]
    public void RegisteredCodecsMatchGoldenAndOwnTheirBodies(bool dynamic)
    {
        var setup = CreateModels(dynamic);
        var input = Encoding.UTF8.GetBytes(FrameJson);
        var extension = Read(input, setup.Context);
        Assert.That(extension.EncodingId, Is.EqualTo(setup.Frame.FrameBinaryEncodingId));
        Assert.That(extension.Encoding, Is.EqualTo(UaExtensionObjectEncodings.Binary));
        Array.Fill(input, (byte)' ');
        var typed = setup.Frame.DecodeFrame(extension);
        Assert.That(typed.Sequence, Is.EqualTo(258));
        Assert.That(typed.Counter, Is.EqualTo(ulong.MaxValue));
        Assert.That(typed.Choice!.Selection, Is.EqualTo(FixtureModel.ChoiceSelection.Values));
        Assert.That(typed.Choice.Values, Is.EqualTo(new[] { 42 }));
        Assert.That(typed.HasNote, Is.True);
        Assert.That(typed.Note, Is.Null);
        AssertSameJson(Write(extension, setup.Context), FrameJson);
        var second = Read(Encoding.UTF8.GetBytes(FrameJson), setup.Context);
        Assert.That(second.Body, Is.EqualTo(extension.Body).And.Not.SameAs(extension.Body));
        var runtime = setup.Registry.Decode(extension)!;
        Assert.That(runtime["Counter"], Is.EqualTo(ulong.MaxValue));
        Assert.That(runtime.IsPresent(setup.Frame.Frame.GetFieldIndex("Note")), Is.True);
    }

    /// <summary>
    /// 已注册空结构只携带数据类型身份，仍须恢复有零字节正文的 Binary ExtensionObject。
    /// </summary>
    [TestCase(false, TestName = "BusinessExtension_GeneratedEmptyStructureHasBinaryBody")]
    [TestCase(true, TestName = "BusinessExtension_DynamicEmptyStructureHasBinaryBody")]
    public void RegisteredEmptyStructuresRemainKnown(bool dynamic)
    {
        var setup = CreateModels(dynamic);
        const string golden = "{\"UaTypeId\":\"nsu=urn:test:generated:graph;s=Empty\"}";
        var extension = Read(Encoding.UTF8.GetBytes(golden), setup.Context);
        Assert.That(extension.Encoding, Is.EqualTo(UaExtensionObjectEncodings.Binary));
        Assert.That(extension.EncodingId, Is.EqualTo(setup.Graph.EmptyBinaryEncodingId));
        Assert.That(extension.Body, Is.Empty.And.Not.Null);
        Assert.That(setup.Graph.DecodeEmpty(extension), Is.Not.Null);
        AssertSameJson(Write(extension, setup.Context), golden);
    }

    /// <summary>
    /// JSON 的 null 内联字段及元素转换为 Binary 默认结构，null 数组保持 null，不修改独立文本入口的 null 合同。
    /// </summary>
    [TestCase(false, TestName = "BusinessExtension_GeneratedNullInlineValuesUseBinaryDefaults")]
    [TestCase(true, TestName = "BusinessExtension_DynamicNullInlineValuesUseBinaryDefaults")]
    public void NullInlineValuesNormalizeAtTheBinaryBoundary(bool dynamic)
    {
        var setup = CreateModels(dynamic);
        const string golden = """
            {"UaTypeId":"ns=1;s=Envelope","Parent":null,"Children":[null],"EmptyValues":[null],
             "TreeMatrix":{"Dimensions":[1,1],"Array":[null]},"Texts":null}
            """;
        var extension = Read(Encoding.UTF8.GetBytes(golden), setup.Context);
        var typed = setup.Graph.DecodeEnvelope(extension);
        Assert.That(typed.Parent!.Counter, Is.Zero);
        Assert.That(typed.Children![0].Counter, Is.Zero);
        Assert.That(typed.Children[0].HasNext, Is.False);
        Assert.That(typed.EmptyValues![0], Is.Not.Null);
        Assert.That(((TypedGraphModel.LinkValue[])typed.TreeMatrix!.Values)[0].Counter, Is.Zero);
        Assert.That(typed.Texts, Is.Null);
        var direct = setup.Graph.DecodeEnvelopeJson(Encoding.UTF8.GetBytes(golden), setup.Context);
        Assert.That(direct.Parent, Is.Null);
        Assert.That(direct.Children![0], Is.Null);
        Assert.That(((TypedGraphModel.LinkValue[])direct.TreeMatrix!.Values)[0], Is.Null);
    }

    /// <summary>
    /// BSD 与 C# 声明产生的绑定同样进入通用分派，默认正文省略时仍保留可选字段存在状态。
    /// </summary>
    [TestCase(false, TestName = "BusinessExtension_GeneratedBsdKeepsPresentNullArray")]
    [TestCase(true, TestName = "BusinessExtension_DynamicBsdKeepsPresentNullArray")]
    public void BinaryDictionaryModelsParticipateInRegistration(bool dynamic)
    {
        var uris = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:bsd:main", "urn:test:bsd:external" };
        var model = new BsdLibraryModel(uris);
        var external = new BsdExternalModel(uris);
        var registry = Register(model.Descriptors.Concat(external.Descriptors).ToArray());
        var codecs = dynamic ? new IUaJsonModelCodec[] { registry } : new IUaJsonModelCodec[] { model, external };
        var context = new UaTextEncodingContext(uris, modelCodecs: codecs);
        const string golden = "{\"UaTypeId\":\"nsu=urn:test:bsd:main;s=Optional\",\"EncodingMask\":2,\"Samples\":null}";
        var extension = Read(Encoding.UTF8.GetBytes(golden), context);
        var typed = model.DecodeOptional(extension);
        Assert.That(extension.EncodingId, Is.EqualTo(model.OptionalBinaryEncodingId));
        Assert.That(typed.HasSamples, Is.True);
        Assert.That(typed.Samples, Is.Null);
        Assert.That(typed.HasNote, Is.False);
        AssertSameJson(Write(extension, context), golden);
    }

    /// <summary>
    /// C# 可选整数即使只声明掩码也恢复为存在的零，不能在通用 ExtensionObject 转换中变为缺失。
    /// </summary>
    [TestCase(false, TestName = "BusinessExtension_GeneratedCSharpRestoresOptionalDefault")]
    [TestCase(true, TestName = "BusinessExtension_DynamicCSharpRestoresOptionalDefault")]
    public void CSharpModelsParticipateInRegistration(bool dynamic)
    {
        var uris = new[] { UaBinarySchema.UaNamespaceUri, CSharpSchema.ExternalUri, CSharpSchema.NamespaceUri };
        var model = new CSharpModel(uris);
        var external = new CSharpExternalModel(uris);
        var registry = Register(model.Descriptors.Concat(external.Descriptors).ToArray());
        var codecs = dynamic ? new IUaJsonModelCodec[] { registry } : new IUaJsonModelCodec[] { model, external };
        var context = new UaTextEncodingContext(uris, modelCodecs: codecs);
        var extension = Read("{\"UaTypeId\":\"nsu=urn:test:csharp:main;s=CSharp.Frame\",\"EncodingMask\":2}"u8, context);
        var typed = model.DecodeFrame(extension);
        Assert.That(typed.HasMode, Is.True);
        Assert.That(typed.Mode, Is.Zero);
        Assert.That(typed.HasLabel, Is.False);
        Assert.That(typed.Nested, Is.Not.Null);
        AssertSameJson(Write(extension, context), "{\"UaTypeId\":\"nsu=urn:test:csharp:main;s=CSharp.Frame\",\"EncodingMask\":2,\"Mode\":0,\"Nested\":{}}");
    }

    /// <summary>
    /// 标准服务、DataValue、Variant 数组及矩阵形状共同使用同一业务目录，不在嵌套值中退回 opaque 正文。
    /// </summary>
    [TestCase(false, TestName = "BusinessExtension_GeneratedServiceAndMatrixUseRegistration")]
    [TestCase(true, TestName = "BusinessExtension_DynamicServiceAndMatrixUseRegistration")]
    public void StandardServicesUseRegisteredNestedValues(bool dynamic)
    {
        var setup = CreateModels(dynamic);
        var extension = Read(Encoding.UTF8.GetBytes(FrameJson), setup.Context);
        var value = new UaVariant(UaBuiltInType.ExtensionObject, new[] { extension, extension }, true, new[] { 1, 2 });
        var response = new ReadResponse { Results = new[] { new UaDataValue(value, UaStatusCodes.Uncertain) } };
        var bytes = UaJsonEncoding.EncodeMessage(response, setup.Context);
        using var document = JsonDocument.Parse(bytes);
        var item = document.RootElement.GetProperty("Results")[0];
        Assert.That(item.GetProperty("UaType").GetByte(), Is.EqualTo((byte)UaBuiltInType.ExtensionObject));
        Assert.That(item.GetProperty("Dimensions").EnumerateArray().Select(part => part.GetInt32()), Is.EqualTo(new[] { 1, 2 }));
        Assert.That(item.GetProperty("Value")[0].GetProperty("Counter").GetString(), Is.EqualTo("18446744073709551615"));
        Assert.That(item.GetProperty("Value")[0].TryGetProperty("UaBody", out _), Is.False);
        var decoded = (ReadResponse)UaJsonEncoding.DecodeMessage(bytes, setup.Context);
        Assert.That(decoded.Results, Has.Length.EqualTo(1));
        Assert.That(decoded.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Uncertain));
        var array = (UaExtensionObject[])decoded.Results[0].Value!.Value.Value!;
        Assert.That(array, Has.Length.EqualTo(2));
        Assert.That(array[0].EncodingId, Is.EqualTo(extension.EncodingId));
        Assert.That(array[0].Body, Is.EqualTo(extension.Body).And.Not.SameAs(extension.Body));
        Assert.That(array[1].Body, Is.EqualTo(extension.Body).And.Not.SameAs(array[0].Body));
        Assert.That(decoded.Results[0].Value!.Value.Dimensions, Is.EqualTo(new[] { 1, 2 }));
    }

    /// <summary>
    /// 业务结构中的多态字段与 Variant 再次进入注册分派，不能丢失外层模型、跨模型基础字段或可选存在位。
    /// </summary>
    [TestCase(false, TestName = "BusinessExtension_GeneratedPolymorphicAndVariantFields")]
    [TestCase(true, TestName = "BusinessExtension_DynamicPolymorphicAndVariantFields")]
    public void NestedBusinessFieldsReuseTheSameRegistration(bool dynamic)
    {
        var setup = CreateModels(dynamic);
        var frame = Read(Encoding.UTF8.GetBytes(FrameJson), setup.Context);
        var envelope = new TypedGraphModel.EnvelopeValue
        {
            Parent = new BaseLibraryModel.BaseVectorValue { Counter = ulong.MaxValue },
            Actual = frame,
            Raw = new UaVariant(UaBuiltInType.ExtensionObject, frame)
        };
        var encoded = Write(setup.Graph.EncodeEnvelope(envelope), setup.Context);
        using var document = JsonDocument.Parse(encoded);
        Assert.That(document.RootElement.GetProperty("Actual").GetProperty("Sequence").GetUInt16(), Is.EqualTo(258));
        Assert.That(document.RootElement.GetProperty("Raw").GetProperty("Value").GetProperty("Note").ValueKind,
            Is.EqualTo(JsonValueKind.Null));
        var restored = setup.Graph.DecodeEnvelope(Read(encoded, setup.Context));
        Assert.That(restored.Parent!.Counter, Is.EqualTo(ulong.MaxValue));
        Assert.That(restored.Actual.EncodingId, Is.EqualTo(frame.EncodingId));
        Assert.That(restored.Actual.Body, Is.EqualTo(frame.Body));
        Assert.That(((UaExtensionObject)restored.Raw.Value!).Body, Is.EqualTo(frame.Body));
    }

    /// <summary>
    /// opaque Binary 信封携带数据类型身份时反向找到编码身份；空正文保持 null，XML 不借用 Binary 身份映射。
    /// </summary>
    [TestCase(false, TestName = "BusinessExtension_GeneratedOpaqueEnvelopeMapsBinaryIdentity")]
    [TestCase(true, TestName = "BusinessExtension_DynamicOpaqueEnvelopeMapsBinaryIdentity")]
    public void OpaqueEnvelopesKeepEncodingIdentityAndNull(bool dynamic)
    {
        var setup = CreateModels(dynamic);
        var original = Read(Encoding.UTF8.GetBytes(FrameJson), setup.Context);
        var golden = "{\"UaTypeId\":\"nsu=urn:test:generated:main;i=1001\",\"UaEncoding\":1,\"UaBody\":\""
            + Convert.ToBase64String(original.Body!) + "\"}";
        var mapped = Read(Encoding.UTF8.GetBytes(golden), setup.Context);
        Assert.That(mapped.EncodingId, Is.EqualTo(setup.Frame.FrameBinaryEncodingId));
        Assert.That(mapped.Body, Is.EqualTo(original.Body));
        var empty = original with { Body = null };
        var restored = Read(Write(empty, setup.Context), setup.Context);
        Assert.That(restored.EncodingId, Is.EqualTo(empty.EncodingId));
        Assert.That(restored.Encoding, Is.EqualTo(UaExtensionObjectEncodings.Binary));
        Assert.That(restored.Body, Is.Null);
        var xml = original with { Encoding = (byte)UaExtensionObjectEncodings.Xml, Body = Encoding.UTF8.GetBytes("<v>中</v>") };
        var xmlRestored = Read(Write(xml, setup.Context), setup.Context);
        Assert.That(xmlRestored.EncodingId, Is.EqualTo(xml.EncodingId));
        Assert.That(xmlRestored.Encoding, Is.EqualTo(UaExtensionObjectEncodings.Xml));
        Assert.That(xmlRestored.Body, Is.EqualTo(xml.Body));
    }

    /// <summary>
    /// 后注册已知模型不改写此前独占保存的 JSON，未知身份仍能原样转发，Binary 编码身份不能冒充数据类型身份。
    /// </summary>
    [TestCase(false, TestName = "BusinessExtension_GeneratedRegistrationPreservesJsonReplay")]
    [TestCase(true, TestName = "BusinessExtension_DynamicRegistrationPreservesJsonReplay")]
    public void RegistrationDoesNotRewriteRetainedJson(bool dynamic)
    {
        var setup = CreateModels(dynamic);
        var context = new UaTextEncodingContext(Namespaces);
        var input = Encoding.UTF8.GetBytes(FrameJson);
        var retained = Read(input, context);
        Assert.That(retained.Encoding, Is.EqualTo(UaExtensionObjectEncodings.Json));
        Assert.That(retained.Body, Is.EqualTo(input).And.Not.SameAs(input));
        Assert.That(Write(retained, setup.Context), Is.EqualTo(input));
        var decoded = Read(Write(retained, setup.Context), setup.Context);
        Assert.That(decoded.EncodingId, Is.EqualTo(setup.Frame.FrameBinaryEncodingId));
        const string unknown = "{\"UaTypeId\":\"ns=1;s=Vendor.Unknown\",\"Data\":[1,null]}";
        Assert.That(Write(Read(Encoding.UTF8.GetBytes(unknown), setup.Context), setup.Context), Is.EqualTo(Encoding.UTF8.GetBytes(unknown)));
        var wrongType = "{\"UaTypeId\":\"" + setup.Context.FormatNodeId(setup.Graph.LinkBinaryEncodingId) + "\",\"Counter\":7}";
        var opaque = Read(Encoding.UTF8.GetBytes(wrongType), setup.Context);
        Assert.That(opaque.Encoding, Is.EqualTo(UaExtensionObjectEncodings.Json));
        Assert.That(opaque.EncodingId, Is.EqualTo(setup.Graph.LinkBinaryEncodingId));
        var emptyJson = Encoding.UTF8.GetBytes("{\"UaTypeId\":\"ns=1;s=Empty\"}");
        var knownEmpty = new UaExtensionObject(setup.Graph.EmptyDataTypeId, (byte)UaExtensionObjectEncodings.Json, emptyJson);
        Assert.That(Write(knownEmpty, setup.Context), Is.EqualTo(emptyJson));
    }

    /// <summary>
    /// 显式类型注册表拒绝重复类型、重复编码和两种身份交叉碰撞，不依赖 codec 传入顺序选择解释。
    /// </summary>
    [TestCase("DuplicateModel", TestName = "BusinessExtension_RegistrationRejectsDuplicateModel")]
    [TestCase("DuplicateType", TestName = "BusinessExtension_RegistrationRejectsDuplicateType")]
    [TestCase("DuplicateEncoding", TestName = "BusinessExtension_RegistrationRejectsDuplicateEncoding")]
    [TestCase("CrossIdentity", TestName = "BusinessExtension_RegistrationRejectsCrossIdentity")]
    [TestCase("StandardType", TestName = "BusinessExtension_RegistrationRejectsStandardDataType")]
    [TestCase("StandardEncoding", TestName = "BusinessExtension_RegistrationRejectsStandardBinaryEncoding")]
    public void RegistrationRejectsAmbiguousIdentities(string scenario)
    {
        var first = new UaTypeDescriptor(new UaNodeId("First", 1), new UaNodeId("First.Binary", 1), "First", UaTypeKind.Structure);
        var type = scenario switch
        {
            "DuplicateType" => first.DataTypeId,
            "StandardType" => UaNodeIds.Int32,
            _ => new UaNodeId("Second", 1)
        };
        var encoding = scenario switch
        {
            "DuplicateEncoding" => first.BinaryEncodingId,
            "CrossIdentity" => first.DataTypeId,
            "StandardEncoding" => UaMessageEncoding.EncodeExtension(new UaRange()).EncodingId,
            _ => new UaNodeId("Second.Binary", 1)
        };
        var second = new UaTypeDescriptor(type, encoding, "Second", UaTypeKind.Structure);
        var left = Register(first);
        var codecs = scenario == "DuplicateModel" ? new IUaJsonModelCodec[] { left, left }
            : new IUaJsonModelCodec[] { left, Register(second) };
        Assert.Throws<ArgumentException>(() => new UaTextEncodingContext(Namespaces, modelCodecs: codecs));
        var valid = new UaTextEncodingContext(Namespaces, modelCodecs: new IUaJsonModelCodec[] { left });
        Assert.That(Read("{\"UaTypeId\":\"ns=1;s=First\"}"u8, valid).EncodingId, Is.EqualTo(first.BinaryEncodingId));
    }

    /// <summary>
    /// 源生成完整绑定与动态描述器 URI 都必须在注册阶段匹配，错误命名空间不能静默成为新身份。
    /// </summary>
    [TestCase(false, TestName = "BusinessExtension_GeneratedRegistrationRejectsWrongUri")]
    [TestCase(true, TestName = "BusinessExtension_DynamicRegistrationRejectsWrongUri")]
    public void RegistrationRejectsDifferentNamespaceBindings(bool dynamic)
    {
        var setup = CreateModels(dynamic);
        var uris = (string[])Namespaces.Clone();
        uris[1] = "urn:test:different";
        var codecs = dynamic ? new IUaJsonModelCodec[] { setup.Registry }
            : new IUaJsonModelCodec[] { setup.Graph };
        Assert.That(Assert.Throws<UaException>(() => new UaTextEncodingContext(uris, modelCodecs: codecs))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
    }

    /// <summary>
    /// runtime 字段不能与通用信封的编码或正文保留名冲突，注册失败不影响随后正确模型的正常消费。
    /// </summary>
    [TestCase("UaEncoding", TestName = "BusinessExtension_RegistrationRejectsEncodingField")]
    [TestCase("UaBody", TestName = "BusinessExtension_RegistrationRejectsOpaqueBodyField")]
    public void RegistrationRejectsReservedEnvelopeFields(string field)
    {
        var definition = new UaTypeDescriptor(new UaNodeId("Conflict", 1), new UaNodeId("Conflict.Binary", 1), "Conflict", UaTypeKind.Structure,
            new UaFieldDescriptor[] { new(field, UaNodeIds.UInt32) });
        Assert.That(Assert.Throws<UaException>(() => new UaTextEncodingContext(Namespaces,
            modelCodecs: new IUaJsonModelCodec[] { Register(definition) }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingError));
        var setup = CreateModels(false);
        Assert.That(Read("{\"UaTypeId\":\"ns=1;s=Empty\"}"u8, setup.Context).EncodingId, Is.EqualTo(setup.Graph.EmptyBinaryEncodingId));
    }

    /// <summary>
    /// 注册类型数精确边界与相邻超限均受配额约束，外部 codec 数组和 URI 数组随后修改不影响已发布上下文。
    /// </summary>
    [Test]
    public void RegistrationLimitsAndCallerOwnershipArePreserved()
    {
        var definitions = Enumerable.Range(0, Namespaces.Length + 1).Select(index =>
            new UaTypeDescriptor(new UaNodeId("Packet" + index, 1), new UaNodeId("Packet.Binary" + index, 1),
                "Packet" + index, UaTypeKind.Structure)).ToArray();
        var limits = new UaEncodingLimits(maxArrayLength: Namespaces.Length);
        var exact = Register(definitions.Take(Namespaces.Length).ToArray());
        var uris = (string[])Namespaces.Clone();
        var codecs = new IUaJsonModelCodec[] { exact };
        var context = new UaTextEncodingContext(uris, limits: limits, modelCodecs: codecs);
        codecs[0] = Register(definitions.Last());
        uris[1] = "urn:changed";
        Assert.That(Read("{\"UaTypeId\":\"ns=1;s=Packet0\"}"u8, context).EncodingId, Is.EqualTo(definitions[0].BinaryEncodingId));
        Assert.That(context.NamespaceUris[1], Is.EqualTo(Namespaces[1]));
        Assert.That(Assert.Throws<UaException>(() => new UaTextEncodingContext(Namespaces, limits: limits,
            modelCodecs: new IUaJsonModelCodec[] { Register(definitions) }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => new UaTextEncodingContext(Namespaces, limits: limits,
            modelCodecs: Enumerable.Repeat<IUaJsonModelCodec>(exact, Namespaces.Length + 1).ToArray()))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>
    /// 同 ID 的新模型不能被旧上下文自动采用；替换、移除分别拒绝旧计划，新上下文才能使用新布局。
    /// </summary>
    [Test]
    public void ReplacedAndRemovedModelsInvalidateCapturedDescriptors()
    {
        var uris = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:json:version" };
        var first = new UaTypeDescriptor(new UaNodeId("Packet", 1), new UaNodeId("Packet.Binary", 1), "Packet", UaTypeKind.Structure,
            new UaFieldDescriptor[] { new("Counter", UaNodeIds.UInt64) }, namespaceUri: uris[1]);
        var registry = new UaComplexTypeRegistry();
        registry.InstallModels(new[] { new UaComplexTypeModel(uris[1], "1", new[] { first }) });
        var oldContext = new UaTextEncodingContext(uris, modelCodecs: new IUaJsonModelCodec[] { registry });
        var original = Read("{\"UaTypeId\":\"ns=1;s=Packet\",\"Counter\":\"7\"}"u8, oldContext);
        var next = new UaTypeDescriptor(first.DataTypeId, first.BinaryEncodingId, "Packet", UaTypeKind.Structure,
            new UaFieldDescriptor[] { new("Counter", UaNodeIds.String) }, namespaceUri: uris[1]);
        registry.InstallModels(new[] { new UaComplexTypeModel(uris[1], "2", new[] { next }) });
        Assert.That(Assert.Throws<UaException>(() => Write(original, oldContext))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => Read("{\"UaTypeId\":\"ns=1;s=Packet\",\"Counter\":\"new\"}"u8, oldContext))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var current = new UaTextEncodingContext(uris, modelCodecs: new IUaJsonModelCodec[] { registry });
        var restored = Read("{\"UaTypeId\":\"ns=1;s=Packet\",\"Counter\":\"new\"}"u8, current);
        Assert.That(registry.Decode(restored)!["Counter"], Is.EqualTo("new"));
        registry.RemoveModels(new[] { uris[1] });
        Assert.That(Assert.Throws<UaException>(() => Write(restored, current))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => Read("{\"UaTypeId\":\"ns=1;s=Packet\"}"u8, current))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
    }

    /// <summary>
    /// 单值可解码而同一数组的累计成本超限，证明每个业务子读取器及反向 Binary 缓冲没有重新获得整份预算。
    /// </summary>
    [TestCase(false, TestName = "BusinessExtension_GeneratedSharesCumulativeBudget")]
    [TestCase(true, TestName = "BusinessExtension_DynamicSharesCumulativeBudget")]
    public void RegisteredChildrenShareTheOuterAllocationBudget(bool dynamic)
    {
        var setup = CreateModels(dynamic);
        var limits = new UaEncodingLimits(400, 400, 32);
        const string child = "{\"UaTypeId\":\"ns=1;s=Empty\"}";
        var single = Encoding.UTF8.GetBytes("{\"UaType\":22,\"Value\":" + child + "}");
        Assert.That(((UaExtensionObject)UaJsonEncoding.DecodeVariant(single, setup.Context, limits).Value!).Encoding,
            Is.EqualTo(UaExtensionObjectEncodings.Binary));
        var array = Encoding.UTF8.GetBytes("{\"UaType\":22,\"Value\":[" + string.Join(',', Enumerable.Repeat(child, 4)) + "]}");
        Assert.That(array.Length, Is.LessThan(limits.MaxMessageLength));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeVariant(array, setup.Context, limits))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(((UaExtensionObject)UaJsonEncoding.DecodeVariant(single, setup.Context, limits).Value!).EncodingId,
            Is.EqualTo(setup.Graph.EmptyBinaryEncodingId));
    }

    /// <summary>
    /// 独立业务值恰好在深度边界内，外包 Variant 后超出一层必须拒绝，失败后的正常消息仍可解码。
    /// </summary>
    [TestCase(false, TestName = "BusinessExtension_GeneratedKeepsActualOuterDepth")]
    [TestCase(true, TestName = "BusinessExtension_DynamicKeepsActualOuterDepth")]
    public void RegisteredChildrenRetainTheirActualOuterDepth(bool dynamic)
    {
        var setup = CreateModels(dynamic);
        var limits = new UaEncodingLimits(maxDepth: 2);
        const string child = "{\"UaTypeId\":\"ns=1;s=Link\",\"Next\":{\"Counter\":7}}";
        var extension = Read(Encoding.UTF8.GetBytes(child), setup.Context, limits);
        Assert.That(setup.Graph.DecodeLink(extension).Next!.Counter, Is.EqualTo(7));
        var wrapped = Encoding.UTF8.GetBytes("{\"UaType\":22,\"Value\":" + child + "}");
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeVariant(wrapped, setup.Context, limits))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var shallow = Encoding.UTF8.GetBytes("{\"UaType\":22,\"Value\":{\"UaTypeId\":\"ns=1;s=Link\",\"Counter\":9}}");
        Assert.That(setup.Graph.DecodeLink((UaExtensionObject)UaJsonEncoding.DecodeVariant(shallow, setup.Context, limits).Value!).Counter,
            Is.EqualTo(9));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.EncodeVariant(new UaVariant(UaBuiltInType.ExtensionObject, extension),
            setup.Context, limits))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>
    /// 已注册正文的非法字段掩码与重复名沿用业务协议拒绝，截断 Binary 和尾随字节同样不能退回 opaque 成功。
    /// </summary>
    [TestCase(false, TestName = "BusinessExtension_GeneratedRejectsBadBodiesAndRecovers")]
    [TestCase(true, TestName = "BusinessExtension_DynamicRejectsBadBodiesAndRecovers")]
    public void InvalidRegisteredBodiesFailAndRecover(bool dynamic)
    {
        var setup = CreateModels(dynamic);
        foreach (var fields in new[] { "\"EncodingMask\":0,\"Note\":null", "\"Sequence\":1,\"Sequence\":2" })
        {
            var bad = Encoding.UTF8.GetBytes("{\"UaTypeId\":\"nsu=urn:test:generated:main;i=1001\"," + fields + "}");
            Assert.That(Assert.Throws<UaException>(() => Read(bad, setup.Context))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        }
        var normal = Read(Encoding.UTF8.GetBytes(FrameJson), setup.Context);
        Assert.That(Assert.Throws<UaException>(() => Write(normal with { Body = normal.Body![..^1] }, setup.Context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => Write(normal with { Body = normal.Body!.Concat(new byte[] { 0 }).ToArray() }, setup.Context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        AssertSameJson(Write(normal, setup.Context), FrameJson);
    }

    /// <summary>
    /// 同一冻结模型闭包分别提供静态或动态注册，返回各真实入口以核对跨路径协议合同。
    /// </summary>
    private static (FixtureModel Frame, TypedGraphModel Graph, UaComplexTypeRegistry Registry, UaTextEncodingContext Context) CreateModels(bool dynamic)
    {
        var frame = new FixtureModel(Namespaces);
        var graph = new TypedGraphModel(Namespaces);
        var basis = new BaseLibraryModel(Namespaces);
        var registry = Register(frame.Descriptors.Concat(graph.Descriptors).Concat(basis.Descriptors).ToArray());
        var codecs = dynamic ? new IUaJsonModelCodec[] { registry } : new IUaJsonModelCodec[] { frame, graph, basis };
        return (frame, graph, registry, new UaTextEncodingContext(Namespaces, modelCodecs: codecs));
    }

    /// <summary>
    /// 冷路径一次提交完整依赖闭包，不让测试通过逐字段修改注册目录规避绑定验证。
    /// </summary>
    private static UaComplexTypeRegistry Register(params UaTypeDescriptor[] descriptors)
    {
        var registry = new UaComplexTypeRegistry();
        registry.Register(descriptors);
        return registry;
    }

    /// <summary>
    /// 直接消费完整 ExtensionObject 文本，必须检查尾随内容，返回值独立于输入切片。
    /// </summary>
    private static UaExtensionObject Read(ReadOnlySpan<byte> input, UaTextEncodingContext context, UaEncodingLimits? limits = null)
    {
        var reader = new UaJsonReader(input, context, limits);
        var value = reader.ReadExtensionObject();
        reader.EnsureEnd();
        return value;
    }

    /// <summary>
    /// 通用 writer 使用已注册上下文，调用结束后仅返回独占 JSON，不在辅助函数中猜测业务类型。
    /// </summary>
    private static byte[] Write(UaExtensionObject extension, UaTextEncodingContext context)
    {
        using var writer = new UaJsonWriter(context);
        writer.WriteExtensionObject(extension);
        return writer.GetEncodedBytes();
    }

    /// <summary>
    /// 比较独立黄金文本的对象语义，允许字段重排但不放宽精度、类型和空值合同。
    /// </summary>
    private static void AssertSameJson(byte[] actual, string expected)
    {
        using var encoded = JsonDocument.Parse(actual);
        using var golden = JsonDocument.Parse(expected);
        Assert.That(JsonElement.DeepEquals(encoded.RootElement, golden.RootElement), Is.True,
            Encoding.UTF8.GetString(actual));
    }
}
