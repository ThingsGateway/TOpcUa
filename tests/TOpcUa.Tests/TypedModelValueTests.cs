using System;

using NUnit.Framework;

using TOpcUa.Models;

namespace TOpcUa.Tests;

/// <summary>
/// 业务生成的深复制和内容比较直接运行真实 CLR 类型，验证所有权、存在位、递归与操作预算。
/// </summary>
public sealed class TypedModelValueTests
{
    /// <summary>
    /// 跨文件继承与嵌套结构复制保持准确数值，同时独立持有数组和所有可变子结构。
    /// </summary>
    [Test]
    public void DeepCloneOwnsNestedStructuresArraysAndMatrices()
    {
        var child = new TypedGraphModel.LinkValue { Counter = 7, HasNext = true, Next = new TypedGraphModel.LinkValue { Counter = 9 } };
        var value = new TypedGraphModel.EnvelopeValue
        {
            Parent = new BaseLibraryModel.BaseVectorValue { Counter = ulong.MaxValue },
            Children = new[] { child },
            EmptyValues = new[] { new TypedGraphModel.EmptyValue() },
            Matrix = new UaMatrix(new[] { 1, -2, 3, int.MaxValue }, new[] { 2, 2 }),
            TreeMatrix = new UaMatrix(new[] { child }, new[] { 1, 1 }),
            Blobs = new byte[]?[] { null, Array.Empty<byte>(), new byte[] { 1, 2 } },
            Texts = new string?[] { null, string.Empty, "模型" },
            Flags = new[] { true, false },
            Modes = new[] { FixtureModel.ModeValue.Failure, (FixtureModel.ModeValue)int.MinValue },
            Actual = new UaExtensionObject(new UaNodeId("Unknown.Binary", 1), (byte)UaExtensionObjectEncodings.Binary, new byte[] { 3, 4 }),
            Raw = new UaVariant(UaBuiltInType.DataValue, new[] { new UaDataValue(new UaVariant(UaBuiltInType.ByteString, new byte[] { 5, 6 }),
                UaStatusCodes.Uncertain, new DateTime(638_700_000_000_000_001, DateTimeKind.Utc)) }, true)
        };
        var clone = value.DeepClone();
        Assert.That(value.ContentEquals(clone), Is.True);
        Assert.That(clone, Is.Not.SameAs(value));
        Assert.That(clone.Parent, Is.Not.SameAs(value.Parent));
        Assert.That(clone.Parent!.Counter, Is.EqualTo(ulong.MaxValue));
        Assert.That(clone.Children, Is.Not.SameAs(value.Children));
        Assert.That(clone.Children![0], Is.Not.SameAs(child));
        Assert.That(clone.Children[0].Next, Is.Not.SameAs(child.Next));
        Assert.That(clone.EmptyValues![0], Is.Not.SameAs(value.EmptyValues[0]));
        Assert.That(clone.Blobs![0], Is.Null);
        Assert.That(clone.Blobs[1], Is.Empty);
        Assert.That(clone.Blobs[2], Is.Not.SameAs(value.Blobs[2]));
        Assert.That(clone.Modes, Is.EqualTo(value.Modes));
        Assert.That(clone.Modes, Is.Not.SameAs(value.Modes));
        Assert.That(clone.TreeMatrix!.Values, Is.Not.SameAs(value.TreeMatrix.Values));
        Assert.That(((TypedGraphModel.LinkValue[])clone.TreeMatrix.Values)[0], Is.Not.SameAs(child));
        Assert.That(clone.Actual.Body, Is.Not.SameAs(value.Actual.Body));
        clone.Children[0].Next!.Counter = 42;
        clone.Blobs[2]![0] = 8;
        ((int[])clone.Matrix!.Values)[0] = 99;
        clone.Actual.Body![0] = 9;
        var wrapped = (UaDataValue[])clone.Raw.Value!;
        ((byte[])wrapped[0].Value!.Value.Value!)[0] = 10;
        Assert.That(child.Next!.Counter, Is.EqualTo(9));
        Assert.That(value.Blobs[2], Is.EqualTo(new byte[] { 1, 2 }));
        Assert.That(((int[])value.Matrix.Values)[0], Is.EqualTo(1));
        Assert.That(value.Actual.Body, Is.EqualTo(new byte[] { 3, 4 }));
        Assert.That(((byte[])((UaDataValue[])value.Raw.Value!)[0].Value!.Value.Value!), Is.EqualTo(new byte[] { 5, 6 }));
        Assert.That(value.ContentEquals(clone), Is.False);
    }

    /// <summary>
    /// 可选存在位和 Union 选择器决定有效字段，休眠值不被复制或比较，显式 null 仍不同于缺失。
    /// </summary>
    [Test]
    public void PresenceAndUnionSelectionControlLogicalContent()
    {
        var value = new FixtureModel.FrameValue
        {
            Sequence = 42,
            Choice = new FixtureModel.ChoiceValue
            {
                Selection = FixtureModel.ChoiceSelection.Text,
                Text = null,
                Values = new[] { 7 }
            },
            Note = "inactive"
        };
        var clone = value.DeepClone();
        Assert.That(clone.Note, Is.Null);
        Assert.That(clone.HasNote, Is.False);
        Assert.That(clone.Choice!.Text, Is.Null);
        Assert.That(clone.Choice.Values, Is.Null);
        Assert.That(value.ContentEquals(clone), Is.True);
        clone.HasNote = true;
        Assert.That(value.ContentEquals(clone), Is.False);
        value.HasNote = true;
        value.Note = null;
        Assert.That(value.ContentEquals(clone), Is.True);
        clone.Note = string.Empty;
        Assert.That(value.ContentEquals(clone), Is.False);
        clone.Note = null;
        clone.Choice.Selection = FixtureModel.ChoiceSelection.Values;
        Assert.That(value.ContentEquals(clone), Is.False);
        clone.Choice.Selection = FixtureModel.ChoiceSelection.Text;
        clone.Choice.Text = string.Empty;
        Assert.That(value.ContentEquals(clone), Is.False);
        clone.Choice.Selection = (FixtureModel.ChoiceSelection)3;
        Assert.That(Assert.Throws<UaException>(() => clone.DeepClone())!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => clone.ContentEquals(clone))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(value.ContentEquals(null), Is.False);
    }

    /// <summary>
    /// 特殊浮点使用数值相等，诊断链和 DataValue 的完整元数据及二进制正文都需要独立复制。
    /// </summary>
    [Test]
    public void BuiltInWrappersPreserveMetadataAndNumericEquality()
    {
        var time = new DateTime(638_700_000_000_000_001, DateTimeKind.Utc);
        var value = new TypedGraphModel.ScalarsValue
        {
            UInt64Value = ulong.MaxValue,
            Int64Value = long.MinValue,
            FloatValue = float.NaN,
            DoubleValue = -0.0,
            ByteStringValue = new byte[] { 1, 2 },
            DiagnosticValue = new UaDiagnosticInfo
            {
                AdditionalInfo = "outer",
                SymbolicId = 0,
                InnerDiagnosticInfo = new UaDiagnosticInfo { InnerStatusCode = UaStatusCodes.BadOutOfRange, Locale = 1 }
            },
            DataValueValue = new UaDataValue(new UaVariant(UaBuiltInType.ByteString, new byte[] { 3, 4 }),
                UaStatusCodes.Uncertain, time, time.AddTicks(1), 7, 9),
            ExtensionValue = new UaExtensionObject(new UaNodeId("Vendor.Xml", 1), (byte)UaExtensionObjectEncodings.Xml, new byte[] { 5, 6 }),
            VariantValue = new UaVariant(UaBuiltInType.UInt64, new[] { ulong.MaxValue, 2UL }, true, new[] { 1, 2 })
        };
        var clone = value.DeepClone();
        clone.DoubleValue = 0.0;
        clone.FloatValue = BitConverter.Int32BitsToSingle(int.MaxValue);
        Assert.That(value.ContentEquals(clone), Is.True);
        Assert.That(clone.DiagnosticValue, Is.Not.SameAs(value.DiagnosticValue));
        Assert.That(clone.DiagnosticValue!.InnerDiagnosticInfo, Is.Not.SameAs(value.DiagnosticValue!.InnerDiagnosticInfo));
        Assert.That(clone.DataValueValue.SourceTimestamp, Is.EqualTo(time));
        Assert.That(clone.DataValueValue.ServerTimestamp, Is.EqualTo(time.AddTicks(1)));
        Assert.That(clone.DataValueValue.SourcePicoseconds, Is.EqualTo(7));
        Assert.That(clone.DataValueValue.ServerPicoseconds, Is.EqualTo(9));
        Assert.That(clone.VariantValue.Dimensions, Is.Not.SameAs(value.VariantValue.Dimensions));
        Assert.That(clone.ExtensionValue.Body, Is.Not.SameAs(value.ExtensionValue.Body));
        clone.DataValueValue = clone.DataValueValue with { ServerPicoseconds = 10 };
        Assert.That(value.ContentEquals(clone), Is.False);
        clone.DataValueValue = value.DataValueValue;
        clone.DiagnosticValue = new UaDiagnosticInfo
        {
            AdditionalInfo = "outer",
            SymbolicId = 0,
            InnerDiagnosticInfo = new UaDiagnosticInfo { InnerStatusCode = UaStatusCodes.BadOutOfRange, Locale = 2 }
        };
        Assert.That(value.ContentEquals(clone), Is.False);
    }

    /// <summary>
    /// 整数 flags 的最高位及两字节串的 null/空值在复制和比较中保留，不能通过签名转换截断。
    /// </summary>
    [Test]
    public void OptionSetsKeepUnsignedFlagsAndRawByteStrings()
    {
        var value = new OptionSetsModel.PacketValue
        {
            Long = (OptionSetsModel.LongFlagsValue)ulong.MaxValue,
            Longs = new[] { OptionSetsModel.LongFlagsValue.High },
            Extended = new OptionSetsModel.ExtendedFlagsValue { Value = new byte[] { 128 }, ValidBits = Array.Empty<byte>() },
            Sets = new[] { new OptionSetsModel.ExtendedFlagsValue() }
        };
        var clone = value.DeepClone();
        Assert.That(value.ContentEquals(clone), Is.True);
        Assert.That((ulong)clone.Long, Is.EqualTo(ulong.MaxValue));
        Assert.That(clone.Longs, Is.Not.SameAs(value.Longs));
        Assert.That(clone.Extended!.Value, Is.Not.SameAs(value.Extended.Value));
        clone.Extended.ValidBits = null;
        Assert.That(value.ContentEquals(clone), Is.False);
        clone.Extended.ValidBits = Array.Empty<byte>();
        clone.Long = OptionSetsModel.LongFlagsValue.High;
        Assert.That(value.ContentEquals(clone), Is.False);
    }

    /// <summary>
    /// 循环和深链在共享深度处失败；异常只退还已进入的层数，后继合法操作可以继续使用上下文。
    /// </summary>
    [Test]
    public void CyclesAndMixedWrappersShareAndRestoreDepth()
    {
        var value = new TypedGraphModel.LinkValue { HasNext = true };
        value.Next = value;
        var limits = new UaEncodingLimits(maxDepth: 3);
        Assert.That(Assert.Throws<UaException>(() => value.DeepClone(limits))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => value.ContentEquals(value, limits))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var context = new UaValueOperationContext(limits);
        context.EnterStructure();
        context.EnterStructure();
        Assert.Throws<UaException>(() => TypedGraphModel.CloneLinkValue(ref context, value));
        Assert.That(FixtureModel.CloneBaseValue(ref context, new FixtureModel.BaseValue { Sequence = 42 })!.Sequence, Is.EqualTo(42));
        context.ExitStructure();
        context.ExitStructure();
        var wrapped = new TypedGraphModel.ScalarsValue
        {
            VariantValue = new UaVariant(UaBuiltInType.Variant,
            new[] { UaVariant.FromUInt64(ulong.MaxValue) }, true)
        };
        Assert.That(Assert.Throws<UaException>(() => wrapped.DeepClone(new UaEncodingLimits(maxDepth: 2)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => wrapped.ContentEquals(wrapped, new UaEncodingLimits(maxDepth: 2)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>
    /// 每个字段单独合法仍可能耗尽累计预算；矩阵空维度也不能隐藏其它维度超限或错误元素类型。
    /// </summary>
    [Test]
    public void SharedBudgetsAndMatrixContractsAreEnforced()
    {
        var value = new OptionSetsModel.ExtendedFlagsValue { Value = new byte[40], ValidBits = new byte[40] };
        var limits = new UaEncodingLimits(maxMessageLength: 180, maxByteStringLength: 64);
        Assert.That(Assert.Throws<UaException>(() => value.DeepClone(limits))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => value.ContentEquals(value, limits))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var matrix = new TypedGraphModel.EnvelopeValue { Matrix = new UaMatrix(Array.Empty<int>(), new[] { 0, 5 }) };
        var arrayLimit = new UaEncodingLimits(maxArrayLength: 4);
        Assert.That(Assert.Throws<UaException>(() => matrix.DeepClone(arrayLimit))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => matrix.ContentEquals(matrix, arrayLimit))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        matrix.Matrix = new UaMatrix(new[] { 1L }, new[] { 1, 1 });
        Assert.That(Assert.Throws<UaException>(() => matrix.DeepClone())!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        matrix.Matrix = new UaMatrix(new[] { 1, 2 }, new[] { 1, 2 });
        var clone = matrix.DeepClone();
        clone.Matrix = new UaMatrix(new[] { 1, 2 }, new[] { 2, 1 });
        Assert.That(matrix.ContentEquals(clone), Is.False);
        clone.Matrix = null;
        Assert.That(matrix.ContentEquals(clone), Is.False);
        Assert.That(matrix.DeepClone().ContentEquals(matrix), Is.True);
    }
}
