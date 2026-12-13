using System;
using System.Buffers;

using NUnit.Framework;

using TOpcUa.Protocol;

using TouchSocket.Core;

namespace TOpcUa.Tests;

/// <summary>字节串数组预留保持空值、完整载荷、生成模型和失败前缀的原有合同。</summary>
public sealed class BinaryByteStringReservationTests
{
    /// <summary>独立载荷覆盖 null、空数组和非空字节，不共享可被后续修改的正文。</summary>
    private static byte[]?[] CreateValues(int count)
    {
        var values = new byte[]?[count];
        for (var index = 0; index < values.Length; index++)
            values[index] = (index % 4) switch
            {
                0 => null,
                1 => Array.Empty<byte>(),
                2 => new byte[] { byte.MinValue, byte.MaxValue, 1, 127 },
                _ => new byte[] { 3, 2, 1 }
            };
        return values;
    }

    /// <summary>黄金向量独立声明负一长度、零长度和完整正文，不使用被测标量编码生成。</summary>
    [Test]
    public void NullablePayloadsMatchGoldenBytes()
    {
        var values = CreateValues(32);
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteByteStringArray(values);
        var group = Convert.FromHexString("FFFFFFFF000000000400000000FF017F03000000030201");
        var expected = new byte[sizeof(int) + 8 * group.Length];
        expected[0] = (byte)values.Length;
        for (var index = 0; index < 8; index++) group.CopyTo(expected, sizeof(int) + index * group.Length);
        Assert.That(output.WrittenSpan.ToArray(), Is.EqualTo(expected));
    }

    /// <summary>所有形状保持每一项 null 与空值的差异，编码结果独立于后续输入改写。</summary>
    [TestCase(-1, false)]
    [TestCase(0, false)]
    [TestCase(1, false)]
    [TestCase(31, false)]
    [TestCase(32, false)]
    [TestCase(64, false)]
    [TestCase(1024, false)]
    [TestCase(1024, true)]
    [TestCase(16384, true)]
    public void ValuesShapesAndOutputOwnershipArePreserved(int count, bool matrix)
    {
        var values = count < 0 ? null : CreateValues(count);
        var expected = count < 0 ? null : CreateValues(count);
        var dimensions = matrix ? new[] { count / 32, 32 } : null;
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteVariant(new UaVariant(UaBuiltInType.ByteString, values, true, dimensions));
        if (values != null)
        {
            foreach (var value in values)
                if (value != null) Array.Fill(value, byte.MaxValue);
            Array.Fill(values, null);
        }
        var reader = new UaBinaryReader(output.WrittenSpan);
        var decoded = reader.ReadVariant();
        reader.EnsureEnd();
        Assert.That(decoded.Type, Is.EqualTo(UaBuiltInType.ByteString));
        Assert.That(decoded.IsArray, Is.True);
        Assert.That(decoded.Dimensions, Is.EqualTo(dimensions));
        Assert.That(decoded.Value, Is.EqualTo(expected));
    }

    /// <summary>信任列表四组字节串经真实生成器编码，后继字段仍完整消费且空组语义不变。</summary>
    [Test]
    public void GeneratedTrustListPreservesAllFollowingGroups()
    {
        var model = new TrustListDataType
        {
            SpecifiedLists = (uint)TrustListMasks.All,
            TrustedCertificates = CreateValues(64),
            TrustedCrls = CreateValues(32),
            IssuerCertificates = null,
            IssuerCrls = Array.Empty<byte[]?>()
        };
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        model.Encode(ref writer);
        var reader = new UaBinaryReader(output.WrittenSpan);
        var decoded = UaProtocolCodec.ReadTrustListDataType(ref reader);
        reader.EnsureEnd();
        Assert.That(decoded.SpecifiedLists, Is.EqualTo(model.SpecifiedLists));
        Assert.That(decoded.TrustedCertificates, Is.EqualTo(model.TrustedCertificates));
        Assert.That(decoded.TrustedCrls, Is.EqualTo(model.TrustedCrls));
        Assert.That(decoded.IssuerCertificates, Is.Null);
        Assert.That(decoded.IssuerCrls, Is.Empty);
    }

    /// <summary>元素超限、总预算不足和数组超限均保留原顺序已提交的字节。</summary>
    [TestCase("field")]
    [TestCase("message")]
    [TestCase("array")]
    public void FailuresKeepSequentialPrefix(string scenario)
    {
        var values = CreateValues(64);
        if (scenario == "field") values[40] = new byte[33];
        var limits = new UaEncodingLimits(scenario == "message" ? 129 : 4096, 32,
            scenario == "array" ? 32 : UaEncodingLimits.Default.MaxArrayLength);
        var first = new ArrayBufferWriter<byte>();
        var second = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(first, limits);
        var sequential = new UaBinaryWriter(second, limits);
        UaException? error = null;
        UaException? expectedError = null;
        try { writer.WriteByteStringArray(values); }
        catch (UaException failure) { error = failure; }
        try
        {
            sequential.WriteArrayLength(values.Length);
            foreach (var value in values) sequential.WriteByteString(value);
        }
        catch (UaException failure) { expectedError = failure; }
        Assert.That(error?.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(error?.StatusCode, Is.EqualTo(expectedError?.StatusCode));
        Assert.That(first.WrittenSpan.ToArray(), Is.EqualTo(second.WrittenSpan.ToArray()));
        Assert.That(writer.WrittenCount, Is.EqualTo(sequential.WrittenCount));
    }

    /// <summary>固定缓冲容量不足仍在原字段写入点失败，不提前保留整条数组。</summary>
    [Test]
    public void FixedBufferKeepsSequentialFailurePosition()
    {
        var values = CreateValues(64);
        using var first = new ByteBlock(new byte[129]);
        using var second = new ByteBlock(new byte[129]);
        first.Reset();
        second.Reset();
        var writer = new UaBinaryWriter(first);
        var sequential = new UaBinaryWriter(second);
        Exception? error = null;
        Exception? expectedError = null;
        try { writer.WriteByteStringArray(values); }
        catch (Exception failure) { error = failure; }
        try
        {
            sequential.WriteArrayLength(values.Length);
            foreach (var value in values) sequential.WriteByteString(value);
        }
        catch (Exception failure) { expectedError = failure; }
        Assert.That(error, Is.TypeOf<NotSupportedException>());
        Assert.That(expectedError, Is.TypeOf<NotSupportedException>());
        Assert.That(first.Span.ToArray(), Is.EqualTo(second.Span.ToArray()));
        Assert.That(writer.WrittenCount, Is.EqualTo(sequential.WrittenCount));
    }

    /// <summary>分段输出仍遵循各次 GetSpan 与 Advance 的所有权，不保留失效的借用区。</summary>
    [Test]
    public void SegmentedOutputKeepsOwnershipContract()
    {
        var values = CreateValues(64);
        using var first = new SegmentedByteWriter();
        using var second = new SegmentedByteWriter();
        var writer = new UaBinaryWriter(first);
        var sequential = new UaBinaryWriter(second);
        writer.WriteByteStringArray(values);
        sequential.WriteArrayLength(values.Length);
        foreach (var value in values) sequential.WriteByteString(value);
        Assert.That(first.ToArray(), Is.EqualTo(second.ToArray()));
    }
}
