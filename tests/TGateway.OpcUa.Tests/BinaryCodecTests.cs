using System;
using System.Buffers;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 验证内置值线格式、配额与恶意输入边界。
/// </summary>
public sealed class BinaryCodecTests
{
    /// <summary>
    /// 可空字符串与空字节串在线格式不同；多字节字符长度使用 UTF-8 字节数。
    /// </summary>
    [Test]
    public void StringsPreserveNullEmptyAndUtf8()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteString(null);
        writer.WriteString(string.Empty);
        writer.WriteString("中😀");
        writer.WriteByteString(Array.Empty<byte>());
        Assert.That(Convert.ToHexString(buffer.WrittenSpan), Is.EqualTo("FFFFFFFF0000000007000000E4B8ADF09F988000000000"));
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        Assert.That(reader.ReadString(), Is.Null);
        Assert.That(reader.ReadString(), Is.Empty);
        Assert.That(reader.ReadString(), Is.EqualTo("中😀"));
        Assert.That(reader.ReadByteString(), Is.Empty);
        reader.EnsureEnd();
    }

    /// <summary>
    /// 截断与恶意声明长度在申请缓冲前被拒绝，UTF-8 不使用替换字符容错。
    /// </summary>
    [TestCase("FEFFFFFF", TestName = "RejectString_NegativeLength")]
    [TestCase("0200000001", TestName = "RejectString_Truncated")]
    [TestCase("FFFFFF7F", TestName = "RejectString_HugeLength")]
    [TestCase("01000000FF", TestName = "RejectString_InvalidUtf8")]
    public void TruncatedAndOversizedPayloadsAreRejected(string hex)
    {
        var exception = Assert.Throws<UaException>(() => DecodeString(Convert.FromHexString(hex)));
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>
    /// 矩阵保留扁平数组及维度，浮点 NaN 位模式不被规范化。
    /// </summary>
    [Test]
    public void NumericArrayAndMatrixRetainBits()
    {
        var nan = BitConverter.Int64BitsToDouble(unchecked((long)0x7ff8000000000042UL));
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteVariant(new UaVariant(UaBuiltInType.Double, new[] { nan, -0d, double.PositiveInfinity, 1.5 }, true, new[] { 2, 2 }));
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        var value = reader.ReadVariant();
        var actual = (double[])value.Value!;
        Assert.That(BitConverter.DoubleToInt64Bits(actual[0]), Is.EqualTo(unchecked((long)0x7ff8000000000042UL)));
        Assert.That(BitConverter.DoubleToInt64Bits(actual[1]), Is.EqualTo(long.MinValue));
        Assert.That(actual[2], Is.EqualTo(double.PositiveInfinity));
        Assert.That(value.Dimensions, Is.EqualTo(new[] { 2, 2 }));
        reader.EnsureEnd();
    }

    /// <summary>
    /// 数值数组同时检查长度前缀与正文预算，失败不会留下半个字段，空数组和 null 仍可继续编码。
    /// </summary>
    [Test]
    public void NumericArrayChecksWholeWriteBeforeCommittingOutput()
    {
        var limits = new UaEncodingLimits(maxMessageLength: 12, maxByteStringLength: 12, maxArrayLength: 2);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer, limits);
        writer.WriteInt32(0x05060708);
        UaException? failure = null;
        try
        {
            writer.WriteUnmanagedArray(new[] { 1, 2 });
        }
        catch (UaException exception)
        {
            failure = exception;
        }
        Assert.That(failure?.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(writer.WrittenCount, Is.EqualTo(4));
        Assert.That(Convert.ToHexString(buffer.WrittenSpan), Is.EqualTo("08070605"));
        writer.WriteUnmanagedArray(Array.Empty<int>());
        writer.WriteUnmanagedArray<int>(null);
        Assert.That(Convert.ToHexString(buffer.WrittenSpan), Is.EqualTo("0807060500000000FFFFFFFF"));
        var exact = new ArrayBufferWriter<byte>();
        var exactWriter = new UaBinaryWriter(exact, limits);
        exactWriter.WriteUnmanagedArray(new[] { int.MinValue, int.MaxValue });
        Assert.That(Convert.ToHexString(exact.WrittenSpan), Is.EqualTo("0200000000000080FFFFFF7F"));
    }

    /// <summary>
    /// 大数组的每个位置必须覆盖完整数据，输出不能借用输入；截断正文在申请输出前拒绝。
    /// </summary>
    [Test]
    public void LargeNumericArrayReadCopiesAllBytesAndOwnsItsStorage()
    {
        var values = new int[262144];
        for (var index = 0; index < values.Length; index++)
        {
            values[index] = unchecked(index * 7919 + int.MinValue);
        }

        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteUnmanagedArray(values);
        var input = buffer.WrittenSpan.ToArray();
        var reader = new UaBinaryReader(input);
        var decoded = reader.ReadUnmanagedArray<int>()!;
        reader.EnsureEnd();
        Assert.That(decoded.AsSpan().SequenceEqual(values), Is.True);
        Array.Clear(input);
        Assert.That(decoded.AsSpan().SequenceEqual(values), Is.True);
        var truncated = buffer.WrittenMemory[..^1].ToArray();
        Assert.That(Assert.Throws<UaException>(() => DecodeInt32Array(truncated))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>
    /// 数据值同时携带品质、两个时标和皮秒时按标准交错顺序编码。
    /// </summary>
    [Test]
    public void DataValueHasCanonicalFieldOrder()
    {
        var timestamp = new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(1);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteDataValue(new UaDataValue(new UaVariant(UaBuiltInType.UInt16, (ushort)0x1234), UaStatusCodes.BadUnexpectedError,
            timestamp, timestamp.AddTicks(1), 3, 4));
        Assert.That(Convert.ToHexString(buffer.WrittenSpan), Is.EqualTo("3F053412000001800100000000000000030002000000000000000400"));
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        Assert.That(reader.ReadDataValue(), Is.EqualTo(new UaDataValue(new UaVariant(UaBuiltInType.UInt16, (ushort)0x1234),
            UaStatusCodes.BadUnexpectedError, timestamp, timestamp.AddTicks(1), 3, 4)));
    }

    /// <summary>
    /// 非法 Variant 形状不能以成功值返回。
    /// </summary>
    [TestCase("40", TestName = "RejectVariant_DimensionsOnScalar")]
    [TestCase("1A", TestName = "RejectVariant_ReservedType")]
    [TestCase("C60100000001000000020000000200000002000000", TestName = "RejectVariant_MatrixProductMismatch")]
    public void InvalidVariantsAreRejected(string hex)
    {
        Assert.Throws<UaException>(() => DecodeVariant(Convert.FromHexString(hex)));
    }

    /// <summary>
    /// 结构递归由同一消息计数，不允许嵌套 Variant 绕过深度上限。
    /// </summary>
    [Test]
    public void RecursiveVariantsRespectSharedDepthLimit()
    {
        var value = new UaVariant(UaBuiltInType.Int32, 7);
        for (var index = 0; index < 5; index++)
            value = new UaVariant(UaBuiltInType.Variant, value);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteVariant(value);
        Assert.Throws<UaException>(() => DecodeVariant(buffer.WrittenMemory.ToArray(), new UaEncodingLimits(maxDepth: 3)));
    }

    /// <summary>
    /// 在普通委托中创建局部 ref struct，避免测试借用跨越断言边界。
    /// </summary>
    private static string? DecodeString(byte[] bytes)
    {
        var reader = new UaBinaryReader(bytes);
        return reader.ReadString();
    }

    /// <summary>
    /// 通过公开解码 API 触发形状和配额检查。
    /// </summary>
    private static UaVariant DecodeVariant(byte[] bytes, UaEncodingLimits? limits = null)
    {
        var reader = new UaBinaryReader(bytes, limits);
        return reader.ReadVariant();
    }

    /// <summary>
    /// 通过实际数值数组解码入口触发截断检查，不让 ref struct 跨越断言委托。
    /// </summary>
    private static int[]? DecodeInt32Array(byte[] bytes)
    {
        var reader = new UaBinaryReader(bytes);
        return reader.ReadUnmanagedArray<int>();
    }
}
