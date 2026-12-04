using System;
using System.Linq;
using System.Text;
using System.Text.Json;

using NUnit.Framework;

using TGateway.OpcUa.Models;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 独立JSON黄金文本约束三种源生成模型与动态目录，掩码、矩阵及URI不能只靠自身往返证明。
/// </summary>
public sealed class BusinessJsonCodecTests
{
    /// <summary>
    /// 源模型顺序与实际会话顺序不同，所有跨模型字段必须使用URI绑定。
    /// </summary>
    private static readonly string[] Namespaces = { UaBinarySchema.UaNamespaceUri, "urn:test:generated:graph",
        "urn:test:generated:metadata", "urn:test:generated:base", "urn:test:generated:main" };

    /// <summary>
    /// 整个消息共用不可变URI目录，避免字段之间隐式追加或重绑。
    /// </summary>
    private static readonly UaTextEncodingContext Context = new(Namespaces);

    /// <summary>
    /// 继承、UInt64别名、嵌套Union和显式可选null的黄金文本，字段顺序刻意不同于声明。
    /// </summary>
    private const string FrameJson = """
        {"Note":null,"Samples":[1,-1],"Choice":{"Values":[42],"SwitchField":2},
         "Counter":"18446744073709551615","State":-2,"Sequence":258,"EncodingMask":1,
         "UaTypeId":"nsu=urn:test:generated:main;i=1001"}
        """;

    /// <summary>
    /// 静态与动态入口分别读取独立文本，Binary只作额外合同核对而不参与JSON实现。
    /// </summary>
    [Test]
    public void NodeSetInheritanceUnionAndPresenceMatchGoldenJson()
    {
        var model = new FixtureModel(Namespaces);
        var bytes = Encoding.UTF8.GetBytes(FrameJson);
        var typed = model.DecodeFrameJson(bytes, Context);
        var registry = Register(model.Descriptors.ToArray());
        var dynamic = registry.DecodeJson(model.FrameDataTypeId, bytes, Context);
        Array.Fill(bytes, (byte)' ');
        Assert.That(typed.Sequence, Is.EqualTo(258));
        Assert.That(typed.State, Is.EqualTo(FixtureModel.ModeValue.Failure));
        Assert.That(typed.Counter, Is.EqualTo(ulong.MaxValue));
        Assert.That(typed.Samples, Is.EqualTo(new[] { 1, -1 }));
        Assert.That(typed.Choice!.Selection, Is.EqualTo(FixtureModel.ChoiceSelection.Values));
        Assert.That(typed.Choice.Values, Is.EqualTo(new[] { 42 }));
        Assert.That(typed.HasNote, Is.True);
        Assert.That(typed.Note, Is.Null);
        Assert.That(dynamic["State"], Is.EqualTo(-2));
        Assert.That(dynamic["Counter"], Is.EqualTo(ulong.MaxValue));
        Assert.That(dynamic.IsPresent(model.Frame.GetFieldIndex("Note")), Is.True);
        Assert.That(dynamic["Note"], Is.Null);
        Assert.That(((UaStructureValue)dynamic["Choice"]!).UnionSwitch, Is.EqualTo(2));
        AssertSameJson(model.EncodeFrameJson(typed, Context), FrameJson);
        AssertSameJson(registry.EncodeJson(dynamic, Context), FrameJson);
        Assert.That(registry.Encode(dynamic).Body, Is.EqualTo(model.EncodeFrame(typed).Body));
        Assert.That(((int[])dynamic["Samples"]!), Is.Not.SameAs(typed.Samples));
    }

    /// <summary>
    /// 掩码允许省略默认正文，没有掩码时按实际字段推导；显式null仍然属于存在字段。
    /// </summary>
    [TestCase("\"EncodingMask\":1", true, TestName = "BusinessJson_OptionalMaskRestoresOmittedDefault")]
    [TestCase("\"Note\":null", true, TestName = "BusinessJson_OptionalPresenceInferredFromNull")]
    [TestCase("\"EncodingMask\":0", false, TestName = "BusinessJson_ZeroOptionalMaskKeepsAbsence")]
    public void OptionalDefaultsPreservePresence(string fields, bool expected)
    {
        var model = new FixtureModel(Namespaces);
        var input = Encoding.UTF8.GetBytes("{\"UaTypeId\":\"nsu=urn:test:generated:main;i=1001\"," + fields + "}");
        var typed = model.DecodeFrameJson(input, Context);
        var registry = Register(model.Descriptors.ToArray());
        var dynamic = registry.DecodeJson(model.FrameDataTypeId, input, Context);
        Assert.That(typed.HasNote, Is.EqualTo(expected));
        Assert.That(typed.Note, Is.Null);
        Assert.That(typed.Sequence, Is.Zero);
        Assert.That(dynamic["Sequence"], Is.EqualTo((ushort)0));
        Assert.That(dynamic["State"], Is.EqualTo(0));
        Assert.That(dynamic["Counter"], Is.EqualTo(0UL));
        Assert.That(dynamic.IsPresent(model.Frame.GetFieldIndex("Note")), Is.EqualTo(expected));
        Assert.That(dynamic["Note"], Is.Null);
        Assert.That(model.DecodeFrameJson(registry.EncodeJson(dynamic, Context), Context).HasNote, Is.EqualTo(expected));
    }

    /// <summary>
    /// 非法掩码不能通过字段顺序、重复转义名或未知字段掩盖，失败后原入口可继续解码正常消息。
    /// </summary>
    [TestCase("\"EncodingMask\":0,\"Note\":null", TestName = "BusinessJson_OptionalFieldConflictsWithMask")]
    [TestCase("\"Note\":null,\"EncodingMask\":0", TestName = "BusinessJson_LateMaskCannotClearAField")]
    [TestCase("\"EncodingMask\":2", TestName = "BusinessJson_OptionalMaskRejectsUnknownBit")]
    [TestCase("\"Note\":null,\"No\\u0074e\":\"x\"", TestName = "BusinessJson_EscapedDuplicateCannotOverwritePresence")]
    [TestCase("\"Unknown\":{\"x\":1,\"x\":2}", TestName = "BusinessJson_UnknownObjectStillRejectsDuplicates")]
    public void InvalidOptionalObjectsRejectAndRecover(string fields)
    {
        var model = new FixtureModel(Namespaces);
        var registry = Register(model.Descriptors.ToArray());
        var input = Encoding.UTF8.GetBytes("{\"UaTypeId\":\"nsu=urn:test:generated:main;i=1001\"," + fields + "}");
        Assert.That(Assert.Throws<UaException>(() => model.DecodeFrameJson(input, Context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => registry.DecodeJson(model.FrameDataTypeId, input, Context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(model.DecodeFrameJson(Encoding.UTF8.GetBytes(FrameJson), Context).Counter, Is.EqualTo(ulong.MaxValue));
        Assert.That(registry.DecodeJson(model.FrameDataTypeId, Encoding.UTF8.GetBytes(FrameJson), Context)["Counter"], Is.EqualTo(ulong.MaxValue));
    }

    /// <summary>
    /// Union可按字段推导选择器，也可只用选择器表达默认分支，空Union不携带休眠字段。
    /// </summary>
    [TestCase("\"Text\":null", 1u, TestName = "BusinessJson_UnionInfersExplicitNullBranch")]
    [TestCase("\"SwitchField\":1", 1u, TestName = "BusinessJson_UnionSelectorRestoresDefaultBranch")]
    [TestCase("\"SwitchField\":0", 0u, TestName = "BusinessJson_UnionZeroSelectorKeepsNoBranch")]
    public void UnionDefaultsKeepTheirSelectedBranch(string fields, uint selected)
    {
        var model = new FixtureModel(Namespaces);
        var input = Encoding.UTF8.GetBytes("{\"UaTypeId\":\"nsu=urn:test:generated:main;b=AQID\"," + fields + "}");
        var typed = model.DecodeChoiceJson(input, Context);
        var registry = Register(model.Descriptors.ToArray());
        var dynamic = registry.DecodeJson(model.ChoiceDataTypeId, input, Context);
        Assert.That((uint)typed.Selection, Is.EqualTo(selected));
        Assert.That(dynamic.UnionSwitch, Is.EqualTo(selected));
        Assert.That(typed.Text, Is.Null);
        Assert.That(dynamic.IsPresent(0), Is.EqualTo(selected == 1));
        Assert.That(registry.Encode(dynamic).Body, Is.EqualTo(model.EncodeChoice(typed).Body));
    }

    /// <summary>
    /// 多分支在设置动态容器前拒绝，不能让容器自动清旧分支而丢失冲突证据。
    /// </summary>
    [TestCase("\"Text\":null,\"Values\":[]", TestName = "BusinessJson_UnionRejectsTwoActualBranches")]
    [TestCase("\"SwitchField\":0,\"Text\":null", TestName = "BusinessJson_UnionRejectsFieldWithZeroSelector")]
    [TestCase("\"Values\":[1],\"SwitchField\":1", TestName = "BusinessJson_UnionRejectsLateConflictingSelector")]
    [TestCase("\"SwitchField\":3", TestName = "BusinessJson_UnionRejectsUnknownSelector")]
    public void InvalidUnionsRejectConflicts(string fields)
    {
        var model = new FixtureModel(Namespaces);
        var registry = Register(model.Descriptors.ToArray());
        var input = Encoding.UTF8.GetBytes("{\"UaTypeId\":\"nsu=urn:test:generated:main;b=AQID\"," + fields + "}");
        Assert.That(Assert.Throws<UaException>(() => model.DecodeChoiceJson(input, Context))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => registry.DecodeJson(model.ChoiceDataTypeId, input, Context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => model.EncodeChoiceJson(new FixtureModel.ChoiceValue
            { Selection = (FixtureModel.ChoiceSelection)uint.MaxValue }, Context))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingError));
    }

    /// <summary>
    /// 跨模型结构、内置矩阵、结构矩阵和可空元素分别与独立形状及正文核对。
    /// </summary>
    [Test]
    public void MatricesAndCrossModelArraysMatchIndependentShapes()
    {
        const string golden = """
            {"UaTypeId":"nsu=urn:test:generated:graph;s=Envelope","Parent":{"Counter":"18446744073709551615"},
             "Children":[{"Counter":7},null],"EmptyValues":[{},null],
             "Matrix":{"Array":[1,2,3,4],"Dimensions":[2,2]},
             "TreeMatrix":{"Dimensions":[1,2],"Array":[{"Counter":9},null]},
             "Blobs":[null,"","EjQ="],"Texts":[null,""],"Flags":[false,true],"Modes":[-2,123]}
            """;
        var model = new TypedGraphModel(Namespaces);
        var registry = Register(model.Descriptors.Concat(new BaseLibraryModel(Namespaces).Descriptors)
            .Concat(new FixtureModel(Namespaces).Descriptors).ToArray());
        var typed = model.DecodeEnvelopeJson(Encoding.UTF8.GetBytes(golden), Context);
        var dynamic = registry.DecodeJson(model.EnvelopeDataTypeId, Encoding.UTF8.GetBytes(golden), Context);
        Assert.That(typed.Parent!.Counter, Is.EqualTo(ulong.MaxValue));
        Assert.That(typed.Children![0].Counter, Is.EqualTo(7));
        Assert.That(typed.Children[1], Is.Null);
        Assert.That(typed.EmptyValues![0], Is.Not.Null);
        Assert.That(typed.EmptyValues[1], Is.Null);
        Assert.That(typed.Matrix!.Dimensions.ToArray(), Is.EqualTo(new[] { 2, 2 }));
        Assert.That(typed.Matrix.Values, Is.TypeOf<int[]>().And.EqualTo(new[] { 1, 2, 3, 4 }));
        Assert.That(((TypedGraphModel.LinkValue[])typed.TreeMatrix!.Values)[0].Counter, Is.EqualTo(9));
        Assert.That(((TypedGraphModel.LinkValue[])typed.TreeMatrix.Values)[1], Is.Null);
        Assert.That(typed.Blobs, Is.EqualTo(new byte[]?[] { null, Array.Empty<byte>(), new byte[] { 18, 52 } }));
        Assert.That(typed.Texts, Is.EqualTo(new string?[] { null, "" }));
        Assert.That(typed.Flags, Is.EqualTo(new[] { false, true }));
        Assert.That(typed.Modes, Is.EqualTo(new[] { FixtureModel.ModeValue.Failure, (FixtureModel.ModeValue)123 }));
        var tree = (UaMatrix)dynamic["TreeMatrix"]!;
        Assert.That(tree.Dimensions.ToArray(), Is.EqualTo(new[] { 1, 2 }));
        Assert.That(((UaStructureValue[])tree.Values)[0]["Counter"], Is.EqualTo(9u));
        Assert.That(((UaStructureValue[])tree.Values)[1], Is.Null);
        AssertSameJson(model.EncodeEnvelopeJson(typed, Context), golden);
        AssertSameJson(registry.EncodeJson(dynamic, Context), golden);
        ((int[])typed.Matrix.Values)[0] = 99;
        Assert.That(((int[])((UaMatrix)dynamic["Matrix"]!).Values)[0], Is.EqualTo(1));
    }

    /// <summary>
    /// 空矩阵仍保留其声明秩和零维度，元素数组必须为空而不是null或任意数量。
    /// </summary>
    [Test]
    public void EmptyMatricesPreserveDeclaredRank()
    {
        const string golden = "{\"UaTypeId\":\"nsu=urn:test:generated:graph;s=Envelope\",\"Matrix\":{\"Array\":[],\"Dimensions\":[0,3]}}";
        var model = new TypedGraphModel(Namespaces);
        var registry = Register(model.Descriptors.Concat(new BaseLibraryModel(Namespaces).Descriptors)
            .Concat(new FixtureModel(Namespaces).Descriptors).ToArray());
        var typed = model.DecodeEnvelopeJson(Encoding.UTF8.GetBytes(golden), Context);
        Assert.That(typed.Matrix!.Dimensions.ToArray(), Is.EqualTo(new[] { 0, 3 }));
        Assert.That(typed.Matrix.Values, Is.Empty);
        var dynamic = registry.DecodeJson(model.EnvelopeDataTypeId, Encoding.UTF8.GetBytes(golden), Context);
        Assert.That(((UaMatrix)dynamic["Matrix"]!).Values, Is.Empty);
        AssertSameJson(model.EncodeEnvelopeJson(typed, Context), golden);
        AssertSameJson(registry.EncodeJson(dynamic, Context), golden);
    }

    /// <summary>
    /// 非法形状、计数与字段类型不能被矩阵切片或零维度隐藏。
    /// </summary>
    [TestCase("{\"Dimensions\":[2,2],\"Array\":[1]}", TestName = "BusinessJson_MatrixRejectsShortArray")]
    [TestCase("{\"Dimensions\":[1,1],\"Array\":[1,2]}", TestName = "BusinessJson_MatrixRejectsExtraElement")]
    [TestCase("{\"Dimensions\":[1],\"Array\":[1]}", TestName = "BusinessJson_MatrixRejectsWrongRank")]
    [TestCase("{\"Dimensions\":[-1,1],\"Array\":[]}", TestName = "BusinessJson_MatrixRejectsNegativeDimension")]
    [TestCase("{\"Dimensions\":[1,1],\"Array\":null}", TestName = "BusinessJson_MatrixRejectsNullElements")]
    [TestCase("{\"Dimensions\":[1,1]}", TestName = "BusinessJson_MatrixRequiresArrayField")]
    [TestCase("{\"Array\":[1]}", TestName = "BusinessJson_MatrixRequiresDimensionsField")]
    [TestCase("{\"Dimensions\":[2147483647,2],\"Array\":[]}", TestName = "BusinessJson_MatrixRejectsProductOverflow")]
    public void InvalidMatricesRejectShapeViolations(string matrix)
    {
        var model = new TypedGraphModel(Namespaces);
        var registry = Register(model.Descriptors.Concat(new BaseLibraryModel(Namespaces).Descriptors)
            .Concat(new FixtureModel(Namespaces).Descriptors).ToArray());
        var input = Encoding.UTF8.GetBytes("{\"UaTypeId\":\"nsu=urn:test:generated:graph;s=Envelope\",\"Matrix\":" + matrix + "}");
        Assert.That(Assert.Throws<UaException>(() => model.DecodeEnvelopeJson(input, Context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => registry.DecodeJson(model.EnvelopeDataTypeId, input, Context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>
    /// 真实内置语义不能因CLR存储相同而把StatusCode写为整数或把Variant当作嵌套Variant正文。
    /// </summary>
    [Test]
    public void BuiltInFieldsKeepJsonSemanticsAndOwnedOpaqueBodies()
    {
        var golden = "{\"UaTypeId\":\"nsu=urn:test:generated:graph;s=Scalars\",\"StatusValue\":{\"Code\":"
            + UaStatusCodes.BadTypeMismatch + "},\"XmlValue\":\"<x>雪</x>\",\"NodeValue\":\"nsu=urn:test:generated:main;s=Counter\","
            + "\"VariantValue\":{\"UaType\":9,\"Value\":\"18446744073709551615\"},\"DiagnosticValue\":{\"AdditionalInfo\":\"detail\"},"
            + "\"ExtensionValue\":{\"UaTypeId\":\"nsu=urn:test:generated:main;s=Vendor\",\"Counter\":7}}";
        var model = new TypedGraphModel(Namespaces);
        var registry = Register(model.Descriptors.Concat(new BaseLibraryModel(Namespaces).Descriptors)
            .Concat(new FixtureModel(Namespaces).Descriptors).ToArray());
        var input = Encoding.UTF8.GetBytes(golden);
        var typed = model.DecodeScalarsJson(input, Context);
        var dynamic = registry.DecodeJson(model.ScalarsDataTypeId, input, Context);
        Array.Fill(input, (byte)' ');
        Assert.That(typed.StatusValue, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(typed.XmlValue, Is.EqualTo("<x>雪</x>"));
        Assert.That(typed.NodeValue, Is.EqualTo(new UaNodeId("Counter", 4)));
        Assert.That(typed.VariantValue.GetUInt64(), Is.EqualTo(ulong.MaxValue));
        Assert.That(((UaVariant)dynamic["VariantValue"]!).GetUInt64(), Is.EqualTo(ulong.MaxValue));
        Assert.That(((UaDiagnosticInfo)dynamic["DiagnosticValue"]!).AdditionalInfo, Is.EqualTo("detail"));
        var opaque = (UaExtensionObject)dynamic["ExtensionValue"]!;
        Assert.That(opaque.Encoding, Is.EqualTo((byte)UaExtensionObjectEncodings.Json));
        Assert.That(opaque.Body, Is.Not.SameAs(typed.ExtensionValue.Body));
        AssertSameJson(model.EncodeScalarsJson(typed, Context), golden);
        AssertSameJson(registry.EncodeJson(dynamic, Context), golden);
    }

    /// <summary>
    /// 整数位集合的最高有效位不经过signed转换，结构OptionSet的值与有效位保持两条独立字节串。
    /// </summary>
    [Test]
    public void OptionSetsPreserveUnsignedWidthsAndValidityBytes()
    {
        var uris = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:generated:options" };
        var context = new UaTextEncodingContext(uris);
        var model = new OptionSetsModel(uris);
        const string golden = """
            {"UaTypeId":"nsu=urn:test:generated:options;s=Packet","Byte":255,"Short":65535,"Word":4294967295,
             "Long":"18446744073709551615","Longs":["9223372036854775808","18446744073709551615"],
             "Extended":{"Value":"AQ==","ValidBits":"gA=="},"Sets":[{"Value":"","ValidBits":"AA=="},null]}
            """;
        var typed = model.DecodePacketJson(Encoding.UTF8.GetBytes(golden), context);
        var registry = Register(model.Descriptors.ToArray());
        var dynamic = registry.DecodeJson(model.PacketDataTypeId, Encoding.UTF8.GetBytes(golden), context);
        Assert.That((byte)typed.Byte, Is.EqualTo(byte.MaxValue));
        Assert.That((ushort)typed.Short, Is.EqualTo(ushort.MaxValue));
        Assert.That((uint)typed.Word, Is.EqualTo(uint.MaxValue));
        Assert.That((ulong)typed.Long, Is.EqualTo(ulong.MaxValue));
        Assert.That(typed.Longs!.Select(value => (ulong)value), Is.EqualTo(new[] { 1UL << 63, ulong.MaxValue }));
        Assert.That(dynamic["Longs"], Is.TypeOf<ulong[]>().And.EqualTo(new[] { 1UL << 63, ulong.MaxValue }));
        Assert.That(typed.Extended!.Value, Is.EqualTo(new byte[] { 1 }));
        Assert.That(typed.Extended.ValidBits, Is.EqualTo(new byte[] { 128 }));
        Assert.That(typed.Sets![0].Value, Is.Empty);
        Assert.That(typed.Sets[1], Is.Null);
        AssertSameJson(model.EncodePacketJson(typed, context), golden);
        AssertSameJson(registry.EncodeJson(dynamic, context), golden);
    }

    /// <summary>
    /// BSD生成器共用同一JSON字段计划，继承和跨字典引用不依赖源namespace索引。
    /// </summary>
    [Test]
    public void BinarySchemaModelsPreserveWidthsAndExternalReferences()
    {
        var uris = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:bsd:external", "urn:unrelated", "urn:test:bsd:main" };
        var context = new UaTextEncodingContext(uris);
        var model = new BsdLibraryModel(uris);
        const string golden = """
            {"UaTypeId":"nsu=urn:test:bsd:main;s=Derived","Sequence":258,"State":-7,"SmallCode":-1234,
             "TinyCode":-7,"WideCode":"-9223372036854775808","Samples":[1,-1],"Blocks":[null,"","EjQ="],"External":{"Label":"雪"}}
            """;
        var typed = model.DecodeDerivedJson(Encoding.UTF8.GetBytes(golden), context);
        var registry = Register(model.Descriptors.Concat(new BsdExternalModel(uris).Descriptors).ToArray());
        var dynamic = registry.DecodeJson(model.DerivedDataTypeId, Encoding.UTF8.GetBytes(golden), context);
        Assert.That(typed.Sequence, Is.EqualTo(258));
        Assert.That((sbyte)typed.TinyCode, Is.EqualTo(-7));
        Assert.That((short)typed.SmallCode, Is.EqualTo(-1234));
        Assert.That((long)typed.WideCode, Is.EqualTo(long.MinValue));
        Assert.That(typed.External!.Label, Is.EqualTo("雪"));
        Assert.That(dynamic["WideCode"], Is.EqualTo(long.MinValue));
        Assert.That(registry.Encode(dynamic).Body, Is.EqualTo(model.EncodeDerived(typed).Body));
        AssertSameJson(model.EncodeDerivedJson(typed, context), golden);
        AssertSameJson(registry.EncodeJson(dynamic, context), golden);
        var named = golden.Replace("\"TinyCode\":-7", "\"TinyCode\":\"Hint_-7\"", StringComparison.Ordinal);
        Assert.That((sbyte)model.DecodeDerivedJson(Encoding.UTF8.GetBytes(named), context).TinyCode, Is.EqualTo(-7));
        Assert.That(registry.DecodeJson(model.DerivedDataTypeId, Encoding.UTF8.GetBytes(named), context)["TinyCode"], Is.EqualTo((sbyte)-7));
    }

    /// <summary>
    /// C#声明的显式类型重载在JSON仍保持ByteString、Byte数组、品质对象、XML及矩阵的独立合同。
    /// </summary>
    [Test]
    public void CSharpDeclarationsKeepExplicitStorageContracts()
    {
        var uris = new[] { UaBinarySchema.UaNamespaceUri, CSharpSchema.ExternalUri, CSharpSchema.NamespaceUri };
        var context = new UaTextEncodingContext(uris);
        var model = new CSharpModel(uris);
        var registry = Register(model.Descriptors.Concat(new CSharpExternalModel(uris).Descriptors).ToArray());
        var golden = "{\"UaTypeId\":\"nsu=urn:test:csharp:main;s=CSharp.Storage\",\"Bytes\":\"AQI=\",\"ByteArray\":[1,2],"
            + "\"Status\":{\"Code\":" + UaStatusCodes.BadTypeMismatch + "},\"Xml\":\"<x/>\",\"Alias\":4294967295,"
            + "\"Grid\":{\"Dimensions\":[1,2],\"Array\":[1.25,\"NaN\"]}}";
        var typed = model.DecodeStorageJson(Encoding.UTF8.GetBytes(golden), context);
        var dynamic = registry.DecodeJson(model.StorageDataTypeId, Encoding.UTF8.GetBytes(golden), context);
        Assert.That(typed.Bytes, Is.EqualTo(new byte[] { 1, 2 }));
        Assert.That(typed.ByteArray, Is.EqualTo(new byte[] { 1, 2 }));
        Assert.That(typed.Status, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(typed.Xml, Is.EqualTo("<x/>"));
        Assert.That(typed.Alias, Is.EqualTo(uint.MaxValue));
        Assert.That((double[])typed.Grid!.Values, Is.EqualTo(new[] { 1.25, double.NaN }));
        Assert.That(dynamic["Alias"], Is.EqualTo(uint.MaxValue));
        Assert.That(registry.Encode(dynamic).Body, Is.EqualTo(model.EncodeStorage(typed).Body));
        AssertSameJson(model.EncodeStorageJson(typed, context), golden);
        AssertSameJson(registry.EncodeJson(dynamic, context), golden);
    }

    /// <summary>
    /// 四种枚举宽度分别拒绝紧邻上界的值，诊断来自协议边界而不是泄漏CLR溢出异常。
    /// </summary>
    [TestCase("TinyCode", "128", TestName = "BusinessJson_EnumerationRejectsSByteOverflow")]
    [TestCase("ShortCode", "32768", TestName = "BusinessJson_EnumerationRejectsInt16Overflow")]
    [TestCase("StateCode", "2147483648", TestName = "BusinessJson_EnumerationRejectsInt32Overflow")]
    [TestCase("WideCode", "\"9223372036854775808\"", TestName = "BusinessJson_EnumerationRejectsInt64Overflow")]
    public void EnumerationOverflowRejectsAtDeclaredWidth(string field, string number)
    {
        var uris = new[] { UaBinarySchema.UaNamespaceUri, CSharpSchema.ExternalUri, CSharpSchema.NamespaceUri };
        var context = new UaTextEncodingContext(uris);
        var model = new CSharpModel(uris);
        var registry = Register(model.Descriptors.Concat(new CSharpExternalModel(uris).Descriptors).ToArray());
        var input = Encoding.UTF8.GetBytes("{\"UaTypeId\":\"nsu=urn:test:csharp:main;s=CSharp.Frame\",\"" + field + "\":" + number + "}");
        Assert.That(Assert.Throws<UaException>(() => model.DecodeFrameJson(input, context))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => registry.DecodeJson(model.FrameDataTypeId, input, context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>
    /// 运行时描述器允许无符号枚举存储，数值及名称后缀不能把数组或矩阵缩窄为signed存储。
    /// </summary>
    [Test]
    public void UnsignedEnumerationsKeepScalarArrayAndMatrixExtremes()
    {
        var uris = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:business:json" };
        var context = new UaTextEncodingContext(uris);
        var mode = new UaTypeDescriptor(new UaNodeId("UnsignedMode", 1), default, "UnsignedMode", UaTypeKind.Enumeration,
            enumStorage: UaBuiltInType.UInt64, namespaceUri: uris[1]);
        var packet = new UaTypeDescriptor(new UaNodeId("UnsignedPacket", 1), new UaNodeId("UnsignedPacket.Binary", 1),
            "UnsignedPacket", UaTypeKind.Structure, fields: new UaFieldDescriptor[]
            {
                new("Mode", mode.DataTypeId), new("Modes", mode.DataTypeId, IsArray: true),
                new("Grid", mode.DataTypeId, IsArray: true, ArrayRank: 2)
            }, namespaceUri: uris[1]);
        var registry = Register(new[] { mode, packet });
        const string golden = """
            {"UaTypeId":"nsu=urn:test:business:json;s=UnsignedPacket","Mode":"18446744073709551615",
             "Modes":["0","9223372036854775808","18446744073709551615"],
             "Grid":{"Array":["18446744073709551615"],"Dimensions":[1,1]}}
            """;
        var input = Encoding.UTF8.GetBytes(golden.Replace("\"Mode\":\"18446744073709551615\"",
            "\"Mode\":\"Unknown_18446744073709551615\"", StringComparison.Ordinal));
        var dynamic = registry.DecodeJson(packet.DataTypeId, input, context);
        Assert.That(dynamic["Mode"], Is.EqualTo(ulong.MaxValue));
        Assert.That(dynamic["Modes"], Is.TypeOf<ulong[]>().And.EqualTo(new[] { 0UL, 1UL << 63, ulong.MaxValue }));
        Assert.That(((UaMatrix)dynamic["Grid"]!).Values, Is.TypeOf<ulong[]>().And.EqualTo(new[] { ulong.MaxValue }));
        AssertSameJson(registry.EncodeJson(dynamic, context), golden);
        foreach (var invalid in new[] { "-1", "\"18446744073709551616\"" })
        {
            var bad = Encoding.UTF8.GetBytes("{\"UaTypeId\":\"nsu=urn:test:business:json;s=UnsignedPacket\",\"Mode\":" + invalid + "}");
            Assert.That(Assert.Throws<UaException>(() => registry.DecodeJson(packet.DataTypeId, bad, context))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadDecodingError));
        }
        Assert.That(Assert.Throws<UaException>(() => registry.DecodeJson(mode.DataTypeId, "{}"u8, context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
    }

    /// <summary>
    /// BSD可选数组的null、空和省略分别保持字段存在状态，不由数组长度猜测存在位。
    /// </summary>
    [TestCase("null", TestName = "BusinessJson_OptionalArrayKeepsPresentNull")]
    [TestCase("[]", TestName = "BusinessJson_OptionalArrayKeepsPresentEmpty")]
    public void OptionalArraysKeepPresentNullAndEmpty(string samples)
    {
        var uris = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:bsd:main", "urn:test:bsd:external" };
        var context = new UaTextEncodingContext(uris);
        var model = new BsdLibraryModel(uris);
        var registry = Register(model.Descriptors.Concat(new BsdExternalModel(uris).Descriptors).ToArray());
        var golden = "{\"UaTypeId\":\"nsu=urn:test:bsd:main;s=Optional\",\"EncodingMask\":2,\"Samples\":" + samples + "}";
        var typed = model.DecodeOptionalJson(Encoding.UTF8.GetBytes(golden), context);
        var dynamic = registry.DecodeJson(model.OptionalDataTypeId, Encoding.UTF8.GetBytes(golden), context);
        Assert.That(typed.HasSamples, Is.True);
        Assert.That(typed.HasNote, Is.False);
        Assert.That(dynamic.IsPresent(model.Optional.GetFieldIndex("Samples")), Is.True);
        if (samples == "null")
        {
            Assert.That(typed.Samples, Is.Null);
            Assert.That(dynamic["Samples"], Is.Null);
        }
        else
        {
            Assert.That(typed.Samples, Is.Empty);
            Assert.That(dynamic["Samples"], Is.TypeOf<double[]>().And.Empty);
        }
        AssertSameJson(model.EncodeOptionalJson(typed, context), golden);
        AssertSameJson(registry.EncodeJson(dynamic, context), golden);
        Assert.That(registry.Encode(dynamic).Body, Is.EqualTo(model.EncodeOptional(typed).Body));
    }

    /// <summary>
    /// 矩阵在最大元素边界可用，越界及零维度掩盖的非零乘积均拒绝，写入也检查准确元素类型。
    /// </summary>
    [Test]
    public void MatrixLimitsAndDeclaredStorageAreEnforced()
    {
        var uris = new[] { UaBinarySchema.UaNamespaceUri, CSharpSchema.ExternalUri, CSharpSchema.NamespaceUri };
        var context = new UaTextEncodingContext(uris);
        var model = new CSharpModel(uris);
        var registry = Register(model.Descriptors.Concat(new CSharpExternalModel(uris).Descriptors).ToArray());
        var limits = new UaEncodingLimits(4096, 4096, 2);
        const string valid = "{\"UaTypeId\":\"nsu=urn:test:csharp:main;s=CSharp.Matrix\",\"Grid\":{\"Dimensions\":[1,2],\"Array\":[1,2]}}";
        var typed = model.DecodeMatrixJson(Encoding.UTF8.GetBytes(valid), context, limits);
        var dynamic = registry.DecodeJson(model.MatrixDataTypeId, Encoding.UTF8.GetBytes(valid), context, limits);
        Assert.That((double[])typed.Grid!.Values, Is.EqualTo(new double[] { 1, 2 }));
        AssertSameJson(model.EncodeMatrixJson(typed, context, limits), valid);
        AssertSameJson(registry.EncodeJson(dynamic, context, limits), valid);
        foreach (var shape in new[] { "[1,3]", "[0,3]" })
        {
            var bad = Encoding.UTF8.GetBytes("{\"UaTypeId\":\"nsu=urn:test:csharp:main;s=CSharp.Matrix\",\"Grid\":{\"Dimensions\":" + shape + ",\"Array\":[]}}");
            Assert.That(Assert.Throws<UaException>(() => model.DecodeMatrixJson(bad, context, limits))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
            Assert.That(Assert.Throws<UaException>(() => registry.DecodeJson(model.MatrixDataTypeId, bad, context, limits))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        }
        typed.Grid = new UaMatrix(new int[] { 1, 2 }, new[] { 1, 2 });
        dynamic["Grid"] = typed.Grid;
        Assert.That(Assert.Throws<UaException>(() => model.EncodeMatrixJson(typed, context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => registry.EncodeJson(dynamic, context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
    }

    /// <summary>
    /// 掩码声明存在的数值字段即使省略正文也恢复零，不能把默认数值误判为缺失。
    /// </summary>
    [Test]
    public void OptionalNumericMaskRestoresTheDefaultValue()
    {
        var uris = new[] { UaBinarySchema.UaNamespaceUri, CSharpSchema.ExternalUri, CSharpSchema.NamespaceUri };
        var context = new UaTextEncodingContext(uris);
        var model = new CSharpModel(uris);
        var registry = Register(model.Descriptors.Concat(new CSharpExternalModel(uris).Descriptors).ToArray());
        const string input = "{\"UaTypeId\":\"nsu=urn:test:csharp:main;s=CSharp.Frame\",\"EncodingMask\":2}";
        var typed = model.DecodeFrameJson(Encoding.UTF8.GetBytes(input), context);
        var dynamic = registry.DecodeJson(model.FrameDataTypeId, Encoding.UTF8.GetBytes(input), context);
        Assert.That(typed.HasMode, Is.True);
        Assert.That(typed.Mode, Is.Zero);
        Assert.That(typed.HasLabel, Is.False);
        Assert.That(dynamic.IsPresent(model.Frame.GetFieldIndex("Mode")), Is.True);
        Assert.That(dynamic["Mode"], Is.EqualTo(0));
        const string expected = "{\"UaTypeId\":\"nsu=urn:test:csharp:main;s=CSharp.Frame\",\"EncodingMask\":2,\"Mode\":0}";
        AssertSameJson(model.EncodeFrameJson(typed, context), expected);
        AssertSameJson(registry.EncodeJson(dynamic, context), expected);
    }

    /// <summary>
    /// 模型绑定核对全部会话namespace，根类型、缺失身份和尾随消息分别检查实际入口。
    /// </summary>
    [Test]
    public void NamespaceBindingsAndRootIdentityCannotBeSilentlyChanged()
    {
        var model = new FixtureModel(Namespaces);
        var registry = Register(model.Descriptors.ToArray());
        var wrong = (string[])Namespaces.Clone();
        (wrong[2], wrong[3]) = (wrong[3], wrong[2]);
        var context = new UaTextEncodingContext(wrong);
        var input = Encoding.UTF8.GetBytes(FrameJson);
        Assert.That(Assert.Throws<UaException>(() => model.DecodeFrameJson(input, context))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => model.EncodeFrameJson(new FixtureModel.FrameValue(), context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => registry.DecodeJson(model.FrameDataTypeId, input, context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => model.DecodeFrameJson("{}"u8, Context))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => registry.DecodeJson(model.FrameDataTypeId, "{}"u8, Context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        var other = Encoding.UTF8.GetBytes(FrameJson.Replace(";i=1001", ";s=Other", StringComparison.Ordinal));
        Assert.That(Assert.Throws<UaException>(() => model.DecodeFrameJson(other, Context))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => registry.DecodeJson(model.FrameDataTypeId, other, Context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var trailing = Encoding.UTF8.GetBytes(FrameJson + "{}");
        Assert.Throws<UaException>(() => model.DecodeFrameJson(trailing, Context));
        Assert.Throws<UaException>(() => registry.DecodeJson(model.FrameDataTypeId, trailing, Context));
    }

    /// <summary>
    /// 内联结构显式携带身份时必须匹配字段类型，不能把错误类型头作为未知字段静默丢弃。
    /// </summary>
    [Test]
    public void NestedExplicitTypeIdentityMustMatchTheDeclaredField()
    {
        var model = new FixtureModel(Namespaces);
        var registry = Register(model.Descriptors.ToArray());
        var valid = FrameJson.Replace("{\"Values\":[42]", "{\"UaTypeId\":\"nsu=urn:test:generated:main;b=AQID\",\"Values\":[42]", StringComparison.Ordinal);
        var input = Encoding.UTF8.GetBytes(valid);
        Assert.That(model.DecodeFrameJson(input, Context).Choice!.Values, Is.EqualTo(new[] { 42 }));
        Assert.That(((UaStructureValue)registry.DecodeJson(model.FrameDataTypeId, input, Context)["Choice"]!)["Values"],
            Is.EqualTo(new[] { 42 }));
        var bad = Encoding.UTF8.GetBytes(valid.Replace(";b=AQID", ";s=Other", StringComparison.Ordinal));
        Assert.That(Assert.Throws<UaException>(() => model.DecodeFrameJson(bad, Context))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => registry.DecodeJson(model.FrameDataTypeId, bad, Context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
    }

    /// <summary>
    /// 动态配置的保留字段冲突同样拒绝，不能输出重复UaTypeId、掩码或Union选择器。
    /// </summary>
    [TestCase("UaTypeId", UaTypeKind.Structure, false, TestName = "BusinessJson_RuntimeRejectsTypeIdentityFieldCollision")]
    [TestCase("UaEncoding", UaTypeKind.Structure, false, TestName = "BusinessJson_RuntimeRejectsEncodingArtifactFieldCollision")]
    [TestCase("UaBody", UaTypeKind.Structure, false, TestName = "BusinessJson_RuntimeRejectsOpaqueBodyFieldCollision")]
    [TestCase("EncodingMask", UaTypeKind.OptionalStructure, true, TestName = "BusinessJson_RuntimeRejectsMaskFieldCollision")]
    [TestCase("SwitchField", UaTypeKind.Union, false, TestName = "BusinessJson_RuntimeRejectsUnionSelectorFieldCollision")]
    public void RuntimeReservedArtifactsCannotShadowFields(string field, UaTypeKind kind, bool optional)
    {
        var descriptor = new UaTypeDescriptor(new UaNodeId("Collision", 4), new UaNodeId("Collision.Binary", 4),
            "Collision", kind, new[] { new UaFieldDescriptor(field, UaNodeIds.UInt32, IsOptional: optional) },
            namespaceUri: Namespaces[4]);
        var registry = Register(new[] { descriptor });
        var value = new UaStructureValue(descriptor) { [field] = 7u };
        Assert.That(Assert.Throws<UaException>(() => registry.EncodeJson(value, Context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingError));
        Assert.That(Assert.Throws<UaException>(() => registry.DecodeJson(descriptor.DataTypeId,
            "{\"UaTypeId\":\"nsu=urn:test:generated:main;s=Collision\"}"u8, Context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingError));
    }

    /// <summary>
    /// 相同类型编号的新代目录仍拒绝旧根及旧嵌套值，失败后新代JSON继续正常编码。
    /// </summary>
    [Test]
    public void RegistryRejectsRetiredRootAndNestedDescriptors()
    {
        var oldModel = new FixtureModel(Namespaces);
        var model = new FixtureModel(Namespaces);
        var registry = Register(oldModel.Descriptors.ToArray());
        var retired = registry.DecodeJson(oldModel.FrameDataTypeId, Encoding.UTF8.GetBytes(FrameJson), Context);
        registry.Clear();
        registry.Register(model.Descriptors);
        Assert.That(Assert.Throws<UaException>(() => registry.EncodeJson(retired, Context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var current = registry.DecodeJson(model.FrameDataTypeId, Encoding.UTF8.GetBytes(FrameJson), Context);
        current["Choice"] = retired["Choice"];
        Assert.That(Assert.Throws<UaException>(() => registry.EncodeJson(current, Context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        current["Choice"] = new UaStructureValue(model.Choice) { ["Values"] = new[] { 42 } };
        AssertSameJson(registry.EncodeJson(current, Context), FrameJson);
    }

    /// <summary>
    /// 嵌套结构、矩阵和数组分配共用预算，拒绝后创建的新消息不继承失败预算。
    /// </summary>
    [Test]
    public void SharedBudgetsAndCyclesRejectWithoutPoisoningLaterMessages()
    {
        var model = new TypedGraphModel(Namespaces);
        var registry = Register(model.Descriptors.Concat(new BaseLibraryModel(Namespaces).Descriptors)
            .Concat(new FixtureModel(Namespaces).Descriptors).ToArray());
        const string small = "{\"UaTypeId\":\"nsu=urn:test:generated:graph;s=Envelope\",\"EmptyValues\":[{},{},{},{}]}";
        var input = Encoding.UTF8.GetBytes(small);
        var limits = new UaEncodingLimits(256, 256, 20);
        Assert.That(input.Length, Is.LessThan(limits.MaxMessageLength));
        Assert.That(Assert.Throws<UaException>(() => model.DecodeEnvelopeJson(input, Context, limits))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => registry.DecodeJson(model.EnvelopeDataTypeId, input, Context, limits))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(model.DecodeEnvelopeJson(input, Context).EmptyValues, Has.Length.EqualTo(4));
        Assert.That(registry.DecodeJson(model.EnvelopeDataTypeId, input, Context)["EmptyValues"], Has.Length.EqualTo(4));
        var loop = new TypedGraphModel.LinkValue { HasNext = true };
        loop.Next = loop;
        var dynamicLoop = new UaStructureValue(model.Link);
        dynamicLoop["Next"] = dynamicLoop;
        var depthLimits = new UaEncodingLimits(4096, 4096, 20, 5);
        Assert.That(Assert.Throws<UaException>(() => model.EncodeLinkJson(loop, Context, depthLimits))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => registry.EncodeJson(dynamicLoop, Context, depthLimits))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var deep = Encoding.UTF8.GetBytes("{\"UaTypeId\":\"nsu=urn:test:generated:graph;s=Link\",\"Next\":{\"Next\":{\"Next\":{\"Next\":{\"Next\":{}}}}}}");
        Assert.Throws<UaException>(() => model.DecodeLinkJson(deep, Context, depthLimits));
        Assert.Throws<UaException>(() => registry.DecodeJson(model.LinkDataTypeId, deep, Context, depthLimits));
        Assert.That(model.DecodeLinkJson("{\"UaTypeId\":\"nsu=urn:test:generated:graph;s=Link\",\"Counter\":7}"u8, Context).Counter, Is.EqualTo(7));
    }

    /// <summary>
    /// 创建本测试独占的目录，描述器来自真实模型绑定，不使用反射或测试专用生产入口。
    /// </summary>
    private static UaComplexTypeRegistry Register(UaTypeDescriptor[] descriptors)
    {
        var registry = new UaComplexTypeRegistry();
        registry.Register(descriptors);
        return registry;
    }

    /// <summary>
    /// 语义比较允许属性顺序和合法Unicode转义变化，所有预期字段来自测试独立声明。
    /// </summary>
    private static void AssertSameJson(byte[] actual, string expected)
    {
        using var actualDocument = JsonDocument.Parse(actual);
        using var expectedDocument = JsonDocument.Parse(expected);
        Assert.That(JsonElement.DeepEquals(actualDocument.RootElement, expectedDocument.RootElement), Is.True,
            Encoding.UTF8.GetString(actual));
    }
}
