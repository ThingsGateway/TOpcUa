using System;
using System.Linq;
using System.Text;
using System.Text.Json;

using NUnit.Framework;

using TOpcUa.Models;
using TOpcUa.Protocol;

using UaRange = TOpcUa.Protocol.Range;

namespace TOpcUa.Tests;

/// <summary>
/// 用独立文本约束三种JSON模式，验证源生成、动态模型、抽象身份与RawData元数据的真实交互。
/// </summary>
public sealed class JsonEncodingModeTests
{
    /// <summary>
    /// 业务模型使用重排后的会话目录，模式切换不能改变绑定身份。
    /// </summary>
    private static readonly string[] Namespaces = { UaBinarySchema.UaNamespaceUri, "urn:test:generated:metadata", "urn:test:generated:main" };

    /// <summary>
    /// 不注册业务codec时仍允许具体模型使用绑定URI直接读写。
    /// </summary>
    private static readonly UaTextEncodingContext Context = new(Namespaces);

    /// <summary>
    /// 具体标准根只有RawData省略身份，零值字段是否出现由模式决定。
    /// </summary>
    [TestCase(0, TestName = "JsonModes_CompactStandardDefaults")]
    [TestCase(1, TestName = "JsonModes_VerboseStandardDefaults")]
    [TestCase(2, TestName = "JsonModes_RawStandardDefaults")]
    public void StandardDefaultsMatchIndependentText(int mode)
    {
        var golden = mode == 0 ? "{\"UaTypeId\":\"i=884\"}"
            : mode == 1 ? "{\"UaTypeId\":\"i=884\",\"Low\":0,\"High\":0}" : "{\"Low\":0,\"High\":0}";
        var bytes = UaJsonEncoding.EncodeMessage(new UaRange(), options: Options(mode));
        AssertJson(bytes, golden);
        var restored = (UaRange)UaJsonEncoding.DecodeMessage(bytes, UaNodeIds.Range);
        Assert.That((restored.Low, restored.High), Is.EqualTo((0d, 0d)));
        if (mode == 2)
            Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeMessage(bytes))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadDataEncodingUnsupported));
    }

    /// <summary>
    /// Verbose保留普通null和空数组，枚举使用声明名称；无已声明名称时只写完整数值字符串。
    /// </summary>
    [TestCase(false, false, TestName = "JsonModes_VerboseNullArrayAndNamedEnum")]
    [TestCase(true, false, TestName = "JsonModes_VerboseEmptyArrayAndNamedEnum")]
    [TestCase(false, true, TestName = "JsonModes_VerboseUnknownEnum")]
    public void StandardFieldsPreserveNullEmptyArraysAndEnumeration(bool emptyArray, bool unknown)
    {
        var request = new ReadRequest
        {
            RequestHeader = null!,
            NodesToRead = emptyArray ? Array.Empty<ReadValueId>() : null,
            TimestampsToReturn = unknown ? (TimestampsToReturn)77 : TimestampsToReturn.Both
        };
        using var writer = new UaJsonWriter(options: UaJsonEncodingOptions.Verbose);
        UaJsonProtocolCodec.WriteReadRequest(writer, request);
        var golden = "{\"RequestHeader\":null,\"MaxAge\":0,\"TimestampsToReturn\":\"" + (unknown ? "77" : "Both_2")
            + "\",\"NodesToRead\":" + (emptyArray ? "[]" : "null") + "}";
        var bytes = writer.GetEncodedBytes();
        AssertJson(bytes, golden);
        var reader = new UaJsonReader(bytes);
        var restored = UaJsonProtocolCodec.ReadReadRequest(ref reader);
        reader.EnsureEnd();
        Assert.That(restored.TimestampsToReturn, Is.EqualTo(request.TimestampsToReturn));
        Assert.That(restored.NodesToRead, emptyArray ? Is.Empty : Is.Null);
    }

    /// <summary>
    /// 缺省规则允许分别关闭，普通null需两个省略开关均关闭才出现，数值零只受默认开关控制。
    /// </summary>
    [TestCase(false, false, TestName = "JsonModes_CustomIncludesNullAndZero")]
    [TestCase(true, false, TestName = "JsonModes_CustomOmitsNullOnly")]
    [TestCase(false, true, TestName = "JsonModes_CustomDefaultOmissionAlsoOmitsNull")]
    public void CustomOmissionRulesAgreeAcrossStaticAndDynamic(bool ignoreNull, bool ignoreDefault)
    {
        var model = new FixtureModel(Namespaces);
        var registry = Registry(model.Descriptors.ToArray());
        var options = UaJsonEncodingOptions.Compact with { IgnoreNullValues = ignoreNull, IgnoreDefaultValues = ignoreDefault };
        var typed = new FixtureModel.FrameValue();
        var dynamic = registry.DecodeJson(model.FrameDataTypeId,
            Encoding.UTF8.GetBytes("{\"UaTypeId\":\"nsu=urn:test:generated:main;i=1001\"}"), Context);
        var bytes = model.EncodeFrameJson(typed, Context, options: options);
        using var json = JsonDocument.Parse(bytes);
        Assert.That(json.RootElement.TryGetProperty("Sequence", out _), Is.EqualTo(!ignoreDefault));
        Assert.That(json.RootElement.TryGetProperty("Choice", out _), Is.EqualTo(!ignoreNull && !ignoreDefault));
        Assert.That(json.RootElement.TryGetProperty("Note", out _), Is.False);
        AssertJson(registry.EncodeJson(dynamic, Context, options: options), Encoding.UTF8.GetString(bytes));
    }

    /// <summary>
    /// 可选null与选中的Union null在省略控制制品后仍保持存在，不会被Verbose默认字段填充成其它分支。
    /// </summary>
    [TestCase(0, TestName = "JsonModes_CompactBusinessPresence")]
    [TestCase(1, TestName = "JsonModes_VerboseBusinessPresence")]
    [TestCase(2, TestName = "JsonModes_RawBusinessPresence")]
    public void BusinessFieldsMatchGoldenPresenceAndSelector(int mode)
    {
        var model = new FixtureModel(Namespaces);
        var registry = Registry(model.Descriptors.ToArray());
        var typed = new FixtureModel.FrameValue
        {
            State = FixtureModel.ModeValue.Failure,
            HasNote = true,
            Choice = new FixtureModel.ChoiceValue { Selection = FixtureModel.ChoiceSelection.Text, Text = null },
            Samples = Array.Empty<int>()
        };
        var dynamic = registry.DecodeJson(model.FrameDataTypeId, model.EncodeFrameJson(typed, Context), Context);
        var golden = mode == 0
            ? "{\"UaTypeId\":\"nsu=urn:test:generated:main;i=1001\",\"EncodingMask\":1,\"State\":-2,\"Choice\":{\"SwitchField\":1,\"Text\":null},\"Samples\":[],\"Note\":null}"
            : (mode == 1 ? "{\"UaTypeId\":\"nsu=urn:test:generated:main;i=1001\"," : "{")
                + "\"Sequence\":0,\"State\":\"Failure_-2\",\"Choice\":{\"Text\":null},\"Counter\":\"0\",\"Samples\":[],\"Note\":null}";
        if (mode != 0)
            dynamic["Samples"] = Array.Empty<int>();
        var bytes = model.EncodeFrameJson(typed, Context, options: Options(mode));
        AssertJson(bytes, golden);
        AssertJson(registry.EncodeJson(dynamic, Context, options: Options(mode)), golden);
        var restored = model.DecodeFrameJson(bytes, Context, requireTypeId: mode != 2);
        Assert.That(restored.HasNote, Is.True);
        Assert.That(restored.Note, Is.Null);
        Assert.That(restored.Choice!.Selection, Is.EqualTo(FixtureModel.ChoiceSelection.Text));
        var restoredDynamic = registry.DecodeJson(model.FrameDataTypeId, bytes, Context, requireTypeId: mode != 2);
        Assert.That(restoredDynamic.IsPresent(model.Frame.GetFieldIndex("Note")), Is.True);
        Assert.That(((UaStructureValue)restoredDynamic["Choice"]!).UnionSwitch, Is.EqualTo(1));
    }

    /// <summary>
    /// RawData模式下抽象注册入口仍输出UaType和UaTypeId，两种codec注册路径恢复独占Binary正文。
    /// </summary>
    [TestCase(false, TestName = "JsonModes_RawGeneratedExtensionKeepsIdentity")]
    [TestCase(true, TestName = "JsonModes_RawDynamicExtensionKeepsIdentity")]
    public void AbstractBusinessExtensionsKeepIdentity(bool dynamicCodec)
    {
        var model = new FixtureModel(Namespaces);
        var registry = Registry(model.Descriptors.ToArray());
        var codec = dynamicCodec ? (IUaJsonModelCodec)registry : model;
        var context = new UaTextEncodingContext(Namespaces, modelCodecs: new[] { codec });
        var extension = model.EncodeBase(new FixtureModel.BaseValue { Sequence = 7 });
        var bytes = UaJsonEncoding.EncodeVariant(new UaVariant(UaBuiltInType.ExtensionObject, extension), context,
            options: UaJsonEncodingOptions.RawData);
        AssertJson(bytes, "{\"UaType\":22,\"Value\":{\"UaTypeId\":\"nsu=urn:test:generated:main;s=Base\",\"Sequence\":7}}");
        var restored = (UaExtensionObject)UaJsonEncoding.DecodeVariant(bytes, context).Value!;
        Assert.That(restored.EncodingId, Is.EqualTo(extension.EncodingId));
        Assert.That(restored.Body, Is.EqualTo(extension.Body).And.Not.SameAs(extension.Body));
    }

    /// <summary>
    /// 标准ExtensionObject也属于抽象边界，不能因根RawData选项丢失标准数据类型。
    /// </summary>
    [Test]
    public void AbstractStandardExtensionKeepsIdentity()
    {
        var extension = UaMessageEncoding.EncodeExtension(new UaRange { High = 2 });
        var bytes = UaJsonEncoding.EncodeVariant(new UaVariant(UaBuiltInType.ExtensionObject, extension), options: UaJsonEncodingOptions.RawData);
        AssertJson(bytes, "{\"UaType\":22,\"Value\":{\"UaTypeId\":\"i=884\",\"Low\":0,\"High\":2}}");
        var restored = (UaRange)UaMessageEncoding.DecodeExtension((UaExtensionObject)UaJsonEncoding.DecodeVariant(bytes).Value!)!;
        Assert.That((restored.Low, restored.High), Is.EqualTo((0d, 2d)));
    }

    /// <summary>
    /// 已知类型不会授权正文更换身份，标准根、内联标准结构及业务根都检查冲突。
    /// </summary>
    [TestCase(false, TestName = "JsonModes_StandardRootRejectsMetadataConflict")]
    [TestCase(true, TestName = "JsonModes_StandardNestedRejectsMetadataConflict")]
    public void ExplicitStandardTypeRejectsConflictingIdentity(bool nested)
    {
        var input = Encoding.UTF8.GetBytes(nested
            ? "{\"UaTypeId\":\"i=629\",\"RequestHeader\":{\"UaTypeId\":\"i=884\"}}"
            : "{\"UaTypeId\":\"i=629\",\"Low\":0}");
        var exception = Assert.Throws<UaException>(() =>
        {
            if (nested)
                UaJsonEncoding.DecodeMessage(input);
            else
                UaJsonEncoding.DecodeMessage(input, UaNodeIds.Range);
        });
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(((UaRange)UaJsonEncoding.DecodeMessage("{\"Low\":2}"u8, UaNodeIds.Range)).Low, Is.EqualTo(2));
    }

    /// <summary>
    /// 放宽根身份必填只用于明确元数据，已有错误身份或默认入口缺失身份均被拒绝。
    /// </summary>
    [Test]
    public void BusinessRawMetadataDoesNotDisableIdentityValidation()
    {
        var model = new FixtureModel(Namespaces);
        var registry = Registry(model.Descriptors.ToArray());
        var raw = "{\"Sequence\":7}"u8.ToArray();
        Assert.That(Assert.Throws<UaException>(() => model.DecodeBaseJson(raw, Context))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => registry.DecodeJson(model.BaseDataTypeId, raw, Context))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        var conflict = "{\"UaTypeId\":\"nsu=urn:test:generated:main;i=1001\",\"Sequence\":7}"u8.ToArray();
        Assert.That(Assert.Throws<UaException>(() => model.DecodeBaseJson(conflict, Context, requireTypeId: false))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => registry.DecodeJson(model.BaseDataTypeId, conflict, Context, requireTypeId: false))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(model.DecodeBaseJson(raw, Context, requireTypeId: false).Sequence, Is.EqualTo(7));
        Assert.That(registry.DecodeJson(model.BaseDataTypeId, raw, Context, requireTypeId: false)["Sequence"], Is.EqualTo((ushort)7));
    }

    /// <summary>
    /// BSD的宽枚举直接写名称与Int64极值，未知值不会被显示名称或窄整数转换替换。
    /// </summary>
    [TestCase(false, TestName = "JsonModes_BsdVerboseNamedWideEnum")]
    [TestCase(true, TestName = "JsonModes_BsdVerboseUnknownWideEnum")]
    public void BinarySchemaEnumerationNamesKeepDeclaredWidths(bool unknown)
    {
        var uris = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:bsd:external", "urn:test:bsd:main" };
        var context = new UaTextEncodingContext(uris);
        var model = new BsdLibraryModel(uris);
        var registry = Registry(model.Descriptors.Concat(new BsdExternalModel(uris).Descriptors).ToArray());
        var typed = new BsdLibraryModel.DerivedValue { WideCode = (BsdLibraryModel.WideValue)(unknown ? long.MinValue + 1 : long.MinValue) };
        var dynamic = registry.DecodeJson(model.DerivedDataTypeId, model.EncodeDerivedJson(typed, context), context);
        var golden = "{\"UaTypeId\":\"nsu=urn:test:bsd:main;s=Derived\",\"Sequence\":0,\"State\":\"0\",\"SmallCode\":\"0\",\"TinyCode\":\"0\","
            + "\"WideCode\":\"" + (unknown ? "-9223372036854775807" : "Minimum_-9223372036854775808") + "\",\"Samples\":null,\"Blocks\":null,\"External\":null}";
        AssertJson(model.EncodeDerivedJson(typed, context, options: UaJsonEncodingOptions.Verbose), golden);
        AssertJson(registry.EncodeJson(dynamic, context, options: UaJsonEncodingOptions.Verbose), golden);
        Assert.That((long)model.DecodeDerivedJson(Encoding.UTF8.GetBytes(golden), context).WideCode,
            Is.EqualTo(unknown ? long.MinValue + 1 : long.MinValue));
    }

    /// <summary>
    /// C#来源使用相同符号分派，空可选值和完整宽度不会依赖原始声明类型的反射转换器。
    /// </summary>
    [Test]
    public void CSharpEnumerationNamesAndPresenceUseGeneratedFields()
    {
        var uris = new[] { UaBinarySchema.UaNamespaceUri, CSharpSchema.ExternalUri, CSharpSchema.NamespaceUri };
        var context = new UaTextEncodingContext(uris);
        var model = new CSharpModel(uris);
        var registry = Registry(model.Descriptors.Concat(new CSharpExternalModel(uris).Descriptors).ToArray());
        var typed = new CSharpModel.FrameValue { WideCode = CSharpModel.WideValue.Maximum, HasLabel = true, Label = null, HasMode = true, Mode = 0 };
        var dynamic = registry.DecodeJson(model.FrameDataTypeId, model.EncodeFrameJson(typed, context), context);
        var golden = "{\"UaTypeId\":\"nsu=urn:test:csharp:main;s=CSharp.Frame\",\"Sequence\":\"0\",\"TinyCode\":\"0\",\"ShortCode\":\"0\",\"StateCode\":\"0\","
            + "\"WideCode\":\"Maximum_9223372036854775807\",\"Nested\":null,\"Blobs\":null,\"Label\":null,\"Mode\":0}";
        AssertJson(model.EncodeFrameJson(typed, context, options: UaJsonEncodingOptions.Verbose), golden);
        AssertJson(registry.EncodeJson(dynamic, context, options: UaJsonEncodingOptions.Verbose), golden);
        var restored = model.DecodeFrameJson(Encoding.UTF8.GetBytes(golden), context);
        Assert.That(restored.WideCode, Is.EqualTo(CSharpModel.WideValue.Maximum));
        Assert.That(restored.HasLabel && restored.HasMode, Is.True);
        Assert.That(restored.Label, Is.Null);
        Assert.That(restored.Mode, Is.Zero);
    }

    /// <summary>
    /// DataValue仅移除自身类型，数组矩阵的类型和形状由显式元数据恢复，结果不借用输入。
    /// </summary>
    [Test]
    public void RawDataValueRequiresMetadataAndOwnsMatrix()
    {
        const string golden = "{\"Value\":[\"18446744073709551615\",\"0\"],\"Dimensions\":[1,2]}";
        var value = new UaDataValue(new UaVariant(UaBuiltInType.UInt64, new[] { ulong.MaxValue, 0UL }, true, new[] { 1, 2 }));
        var bytes = UaJsonEncoding.EncodeDataValue(value, options: UaJsonEncodingOptions.RawData);
        AssertJson(bytes, golden);
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeDataValue(bytes))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        var restored = UaJsonEncoding.DecodeDataValue(bytes, UaBuiltInType.UInt64, true);
        Array.Fill(bytes, (byte)' ');
        Assert.That(restored.Value!.Value.Value, Is.TypeOf<ulong[]>().And.EqualTo(new[] { ulong.MaxValue, 0UL }));
        Assert.That(restored.Value.Value.Dimensions, Is.EqualTo(new[] { 1, 2 }).And.Not.SameAs(value.Value!.Value.Dimensions));
        Assert.That(restored.Value.Value.Value, Is.Not.SameAs(value.Value.Value.Value));
    }

    /// <summary>
    /// RawData的DataValue内部Variant和ExtensionObject继续保留抽象身份。
    /// </summary>
    [Test]
    public void RawDataValueKeepsNestedAbstractArtifacts()
    {
        var extension = UaMessageEncoding.EncodeExtension(new UaRange { High = 2 });
        var variants = new[] { UaVariant.FromUInt32(7), new UaVariant(UaBuiltInType.ExtensionObject, extension) };
        var bytes = UaJsonEncoding.EncodeDataValue(new UaDataValue(new UaVariant(UaBuiltInType.Variant, variants, true)), options: UaJsonEncodingOptions.RawData);
        AssertJson(bytes, "{\"Value\":[{\"UaType\":7,\"Value\":7},{\"UaType\":22,\"Value\":{\"UaTypeId\":\"i=884\",\"Low\":0,\"High\":2}}]}");
        var values = (UaVariant[])UaJsonEncoding.DecodeDataValue(bytes, UaBuiltInType.Variant, true).Value!.Value.Value!;
        Assert.That(values[0].GetUInt32(), Is.EqualTo(7));
        Assert.That(((UaRange)UaMessageEncoding.DecodeExtension((UaExtensionObject)values[1].Value!)!).High, Is.EqualTo(2));
    }

    /// <summary>
    /// 元数据不覆盖已有类型、不猜测数组形状，非法矩阵与重复身份仍失败，后继合法值可恢复。
    /// </summary>
    [TestCase(0, TestName = "JsonModes_RawDataValueRejectsTypeConflict")]
    [TestCase(1, TestName = "JsonModes_RawDataValueRejectsArrayAsScalar")]
    [TestCase(2, TestName = "JsonModes_RawDataValueRejectsScalarAsArray")]
    [TestCase(3, TestName = "JsonModes_RawDataValueRejectsDimensionMismatch")]
    [TestCase(4, TestName = "JsonModes_RawDataValueRejectsDuplicateType")]
    public void DataValueMetadataRejectsConflictsAndRecovers(int scenario)
    {
        var input = scenario switch
        {
            0 => "{\"UaType\":6,\"Value\":1}",
            1 => "{\"Value\":[1]}",
            2 => "{\"Value\":1}",
            3 => "{\"Value\":[1],\"Dimensions\":[1,2]}",
            _ => "{\"UaType\":7,\"UaType\":7,\"Value\":1}"
        };
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeDataValue(Encoding.UTF8.GetBytes(input), UaBuiltInType.UInt32,
            scenario is 2 or 3))!.StatusCode, Is.EqualTo(scenario == 0 ? UaStatusCodes.BadTypeMismatch : UaStatusCodes.BadDecodingError));
        Assert.That(UaJsonEncoding.DecodeDataValue("{\"Value\":7}"u8, UaBuiltInType.UInt32).Value!.Value.GetUInt32(), Is.EqualTo(7));
    }

    /// <summary>
    /// 无载荷品质记录不能因提供类型元数据虚构一个默认值，显式null载荷则保留其声明类型。
    /// </summary>
    [Test]
    public void DataValueMetadataKeepsAbsentAndExplicitNullDistinct()
    {
        Assert.That(UaJsonEncoding.DecodeDataValue("{}"u8, UaBuiltInType.String).Value, Is.Null);
        var present = UaJsonEncoding.DecodeDataValue("{\"Value\":null}"u8, UaBuiltInType.String);
        Assert.That(present.Value!.Value.Type, Is.EqualTo(UaBuiltInType.String));
        Assert.That(present.Value.Value.Value, Is.Null);
        AssertJson(UaJsonEncoding.EncodeDataValue(present, options: UaJsonEncodingOptions.RawData), "{\"Value\":null}");
    }

    /// <summary>
    /// 状态符号由高位标准状态决定，信息位完整保留，Good无符号，厂商未知状态不猜测名称。
    /// </summary>
    [TestCase(0, UaStatusCodes.BadTypeMismatch, nameof(UaStatusCodes.BadTypeMismatch), TestName = "JsonModes_CompactStatusCode")]
    [TestCase(1, UaStatusCodes.BadTypeMismatch, nameof(UaStatusCodes.BadTypeMismatch), TestName = "JsonModes_VerboseStatusSymbol")]
    [TestCase(2, UaStatusCodes.BadTypeMismatch, nameof(UaStatusCodes.BadTypeMismatch), TestName = "JsonModes_RawStatusSymbol")]
    [TestCase(0, UaStatusCodes.BadDeviceFailure, nameof(UaStatusCodes.BadDeviceFailure), TestName = "JsonModes_CompactDeviceFailure")]
    [TestCase(1, UaStatusCodes.BadDeviceFailure, nameof(UaStatusCodes.BadDeviceFailure), TestName = "JsonModes_VerboseDeviceFailure")]
    [TestCase(2, UaStatusCodes.BadDeviceFailure, nameof(UaStatusCodes.BadDeviceFailure), TestName = "JsonModes_RawDeviceFailure")]
    [TestCase(0, UaStatusCodes.BadNotConnected, nameof(UaStatusCodes.BadNotConnected), TestName = "JsonModes_CompactNotConnected")]
    [TestCase(1, UaStatusCodes.BadNotConnected, nameof(UaStatusCodes.BadNotConnected), TestName = "JsonModes_VerboseNotConnected")]
    [TestCase(2, UaStatusCodes.BadNotConnected, nameof(UaStatusCodes.BadNotConnected), TestName = "JsonModes_RawNotConnected")]
    public void StatusSymbolsPreserveAllCodeBits(int mode, uint code, string symbol)
    {
        var status = code | UaStatusCodeMasks.Overflow;
        using var writer = new UaJsonWriter(options: Options(mode));
        writer.StartArray(3);
        writer.WriteStatusCode(status);
        writer.WriteStatusCode(UaStatusCodes.Good);
        writer.WriteStatusCode(uint.MaxValue);
        writer.EndArray();
        var bytes = writer.GetEncodedBytes();
        AssertJson(bytes, "[{\"Code\":" + status + (mode == 0 ? "}" : ",\"Symbol\":\"" + symbol + "\"}")
            + ",{}, {\"Code\":4294967295}]");
        if (mode == 0)
        {
            using var defaultWriter = new UaJsonWriter();
            defaultWriter.StartArray(3);
            defaultWriter.WriteStatusCode(status);
            defaultWriter.WriteStatusCode(UaStatusCodes.Good);
            defaultWriter.WriteStatusCode(uint.MaxValue);
            defaultWriter.EndArray();
            Assert.That(defaultWriter.GetEncodedBytes(), Is.EqualTo(bytes));
        }
        Assert.That(UaJsonEncoding.DecodeVariant(Encoding.UTF8.GetBytes("{\"UaType\":19,\"Value\":{\"Code\":" + status
            + ",\"Symbol\":\"UntrustedHint\"}}")).Value, Is.TypeOf<uint>().And.EqualTo(status));
    }

    /// <summary>
    /// URI选项传入所有身份原语，默认上下文不变，关闭时只输出当前目录索引。
    /// </summary>
    [TestCase(true, TestName = "JsonModes_IdentityUsesNamespaceUri")]
    [TestCase(false, TestName = "JsonModes_IdentityUsesNamespaceIndex")]
    public void NamespaceOptionAppliesToAllIdentityPrimitives(bool useUris)
    {
        using var writer = new UaJsonWriter(Context, options: UaJsonEncodingOptions.Verbose with { ForceNamespaceUri = useUris });
        writer.StartArray(3);
        writer.WriteNodeId(new UaNodeId("Counter", 2));
        writer.WriteExpandedNodeId(new UaExpandedNodeId(new UaNodeId("Counter", 2)));
        writer.WriteQualifiedName(new UaQualifiedName(2, "Counter"));
        writer.EndArray();
        AssertJson(writer.GetEncodedBytes(), useUris
            ? "[\"nsu=urn:test:generated:main;s=Counter\",\"nsu=urn:test:generated:main;s=Counter\",\"nsu=urn:test:generated:main;Counter\"]"
            : "[\"ns=2;s=Counter\",\"ns=2;s=Counter\",\"2:Counter\"]");
    }

    /// <summary>
    /// 缩进和符号新增字节都计入同一消息预算，准确上限通过而少一字节失败。
    /// </summary>
    [Test]
    public void IndentationCountsTowardExactMessageLimit()
    {
        var options = UaJsonEncodingOptions.Verbose with { Indented = true };
        var value = new UaRange { High = 2 };
        var bytes = UaJsonEncoding.EncodeMessage(value, options: options);
        Assert.That(Encoding.UTF8.GetString(bytes), Does.Contain("\n  \"Low\""));
        AssertJson(bytes, "{\"UaTypeId\":\"i=884\",\"Low\":0,\"High\":2}");
        Assert.That(UaJsonEncoding.EncodeMessage(value, limits: new UaEncodingLimits(bytes.Length, bytes.Length), options: options), Is.EqualTo(bytes));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.EncodeMessage(value,
            limits: new UaEncodingLimits(bytes.Length - 1, bytes.Length - 1), options: options))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>
    /// 两层RawData嵌套仍占用真实深度，不能因省略制品获得额外对象层数。
    /// </summary>
    [Test]
    public void RawNestedArtifactsKeepActualDepthBudget()
    {
        var value = new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(new UaRange { High = 2 }));
        var bytes = UaJsonEncoding.EncodeVariant(value, limits: new UaEncodingLimits(maxDepth: 2), options: UaJsonEncodingOptions.RawData);
        Assert.That(((UaExtensionObject)UaJsonEncoding.DecodeVariant(bytes, limits: new UaEncodingLimits(maxDepth: 2)).Value!).Encoding,
            Is.EqualTo((byte)UaExtensionObjectEncodings.Binary));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.EncodeVariant(value,
            limits: new UaEncodingLimits(maxDepth: 1), options: UaJsonEncodingOptions.RawData))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>
    /// 空Union与非法选择器在三模式下具有相同状态合同，制品省略不能隐藏错误选择器。
    /// </summary>
    [TestCase(0, TestName = "JsonModes_CompactUnionValidation")]
    [TestCase(1, TestName = "JsonModes_VerboseUnionValidation")]
    [TestCase(2, TestName = "JsonModes_RawUnionValidation")]
    public void UnionNoneAndInvalidSelectionsRemainDistinct(int mode)
    {
        var model = new FixtureModel(Namespaces);
        var registry = Registry(model.Descriptors.ToArray());
        var typed = new FixtureModel.ChoiceValue();
        var bytes = model.EncodeChoiceJson(typed, Context, options: Options(mode));
        var golden = mode == 0 ? "{\"UaTypeId\":\"nsu=urn:test:generated:main;b=AQID\",\"SwitchField\":0}"
            : mode == 1 ? "{\"UaTypeId\":\"nsu=urn:test:generated:main;b=AQID\"}" : "{}";
        AssertJson(bytes, golden);
        Assert.That(model.DecodeChoiceJson(bytes, Context, requireTypeId: mode != 2).Selection, Is.EqualTo(FixtureModel.ChoiceSelection.None));
        var dynamic = registry.DecodeJson(model.ChoiceDataTypeId, bytes, Context, requireTypeId: mode != 2);
        Assert.That(dynamic.UnionSwitch, Is.Zero);
        AssertJson(registry.EncodeJson(dynamic, Context, options: Options(mode)), golden);
        typed.Selection = (FixtureModel.ChoiceSelection)uint.MaxValue;
        Assert.That(Assert.Throws<UaException>(() => model.EncodeChoiceJson(typed, Context, options: Options(mode)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingError));
    }

    /// <summary>
    /// 选中数组分支的null与空数组保留独立正文，无需SwitchField也能恢复同一分支。
    /// </summary>
    [TestCase(1, false, TestName = "JsonModes_VerboseUnionNullArray")]
    [TestCase(1, true, TestName = "JsonModes_VerboseUnionEmptyArray")]
    [TestCase(2, false, TestName = "JsonModes_RawUnionNullArray")]
    [TestCase(2, true, TestName = "JsonModes_RawUnionEmptyArray")]
    public void UnionArraysRetainNullAndEmptyWithoutSelector(int mode, bool empty)
    {
        var model = new FixtureModel(Namespaces);
        var registry = Registry(model.Descriptors.ToArray());
        var typed = new FixtureModel.ChoiceValue { Selection = FixtureModel.ChoiceSelection.Values, Values = empty ? Array.Empty<int>() : null };
        var golden = (mode == 1 ? "{\"UaTypeId\":\"nsu=urn:test:generated:main;b=AQID\"," : "{")
            + "\"Values\":" + (empty ? "[]}" : "null}");
        var bytes = model.EncodeChoiceJson(typed, Context, options: Options(mode));
        AssertJson(bytes, golden);
        var dynamic = registry.DecodeJson(model.ChoiceDataTypeId, bytes, Context, requireTypeId: mode != 2);
        Assert.That(dynamic.UnionSwitch, Is.EqualTo(2));
        Assert.That(dynamic["Values"], empty ? Is.Empty : Is.Null);
        AssertJson(registry.EncodeJson(dynamic, Context, options: Options(mode)), golden);
        var restored = model.DecodeChoiceJson(bytes, Context, requireTypeId: mode != 2);
        Assert.That(restored.Selection, Is.EqualTo(FixtureModel.ChoiceSelection.Values));
        Assert.That(restored.Values, empty ? Is.Empty : Is.Null);
    }

    /// <summary>
    /// 名称提示与宽数值读取保持完整signed/unsigned范围，RawData不会移除枚举数值本身。
    /// </summary>
    [TestCase(0, TestName = "JsonModes_CompactWideEnumerationPrimitives")]
    [TestCase(1, TestName = "JsonModes_VerboseWideEnumerationPrimitives")]
    [TestCase(2, TestName = "JsonModes_RawWideEnumerationPrimitives")]
    public void WideEnumerationPrimitivesKeepSignedAndUnsignedBoundaries(int mode)
    {
        using var writer = new UaJsonWriter(options: Options(mode));
        writer.StartArray(3);
        writer.WriteUnsignedEnumeration(ulong.MaxValue, stringEncoded: true);
        writer.WriteEnumeration(long.MinValue, "Minimum", true);
        writer.WriteUnsignedEnumeration(uint.MaxValue);
        writer.EndArray();
        var bytes = writer.GetEncodedBytes();
        AssertJson(bytes, mode == 0 ? "[\"18446744073709551615\",\"-9223372036854775808\",4294967295]"
            : "[\"18446744073709551615\",\"Minimum_-9223372036854775808\",\"4294967295\"]");
        var reader = new UaJsonReader(bytes);
        Assert.That(reader.ReadArrayLength(sizeof(ulong)), Is.EqualTo(3));
        Assert.That(reader.ReadUnsignedEnumeration(), Is.EqualTo(ulong.MaxValue));
        Assert.That(reader.ReadEnumeration(), Is.EqualTo(long.MinValue));
        Assert.That(reader.ReadUnsignedEnumeration(), Is.EqualTo(uint.MaxValue));
        reader.EndArray();
        reader.EnsureEnd();
    }

    /// <summary>
    /// 普通枚举数组逐元素应用符号规则，未知成员不能误用相邻元素名称或默认值。
    /// </summary>
    [Test]
    public void EnumerationArraysShareModeAcrossGeneratedAndDynamicModels()
    {
        var uris = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:generated:graph", "urn:test:generated:base",
            "urn:test:generated:metadata", "urn:test:generated:main" };
        var context = new UaTextEncodingContext(uris);
        var model = new TypedGraphModel(uris);
        var registry = Registry(model.Descriptors.Concat(new FixtureModel(uris).Descriptors).Concat(new BaseLibraryModel(uris).Descriptors).ToArray());
        var typed = new TypedGraphModel.EnvelopeValue { Modes = new[] { FixtureModel.ModeValue.Failure, (FixtureModel.ModeValue)37 } };
        var bytes = model.EncodeEnvelopeJson(typed, context, options: UaJsonEncodingOptions.Verbose);
        using var json = JsonDocument.Parse(bytes);
        Assert.That(json.RootElement.GetProperty("Modes").EnumerateArray().Select(value => value.GetString()), Is.EqualTo(new[] { "Failure_-2", "37" }));
        var dynamic = registry.DecodeJson(model.EnvelopeDataTypeId, bytes, context);
        Assert.That(dynamic["Modes"], Is.TypeOf<int[]>().And.EqualTo(new[] { -2, 37 }));
        AssertJson(registry.EncodeJson(dynamic, context, options: UaJsonEncodingOptions.Verbose), Encoding.UTF8.GetString(bytes));
        Assert.That(model.DecodeEnvelopeJson(bytes, context).Modes, Is.EqualTo(typed.Modes).And.Not.SameAs(typed.Modes));
    }

    /// <summary>
    /// RawData矩阵的维度与延迟Value读取共用累计预算，准确边界通过，少一个字节拒绝而不重置子读取器预算。
    /// </summary>
    [Test]
    public void RawDataValueSharesExactAllocationBudgetWithDimensions()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"Dimensions\":[1,100],\"Value\":[" + string.Join(',', Enumerable.Repeat("0", 100)) + "]}");
        const int totalAllocation = sizeof(int) * 2 + sizeof(uint) * 100;
        var good = new UaEncodingLimits(totalAllocation, totalAllocation, 100);
        var value = UaJsonEncoding.DecodeDataValue(bytes, UaBuiltInType.UInt32, true, limits: good);
        Assert.That(value.Value!.Value.Value, Is.TypeOf<uint[]>().And.EqualTo(new uint[100]));
        Assert.That(value.Value.Value.Dimensions, Is.EqualTo(new[] { 1, 100 }));
        var bad = new UaEncodingLimits(totalAllocation - 1, totalAllocation - 1, 100);
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeDataValue(bytes, UaBuiltInType.UInt32, true, limits: bad))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(UaJsonEncoding.DecodeDataValue("{\"Value\":7}"u8, UaBuiltInType.UInt32, limits: bad).Value!.Value.GetUInt32(), Is.EqualTo(7));
    }

    /// <summary>
    /// JSON深度不能通过带元数据的Value切片重置，最后合法和首个非法嵌套边界均独立核对。
    /// </summary>
    [Test]
    public void RawDataValueMetadataSharesActualNestedDepth()
    {
        var bytes = "{\"Value\":[{\"UaType\":7,\"Value\":7}]}"u8.ToArray();
        var value = UaJsonEncoding.DecodeDataValue(bytes, UaBuiltInType.Variant, true, limits: new UaEncodingLimits(maxDepth: 3));
        Assert.That(((UaVariant[])value.Value!.Value.Value!)[0].GetUInt32(), Is.EqualTo(7));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeDataValue(bytes, UaBuiltInType.Variant, true,
            limits: new UaEncodingLimits(maxDepth: 2)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>
    /// 最深对象内的标量不增加容器深度，延迟读取Value时不能额外消耗一层配额。
    /// </summary>
    [Test]
    public void ScalarValueAtMaximumContainerDepthRemainsValid()
    {
        var limits = new UaEncodingLimits(maxDepth: 1);
        var bytes = "{\"UaType\":7,\"Value\":7}"u8;
        Assert.That(UaJsonEncoding.DecodeVariant(bytes, limits: limits).GetUInt32(), Is.EqualTo(7));
        Assert.That(UaJsonEncoding.DecodeDataValue(bytes, limits: limits).Value!.Value.GetUInt32(), Is.EqualTo(7));
        Assert.That(UaJsonEncoding.DecodeDataValue("{\"Value\":7}"u8, UaBuiltInType.UInt32, limits: limits).Value!.Value.GetUInt32(), Is.EqualTo(7));
        Assert.That(UaJsonEncoding.EncodeVariant(UaVariant.FromUInt32(7), limits: limits), Is.EqualTo(bytes.ToArray()));
    }

    /// <summary>
    /// 省略选项不能绕过状态名称的UTF8上限，正好容纳和少一字节的边界均保留原Code合同。
    /// </summary>
    [Test]
    public void VerboseStatusSymbolRespectsStringQuota()
    {
        var length = Encoding.UTF8.GetByteCount(nameof(UaStatusCodes.BadTypeMismatch));
        using var good = new UaJsonWriter(limits: new UaEncodingLimits(maxByteStringLength: length), options: UaJsonEncodingOptions.Verbose);
        good.WriteStatusCode(UaStatusCodes.BadTypeMismatch);
        Assert.That(good.GetEncodedBytes(), Is.Not.Empty);
        using var bad = new UaJsonWriter(limits: new UaEncodingLimits(maxByteStringLength: length - 1), options: UaJsonEncodingOptions.Verbose);
        Assert.That(Assert.Throws<UaException>(() => bad.WriteStatusCode(UaStatusCodes.BadTypeMismatch))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>
    /// 动态无符号普通枚举在标量、数组和矩阵中均保留最高位，Int64元数据不覆盖超范围的未知值。
    /// </summary>
    [Test]
    public void DynamicUnsignedEnumerationsPreserveHighBitAcrossShapes()
    {
        var enumerationId = new UaNodeId("UnsignedEnumeration", 2);
        var enumeration = new UaTypeDescriptor(enumerationId, default, "UnsignedEnumeration", UaTypeKind.Enumeration,
            enumStorage: UaBuiltInType.UInt64, enumMembers: new[] { new UaEnumMember("One", 1) });
        var descriptor = new UaTypeDescriptor(new UaNodeId("UnsignedPacket", 2), new UaNodeId("UnsignedPacket.Binary", 2), "UnsignedPacket",
            UaTypeKind.Structure, new[] { new UaFieldDescriptor("Scalar", enumerationId), new UaFieldDescriptor("Array", enumerationId, true),
                new UaFieldDescriptor("Matrix", enumerationId, true, ArrayRank: 2) });
        var registry = Registry(new[] { enumeration, descriptor });
        var source = new UaStructureValue(descriptor)
        {
            ["Scalar"] = ulong.MaxValue,
            ["Array"] = new[] { 1UL, ulong.MaxValue },
            ["Matrix"] = new UaMatrix(new[] { ulong.MaxValue, 1UL }, new[] { 1, 2 })
        };
        const string golden = "{\"UaTypeId\":\"nsu=urn:test:generated:main;s=UnsignedPacket\",\"Scalar\":\"18446744073709551615\","
            + "\"Array\":[\"One_1\",\"18446744073709551615\"],\"Matrix\":{\"Dimensions\":[1,2],\"Array\":[\"18446744073709551615\",\"One_1\"]}}";
        var bytes = registry.EncodeJson(source, Context, options: UaJsonEncodingOptions.Verbose);
        AssertJson(bytes, golden);
        var restored = registry.DecodeJson(descriptor.DataTypeId, Encoding.UTF8.GetBytes(golden), Context);
        Assert.That(restored["Scalar"], Is.TypeOf<ulong>().And.EqualTo(ulong.MaxValue));
        Assert.That(restored["Array"], Is.TypeOf<ulong[]>().And.EqualTo(new[] { 1UL, ulong.MaxValue }));
        Assert.That(((UaMatrix)restored["Matrix"]!).Values, Is.TypeOf<ulong[]>().And.EqualTo(new[] { ulong.MaxValue, 1UL }));
        Assert.That(restored["Array"], Is.Not.SameAs(source["Array"]));
    }

    /// <summary>
    /// 将用例的模式编号映射到紧凑、详细或原始值 JSON 编码预设。
    /// </summary>
    private static UaJsonEncodingOptions Options(int mode) => mode switch
    {
        0 => UaJsonEncodingOptions.Compact,
        1 => UaJsonEncodingOptions.Verbose,
        _ => UaJsonEncodingOptions.RawData
    };

    /// <summary>
    /// 动态路径独立注册已生成描述器，类型布局与静态值容器保持分离。
    /// </summary>
    private static UaComplexTypeRegistry Registry(UaTypeDescriptor[] descriptors)
    {
        var registry = new UaComplexTypeRegistry();
        registry.Register(descriptors);
        return registry;
    }

    /// <summary>
    /// 黄金值由独立文本给出，只忽略JSON对象字段顺序与转义表现差异。
    /// </summary>
    private static void AssertJson(byte[] bytes, string golden)
    {
        using var actual = JsonDocument.Parse(bytes);
        using var expected = JsonDocument.Parse(golden);
        Assert.That(JsonElement.DeepEquals(actual.RootElement, expected.RootElement), Is.True,
            Encoding.UTF8.GetString(bytes));
    }
}
