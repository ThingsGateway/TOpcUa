using System;
using System.Buffers;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>数据值数组的预留必须保留线值、顺序失败、外部缓冲合同和最终输出所有权。</summary>
public sealed class BinaryDataValueArrayTests
{
    /// <summary>带双时标的大数组通过公开 Variant 和生成模型入口写入，只保留最终连续输出。</summary>
    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public void LargeArraysKeepValuesWithinOutputAllocationBudget(bool model)
    {
        var values = CreateValues(4096);
        var expected = (UaDataValue[])values.Clone();
        _ = Encode(values, model);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var encoded = Encode(values, model);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Clear(values);
        var reader = new UaBinaryReader(encoded.Span);
        var actual = model ? UaProtocolCodec.ReadHistoryData(ref reader).DataValues!
            : (UaDataValue[])reader.ReadVariant().Value!;
        reader.EnsureEnd();
        Assert.That(actual, Has.Length.EqualTo(expected.Length));
        for (var index = 0; index < expected.Length; index++)
            Assert.That(UaValueOperations.ContentEquals(actual[index], expected[index]), Is.True, $"index {index}");
        Assert.That(allocated, Is.LessThanOrEqualTo(encoded.Length + 2048L));
    }

    /// <summary>缺省、空、小数组和预留阈值两侧的线值及每个字段均与顺序原语相同。</summary>
    [TestCase(-1)]
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(31)]
    [TestCase(32)]
    [TestCase(257)]
    public void ArrayWireMatchesSequentialFields(int count)
    {
        var values = count < 0 ? null : CreateValues(count);
        var expected = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(expected);
        WriteSequential(ref writer, values);
        var actual = Encode(values, false);
        Assert.That(actual.ToArray(), Is.EqualTo(expected.WrittenSpan.ToArray()));
        var reader = new UaBinaryReader(actual.Span);
        var decoded = reader.ReadVariant();
        reader.EnsureEnd();
        Assert.That(decoded.Type, Is.EqualTo(UaBuiltInType.DataValue));
        Assert.That(decoded.IsArray, Is.True);
        Assert.That(decoded.Value == null, Is.EqualTo(values == null));
    }

    /// <summary>复杂值回到原顺序路径，非法皮秒、深度和消息预算的失败前缀及后继写入均保持一致。</summary>
    [TestCase("message")]
    [TestCase("picoseconds")]
    [TestCase("depth")]
    [TestCase("complex")]
    [TestCase("shape")]
    [TestCase("utf8")]
    public void ArraysKeepSequentialFailureAndContinuation(string condition)
    {
        var values = CreateValues(64);
        if (condition == "picoseconds") values[40] = new UaDataValue(null, SourcePicoseconds: 1);
        if (condition == "complex") values[40] = new UaDataValue(new UaVariant(UaBuiltInType.ByteString, new byte[] { 1, 2, 3 }));
        if (condition == "shape") values[40] = new UaDataValue(new UaVariant(UaBuiltInType.Null, null, true));
        if (condition == "utf8") values[40] = new UaDataValue(new UaVariant(UaBuiltInType.String, "\ud800"));
        var limit = condition == "message" ? 577 : 8192;
        var limits = new UaEncodingLimits(limit, limit, maxDepth: condition == "depth" ? 1 : 64);
        var first = new ArrayBufferWriter<byte>();
        var second = new ArrayBufferWriter<byte>();
        var firstWriter = new UaBinaryWriter(first, limits);
        var secondWriter = new UaBinaryWriter(second, limits);
        Exception? firstError = null;
        Exception? secondError = null;
        try { firstWriter.WriteVariant(new UaVariant(UaBuiltInType.DataValue, values, true)); }
        catch (Exception error) { firstError = error; }
        try { WriteSequential(ref secondWriter, values); }
        catch (Exception error) { secondError = error; }
        Assert.That(firstError?.GetType(), Is.EqualTo(secondError?.GetType()));
        Assert.That(firstError == null, Is.EqualTo(condition == "complex"));
        if (firstError is UaException firstProtocol && secondError is UaException secondProtocol)
            Assert.That(firstProtocol.StatusCode, Is.EqualTo(secondProtocol.StatusCode));
        Assert.That(firstWriter.WrittenCount, Is.EqualTo(secondWriter.WrittenCount));
        Assert.That(first.WrittenSpan.ToArray(), Is.EqualTo(second.WrittenSpan.ToArray()));
        if (condition == "message")
        {
            var remaining = new byte[limit - firstWriter.WrittenCount];
            firstWriter.WriteRaw(remaining);
            secondWriter.WriteRaw(remaining);
        }
        else
        {
            firstWriter.WriteVariant(UaVariant.FromBoolean(true));
            secondWriter.WriteVariant(UaVariant.FromBoolean(true));
        }
        Assert.That(first.WrittenSpan.ToArray(), Is.EqualTo(second.WrittenSpan.ToArray()));
    }

    /// <summary>分段输出仍只按字段申请空间，数据值数组不得要求外部缓冲提供整段连续内存。</summary>
    [Test]
    public void SegmentedOutputKeepsFieldRequestContract()
    {
        var values = CreateValues(64);
        using var first = new SegmentedByteWriter();
        using var second = new SegmentedByteWriter();
        var firstWriter = new UaBinaryWriter(first);
        var secondWriter = new UaBinaryWriter(second);
        firstWriter.WriteVariant(new UaVariant(UaBuiltInType.DataValue, values, true));
        WriteSequential(ref secondWriter, values);
        Assert.That(first.ToArray(), Is.EqualTo(second.ToArray()));
    }

    /// <summary>固定分布覆盖所有预留标量宽度、空值、品质、双时标和皮秒，输入在计量外构造。</summary>
    private static UaDataValue[] CreateValues(int count)
    {
        var values = new UaDataValue[count];
        for (var index = 0; index < count; index++)
        {
            UaVariant? value = (index % 13) switch
            {
                0 => UaVariant.FromUInt64(ulong.MaxValue - (uint)index),
                1 => new UaVariant(UaBuiltInType.Int32, -index),
                2 => UaVariant.FromBoolean(true),
                3 => UaVariant.FromUInt16((ushort)index),
                4 => new UaVariant(UaBuiltInType.Guid, Guid.Empty),
                5 => UaVariant.FromDouble(double.NaN),
                6 => UaVariant.FromDateTime(DateTime.UnixEpoch),
                7 => default(UaVariant),
                8 => new UaVariant(UaBuiltInType.String, "设备😀"),
                9 => new UaVariant(UaBuiltInType.String, null),
                10 => new UaVariant(UaBuiltInType.String, string.Empty),
                11 => new UaVariant(UaBuiltInType.XmlElement, "<v>文本</v>"),
                _ => null
            };
            values[index] = new UaDataValue(value, index % 2 == 0 ? UaStatusCodes.Good : UaStatusCodes.Uncertain,
                DateTime.UnixEpoch.AddTicks(index), DateTime.UnixEpoch.AddTicks(index + 7), 123, 456);
        }
        return values;
    }

    /// <summary>分别通过 Variant 与生成 HistoryData 字段写入，返回缓冲由调用方独占。</summary>
    private static ReadOnlyMemory<byte> Encode(UaDataValue[]? values, bool model)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        if (model) new HistoryData { DataValues = values! }.Encode(ref writer);
        else writer.WriteVariant(new UaVariant(UaBuiltInType.DataValue, values, true));
        return output.WrittenMemory;
    }

    /// <summary>独立顺序原语保留外层深度，使失败对照不绕过正式 Variant 的递归预算。</summary>
    private static void WriteSequential(ref UaBinaryWriter writer, UaDataValue[]? values)
    {
        writer.EnterStructure();
        try
        {
            writer.WriteByte((byte)((byte)UaBuiltInType.DataValue | 0x80));
            writer.WriteArrayLength(values?.Length ?? -1);
            if (values != null)
                foreach (var value in values) writer.WriteDataValue(value);
        }
        finally { writer.ExitStructure(); }
    }
}
