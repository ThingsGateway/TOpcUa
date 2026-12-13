using System;
using System.Buffers;
using System.IO;

using NUnit.Framework;

namespace TOpcUa.Tests;

/// <summary>
/// 以独立黄金正文验证数据值批量编码的存在位、时标边界、提交语义和缓冲借用范围。
/// </summary>
public sealed class DataValueEncodingTests
{
    /// <summary>
    /// 协议时间从一六〇一年开始，测试只通过公开日期构造该边界。
    /// </summary>
    private static readonly DateTime Epoch = new(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// 逐一核对五十四种合法存在组合，并要求仅返回最小分段的写入器产生相同字节。
    /// </summary>
    [Test]
    public void DataValuePresencePartitionsKeepGoldenBytes()
    {
        for (var valueKind = 0; valueKind < 3; valueKind++)
            for (var statusKind = 0; statusKind < 2; statusKind++)
                for (var sourceKind = 0; sourceKind < 3; sourceKind++)
                    for (var serverKind = 0; serverKind < 3; serverKind++)
                    {
                        UaVariant? variant = valueKind switch
                        {
                            0 => null,
                            1 => default(UaVariant),
                            _ => UaVariant.FromUInt16(43981)
                        };
                        var value = new UaDataValue(variant, statusKind == 0 ? UaStatusCodes.Good : UaStatusCodes.Uncertain,
                            sourceKind == 0 ? null : Epoch.AddTicks(1), serverKind == 0 ? null : Epoch.AddTicks(2),
                            sourceKind == 2 ? UaDataValue.MaximumPicoseconds : (ushort)0,
                            serverKind == 2 ? UaDataValue.MaximumPicoseconds : (ushort)0);
                        var mask = (valueKind == 0 ? 0 : 1) + (statusKind == 0 ? 0 : 2)
                            + (sourceKind == 0 ? 0 : 4) + (serverKind == 0 ? 0 : 8)
                            + (sourceKind == 2 ? 16 : 0) + (serverKind == 2 ? 32 : 0);
                        var golden = mask.ToString("X2") + (valueKind == 0 ? "" : valueKind == 1 ? "00" : "05CDAB")
                            + (statusKind == 0 ? "" : "00000040")
                            + (sourceKind == 0 ? "" : "0100000000000000") + (sourceKind == 2 ? "0F27" : "")
                            + (serverKind == 0 ? "" : "0200000000000000") + (serverKind == 2 ? "0F27" : "");
                        var expected = Convert.FromHexString(golden);
                        var buffer = new ArrayBufferWriter<byte>();
                        var writer = new UaBinaryWriter(buffer);
                        writer.WriteDataValue(value);
                        Assert.That(buffer.WrittenSpan.ToArray(), Is.EqualTo(expected), golden);
                        Assert.That(writer.WrittenCount, Is.EqualTo(expected.Length), golden);
                        using var segmented = new SegmentedByteWriter();
                        var segmentedWriter = new UaBinaryWriter(segmented);
                        segmentedWriter.WriteDataValue(value);
                        Assert.That(segmented.ToArray(), Is.EqualTo(expected), golden);
                        Assert.That(segmentedWriter.WrittenCount, Is.EqualTo(expected.Length), golden);
                        var reader = new UaBinaryReader(expected);
                        Assert.That(reader.ReadDataValue(), Is.EqualTo(value), golden);
                        reader.EnsureEnd();
                    }
    }

    /// <summary>
    /// 三种日期 Kind 及纪元相邻边界都使用独立 FileTime 换算作为线值判据。
    /// </summary>
    [Test]
    public void DataValueTimestampBoundariesKeepUtcWireValues()
    {
        var ticks = new[] { DateTime.MinValue.Ticks, Epoch.Ticks - 1, Epoch.Ticks, Epoch.Ticks + 1, DateTime.MaxValue.Ticks };
        foreach (var kind in new[] { DateTimeKind.Unspecified, DateTimeKind.Utc, DateTimeKind.Local })
            foreach (var tick in ticks)
            {
                var timestamp = new DateTime(tick, kind);
                var utc = kind == DateTimeKind.Local ? timestamp.ToUniversalTime() : DateTime.SpecifyKind(timestamp, DateTimeKind.Utc);
                var expected = utc <= Epoch ? 0L : utc == DateTime.MaxValue ? long.MaxValue : utc.ToFileTimeUtc();
                using var output = new SegmentedByteWriter();
                var writer = new UaBinaryWriter(output);
                writer.WriteDataValue(new UaDataValue(null, SourceTimestamp: timestamp, ServerTimestamp: timestamp));
                var reader = new UaBinaryReader(output.ToArray());
                Assert.That(reader.ReadByte(), Is.EqualTo(12));
                Assert.That(reader.ReadInt64(), Is.EqualTo(expected), $"source: {kind}, {tick}");
                Assert.That(reader.ReadInt64(), Is.EqualTo(expected), $"server: {kind}, {tick}");
                reader.EnsureEnd();
                writer.WriteDateTime(timestamp);
                var standalone = new UaBinaryReader(output.ToArray());
                _ = standalone.ReadRaw(17);
                Assert.That(standalone.ReadInt64(), Is.EqualTo(expected), $"standalone: {kind}, {tick}");
                standalone.EnsureEnd();
            }
    }

    /// <summary>
    /// 逐字节收紧预算时保留最后一个完整字段，失败后剩余预算仍可用于后继正常写入。
    /// </summary>
    [Test]
    public void DataValueLimitFailureRetainsCompleteFieldPrefix()
    {
        var golden = Convert.FromHexString("3F05CDAB0000004001000000000000000F2702000000000000000F27");
        var boundaries = new[] { 1, 2, 4, 8, 16, 18, 26, 28 };
        var value = new UaDataValue(UaVariant.FromUInt16(43981), UaStatusCodes.Uncertain,
            Epoch.AddTicks(1), Epoch.AddTicks(2), UaDataValue.MaximumPicoseconds, UaDataValue.MaximumPicoseconds);
        for (var available = 0; available <= golden.Length; available++)
        {
            using var output = new SegmentedByteWriter();
            var writer = new UaBinaryWriter(output, new UaEncodingLimits(8 + available, 0));
            writer.WriteUInt64(0);
            UaException? failure = null;
            try
            {
                writer.WriteDataValue(value);
            }
            catch (UaException error)
            {
                failure = error;
            }
            var committed = 0;
            foreach (var boundary in boundaries)
            {
                if (boundary <= available)
                {
                    committed = boundary;
                }
            }
            Assert.That(failure?.StatusCode, Is.EqualTo(available == golden.Length ? (uint?)null : UaStatusCodes.BadEncodingLimitsExceeded), $"budget: {available}");
            Assert.That(writer.WrittenCount, Is.EqualTo(8 + committed), $"budget: {available}");
            Assert.That(output.ToArray().AsSpan(8).ToArray(), Is.EqualTo(golden.AsSpan(0, committed).ToArray()), $"budget: {available}");
            writer.WriteRaw(new byte[available - committed]);
            Assert.That(writer.WrittenCount, Is.EqualTo(8 + available));
            Assert.That(output.ToArray().Length, Is.EqualTo(8 + available));
        }
    }

    /// <summary>
    /// 真实缓冲申请失败不能丢掉已提交值，也不能损坏同一个编码器的后继输出。
    /// </summary>
    [Test]
    public void DataValueWriterFailureKeepsCommittedValueAndAcceptsNextValue()
    {
        using var output = new SegmentedByteWriter();
        var writer = new UaBinaryWriter(output);
        var value = new UaDataValue(UaVariant.FromUInt16(43981), UaStatusCodes.Uncertain,
            Epoch.AddTicks(1), Epoch.AddTicks(2), 1, 2);
        writer.WriteDataValue(value);
        var previous = output.ToArray();
        output.RejectNextRequest = true;
        IOException? failure = null;
        try
        {
            writer.WriteDataValue(value);
        }
        catch (IOException error)
        {
            failure = error;
        }
        Assert.That(failure, Is.Not.Null);
        Assert.That(output.ToArray(), Is.EqualTo(previous));
        Assert.That(writer.WrittenCount, Is.EqualTo(previous.Length));
        writer.WriteDataValue(new UaDataValue(default(UaVariant)));
        var reader = new UaBinaryReader(output.ToArray());
        Assert.That(reader.ReadDataValue(), Is.EqualTo(value));
        Assert.That(reader.ReadDataValue().Value, Is.Not.Null);
        reader.EnsureEnd();
    }

    /// <summary>
    /// 超范围及没有对应时标的皮秒字段在任何输出前被拒绝，原合法输出与后续值均可继续读取。
    /// </summary>
    [Test]
    public void DataValueInvalidPicosecondsLeaveOutputReusable()
    {
        var inputs = new[]
        {
            new UaDataValue(null, SourceTimestamp: Epoch, SourcePicoseconds: UaDataValue.MaximumPicoseconds + 1),
            new UaDataValue(null, ServerTimestamp: Epoch, ServerPicoseconds: UaDataValue.MaximumPicoseconds + 1),
            new UaDataValue(null, SourcePicoseconds: 1),
            new UaDataValue(null, ServerPicoseconds: 1)
        };
        foreach (var value in inputs)
        {
            using var output = new SegmentedByteWriter();
            var writer = new UaBinaryWriter(output);
            writer.WriteDataValue(default);
            UaException? failure = null;
            try
            {
                writer.WriteDataValue(value);
            }
            catch (UaException error)
            {
                failure = error;
            }
            Assert.That(failure?.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingError));
            Assert.That(writer.WrittenCount, Is.EqualTo(1));
            Assert.That(output.ToArray(), Is.EqualTo(new byte[1]));
            writer.WriteDataValue(new UaDataValue(UaVariant.FromInt32(17)));
            var reader = new UaBinaryReader(output.ToArray());
            Assert.That(reader.ReadDataValue(), Is.EqualTo(default(UaDataValue)));
            Assert.That(reader.ReadDataValue().Value!.Value.GetInt32(), Is.EqualTo(17));
            reader.EnsureEnd();
        }
    }
}
