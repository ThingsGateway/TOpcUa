using System;
using System.Buffers;
using System.Text;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

using TouchSocket.Core;

namespace TGateway.OpcUa.Tests;

/// <summary>字符串数组容量预留必须保留完整字节、外部缓冲行为及失败后的字段前缀。</summary>
public sealed class BinaryStringArrayReservationTests
{
    /// <summary>大数组只保留最终连续缓冲，所有元素和维度独立于输入数组及下一次编码。</summary>
    [Test]
    public void LargeStringMatrixRetainsValuesWithinOutputAllocationBudget()
    {
        var values = new string?[16384];
        for (var index = 0; index < values.Length; index++)
            values[index] = (index % 4) switch { 0 => null, 1 => string.Empty, 2 => "设备😀", _ => "value" };
        var dimensions = new[] { 128, 128 };
        var source = new UaVariant(UaBuiltInType.String, values, true, dimensions);
        _ = Encode(source);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var encoded = Encode(source);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var expected = (string?[])values.Clone();
        Array.Fill(values, "changed");
        _ = Encode(source);
        var reader = new UaBinaryReader(encoded.Span);
        var decoded = reader.ReadVariant();
        reader.EnsureEnd();
        Assert.That((string?[])decoded.Value!, Is.EqualTo(expected));
        Assert.That(decoded.Dimensions, Is.EqualTo(dimensions));
        Assert.That(allocated, Is.LessThanOrEqualTo(encoded.Length + 1024L));
    }

    /// <summary>协议生成字段也消费同一数组写入逻辑，空、缺省和 Unicode 名称保持原值。</summary>
    [Test]
    public void GeneratedResponsePreservesEveryStringTableEntry()
    {
        var values = new string?[64];
        for (var index = 0; index < values.Length; index++)
            values[index] = (index % 3) switch { 0 => null, 1 => string.Empty, _ => "名称😀" + index };
        var expected = (string?[])values.Clone();
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        new ResponseHeader { StringTable = values! }.Encode(ref writer);
        var encoded = buffer.WrittenSpan.ToArray();
        Array.Fill(values, "changed");
        var reader = new UaBinaryReader(encoded);
        var decoded = UaProtocolCodec.ReadResponseHeader(ref reader);
        reader.EnsureEnd();
        Assert.That(decoded.StringTable, Is.EqualTo(expected));
    }

    /// <summary>配额不足或非法文本的失败时点与逐项原语相同，缓冲可继续接收后继字节。</summary>
    [TestCase("message")]
    [TestCase("field")]
    [TestCase("utf8")]
    public void FailedArraysPreserveSequentialPrefix(string kind)
    {
        var values = new string?[64];
        Array.Fill(values, "设备😀");
        if (kind == "utf8") values[40] = "\ud800";
        if (kind == "field") values[40] = new string('a', 33);
        var maximum = kind == "message" ? 257 : 4096;
        var limits = new UaEncodingLimits(maximum, Math.Min(32, maximum));
        var first = new ArrayBufferWriter<byte>();
        var second = new ArrayBufferWriter<byte>();
        var firstWriter = new UaBinaryWriter(first, limits);
        var secondWriter = new UaBinaryWriter(second, limits);
        Exception? firstError = null;
        Exception? secondError = null;
        try { firstWriter.WriteStringArray(values); }
        catch (Exception error) { firstError = error; }
        try
        {
            secondWriter.WriteArrayLength(values.Length);
            foreach (var value in values) secondWriter.WriteString(value);
        }
        catch (Exception error) { secondError = error; }
        Assert.That(firstError, Is.Not.Null);
        Assert.That(firstError!.GetType(), Is.EqualTo(secondError!.GetType()));
        if (firstError is UaException firstProtocol && secondError is UaException secondProtocol)
            Assert.That(firstProtocol.StatusCode, Is.EqualTo(secondProtocol.StatusCode));
        Assert.That(firstWriter.WrittenCount, Is.EqualTo(secondWriter.WrittenCount));
        Assert.That(first.WrittenSpan.ToArray(), Is.EqualTo(second.WrittenSpan.ToArray()));
        firstWriter.WriteByte(0);
        secondWriter.WriteByte(0);
        Assert.That(first.WrittenSpan.ToArray(), Is.EqualTo(second.WrittenSpan.ToArray()));
    }

    /// <summary>任意 IBufferWriter 仍按原字段申请和提交，不额外要求全数组连续空间。</summary>
    [Test]
    public void ArbitrarySegmentedWriterKeepsScalarRequestContract()
    {
        var values = new string?[64];
        Array.Fill(values, "设备😀");
        using var first = new SegmentedByteWriter();
        using var second = new SegmentedByteWriter();
        var firstWriter = new UaBinaryWriter(first);
        var secondWriter = new UaBinaryWriter(second);
        firstWriter.WriteStringArray(values);
        secondWriter.WriteArrayLength(values.Length);
        foreach (var value in values) secondWriter.WriteString(value);
        Assert.That(first.ToArray(), Is.EqualTo(second.ToArray()));
    }

    /// <summary>固定容量的 ByteBlock 保留逐字段失败位置，不能因预留整段提前丢失合法前缀。</summary>
    [Test]
    public void FixedByteBlockPreservesFailurePrefix()
    {
        var values = new string?[64];
        Array.Fill(values, "设备😀");
        using var first = new ByteBlock(new byte[257]);
        using var second = new ByteBlock(new byte[257]);
        first.Reset();
        second.Reset();
        var firstWriter = new UaBinaryWriter(first);
        var secondWriter = new UaBinaryWriter(second);
        Exception? firstError = null;
        Exception? secondError = null;
        try { firstWriter.WriteStringArray(values); }
        catch (Exception error) { firstError = error; }
        try
        {
            secondWriter.WriteArrayLength(values.Length);
            foreach (var value in values) secondWriter.WriteString(value);
        }
        catch (Exception error) { secondError = error; }
        Assert.That(firstError, Is.TypeOf<NotSupportedException>());
        Assert.That(secondError, Is.TypeOf<NotSupportedException>());
        Assert.That(firstWriter.WrittenCount, Is.EqualTo(secondWriter.WrittenCount));
        Assert.That(first.Span.ToArray(), Is.EqualTo(second.Span.ToArray()));
        firstWriter.WriteByte(0);
        secondWriter.WriteByte(0);
        Assert.That(first.Span.ToArray(), Is.EqualTo(second.Span.ToArray()));
    }

    /// <summary>调用方的 ByteBlock 分配器决定容量申请策略，数组编码保持和逐项写入相同的申请序列。</summary>
    [Test]
    public void CustomByteBlockPreservesCapacityRequestSequence()
    {
        var values = new string?[128];
        Array.Fill(values, new string('x', 96));
        var firstRequests = new System.Collections.Generic.List<int>();
        var secondRequests = new System.Collections.Generic.List<int>();
        using var first = new ByteBlock(1024, size => { firstRequests.Add(size); return new byte[size]; }, static _ => { });
        using var second = new ByteBlock(1024, size => { secondRequests.Add(size); return new byte[size]; }, static _ => { });
        var firstWriter = new UaBinaryWriter(first);
        var secondWriter = new UaBinaryWriter(second);
        firstWriter.WriteStringArray(values);
        secondWriter.WriteArrayLength(values.Length);
        foreach (var value in values) secondWriter.WriteString(value);
        Assert.That(first.Span.ToArray(), Is.EqualTo(second.Span.ToArray()));
        Assert.That(firstRequests, Is.EqualTo(secondRequests));
    }

    /// <summary>编码输出由该次调用拥有，返回后可安全执行下一次编码并修改原始输入。</summary>
    private static ReadOnlyMemory<byte> Encode(UaVariant value)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteVariant(value);
        return output.WrittenMemory;
    }
}
