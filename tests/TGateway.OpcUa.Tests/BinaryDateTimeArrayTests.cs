using System;
using System.Buffers;
using NUnit.Framework;
using TGateway.OpcUa.Protocol;
using TouchSocket.Core;

namespace TGateway.OpcUa.Tests;

/// <summary>按时删除和日期 Variant 的批量写入须与逐时标编码逐字节相同，并保存合法的失败前缀。</summary>
public sealed class BinaryDateTimeArrayTests
{
    /// <summary>真实连续缓冲的租赁回调计入每次增长，公开模型与 Variant 都应只为全部日期正文扩容一次。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void LargeTimeArrayGrowsOnceAndMatchesScalarEncoding(bool variant)
    {
        var dates = CreateDates();
        var rentals = 0;
        using var buffer = new ByteBlock(1024, size => { rentals++; return new byte[size]; }, static _ => { });
        var initial = rentals;
        var writer = new UaBinaryWriter(buffer);
        Write(ref writer, dates, variant);
        using var scalar = new SegmentedByteWriter();
        var expected = new UaBinaryWriter(scalar);
        if (variant) expected.WriteByte(0x80 | (byte)UaBuiltInType.DateTime);
        else expected.WriteNodeId(default);
        expected.WriteArrayLength(dates.Length);
        foreach (var date in dates) expected.WriteDateTime(date);

        Assert.That(buffer.Span.ToArray(), Is.EqualTo(scalar.ToArray()));
        Assert.That(rentals - initial, Is.EqualTo(1), "Repeated growth while writing a fixed-width time array.");
    }

    /// <summary>外层预算只剩半个时标时，后续写入从最后一个完整字段起点继续，与外部逐段缓冲一致。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void PartialTimeArrayPreservesCommittedFields(bool variant)
    {
        var dates = CreateDates();
        var limits = new UaEncodingLimits(107, 107);
        using var segmented = new SegmentedByteWriter();
        using var contiguous = new ByteBlock(64);
        var expected = Prefix(segmented);
        var actual = Prefix(contiguous);
        Assert.That(actual, Is.EqualTo(expected));
        Assert.That(contiguous.Span.ToArray(), Is.EqualTo(segmented.ToArray()));

        // 两种缓冲都应留下数组头、十二个完整时标和失败后写入的一个尾字节。
        int Prefix(IBufferWriter<byte> output)
        {
            var writer = new UaBinaryWriter(output, limits);
            UaException? error = null;
            try { Write(ref writer, dates, variant); }
            catch (UaException exception) { error = exception; }
            Assert.That(error?.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
            Assert.That(writer.WrittenCount, Is.EqualTo((variant ? 5 : 6) + 12 * sizeof(long)));
            writer.WriteByte(0x5a);
            return writer.WrittenCount;
        }
    }

    /// <summary>包含本地、UTC、未指定时区、纪元及协议上下界，逐项结果由原标量写入器提供。</summary>
    private static DateTime[] CreateDates()
    {
        var dates = new DateTime[1000];
        for (var i = 0; i < dates.Length; i++)
            dates[i] = DateTime.SpecifyKind(DateTime.UnixEpoch.AddTicks(i), (DateTimeKind)(i % 3));
        dates[0] = DateTime.MinValue;
        dates[1] = DateTime.FromFileTimeUtc(0);
        dates[^1] = DateTime.MaxValue;
        return dates;
    }

    /// <summary>透过正式的生成模型或 Variant 编码入口写入，避免测试绕过数组分派。</summary>
    private static void Write(ref UaBinaryWriter writer, DateTime[] dates, bool variant)
    {
        if (variant) writer.WriteVariant(new UaVariant(UaBuiltInType.DateTime, dates, true));
        else new DeleteAtTimeDetails { ReqTimes = dates }.Encode(ref writer);
    }
}
