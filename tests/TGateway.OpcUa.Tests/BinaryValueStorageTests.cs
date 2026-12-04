using System;
using System.Buffers;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 通过公共值与编解码入口保护紧凑存储的数值位、存在状态、复制语义及批量分配预算。
/// </summary>
public sealed class BinaryValueStorageTests
{
    /// <summary>
    /// 黄金线字节独立给出数值极值、负零和非规范 NaN，不通过同一编码器构造预期输入。
    /// </summary>
    public static TestCaseData[] ScalarCases =>
    [
        new TestCaseData("0101", UaBuiltInType.Boolean, true).SetName("ScalarStorage_Boolean"),
        new TestCaseData("0280", UaBuiltInType.SByte, sbyte.MinValue).SetName("ScalarStorage_SByteMinimum"),
        new TestCaseData("03FF", UaBuiltInType.Byte, byte.MaxValue).SetName("ScalarStorage_ByteMaximum"),
        new TestCaseData("040080", UaBuiltInType.Int16, short.MinValue).SetName("ScalarStorage_Int16Minimum"),
        new TestCaseData("05FFFF", UaBuiltInType.UInt16, ushort.MaxValue).SetName("ScalarStorage_UInt16Maximum"),
        new TestCaseData("0600000080", UaBuiltInType.Int32, int.MinValue).SetName("ScalarStorage_Int32Minimum"),
        new TestCaseData("07FFFFFFFF", UaBuiltInType.UInt32, uint.MaxValue).SetName("ScalarStorage_UInt32Maximum"),
        new TestCaseData("080000000000000080", UaBuiltInType.Int64, long.MinValue).SetName("ScalarStorage_Int64Minimum"),
        new TestCaseData("09FFFFFFFFFFFFFFFF", UaBuiltInType.UInt64, ulong.MaxValue).SetName("ScalarStorage_UInt64Maximum"),
        new TestCaseData("0A00000080", UaBuiltInType.Float, -0f).SetName("ScalarStorage_FloatNegativeZero"),
        new TestCaseData("0A4200C07F", UaBuiltInType.Float, BitConverter.Int32BitsToSingle(0x7fc00042)).SetName("ScalarStorage_FloatNaNPayload"),
        new TestCaseData("0B0000000000000080", UaBuiltInType.Double, -0d).SetName("ScalarStorage_DoubleNegativeZero"),
        new TestCaseData("0B420000000000F87F", UaBuiltInType.Double, BitConverter.Int64BitsToDouble(0x7ff8000000000042L)).SetName("ScalarStorage_DoubleNaNPayload"),
        new TestCaseData("1300000180", UaBuiltInType.StatusCode, UaStatusCodes.BadUnexpectedError).SetName("ScalarStorage_StatusCode")
    ];

    /// <summary>
    /// 读取所有黄金字节后仍保留 CLR 数值类型与完整位，重新编码不得规范化浮点有效载荷。
    /// </summary>
    [TestCaseSource(nameof(ScalarCases))]
    public void ScalarWireBitsSurviveStorageAndReencoding(string hex, UaBuiltInType type, object expected)
    {
        var bytes = Convert.FromHexString(hex);
        var reader = new UaBinaryReader(bytes);
        var value = reader.ReadVariant();
        reader.EnsureEnd();
        Assert.That(value.Type, Is.EqualTo(type));
        Assert.That(value.IsArray, Is.False);
        Assert.That(value.Dimensions, Is.Null);
        Assert.That(value.Value, Is.TypeOf(expected.GetType()));
        if (expected is float single)
        {
            Assert.That(BitConverter.SingleToInt32Bits((float)value.Value!), Is.EqualTo(BitConverter.SingleToInt32Bits(single)));
        }
        else if (expected is double real)
        {
            Assert.That(BitConverter.DoubleToInt64Bits((double)value.Value!), Is.EqualTo(BitConverter.DoubleToInt64Bits(real)));
        }
        else
        {
            Assert.That(value.Value, Is.EqualTo(expected));
        }

        Assert.That(EncodeVariant(value), Is.EqualTo(bytes));
        Assert.That(value, Is.EqualTo(new UaVariant(type, expected)));
        Assert.That(value.GetHashCode(), Is.EqualTo(new UaVariant(type, expected).GetHashCode()));
    }

    /// <summary>
    /// 缺失 Value 与存在的空 Variant 使用不同存在位；最小时间和缺失时间也不互相覆盖。
    /// </summary>
    [Test]
    public void DataValuePresencePreservesNullVariantAndMinimumTimestamp()
    {
        var absent = default(UaDataValue);
        var present = new UaDataValue(default(UaVariant));
        Assert.That(absent.Value, Is.Null);
        Assert.That(present.Value.HasValue, Is.True);
        Assert.That(absent, Is.Not.EqualTo(present));
        Assert.That(Convert.ToHexString(EncodeDataValue(absent)), Is.EqualTo("00"));
        Assert.That(Convert.ToHexString(EncodeDataValue(present)), Is.EqualTo("0100"));

        var input = new UaDataValue(default(UaVariant), SourceTimestamp: DateTime.MinValue);
        var wire = EncodeDataValue(input);
        Assert.That(Convert.ToHexString(wire), Is.EqualTo("05000000000000000000"));
        var reader = new UaBinaryReader(wire);
        var decoded = reader.ReadDataValue();
        reader.EnsureEnd();
        Assert.That(decoded.Value, Is.EqualTo(default(UaVariant)));
        Assert.That(decoded.SourceTimestamp, Is.EqualTo(DateTime.MinValue));
        Assert.That(decoded.SourceTimestamp!.Value.Kind, Is.EqualTo(DateTimeKind.Utc));
        Assert.That(decoded.ServerTimestamp, Is.Null);
        Assert.That(decoded with { Value = null, SourceTimestamp = null }, Is.EqualTo(absent));
    }

    /// <summary>
    /// 内存值保留所有 DateTime Kind、边界时间和皮秒，复制与解构不丢失独立字段。
    /// </summary>
    [Test]
    public void TimestampStoragePreservesKindsExtremesAndRecordCopies()
    {
        foreach (var kind in new[] { DateTimeKind.Unspecified, DateTimeKind.Utc, DateTimeKind.Local })
        {
            foreach (var ticks in new[] { DateTime.MinValue.Ticks, DateTime.UnixEpoch.Ticks + 1234567, DateTime.MaxValue.Ticks })
            {
                var source = new DateTime(ticks, kind);
                var server = new DateTime(DateTime.MaxValue.Ticks - ticks, kind);
                var original = new UaDataValue(new UaVariant(UaBuiltInType.UInt64, ulong.MaxValue), UaStatusCodes.Uncertain,
                    source, server, ushort.MaxValue, ushort.MaxValue);
                var copy = original with { StatusCode = UaStatusCodes.BadUnexpectedError };
                var (value, status, actualSource, actualServer, sourcePico, serverPico) = copy;
                Assert.That(value!.Value.Value, Is.EqualTo(ulong.MaxValue));
                Assert.That(status, Is.EqualTo(UaStatusCodes.BadUnexpectedError));
                Assert.That(actualSource!.Value.ToBinary(), Is.EqualTo(source.ToBinary()));
                Assert.That(actualServer!.Value.ToBinary(), Is.EqualTo(server.ToBinary()));
                Assert.That(sourcePico, Is.EqualTo(ushort.MaxValue));
                Assert.That(serverPico, Is.EqualTo(ushort.MaxValue));
                Assert.That(original.StatusCode, Is.EqualTo(UaStatusCodes.Uncertain));
                var sameTicks = original with { SourceTimestamp = new DateTime(ticks, DateTimeKind.Utc) };
                Assert.That(sameTicks, Is.EqualTo(original));
                Assert.That(sameTicks.GetHashCode(), Is.EqualTo(original.GetHashCode()));
            }
        }
    }

    /// <summary>
    /// 引用存储保留调用方数组身份；矩阵的 with 顺序和解构仍得到对应值、类型及维度。
    /// </summary>
    [Test]
    public void VariantCopiesRetainArrayIdentityAndIndependentShape()
    {
        var array = new[] { 1, 2, 3, 4 };
        var dimensions = new[] { 2, 2 };
        var original = new UaVariant(UaBuiltInType.Int32, array, true, dimensions);
        var changed = original with { Dimensions = new[] { 1, 4 }, Value = new[] { 5, 6, 7, 8 } };
        var (type, value, isArray, shape) = changed;
        Assert.That(original.Value, Is.SameAs(array));
        Assert.That(original.Dimensions, Is.SameAs(dimensions));
        Assert.That(type, Is.EqualTo(UaBuiltInType.Int32));
        Assert.That(value, Is.EqualTo(new[] { 5, 6, 7, 8 }));
        Assert.That(isArray, Is.True);
        Assert.That(shape, Is.EqualTo(new[] { 1, 4 }));
        Assert.That(original, Is.EqualTo(new UaVariant(UaBuiltInType.Int32, array, true, dimensions)));
        Assert.That(original, Is.Not.EqualTo(new UaVariant(UaBuiltInType.Int32, array, true, new[] { 2, 2 })));
        Assert.That(EncodeVariant(changed), Is.EqualTo(Convert.FromHexString("C60400000005000000060000000700000008000000020000000100000004000000")));
        var scalar = new UaVariant(UaBuiltInType.Int32, 1) with { Type = UaBuiltInType.UInt32, Value = uint.MaxValue };
        Assert.That(EncodeVariant(scalar), Is.EqualTo(Convert.FromHexString("07FFFFFFFF")));
    }

    /// <summary>
    /// 静态标量工厂保留完整位和时区标签；错误类型访问必须拒绝，记录修改仍遵循对象值语义。
    /// </summary>
    [Test]
    public void InlineScalarsKeepTypedAccessAndRecordUpdates()
    {
        var number = UaVariant.FromUInt64(ulong.MaxValue);
        Assert.That(number.GetUInt64(), Is.EqualTo(ulong.MaxValue));
        Assert.Throws<InvalidCastException>(() => number.GetInt64());
        var changed = number with { Type = UaBuiltInType.Int64, Value = long.MinValue };
        Assert.That(changed.GetInt64(), Is.EqualTo(long.MinValue));
        Assert.That(number.GetUInt64(), Is.EqualTo(ulong.MaxValue));

        var nan = BitConverter.Int64BitsToDouble(0x7ff8000000000042L);
        var floating = UaVariant.FromDouble(nan);
        Assert.That(BitConverter.DoubleToInt64Bits(floating.GetDouble()), Is.EqualTo(BitConverter.DoubleToInt64Bits(nan)));
        Assert.That(UaVariant.FromDouble(-0d), Is.EqualTo(UaVariant.FromDouble(0d)));
        Assert.That(UaVariant.FromDouble(-0d).GetHashCode(), Is.EqualTo(UaVariant.FromDouble(0d).GetHashCode()));
        Assert.That(floating, Is.EqualTo(UaVariant.FromDouble(double.NaN)));
        Assert.That(floating.GetHashCode(), Is.EqualTo(UaVariant.FromDouble(double.NaN).GetHashCode()));
        foreach (var kind in new[] { DateTimeKind.Unspecified, DateTimeKind.Utc, DateTimeKind.Local })
        {
            var timestamp = new DateTime(DateTime.MaxValue.Ticks, kind);
            var value = UaVariant.FromDateTime(timestamp);
            Assert.That(value.GetDateTime().ToBinary(), Is.EqualTo(timestamp.ToBinary()));
            Assert.That(((DateTime)value.Value!).ToBinary(), Is.EqualTo(timestamp.ToBinary()));
        }
    }

    /// <summary>
    /// null 引用、空引用数组和显式空 Variant 各自保留类型与存在位，错误矩阵形状不会被存储层修正。
    /// </summary>
    [Test]
    public void ReferenceNullsAndInvalidShapesKeepTheirProtocolMeaning()
    {
        var text = new UaDataValue(new UaVariant(UaBuiltInType.String, null));
        var array = new UaDataValue(new UaVariant(UaBuiltInType.Int32, null, true));
        Assert.That(text.Value.HasValue, Is.True);
        Assert.That(array.Value.HasValue, Is.True);
        Assert.That(Convert.ToHexString(EncodeDataValue(text)), Is.EqualTo("010CFFFFFFFF"));
        Assert.That(Convert.ToHexString(EncodeDataValue(array)), Is.EqualTo("0186FFFFFFFF"));
        Assert.That(Convert.ToHexString(EncodeVariant(new UaVariant(UaBuiltInType.Int32, Array.Empty<int>(), true))),
            Is.EqualTo("8600000000"));
        var bytes = new byte[] { 1, 2 };
        Assert.That(new UaVariant(UaBuiltInType.ByteString, bytes).Value, Is.SameAs(bytes));
        object boxed = ulong.MaxValue;
        Assert.That(new UaVariant(UaBuiltInType.UInt64, boxed).Value, Is.SameAs(boxed));
        var scalar = UaVariant.FromInt32(1) with { Dimensions = new[] { 1 } };
        Assert.That(Assert.Throws<UaException>(() => EncodeVariant(scalar))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        var matrix = new UaVariant(UaBuiltInType.Int32, new[] { 1, 2 }, true, new[] { 1, 1 });
        Assert.That(Assert.Throws<UaException>(() => EncodeVariant(matrix))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>
    /// 皮秒仍须依附各自时标，9999 可编码而 10000 被拒绝；对端超范围值按标准饱和且不污染另一时标。
    /// </summary>
    [Test]
    public void PicosecondsPreserveTheirOwnTimestampAndRangeBoundary()
    {
        var timestamp = new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(1);
        foreach (var source in new[] { true, false })
        {
            var valid = source ? new UaDataValue(null, SourceTimestamp: timestamp, SourcePicoseconds: 9999)
                : new UaDataValue(null, ServerTimestamp: timestamp, ServerPicoseconds: 9999);
            var expected = source ? "1401000000000000000F27" : "2801000000000000000F27";
            Assert.That(Convert.ToHexString(EncodeDataValue(valid)), Is.EqualTo(expected));
            var invalid = source ? valid with { SourcePicoseconds = 10000 } : valid with { ServerPicoseconds = 10000 };
            Assert.That(Assert.Throws<UaException>(() => EncodeDataValue(invalid))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingError));
            var orphan = source ? valid with { SourceTimestamp = null } : valid with { ServerTimestamp = null };
            Assert.That(Assert.Throws<UaException>(() => EncodeDataValue(orphan))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingError));
            var reader = new UaBinaryReader(Convert.FromHexString(source ? "1401000000000000001027" : "2801000000000000001027"));
            var saturated = reader.ReadDataValue();
            reader.EnsureEnd();
            Assert.That(saturated, Is.EqualTo(valid));
            Assert.That(source ? saturated.ServerTimestamp : saturated.SourceTimestamp, Is.Null);
            Assert.That(source ? saturated.ServerPicoseconds : saturated.SourcePicoseconds, Is.EqualTo(0));
            var zero = source ? valid with { SourcePicoseconds = 0 } : valid with { ServerPicoseconds = 0 };
            Assert.That(Convert.ToHexString(EncodeDataValue(zero)), Is.EqualTo(source ? "040100000000000000" : "080100000000000000"));
        }
    }

    /// <summary>
    /// 双时标批量解码预算包含返回数组且不含输入构造，防止重新引入每项数值装箱和可空字段膨胀。
    /// </summary>
    [Test]
    [NonParallelizable]
    public void BatchDecodeRetainsEveryFieldWithinAllocationBudget()
    {
        const int count = 1000;
        const long maximumAllocatedBytes = 45024;
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteArrayLength(count);
        for (var index = 0; index < count; index++)
        {
            writer.WriteDataValue(new UaDataValue(new UaVariant(UaBuiltInType.UInt64, ulong.MaxValue - (uint)index),
                UaStatusCodes.Uncertain, DateTime.UnixEpoch.AddTicks(index), DateTime.UnixEpoch.AddTicks(index + 7), 123, 456));
        }

        var input = buffer.WrittenMemory.ToArray();
        _ = DecodeBatch(input);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var values = DecodeBatch(input);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(values, Has.Length.EqualTo(count));
        for (var index = 0; index < count; index++)
        {
            Assert.That(values[index].Value!.Value.Value, Is.EqualTo(ulong.MaxValue - (uint)index));
            Assert.That(values[index].StatusCode, Is.EqualTo(UaStatusCodes.Uncertain));
            Assert.That(values[index].SourceTimestamp, Is.EqualTo(DateTime.UnixEpoch.AddTicks(index)));
            Assert.That(values[index].ServerTimestamp, Is.EqualTo(DateTime.UnixEpoch.AddTicks(index + 7)));
            Assert.That(values[index].SourcePicoseconds, Is.EqualTo(123));
            Assert.That(values[index].ServerPicoseconds, Is.EqualTo(456));
        }

        Array.Clear(input);
        Assert.That(values[count - 1].Value!.Value.Value, Is.EqualTo(ulong.MaxValue - (count - 1)));
        Assert.That(allocated, Is.LessThanOrEqualTo(maximumAllocatedBytes), $"Batch decode allocated {allocated} bytes.");
        GC.KeepAlive(values);
    }

    /// <summary>
    /// 解码一个调用方独占批次，数值访问和断言留在分配计量窗口之外。
    /// </summary>
    private static UaDataValue[] DecodeBatch(byte[] input)
    {
        var reader = new UaBinaryReader(input);
        var values = new UaDataValue[reader.ReadArrayLength(1)];
        for (var index = 0; index < values.Length; index++)
        {
            values[index] = reader.ReadDataValue();
        }

        reader.EnsureEnd();
        return values;
    }

    /// <summary>
    /// 返回独占线字节用于黄金格式核对，不把输出持有期隐藏在借用缓冲中。
    /// </summary>
    private static byte[] EncodeVariant(UaVariant value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteVariant(value);
        return buffer.WrittenMemory.ToArray();
    }

    /// <summary>
    /// 编码完整 DataValue，以线存在位区分缺失字段和合法最小时间。
    /// </summary>
    private static byte[] EncodeDataValue(UaDataValue value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteDataValue(value);
        return buffer.WrittenMemory.ToArray();
    }
}
