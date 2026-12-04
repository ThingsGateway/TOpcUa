using System;
using System.Collections.Generic;

using NUnit.Framework;

using TGateway.OpcUa.Models;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 具名位访问同时核对真假与无效三种状态，避免按有效掩码破坏未知原始位。
/// </summary>
public sealed class OptionSetBitTests
{
    /// <summary>
    /// 生成业务方法采用位索引，跨字节增长不会清除其它位；无效状态保持原有 Value 字节。
    /// </summary>
    [Test]
    public void GeneratedBitAccessPreservesUnknownBitsAndIndependentValidity()
    {
        var value = new OptionSetsModel.ExtendedFlagsValue { Value = new byte[] { 64 }, ValidBits = new byte[] { 0 } };
        Assert.That(value.GetBit(OptionSetsModel.ExtendedFlagsBit.Low), Is.Null);
        value.SetBit(OptionSetsModel.ExtendedFlagsBit.Low, false);
        Assert.That(value.Value, Is.EqualTo(new byte[] { 64 }));
        Assert.That(value.ValidBits, Is.EqualTo(new byte[] { 1 }));
        Assert.That(value.GetBit(OptionSetsModel.ExtendedFlagsBit.Low), Is.False);
        value.SetBit(OptionSetsModel.ExtendedFlagsBit.Remote, true);
        Assert.That(value.Value, Has.Length.EqualTo(9));
        Assert.That(value.ValidBits, Has.Length.EqualTo(9));
        Assert.That(value.Value![0], Is.EqualTo(64));
        Assert.That(value.Value[8], Is.EqualTo(128));
        Assert.That(value.GetBit(OptionSetsModel.ExtendedFlagsBit.Remote), Is.True);
        value.SetBit(OptionSetsModel.ExtendedFlagsBit.Remote, null);
        Assert.That(value.GetBit(OptionSetsModel.ExtendedFlagsBit.Remote), Is.Null);
        Assert.That(value.Value[8], Is.EqualTo(128));
        Assert.That(value.ValidBits![8], Is.Zero);
        Assert.That(value.GetBit((OptionSetsModel.ExtendedFlagsBit)int.MaxValue), Is.Null);
    }

    /// <summary>
    /// 两个字段意外共享同一数组时先解除别名，设置 false 或无效都不能污染另一个字段。
    /// </summary>
    [TestCase(false, TestName = "OptionSetBits_SharedBufferSetFalse")]
    [TestCase(null, TestName = "OptionSetBits_SharedBufferInvalidate")]
    public void SharedBuffersKeepValueAndValidityIndependent(bool? state)
    {
        byte[]? value = new byte[] { 255 };
        byte[]? validity = value;
        UaOptionSetBits.SetBit(ref value, ref validity, 7, state);
        Assert.That(value, Is.Not.SameAs(validity));
        Assert.That(value, Is.EqualTo(new byte[] { state.HasValue ? (byte)127 : byte.MaxValue }));
        Assert.That(validity, Is.EqualTo(new byte[] { state.HasValue ? byte.MaxValue : (byte)127 }));
        Assert.That(UaOptionSetBits.GetBit(value, validity, 7), Is.EqualTo(state));
    }

    /// <summary>
    /// 有效范围外的 Value 视为零；清无效位不扩展，跨配额修改和负索引在原数据改变前拒绝。
    /// </summary>
    [Test]
    public void BitBoundariesAndQuotasDoNotCorruptInputs()
    {
        Assert.That(UaOptionSetBits.GetBit(ReadOnlySpan<byte>.Empty, new byte[] { 128 }, 7), Is.False);
        byte[]? value = null;
        byte[]? validity = Array.Empty<byte>();
        UaOptionSetBits.SetBit(ref value, ref validity, int.MaxValue, null);
        Assert.That(value, Is.Null);
        Assert.That(validity, Is.Empty);
        UaOptionSetBits.SetBit(ref value, ref validity, 7, true, new UaEncodingLimits(maxByteStringLength: 1));
        Assert.That(value, Is.EqualTo(new byte[] { 128 }));
        Assert.That(validity, Is.EqualTo(new byte[] { 128 }));
        Assert.That(Assert.Throws<UaException>(() => UaOptionSetBits.SetBit(ref value, ref validity, 8, true,
            new UaEncodingLimits(maxByteStringLength: 1)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.Throws<ArgumentOutOfRangeException>(() => UaOptionSetBits.SetBit(ref value, ref validity, -1, false));
        Assert.That(value, Is.EqualTo(new byte[] { 128 }));
        Assert.That(validity, Is.EqualTo(new byte[] { 128 }));
    }

    /// <summary>
    /// 动态结构通过元数据名称定位位，返回的具名集合只包含有效且为真的声明项。
    /// </summary>
    [Test]
    public void NamedDynamicAccessMatchesGeneratedWireValues()
    {
        var model = new OptionSetsModel(new[] { UaBinarySchema.UaNamespaceUri, "urn:test:generated:options" });
        var value = new UaStructureValue(model.ExtendedFlags);
        UaOptionSetBits.SetBit(value, "Low", true);
        UaOptionSetBits.SetBit(value, "Remote", true);
        Assert.That(UaOptionSetBits.GetSetFieldNames(value), Is.EqualTo(new[] { "Low", "Remote" }));
        UaOptionSetBits.SetBit(value, "Low", null);
        Assert.That(UaOptionSetBits.GetBit(value, "Low"), Is.Null);
        Assert.That(UaOptionSetBits.GetBit(value, "Remote"), Is.True);
        Assert.That(UaOptionSetBits.GetSetFieldNames(value), Is.EqualTo(new[] { "Remote" }));
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors);
        var typed = model.DecodeExtendedFlags(registry.Encode(value));
        Assert.That(typed.GetBit(OptionSetsModel.ExtendedFlagsBit.Low), Is.Null);
        Assert.That(typed.GetBit(OptionSetsModel.ExtendedFlagsBit.Remote), Is.True);
        Assert.That(typed.Value![0], Is.EqualTo(1));
        Assert.Throws<KeyNotFoundException>(() => UaOptionSetBits.GetBit(value, "Missing"));
        Assert.Throws<ArgumentException>(() => UaOptionSetBits.GetBit(new UaStructureValue(model.Packet), "Long"));
    }
}
