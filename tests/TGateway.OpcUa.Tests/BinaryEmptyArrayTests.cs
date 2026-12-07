using System;
using System.Buffers;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 验证空协议数组保留存在状态，并避免在持续空通知和空历史页面中反复创建容器。
/// </summary>
public sealed class BinaryEmptyArrayTests
{
    /// <summary>
    /// 空引用与空数组在同一读取器中仍按原始线序返回，缺失字段不能被空容器替代。
    /// </summary>
    [Test]
    public void EmptyAndMissingArraysKeepTheirDistinctWireValues()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        var empty = new HistoryEvent { Events = Array.Empty<HistoryEventFieldList>() };
        var missing = new HistoryEvent();
        empty.Encode(ref writer);
        missing.Encode(ref writer);
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        Assert.That(UaProtocolCodec.ReadHistoryEvent(ref reader).Events, Is.Empty);
        Assert.That(UaProtocolCodec.ReadHistoryEvent(ref reader).Events, Is.Null);
        reader.EnsureEnd();
        Assert.That(Convert.ToHexString(buffer.WrittenSpan), Is.EqualTo("00000000FFFFFFFF"));
    }

    /// <summary>
    /// 持续空页面只需创建所属响应模型；字段数组不应继续产生每页临时对象。
    /// </summary>
    [Test]
    [NonParallelizable]
    public void EmptyHistoryPagesStayWithinTheModelAllocationBudget()
    {
        const int count = 4096;
        const long maximumAllocatedBytes = count * 32L + 4096;
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        var empty = new HistoryEvent { Events = Array.Empty<HistoryEventFieldList>() };
        for (var index = 0; index < count; index++) empty.Encode(ref writer);
        var bytes = buffer.WrittenSpan.ToArray();
        _ = DecodePages(bytes, count);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = DecodePages(bytes, count);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(result.Events, Is.Empty);
        Assert.That(allocated, Is.LessThanOrEqualTo(maximumAllocatedBytes), $"Empty history decoding allocated {allocated} bytes.");
        GC.KeepAlive(result);
    }

    /// <summary>
    /// 不同引用与结构类型的空数组都应复用无元素容器，不能只有数值数组满足无额外分配。
    /// </summary>
    [Test]
    [NonParallelizable]
    public void EmptyVariantArraysAvoidPerValueContainers()
    {
        const int repetitions = 1024;
        const long maximumAllocatedBytes = 4096;
        UaVariant[] values = [new(UaBuiltInType.String, Array.Empty<string>(), true),
            new(UaBuiltInType.NodeId, Array.Empty<UaNodeId>(), true),
            new(UaBuiltInType.LocalizedText, Array.Empty<UaLocalizedText>(), true),
            new(UaBuiltInType.ByteString, Array.Empty<byte[]>(), true),
            new(UaBuiltInType.Variant, Array.Empty<UaVariant>(), true)];
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        for (var index = 0; index < repetitions; index++)
            foreach (var value in values) writer.WriteVariant(value);
        var bytes = buffer.WrittenSpan.ToArray();
        _ = DecodeVariants(bytes, values, repetitions);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = DecodeVariants(bytes, values, repetitions);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(result, Is.EqualTo(repetitions * values.Length));
        Assert.That(allocated, Is.LessThanOrEqualTo(maximumAllocatedBytes), $"Empty Variant decoding allocated {allocated} bytes.");
    }

    /// <summary>
    /// 逐页执行正式生成解码器，页面为空也必须返回完整模型且消费全部输入。
    /// </summary>
    private static HistoryEvent DecodePages(byte[] bytes, int count)
    {
        var reader = new UaBinaryReader(bytes);
        HistoryEvent result = null!;
        for (var index = 0; index < count; index++)
        {
            result = UaProtocolCodec.ReadHistoryEvent(ref reader);
            if (result.Events is not { Length: 0 }) throw new InvalidOperationException("An empty history page changed its presence or size.");
        }
        reader.EnsureEnd();
        return result;
    }

    /// <summary>
    /// 每个值同时检查类型、数组标记及独立的零长度状态，防止用缺失值伪造低分配结果。
    /// </summary>
    private static int DecodeVariants(byte[] bytes, UaVariant[] expected, int repetitions)
    {
        var reader = new UaBinaryReader(bytes);
        var count = 0;
        for (var index = 0; index < repetitions; index++)
            foreach (var value in expected)
            {
                var actual = reader.ReadVariant();
                if (actual.Type != value.Type || !actual.IsArray || actual.Value is not Array { Length: 0 })
                    throw new InvalidOperationException("An empty Variant array changed its type, presence or size.");
                count++;
            }
        reader.EnsureEnd();
        return count;
    }
}
