using System;
using System.Buffers;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

using TouchSocket.Core;

namespace TGateway.OpcUa.Tests;

/// <summary>限定名称数组预留保留命名空间、可空文本、缓冲所有权和原顺序失败语义。</summary>
public sealed class BinaryQualifiedNameReservationTests
{
    /// <summary>从空引用到较大矩阵的全部值和维度一致，编码结果不借用随后被修改的输入。</summary>
    [TestCase(-1, false)]
    [TestCase(0, false)]
    [TestCase(1, false)]
    [TestCase(31, false)]
    [TestCase(32, false)]
    [TestCase(1024, true)]
    [TestCase(16384, true)]
    public void QualifiedNamesRetainEveryValueAndShape(int count, bool matrix)
    {
        var values = count < 0 ? null : new UaQualifiedName[count];
        if (values != null)
        {
            for (var index = 0; index < count; index++)
                values[index] = new UaQualifiedName(index % 2 == 0 ? ushort.MaxValue : (ushort)0,
                    index % 3 == 0 ? null : index % 3 == 1 ? string.Empty : "名称😀");
        }
        var expected = values == null ? null : (UaQualifiedName[])values.Clone();
        var dimensions = matrix ? new[] { count / 32, 32 } : null;
        var value = new UaVariant(UaBuiltInType.QualifiedName, values, true, dimensions);
        var first = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(first);
        writer.WriteVariant(value);
        if (values != null)
            Array.Fill(values, new UaQualifiedName(1, "changed"));
        var reader = new UaBinaryReader(first.WrittenSpan);
        var decoded = reader.ReadVariant();
        reader.EnsureEnd();
        Assert.That(decoded.Value, Is.EqualTo(expected));
        Assert.That(decoded.Type, Is.EqualTo(UaBuiltInType.QualifiedName));
        Assert.That(decoded.IsArray, Is.True);
        Assert.That(decoded.Dimensions, Is.EqualTo(dimensions));
    }

    /// <summary>标准筛选字段经过真实生成编码器写入，长度和字段后的 AttributeId 不被预留覆盖。</summary>
    [Test]
    public void GeneratedBrowsePathPreservesFollowingFields()
    {
        var values = new UaQualifiedName[64];
        for (var index = 0; index < values.Length; index++)
            values[index] = new UaQualifiedName((ushort)index, "设备/" + index);
        var model = new SimpleAttributeOperand
        {
            TypeDefinitionId = UaNodeIds.BaseEventType,
            BrowsePath = values,
            AttributeId = UaAttributeIds.Value,
            IndexRange = "1:3"
        };
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        model.Encode(ref writer);
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        var decoded = UaProtocolCodec.ReadSimpleAttributeOperand(ref reader);
        reader.EnsureEnd();
        Assert.That(decoded.BrowsePath, Is.EqualTo(values));
        Assert.That(decoded.TypeDefinitionId, Is.EqualTo(model.TypeDefinitionId));
        Assert.That(decoded.AttributeId, Is.EqualTo(model.AttributeId));
        Assert.That(decoded.IndexRange, Is.EqualTo(model.IndexRange));
    }

    /// <summary>消息预算、字段预算和非法代理项继续在同一元素失败，并允许其后的独立字段写入。</summary>
    [TestCase("message")]
    [TestCase("field")]
    [TestCase("utf8")]
    public void QualifiedNameFailuresPreserveSequentialPrefix(string kind)
    {
        var values = new UaQualifiedName[64];
        Array.Fill(values, new UaQualifiedName(ushort.MaxValue, "设备😀"));
        if (kind == "field") values[40] = new UaQualifiedName(1, new string('x', 33));
        if (kind == "utf8") values[40] = new UaQualifiedName(1, "\ud800");
        var maximum = kind == "message" ? 257 : 4096;
        var limits = new UaEncodingLimits(maximum, 32);
        var first = new ArrayBufferWriter<byte>();
        var second = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(first, limits);
        var sequential = new UaBinaryWriter(second, limits);
        Exception? error = null;
        Exception? expectedError = null;
        try { writer.WriteQualifiedNameArray(values); }
        catch (Exception value) { error = value; }
        try
        {
            sequential.WriteArrayLength(values.Length);
            foreach (var value in values) sequential.WriteQualifiedName(value);
        }
        catch (Exception value) { expectedError = value; }
        Assert.That(error, Is.Not.Null);
        Assert.That(error!.GetType(), Is.EqualTo(expectedError!.GetType()));
        if (error is UaException protocol && expectedError is UaException expectedProtocol)
            Assert.That(protocol.StatusCode, Is.EqualTo(expectedProtocol.StatusCode));
        Assert.That(first.WrittenSpan.ToArray(), Is.EqualTo(second.WrittenSpan.ToArray()));
        Assert.That(writer.WrittenCount, Is.EqualTo(sequential.WrittenCount));
        writer.WriteByte(0);
        sequential.WriteByte(0);
        Assert.That(first.WrittenSpan.ToArray(), Is.EqualTo(second.WrittenSpan.ToArray()));
    }

    /// <summary>固定 ByteBlock 的容量不足仍按标量顺序失败，不因数组预留改变已有前缀。</summary>
    [Test]
    public void QualifiedNamesKeepFixedBufferFailurePosition()
    {
        var values = new UaQualifiedName[64];
        Array.Fill(values, new UaQualifiedName(1, "设备😀"));
        using var first = new ByteBlock(new byte[257]);
        using var second = new ByteBlock(new byte[257]);
        first.Reset();
        second.Reset();
        var writer = new UaBinaryWriter(first);
        var sequential = new UaBinaryWriter(second);
        Exception? error = null;
        Exception? expectedError = null;
        try { writer.WriteQualifiedNameArray(values); }
        catch (Exception value) { error = value; }
        try
        {
            sequential.WriteArrayLength(values.Length);
            foreach (var value in values) sequential.WriteQualifiedName(value);
        }
        catch (Exception value) { expectedError = value; }
        Assert.That(error, Is.TypeOf<NotSupportedException>());
        Assert.That(expectedError, Is.TypeOf<NotSupportedException>());
        Assert.That(first.Span.ToArray(), Is.EqualTo(second.Span.ToArray()));
        Assert.That(writer.WrittenCount, Is.EqualTo(sequential.WrittenCount));
    }

    /// <summary>每次申请立即失效的分段输出仍按原标量请求与提交，不依赖连续额外容量。</summary>
    [Test]
    public void QualifiedNamesKeepSegmentedOutputContract()
    {
        var values = new UaQualifiedName[64];
        Array.Fill(values, new UaQualifiedName(ushort.MaxValue, "设备😀"));
        using var first = new SegmentedByteWriter();
        using var second = new SegmentedByteWriter();
        var writer = new UaBinaryWriter(first);
        var sequential = new UaBinaryWriter(second);
        writer.WriteQualifiedNameArray(values);
        sequential.WriteArrayLength(values.Length);
        foreach (var value in values) sequential.WriteQualifiedName(value);
        Assert.That(first.ToArray(), Is.EqualTo(second.ToArray()));
    }
}
