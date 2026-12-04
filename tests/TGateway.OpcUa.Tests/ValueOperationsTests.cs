using System;
using System.Buffers;
using System.Collections.Generic;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 用独立 Binary 编解码和源数据修改检查源生成快照，内容比较不能仅验证自己产生的副本。
/// </summary>
public sealed class ValueOperationsTests
{
    /// <summary>
    /// 厂商扩展测试使用具名编码标记和字符串节点，不把业务数据误当作标准编号。
    /// </summary>
    private const byte BinaryEncoding = 1;

    /// <summary>
    /// 每个标准内置类型都有独立报告身份，标量和数组在同一案例中共同检查真实分派。
    /// </summary>
    public static IEnumerable<TestCaseData> BuiltInCases()
    {
        foreach (var type in Enum.GetValues<UaBuiltInType>())
            yield return new TestCaseData(type).SetName("ValueClone_" + type);
    }

    /// <summary>
    /// 同值独立解码必须相等，改变任一实际值必须不等；复制后的线字节与原值逐字节相同。
    /// </summary>
    [TestCaseSource(nameof(BuiltInCases))]
    public void CloneAndContentComparisonCoverEveryBuiltIn(UaBuiltInType type)
    {
        if (type == UaBuiltInType.Null)
        {
            var empty = UaValueOperations.Clone(default(UaVariant));
            Assert.That(Encode(empty), Is.EqualTo(new byte[] { 0 }));
            Assert.That(UaValueOperations.ContentEquals(empty, default(UaVariant)), Is.True);
            return;
        }
        var example = Example(type);
        var scalar = new UaVariant(type, example.Value);
        var scalarClone = UaValueOperations.Clone(scalar);
        Assert.That(Encode(scalarClone), Is.EqualTo(Encode(scalar)));
        Assert.That(UaValueOperations.ContentEquals(scalar, Decode(Encode(scalar))), Is.True);
        Assert.That(UaValueOperations.ContentEquals(scalar, new UaVariant(type, example.Different)), Is.False);
        var array = new UaVariant(type, example.Array, true);
        var arrayClone = UaValueOperations.Clone(array);
        Assert.That(arrayClone.Value, Is.Not.SameAs(example.Array));
        Assert.That(Encode(arrayClone), Is.EqualTo(Encode(array)));
        Assert.That(UaValueOperations.ContentEquals(array, Decode(Encode(array))), Is.True);
        Assert.That(UaValueOperations.ContentEquals(array, new UaVariant(type, example.ChangedArray, true)), Is.False);
    }

    /// <summary>
    /// 通知快照不得观察到后续的外部数组、矩阵维度、嵌套 Variant 或扩展正文修改。
    /// </summary>
    [Test]
    public void SnapshotDoesNotObserveLaterSourceMutation()
    {
        var numbers = new[] { 1, 2, 3, 4 };
        var dimensions = new[] { 2, 2 };
        var bytes = new byte[] { 7, 8 };
        var body = new byte[] { 9, 10 };
        var nested = new[]
        {
            new UaVariant(UaBuiltInType.Int32, numbers, true, dimensions),
            new UaVariant(UaBuiltInType.ByteString, new byte[]?[] { null, Array.Empty<byte>(), bytes }, true),
            new UaVariant(UaBuiltInType.ExtensionObject, new UaExtensionObject(new UaNodeId("snapshot"), BinaryEncoding, body))
        };
        var source = new UaDataValue(new UaVariant(UaBuiltInType.Variant, nested, true), UaStatusCodes.Uncertain,
            DateTime.UnixEpoch.AddTicks(12), DateTime.UnixEpoch.AddTicks(34), 5, 6);
        var expected = Encode(source.Value!.Value);
        var snapshot = UaValueOperations.Clone(source);
        numbers[0] = 99;
        dimensions[0] = 1;
        bytes[0] = 98;
        body[0] = 97;
        nested[0] = default;
        Assert.That(Encode(snapshot.Value!.Value), Is.EqualTo(expected));
        Assert.That(snapshot.StatusCode, Is.EqualTo(UaStatusCodes.Uncertain));
        Assert.That(snapshot.SourceTimestamp, Is.EqualTo(DateTime.UnixEpoch.AddTicks(12)));
        Assert.That(snapshot.ServerTimestamp, Is.EqualTo(DateTime.UnixEpoch.AddTicks(34)));
        Assert.That(snapshot.SourcePicoseconds, Is.EqualTo(5));
        Assert.That(snapshot.ServerPicoseconds, Is.EqualTo(6));
        Assert.That(UaValueOperations.ContentEquals(source, snapshot), Is.False);
    }

    /// <summary>
    /// 类型、秩、维度与存在状态都独立影响内容相等，原有记录的数组引用相等性不改变。
    /// </summary>
    [Test]
    public void ContentComparisonPreservesTypeShapeAndPresence()
    {
        var matrix = new UaVariant(UaBuiltInType.Int32, new[] { 1, 2, 3, 4 }, true, new[] { 2, 2 });
        var copy = UaValueOperations.Clone(matrix);
        Assert.That(UaValueOperations.ContentEquals(matrix, copy), Is.True);
        Assert.That(matrix.Equals(copy), Is.False);
        Assert.That(UaValueOperations.ContentEquals(matrix, matrix with { Dimensions = new[] { 1, 4 } }), Is.False);
        Assert.That(UaValueOperations.ContentEquals(matrix, matrix with { Dimensions = null }), Is.False);
        Assert.That(UaValueOperations.ContentEquals(UaVariant.FromInt32(1), UaVariant.FromUInt32(1)), Is.False);
        Assert.That(UaValueOperations.ContentEquals(new UaVariant(UaBuiltInType.Int32, new[] { 1 }, true), UaVariant.FromInt32(1)), Is.False);
        foreach (var type in new[] { UaBuiltInType.String, UaBuiltInType.ByteString })
        {
            var missing = new UaVariant(type, null);
            var empty = new UaVariant(type, type == UaBuiltInType.String ? "" : Array.Empty<byte>());
            Assert.That(UaValueOperations.ContentEquals(missing, empty), Is.False);
            Assert.That(UaValueOperations.ContentEquals(missing, UaValueOperations.Clone(missing)), Is.True);
        }
        var nullArray = new UaVariant(UaBuiltInType.Int32, null, true);
        Assert.That(UaValueOperations.ContentEquals(nullArray, new UaVariant(UaBuiltInType.Int32, Array.Empty<int>(), true)), Is.False);
        Assert.That(UaValueOperations.Clone(nullArray).Value, Is.Null);
        var absent = new UaDataValue(null);
        var present = new UaDataValue(default(UaVariant));
        Assert.That(UaValueOperations.Clone(absent).Value, Is.Null);
        Assert.That(UaValueOperations.Clone(present).Value.HasValue, Is.True);
        Assert.That(UaValueOperations.ContentEquals(absent, present), Is.False);
    }

    /// <summary>
    /// 不同 NaN 位模式稳定视为同一数值，正负零不触发变化，有限值与无穷方向仍分别比较。
    /// </summary>
    [Test]
    public void FloatingPointComparisonUsesUaValueSemantics()
    {
        var otherNaN = BitConverter.Int64BitsToDouble(unchecked((long)0x7FF8000000000001UL));
        Assert.That(UaValueOperations.ContentEquals(UaVariant.FromDouble(double.NaN), UaVariant.FromDouble(otherNaN)), Is.True);
        Assert.That(UaValueOperations.ContentEquals(UaVariant.FromDouble(-0d), UaVariant.FromDouble(0d)), Is.True);
        Assert.That(UaValueOperations.ContentEquals(UaVariant.FromDouble(double.PositiveInfinity), UaVariant.FromDouble(double.NegativeInfinity)), Is.False);
        Assert.That(UaValueOperations.ContentEquals(new UaVariant(UaBuiltInType.Double, new[] { double.NaN, -0d }, true),
            new UaVariant(UaBuiltInType.Double, new[] { otherNaN, 0d }, true)), Is.True);
        Assert.That(UaValueOperations.ContentEquals(UaVariant.FromFloat(float.NaN), UaVariant.FromFloat(float.PositiveInfinity)), Is.False);
    }

    /// <summary>
    /// DataValue 的每个独立元数据字段均可检出变化，诊断的每个存在字段及深层内容也分别验证。
    /// </summary>
    [Test]
    public void DataValueAndDiagnosticFieldsRemainIndependent()
    {
        var original = new UaDataValue(UaVariant.FromInt32(7), UaStatusCodes.Uncertain,
            DateTime.UnixEpoch, DateTime.UnixEpoch.AddTicks(1), 2, 3);
        Assert.That(UaValueOperations.ContentEquals(original, UaValueOperations.Clone(original)), Is.True);
        foreach (var changed in new[]
        {
            original with { Value = UaVariant.FromInt32(8) }, original with { StatusCode = UaStatusCodes.Bad },
            original with { SourceTimestamp = DateTime.UnixEpoch.AddTicks(2) }, original with { ServerTimestamp = null },
            original with { SourcePicoseconds = 4 }, original with { ServerPicoseconds = 5 }
        })
            Assert.That(UaValueOperations.ContentEquals(original, changed), Is.False);
        var diagnostic = new UaVariant(UaBuiltInType.DiagnosticInfo, Diagnostic());
        var snapshot = UaValueOperations.Clone(diagnostic);
        Assert.That(snapshot.Value, Is.Not.SameAs(diagnostic.Value));
        Assert.That(((UaDiagnosticInfo)snapshot.Value!).InnerDiagnosticInfo, Is.Not.SameAs(((UaDiagnosticInfo)diagnostic.Value!).InnerDiagnosticInfo));
        Assert.That(UaValueOperations.ContentEquals(diagnostic, snapshot), Is.True);
        foreach (var changedField in new[] { "symbol", "namespace", "text", "locale", "additional", "status", "inner" })
            Assert.That(UaValueOperations.ContentEquals(diagnostic, new UaVariant(UaBuiltInType.DiagnosticInfo, Diagnostic(changedField))), Is.False, changedField);
        Assert.That(UaValueOperations.ContentEquals(new UaVariant(UaBuiltInType.DiagnosticInfo, null),
            new UaVariant(UaBuiltInType.DiagnosticInfo, new UaDiagnosticInfo())), Is.False);
    }

    /// <summary>
    /// 精确上限仍可执行，相邻超限和循环在有界递归内失败，内容比较也不允许无限循环。
    /// </summary>
    [Test]
    public void RecursiveAndCapacityLimitsAreEnforced()
    {
        var limits = new UaEncodingLimits(1024, 4, 3, 4);
        var exactArray = new UaVariant(UaBuiltInType.Int32, new[] { 1, 2, 3 }, true);
        Assert.That(UaValueOperations.ContentEquals(exactArray, UaValueOperations.Clone(exactArray, limits), limits), Is.True);
        var exactBytes = new UaVariant(UaBuiltInType.ByteString, new byte[] { 1, 2, 3, 4 });
        Assert.That(UaValueOperations.ContentEquals(exactBytes, UaValueOperations.Clone(exactBytes, limits), limits), Is.True);
        foreach (var tooLarge in new[]
        {
            new UaVariant(UaBuiltInType.Int32, new[] { 1, 2, 3, 4 }, true),
            new UaVariant(UaBuiltInType.ByteString, new byte[] { 1, 2, 3, 4, 5 }),
            new UaVariant(UaBuiltInType.ExtensionObject, new UaExtensionObject(new UaNodeId("large"), BinaryEncoding, new byte[5])),
            new UaVariant(UaBuiltInType.Int32, new[] { 1 }, true, new[] { 1, 1, 1, 1 })
        })
        {
            AssertLimit(() => UaValueOperations.Clone(tooLarge, limits));
            AssertLimit(() => UaValueOperations.ContentEquals(tooLarge, tooLarge, limits));
        }
        var nested = UaVariant.FromInt32(1);
        for (var depth = 1; depth < limits.MaxDepth; depth++)
            nested = new UaVariant(UaBuiltInType.Variant, nested);
        Assert.That(UaValueOperations.ContentEquals(nested, UaValueOperations.Clone(nested, limits), limits), Is.True);
        var overDepth = new UaVariant(UaBuiltInType.Variant, nested);
        AssertLimit(() => UaValueOperations.Clone(overDepth, limits));
        AssertLimit(() => UaValueOperations.ContentEquals(overDepth, overDepth, limits));
        var cycleElements = new UaVariant[1];
        var cycle = new UaVariant(UaBuiltInType.Variant, cycleElements, true);
        cycleElements[0] = cycle;
        AssertLimit(() => UaValueOperations.Clone(cycle, limits));
        AssertLimit(() => UaValueOperations.ContentEquals(cycle, cycle, limits));
    }

    /// <summary>
    /// 畸形宿主值必须明确失败，不能通过转换或空副本掩盖实际的类型/形状问题。
    /// </summary>
    [Test]
    public void InvalidStorageIsRejectedBeforeCopy()
    {
        foreach (var invalid in new[]
        {
            new UaVariant(UaBuiltInType.Int32, "wrong"), new UaVariant(UaBuiltInType.UInt32, -1),
            new UaVariant(UaBuiltInType.ByteString, "wrong"), new UaVariant(UaBuiltInType.Int32, new long[] { 1 }, true),
            new UaVariant(UaBuiltInType.Null, new[] { 1 }, true), new UaVariant((UaBuiltInType)byte.MaxValue, null)
        })
        {
            Assert.That(Assert.Throws<UaException>(() => UaValueOperations.Clone(invalid), "Invalid storage: " + invalid.Type)!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
            Assert.That(Assert.Throws<UaException>(() => UaValueOperations.ContentEquals(invalid, invalid))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        }
        var malformed = new UaVariant(UaBuiltInType.Int32, new[] { 1, 2 }, true, new[] { 2, 2 });
        Assert.That(Assert.Throws<UaException>(() => UaValueOperations.Clone(malformed))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>
    /// 限额错误必须是协议异常和精确状态，不能由空引用或栈溢出误报为成功保护。
    /// </summary>
    private static void AssertLimit(Action action)
    {
        Assert.That(Assert.Throws<UaException>(action)!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>
    /// 固定全部诊断字段，仅切换指定字段，防止多个同时变化掩盖某个遗漏的比较分支。
    /// </summary>
    private static UaDiagnosticInfo Diagnostic(string changed = "")
    {
        return new UaDiagnosticInfo
        {
            SymbolicId = changed == "symbol" ? null : 1,
            NamespaceUri = changed == "namespace" ? 7 : 2,
            LocalizedText = changed == "text" ? 7 : 3,
            Locale = changed == "locale" ? null : 4,
            AdditionalInfo = changed == "additional" ? "different" : "details",
            InnerStatusCode = changed == "status" ? null : UaStatusCodes.BadNodeIdUnknown,
            InnerDiagnosticInfo = new UaDiagnosticInfo { AdditionalInfo = changed == "inner" ? "different" : "inner" }
        };
    }

    /// <summary>
    /// 每种内置存储提供实际相异的标量和同型数组，极值可检出数值截断或错误分派。
    /// </summary>
    private static (object? Value, object? Different, Array Array, Array ChangedArray) Example(UaBuiltInType type)
    {
        return type switch
        {
            UaBuiltInType.Boolean => Examples(true, false),
            UaBuiltInType.SByte => Examples(sbyte.MinValue, sbyte.MaxValue),
            UaBuiltInType.Byte => Examples(byte.MinValue, byte.MaxValue),
            UaBuiltInType.Int16 => Examples(short.MinValue, short.MaxValue),
            UaBuiltInType.UInt16 => Examples(ushort.MinValue, ushort.MaxValue),
            UaBuiltInType.Int32 => Examples(int.MinValue, int.MaxValue),
            UaBuiltInType.UInt32 => Examples(uint.MinValue, uint.MaxValue),
            UaBuiltInType.Int64 => Examples(long.MinValue, long.MaxValue),
            UaBuiltInType.UInt64 => Examples(ulong.MinValue, ulong.MaxValue),
            UaBuiltInType.Float => Examples(1.25f, -2.5f),
            UaBuiltInType.Double => Examples(1.25d, -2.5d),
            UaBuiltInType.String => Examples<string?>("中文α", "different"),
            UaBuiltInType.DateTime => Examples(DateTime.UnixEpoch.AddTicks(123), DateTime.UnixEpoch.AddTicks(124)),
            UaBuiltInType.Guid => Examples(Guid.Empty, Guid.Parse("00000001-0002-0003-0405-060708090a0b")),
            UaBuiltInType.ByteString => Examples<byte[]?>(new byte[] { 1, 2 }, new byte[] { 1, 3 }),
            UaBuiltInType.XmlElement => Examples<string?>("<value/>", "<different/>"),
            UaBuiltInType.NodeId => Examples(new UaNodeId("value"), new UaNodeId("different")),
            UaBuiltInType.ExpandedNodeId => Examples(new UaExpandedNodeId(new UaNodeId("value"), "urn:one", 1), new UaExpandedNodeId(new UaNodeId("value"), "urn:two", 1)),
            UaBuiltInType.StatusCode => Examples(UaStatusCodes.Good, UaStatusCodes.BadNodeIdUnknown),
            UaBuiltInType.QualifiedName => Examples(new UaQualifiedName(1, "value"), new UaQualifiedName(2, "value")),
            UaBuiltInType.LocalizedText => Examples(new UaLocalizedText("value", "en"), new UaLocalizedText("value", "zh")),
            UaBuiltInType.ExtensionObject => Examples(new UaExtensionObject(new UaNodeId("type"), BinaryEncoding, new byte[] { 1 }), new UaExtensionObject(new UaNodeId("type"), BinaryEncoding, new byte[] { 2 })),
            UaBuiltInType.DataValue => Examples(new UaDataValue(UaVariant.FromInt32(1)), new UaDataValue(UaVariant.FromInt32(2))),
            UaBuiltInType.Variant => Examples(UaVariant.FromInt32(1), UaVariant.FromInt32(2)),
            UaBuiltInType.DiagnosticInfo => Examples<UaDiagnosticInfo?>(Diagnostic(), Diagnostic("inner")),
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
    }

    /// <summary>
    /// 编译期构造正确元素类型的数组，测试输入也不需要反射数组创建或转换。
    /// </summary>
    private static (object? Value, object? Different, Array Array, Array ChangedArray) Examples<T>(T value, T different)
    {
        return (value, different, new[] { value, different }, new[] { different, value });
    }

    /// <summary>
    /// 使用已有 Binary 编码器作为快照的独立字段保真判据。
    /// </summary>
    private static byte[] Encode(UaVariant value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteVariant(value);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// 从线字节建立与原对象完全独立的值，避免只比较同一个对象图。
    /// </summary>
    private static UaVariant Decode(byte[] bytes)
    {
        var reader = new UaBinaryReader(bytes);
        var value = reader.ReadVariant();
        reader.EnsureEnd();
        return value;
    }
}
