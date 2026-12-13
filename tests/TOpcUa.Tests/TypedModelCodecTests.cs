using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Linq;

using NUnit.Framework;

using TOpcUa.Models;

namespace TOpcUa.Tests;

/// <summary>
/// 直接调用真实编译期生成的业务 CLR 类型，核对独立线向量及与描述器路径的一致性。
/// </summary>
public sealed class TypedModelCodecTests
{
    /// <summary>
    /// 依赖模型和业务模型共用本次会话 URI 目录，顺序刻意不同于源 NodeSet。
    /// </summary>
    private static readonly string[] Namespaces = { UaBinarySchema.UaNamespaceUri, "urn:test:generated:graph",
        "urn:test:generated:metadata", "urn:test:generated:base", "urn:test:generated:main" };

    /// <summary>
    /// 继承字段、枚举、嵌套 Union、UInt64、空数组与显式 null 的独立黄金正文。
    /// </summary>
    private const string FrameBody = "010000000201FEFFFFFF02000000010000002A000000FFFFFFFFFFFFFFFF00000000FFFFFFFF";

    /// <summary>
    /// 直接 codec 与动态描述器互读同一黄金正文，未知枚举值仍按 Int32 原样保存。
    /// </summary>
    [Test]
    public void TypedFrameMatchesGoldenBodyAndDescriptorCodec()
    {
        var model = new FixtureModel(Namespaces);
        var value = new FixtureModel.FrameValue
        {
            Sequence = 258,
            State = FixtureModel.ModeValue.Failure,
            Choice = new FixtureModel.ChoiceValue
            {
                Selection = FixtureModel.ChoiceSelection.Values,
                Values = new[] { 42 }
            },
            Counter = ulong.MaxValue,
            Samples = Array.Empty<int>(),
            HasNote = true,
            Note = null
        };
        var encoded = model.EncodeFrame(value);
        Assert.That(encoded.EncodingId, Is.EqualTo(model.FrameBinaryEncodingId));
        Assert.That(Convert.ToHexString(encoded.Body!), Is.EqualTo(FrameBody));
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors);
        var dynamicValue = registry.Decode(encoded)!;
        Assert.That(dynamicValue["State"], Is.EqualTo(-2));
        Assert.That(dynamicValue["Counter"], Is.EqualTo(ulong.MaxValue));
        Assert.That(((UaStructureValue)dynamicValue["Choice"]!)["Values"], Is.EqualTo(new[] { 42 }));
        var decoded = model.DecodeFrame(registry.Encode(dynamicValue));
        Assert.That(decoded.Sequence, Is.EqualTo(value.Sequence));
        Assert.That(decoded.State, Is.EqualTo(FixtureModel.ModeValue.Failure));
        Assert.That(decoded.Choice!.Selection, Is.EqualTo(FixtureModel.ChoiceSelection.Values));
        Assert.That(decoded.Choice.Values, Is.EqualTo(new[] { 42 }));
        Assert.That(decoded.Counter, Is.EqualTo(ulong.MaxValue));
        Assert.That(decoded.Samples, Is.Empty);
        Assert.That(decoded.HasNote, Is.True);
        Assert.That(decoded.Note, Is.Null);
        value.State = (FixtureModel.ModeValue)int.MinValue;
        Assert.That(model.DecodeFrame(model.EncodeFrame(value)).State, Is.EqualTo((FixtureModel.ModeValue)int.MinValue));
    }

    /// <summary>
    /// 零分支、字符串和数值数组的 null/空状态必须保留不同的准确线正文。
    /// </summary>
    [TestCase("none", "00000000", TestName = "TypedUnion_NoSelection")]
    [TestCase("nullText", "01000000FFFFFFFF", TestName = "TypedUnion_NullString")]
    [TestCase("emptyText", "0100000000000000", TestName = "TypedUnion_EmptyString")]
    [TestCase("nullArray", "02000000FFFFFFFF", TestName = "TypedUnion_NullArray")]
    [TestCase("emptyArray", "0200000000000000", TestName = "TypedUnion_EmptyArray")]
    public void UnionSelectionPreservesNullAndEmptyValues(string scenario, string expected)
    {
        var model = new FixtureModel(Namespaces);
        var value = new FixtureModel.ChoiceValue
        {
            Selection = scenario == "none" ? FixtureModel.ChoiceSelection.None
                : scenario.EndsWith("Text", StringComparison.Ordinal) ? FixtureModel.ChoiceSelection.Text : FixtureModel.ChoiceSelection.Values,
            Text = scenario == "emptyText" ? string.Empty : null,
            Values = scenario == "emptyArray" ? Array.Empty<int>() : null
        };
        var encoded = model.EncodeChoice(value);
        Assert.That(Convert.ToHexString(encoded.Body!), Is.EqualTo(expected));
        var decoded = model.DecodeChoice(encoded);
        Assert.That(decoded.Selection, Is.EqualTo(value.Selection));
        Assert.That(decoded.Text, Is.EqualTo(value.Text));
        Assert.That(decoded.Values, Is.EqualTo(value.Values));
    }

    /// <summary>
    /// 同一字段缺失时不写正文，显式 null 写负一长度，空字符串写零长度。
    /// </summary>
    [Test]
    public void OptionalPresenceIsIndependentFromTheFieldValue()
    {
        var model = new FixtureModel(Namespaces);
        var value = new FixtureModel.FrameValue { Choice = new FixtureModel.ChoiceValue(), Note = "ignored" };
        var absent = model.EncodeFrame(value);
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(absent.Body), Is.Zero);
        var first = model.DecodeFrame(absent);
        Assert.That(first.HasNote, Is.False);
        Assert.That(first.Note, Is.Null);
        Assert.That(first.Samples, Is.Null);
        value.HasNote = true;
        value.Note = null;
        var nullValue = model.EncodeFrame(value);
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(nullValue.Body), Is.EqualTo(1));
        Assert.That(nullValue.Body!.Length, Is.EqualTo(absent.Body!.Length + sizeof(int)));
        Assert.That(BinaryPrimitives.ReadInt32LittleEndian(nullValue.Body.AsSpan(^sizeof(int))), Is.EqualTo(-1));
        Assert.That(model.DecodeFrame(nullValue).HasNote, Is.True);
        value.Note = string.Empty;
        var empty = model.EncodeFrame(value);
        Assert.That(BinaryPrimitives.ReadInt32LittleEndian(empty.Body.AsSpan(^sizeof(int))), Is.Zero);
        Assert.That(model.DecodeFrame(empty).Note, Is.Empty);
    }

    /// <summary>
    /// 跨模型内联结构、递归结构数组、字节串交错数组、枚举数组及两类矩阵保持实际元素类型。
    /// </summary>
    [Test]
    public void CrossModelArraysAndMatricesRemainTypedAndRoundTripThroughDescriptors()
    {
        var model = new TypedGraphModel(Namespaces);
        var vector = new BaseLibraryModel.BaseVectorValue { Counter = ulong.MaxValue };
        var link = new TypedGraphModel.LinkValue
        {
            Counter = 7,
            HasNext = true,
            Next = new TypedGraphModel.LinkValue { Counter = 9 }
        };
        var value = new TypedGraphModel.EnvelopeValue
        {
            Parent = vector,
            Children = new[] { link },
            EmptyValues = Array.Empty<TypedGraphModel.EmptyValue>(),
            Matrix = new UaMatrix(new[] { 1, -2, 3, int.MaxValue }, new[] { 2, 2 }),
            TreeMatrix = new UaMatrix(new[] { link, new TypedGraphModel.LinkValue { Counter = uint.MaxValue } }, new[] { 1, 2 }),
            Blobs = new byte[]?[] { null, Array.Empty<byte>(), new byte[] { 1, 2 } },
            Texts = new string?[] { null, string.Empty, "模型" },
            Flags = new[] { true, false, true },
            Modes = new[] { FixtureModel.ModeValue.Ready, (FixtureModel.ModeValue)int.MinValue },
            Actual = new FixtureModel(Namespaces).EncodeBase(new FixtureModel.BaseValue { Sequence = ushort.MaxValue }),
            Raw = UaVariant.FromUInt64(ulong.MaxValue)
        };
        var encoded = model.EncodeEnvelope(value);
        var registry = new UaComplexTypeRegistry();
        registry.Register(new BaseLibraryModel(Namespaces).Descriptors.Concat(new FixtureModel(Namespaces).Descriptors).Concat(model.Descriptors));
        var dynamicValue = registry.Decode(encoded)!;
        Assert.That(((UaStructureValue)dynamicValue["Parent"]!)["Counter"], Is.EqualTo(ulong.MaxValue));
        Assert.That(((UaMatrix)dynamicValue["Matrix"]!).Values, Is.EqualTo(new[] { 1, -2, 3, int.MaxValue }));
        var decoded = model.DecodeEnvelope(registry.Encode(dynamicValue));
        Assert.That(decoded.Parent!.Counter, Is.EqualTo(ulong.MaxValue));
        Assert.That(decoded.Children![0].Next!.Counter, Is.EqualTo(9));
        Assert.That(decoded.EmptyValues, Is.Empty);
        Assert.That(decoded.Matrix!.Dimensions.ToArray(), Is.EqualTo(new[] { 2, 2 }));
        Assert.That(decoded.Matrix.Values, Is.EqualTo(value.Matrix.Values));
        Assert.That(((TypedGraphModel.LinkValue[])decoded.TreeMatrix!.Values)[1].Counter, Is.EqualTo(uint.MaxValue));
        Assert.That(decoded.Blobs, Is.EqualTo(value.Blobs));
        Assert.That(decoded.Texts, Is.EqualTo(value.Texts));
        Assert.That(decoded.Flags, Is.EqualTo(value.Flags));
        Assert.That(decoded.Modes, Is.EqualTo(value.Modes));
        Assert.That(decoded.Actual.EncodingId, Is.EqualTo(value.Actual.EncodingId));
        Assert.That(decoded.Actual.Body, Is.EqualTo(value.Actual.Body));
        Assert.That(decoded.Raw.GetUInt64(), Is.EqualTo(ulong.MaxValue));
        Assert.That(decoded.Children, Is.Not.SameAs(value.Children));
        Assert.That(decoded.Children[0], Is.Not.SameAs(link));
    }

    /// <summary>
    /// 所有内置标量都进入类型化路径，数值边界、时间、URI 身份和带嵌套值的包装不丢失。
    /// </summary>
    [Test]
    public void EveryBuiltInScalarPreservesItsWireStorage()
    {
        var model = new TypedGraphModel(Namespaces);
        var time = new DateTime(638_700_000_000_000_001, DateTimeKind.Utc);
        var value = new TypedGraphModel.ScalarsValue
        {
            BooleanValue = true,
            SByteValue = sbyte.MinValue,
            ByteValue = byte.MaxValue,
            Int16Value = short.MinValue,
            UInt16Value = ushort.MaxValue,
            Int32Value = int.MinValue,
            UInt32Value = uint.MaxValue,
            Int64Value = long.MinValue,
            UInt64Value = ulong.MaxValue,
            FloatValue = float.NegativeInfinity,
            DoubleValue = -0.0,
            StringValue = "模型",
            DateTimeValue = time,
            GuidValue = Guid.Parse("14c56ce3-061d-4fa8-b68e-ffac67d7c967"),
            ByteStringValue = new byte[] { 0, byte.MaxValue },
            XmlValue = "<v>模型</v>",
            NodeValue = new UaNodeId("reading", 1),
            ExpandedValue = new UaExpandedNodeId(new UaNodeId("remote"), "urn:remote", 2),
            StatusValue = UaStatusCodes.Uncertain,
            QualifiedValue = new UaQualifiedName(1, "qualified"),
            LocalizedValue = new UaLocalizedText("名称", "zh-CN"),
            ExtensionValue = new FixtureModel(Namespaces).EncodeBase(new FixtureModel.BaseValue { Sequence = 42 }),
            DataValueValue = new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue), UaStatusCodes.Uncertain, time),
            VariantValue = UaVariant.FromInt64(long.MinValue),
            DiagnosticValue = new UaDiagnosticInfo { AdditionalInfo = "details" }
        };
        var encoded = model.EncodeScalars(value);
        var decoded = model.DecodeScalars(encoded);
        Assert.That(decoded.BooleanValue, Is.True);
        Assert.That(decoded.SByteValue, Is.EqualTo(sbyte.MinValue));
        Assert.That(decoded.ByteValue, Is.EqualTo(byte.MaxValue));
        Assert.That(decoded.Int16Value, Is.EqualTo(short.MinValue));
        Assert.That(decoded.UInt16Value, Is.EqualTo(ushort.MaxValue));
        Assert.That(decoded.Int32Value, Is.EqualTo(int.MinValue));
        Assert.That(decoded.UInt32Value, Is.EqualTo(uint.MaxValue));
        Assert.That(decoded.Int64Value, Is.EqualTo(long.MinValue));
        Assert.That(decoded.UInt64Value, Is.EqualTo(ulong.MaxValue));
        Assert.That(decoded.FloatValue, Is.EqualTo(float.NegativeInfinity));
        Assert.That(BitConverter.DoubleToInt64Bits(decoded.DoubleValue), Is.EqualTo(BitConverter.DoubleToInt64Bits(-0.0)));
        Assert.That(decoded.StringValue, Is.EqualTo("模型"));
        Assert.That(decoded.DateTimeValue, Is.EqualTo(time));
        Assert.That(decoded.GuidValue, Is.EqualTo(value.GuidValue));
        Assert.That(decoded.ByteStringValue, Is.EqualTo(value.ByteStringValue));
        Assert.That(decoded.XmlValue, Is.EqualTo(value.XmlValue));
        Assert.That(decoded.NodeValue, Is.EqualTo(value.NodeValue));
        Assert.That(decoded.ExpandedValue, Is.EqualTo(value.ExpandedValue));
        Assert.That(decoded.StatusValue, Is.EqualTo(UaStatusCodes.Uncertain));
        Assert.That(decoded.QualifiedValue, Is.EqualTo(value.QualifiedValue));
        Assert.That(decoded.LocalizedValue, Is.EqualTo(value.LocalizedValue));
        Assert.That(decoded.ExtensionValue.Body, Is.EqualTo(value.ExtensionValue.Body));
        Assert.That(decoded.DataValueValue.Value!.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue));
        Assert.That(decoded.DataValueValue.SourceTimestamp, Is.EqualTo(time));
        Assert.That(decoded.VariantValue.GetInt64(), Is.EqualTo(long.MinValue));
        Assert.That(decoded.DiagnosticValue!.AdditionalInfo, Is.EqualTo("details"));
        Assert.That(model.EncodeScalars(decoded).Body, Is.EqualTo(encoded.Body));
    }

    /// <summary>
    /// 每个截断位置、未知掩码、错误身份和尾部都必须失败，合法后继输入仍可解码。
    /// </summary>
    [Test]
    public void MalformedTypedBodiesFailWithoutAcceptingPartialValues()
    {
        var model = new FixtureModel(Namespaces);
        var body = Convert.FromHexString(FrameBody);
        var valid = new UaExtensionObject(model.FrameBinaryEncodingId, (byte)UaExtensionObjectEncodings.Binary, body);
        for (var length = 0; length < body.Length; length++)
        {
            var prefix = body.AsSpan(0, length).ToArray();
            Assert.That(Assert.Throws<UaException>(() => model.DecodeFrame(valid with { Body = prefix }))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadDecodingError), "Truncated length " + length);
        }
        var invalidMask = body.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(invalidMask, 2);
        Assert.That(Assert.Throws<UaException>(() => model.DecodeFrame(valid with { Body = invalidMask }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => model.DecodeFrame(valid with { Body = body.Append((byte)0).ToArray() }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => model.DecodeFrame(valid with { EncodingId = model.BaseBinaryEncodingId }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => model.DecodeFrame(valid with { Encoding = (byte)UaExtensionObjectEncodings.Xml }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => model.DecodeFrame(valid with { Body = null }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => model.EncodeChoice(new FixtureModel.ChoiceValue { Selection = (FixtureModel.ChoiceSelection)3 }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingError));
        var invalidUnion = new UaExtensionObject(model.ChoiceBinaryEncodingId, (byte)UaExtensionObjectEncodings.Binary, new byte[] { 3, 0, 0, 0 });
        Assert.That(Assert.Throws<UaException>(() => model.DecodeChoice(invalidUnion))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        var invalidArray = invalidUnion with { Body = Convert.FromHexString("02000000FEFFFFFF") };
        Assert.That(Assert.Throws<UaException>(() => model.DecodeChoice(invalidArray))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(model.DecodeFrame(valid).Counter, Is.EqualTo(ulong.MaxValue));
    }

    /// <summary>
    /// Binary 内联 null 结构使用默认字段，掩码、Union、整数别名和 null 数组均按独立正文核对。
    /// </summary>
    [Test]
    public void NullInlineStructuresEncodeDefaultFieldsWithoutTemporaryValues()
    {
        var model = new FixtureModel(Namespaces);
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors);
        var expected = Convert.FromHexString("00000000" + "0000" + "00000000" + "00000000" + "0000000000000000" + "FFFFFFFF");
        var typed = model.EncodeFrame(new FixtureModel.FrameValue());
        var runtime = registry.Encode(new UaStructureValue(model.Frame));
        Assert.That(typed.Body, Is.EqualTo(expected));
        Assert.That(runtime.Body, Is.EqualTo(expected));
        var restored = model.DecodeFrame(runtime);
        Assert.That(restored.Choice, Is.Not.Null);
        Assert.That(restored.Choice!.Selection, Is.EqualTo(FixtureModel.ChoiceSelection.None));
        Assert.That(restored.Counter, Is.Zero);
        Assert.That(restored.Samples, Is.Null);
        Assert.That(restored.HasNote, Is.False);
    }

    /// <summary>
    /// 标量、数组和矩阵的 null 内联结构都归一为默认字段，源值保持 null 且不被编码器就地改写。
    /// </summary>
    [Test]
    public void NullInlineArrayAndMatrixElementsNormalizeWithoutMutatingSources()
    {
        var model = new TypedGraphModel(Namespaces);
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors.Concat(new BaseLibraryModel(Namespaces).Descriptors).Concat(new FixtureModel(Namespaces).Descriptors));
        var value = new TypedGraphModel.EnvelopeValue
        {
            Children = new TypedGraphModel.LinkValue[] { null! },
            EmptyValues = new TypedGraphModel.EmptyValue[] { null! },
            TreeMatrix = new UaMatrix(new TypedGraphModel.LinkValue[] { null! }, new[] { 1, 1 })
        };
        var runtime = new UaStructureValue(model.Envelope)
        {
            ["Children"] = new UaStructureValue[] { null! },
            ["EmptyValues"] = new UaStructureValue[] { null! },
            ["TreeMatrix"] = new UaMatrix(new UaStructureValue[] { null! }, new[] { 1, 1 })
        };
        var binary = model.EncodeEnvelope(value);
        Assert.That(registry.Encode(runtime).Body, Is.EqualTo(binary.Body));
        var restored = model.DecodeEnvelope(binary);
        Assert.That(restored.Parent!.Counter, Is.Zero);
        Assert.That(restored.Children![0].Counter, Is.Zero);
        Assert.That(restored.Children[0].HasNext, Is.False);
        Assert.That(restored.EmptyValues![0], Is.Not.Null);
        Assert.That(((TypedGraphModel.LinkValue[])restored.TreeMatrix!.Values)[0].Counter, Is.Zero);
        Assert.That(value.Parent, Is.Null);
        Assert.That(value.Children[0], Is.Null);
        Assert.That(runtime["Parent"], Is.Null);
        Assert.That(((UaStructureValue[])runtime["Children"]!)[0], Is.Null);
        runtime["Parent"] = "wrong storage";
        Assert.That(Assert.Throws<UaException>(() => registry.Encode(runtime))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
    }

    /// <summary>
    /// 存在的可选 null 结构写入默认字段但保留外层存在位，默认路径同样计入递归深度且不修改源模型。
    /// </summary>
    [Test]
    public void PresentNullStructuresKeepPresenceAndDepthLimits()
    {
        var model = new TypedGraphModel(Namespaces);
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors.Concat(new BaseLibraryModel(Namespaces).Descriptors).Concat(new FixtureModel(Namespaces).Descriptors));
        var source = new TypedGraphModel.LinkValue { HasNext = true };
        var runtime = new UaStructureValue(model.Link) { ["Next"] = null };
        var expected = Convert.FromHexString("01000000000000000000000000000000");
        Assert.That(model.EncodeLink(source).Body, Is.EqualTo(expected));
        Assert.That(registry.Encode(runtime).Body, Is.EqualTo(expected));
        var copy = model.DecodeLink(model.EncodeLink(source));
        Assert.That(copy.HasNext, Is.True);
        Assert.That(copy.Next!.HasNext, Is.False);
        Assert.That(copy.Next.Counter, Is.Zero);
        Assert.That(source.HasNext, Is.True);
        Assert.That(source.Next, Is.Null);
        var limits = new UaEncodingLimits(maxDepth: 1);
        Assert.That(Assert.Throws<UaException>(() => model.EncodeLink(source, limits))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => registry.Encode(runtime, limits))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(model.EncodeLink(source).Body, Is.EqualTo(expected));
    }

    /// <summary>
    /// 循环值和合法深链共享外层深度，失败后正文 API 的 finally 必须归还已进入的深度。
    /// </summary>
    [Test]
    public void RecursiveCodecsShareAndRestoreTheOuterDepthBudget()
    {
        var model = new TypedGraphModel(Namespaces);
        var limits = new UaEncodingLimits(maxDepth: 3);
        var cyclic = new TypedGraphModel.LinkValue { HasNext = true };
        cyclic.Next = cyclic;
        Assert.That(Assert.Throws<UaException>(() => model.EncodeLink(cyclic, limits))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var chain = new TypedGraphModel.LinkValue
        {
            HasNext = true,
            Next = new TypedGraphModel.LinkValue
            {
                HasNext = true,
                Next = new TypedGraphModel.LinkValue { HasNext = true, Next = new TypedGraphModel.LinkValue { Counter = 42 } }
            }
        };
        var encoded = model.EncodeLink(chain);
        Assert.That(Assert.Throws<UaException>(() => model.DecodeLink(encoded, limits))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer, limits);
        try
        {
            TypedGraphModel.WriteLinkBody(ref writer, cyclic);
            Assert.Fail("Cyclic values must exhaust the shared depth.");
        }
        catch (UaException exception)
        {
            Assert.That(exception.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        }
        writer.EnterStructure();
        writer.EnterStructure();
        FixtureModel.WriteBaseBody(ref writer, new FixtureModel.BaseValue { Sequence = 42 });
        writer.ExitStructure();
        writer.ExitStructure();
        var reader = new UaBinaryReader(encoded.Body!, limits);
        try
        {
            TypedGraphModel.ReadLinkBody(ref reader);
            Assert.Fail("The fourth nested structure must exceed depth three.");
        }
        catch (UaException exception)
        {
            Assert.That(exception.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        }
        reader.ReadRaw(reader.Remaining);
        reader.EnterStructure();
        reader.EnterStructure();
        TypedGraphModel.ReadEmptyBody(ref reader);
        reader.ExitStructure();
        reader.ExitStructure();
    }

    /// <summary>
    /// 空结构数组也占容器预算，矩阵的空维度不能隐藏其它维度的配额或整数溢出。
    /// </summary>
    [Test]
    public void MatricesAndZeroByteStructuresCannotBypassQuotas()
    {
        var model = new TypedGraphModel(Namespaces);
        var value = new TypedGraphModel.EnvelopeValue
        {
            Parent = new BaseLibraryModel.BaseVectorValue(),
            Matrix = new UaMatrix(new[] { 1, 2, 3, 4 }, new[] { 2, 2 })
        };
        var encoded = model.EncodeEnvelope(value);
        const int matrixOffset = sizeof(ulong) + 2 * sizeof(int);
        var invalidRank = encoded.Body!.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(invalidRank.AsSpan(matrixOffset), 1);
        Assert.That(Assert.Throws<UaException>(() => model.DecodeEnvelope(encoded with { Body = invalidRank }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        var invalidShape = encoded.Body!.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(invalidShape.AsSpan(matrixOffset + sizeof(int)), int.MaxValue);
        Assert.That(Assert.Throws<UaException>(() => model.DecodeEnvelope(encoded with { Body = invalidShape }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        var emptyShape = encoded.Body!.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(emptyShape.AsSpan(matrixOffset + sizeof(int)), 0);
        BinaryPrimitives.WriteInt32LittleEndian(emptyShape.AsSpan(matrixOffset + 2 * sizeof(int)), 5);
        Assert.That(Assert.Throws<UaException>(() => model.DecodeEnvelope(encoded with { Body = emptyShape }, new UaEncodingLimits(maxArrayLength: 4)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        value.Matrix = new UaMatrix(new[] { 1L }, new[] { 1, 1 });
        Assert.That(Assert.Throws<UaException>(() => model.EncodeEnvelope(value))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        value.Matrix = new UaMatrix(Array.Empty<int>(), new[] { 0, 5 });
        Assert.That(Assert.Throws<UaException>(() => model.EncodeEnvelope(value, new UaEncodingLimits(maxArrayLength: 4)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        value.Matrix = null;
        value.EmptyValues = Enumerable.Range(0, 16).Select(_ => new TypedGraphModel.EmptyValue()).ToArray();
        var emptyValues = model.EncodeEnvelope(value);
        Assert.That(Assert.Throws<UaException>(() => model.DecodeEnvelope(emptyValues,
            new UaEncodingLimits(maxMessageLength: 512, maxByteStringLength: 512)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(model.DecodeEnvelope(emptyValues).EmptyValues, Has.Length.EqualTo(16));
    }
}
