using System;
using System.Buffers;
using System.Runtime.InteropServices;

namespace TGateway.OpcUa;

/// <summary>扩展正文跨独占帧时保存稳定序列；公开数组物化后此载体随段链一起释放。</summary>
internal sealed class UaSegmentedBody
{
    /// <summary>按六十四位对象布局保守计入数组头、对齐、段节点和序列载体。</summary>
    private const int ArrayHeaderBytes = 24, Alignment = 8, SegmentBytes = 48, BodyBytes = 56;

    /// <summary>只读正文可以由不同大小的独占帧组成，解码按序消费且不改写段链。</summary>
    internal ReadOnlySequence<byte> Sequence { get; }

    /// <summary>计算包含帧容量、段节点与序列载体的保守保留量，共享数组允许重复计入。</summary>
    internal long RetainedBytes { get; }

    /// <summary>创建时冻结正文切片和保留预算，之后读取不扫描段链或分配数组。</summary>
    internal UaSegmentedBody(ReadOnlySequence<byte> sequence)
    {
        Sequence = sequence;
        RetainedBytes = BodyBytes + SequenceRetainedBytes(sequence);
    }

    /// <summary>切片仍可经Next触及结束位置之后的段，配额沿可达链计入全部节点和完整数组容量。</summary>
    internal static long SequenceRetainedBytes(ReadOnlySequence<byte> sequence)
    {
        long retained = 0;
        if (sequence.Start.GetObject() is ReadOnlySequenceSegment<byte> first)
        {
            for (var segment = first; segment != null; segment = segment.Next)
                retained += SegmentBytes + ArrayRetainedBytes(segment.Memory);
            return retained;
        }
        foreach (var memory in sequence) retained += ArrayRetainedBytes(memory);
        return retained;
    }

    /// <summary>数组切片按底层完整容量计量，防止短正文掩盖长期保留的完整帧。</summary>
    private static long ArrayRetainedBytes(ReadOnlyMemory<byte> memory)
    {
        var length = MemoryMarshal.TryGetArray(memory, out var segment) ? segment.Array?.Length ?? 0 : memory.Length;
        return (ArrayHeaderBytes + (long)length + Alignment - 1) & -Alignment;
    }
}
