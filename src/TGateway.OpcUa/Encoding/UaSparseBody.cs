using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TGateway.OpcUa;

/// <summary>以不可变基准、逐字节差异位图及替换值保存完整线字节，允许任意位置、任意内容的变化。</summary>
internal sealed class UaSparseBody
{
    /// <summary>会话和响应只读共享的独占基准，绝不直接作为公开可变数组发布。</summary>
    private readonly byte[] _basis;

    /// <summary>发布后只读的位置表可供后继响应复用，置位处保存该响应的准确字节，尾部无效位始终为零。</summary>
    internal ulong[] Masks { get; }

    /// <summary>按位图偏移紧凑存放本响应的独占字节，包括复用位置上已恢复为基准的值。</summary>
    private readonly byte[] _changes;

    /// <summary>位图和值均已完整填充后才发布，同一快照可供多个同步解码器并行还原。</summary>
    private UaSparseBody(byte[] basis, ulong[] masks, byte[] changes)
    {
        _basis = basis;
        Masks = masks;
        _changes = changes;
    }

    /// <summary>正文逻辑长度独立于差异数量，配额和公开数组都使用原线长度。</summary>
    internal int Length => _basis.Length;

    /// <summary>每个持有者都保守计入完整基准、三个数组头、对齐及本载体。</summary>
    internal long RetainedBytes => 40L + 3 * 24 + ((_basis.Length + 7) & ~7)
        + Masks.Length * sizeof(ulong) + ((_changes.Length + 7) & ~7);

    /// <summary>一次比较记录全部变化。位置表扩展带来的额外字节最多占一张位图，快照总载荷最多占正文一半。</summary>
    internal static UaSparseBody? TryCreate(byte[] basis, ReadOnlySpan<byte> value, ulong[]? previousMasks)
    {
        var groups = (value.Length + 63) / 64;
        var maskBytes = groups * sizeof(ulong);
        var maximumChanges = value.Length / 2 - maskBytes;
        var scratch = UaChunkReassembler.RentBody(maskBytes);
        try
        {
            var actual = MemoryMarshal.Cast<byte, ulong>(scratch.AsSpan(0, maskBytes));
            var changeCount = 0;
            var unionCount = 0;
            var expanded = false;
            for (var group = 0; group < groups; group++)
            {
                var mask = actual[group] = Differences(basis, value, group * 64);
                changeCount += BitOperations.PopCount(mask);
                if (changeCount > maximumChanges) return null;
                if (previousMasks != null)
                {
                    var previous = previousMasks[group];
                    var combined = mask | previous;
                    unionCount += BitOperations.PopCount(combined);
                    expanded |= combined != previous;
                }
            }
            ulong[] masks;
            if (previousMasks != null && unionCount <= maximumChanges && unionCount - changeCount <= maskBytes)
            {
                changeCount = unionCount;
                masks = previousMasks;
                if (expanded)
                {
                    masks = actual.ToArray();
                    for (var group = 0; group < groups; group++) masks[group] |= previousMasks[group];
                }
            }
            else masks = actual.ToArray();

            var changes = GC.AllocateUninitializedArray<byte>(changeCount);
            var written = 0;
            for (var group = 0; group < groups; group++)
            {
                var offset = group * 64;
                var mask = masks[group];
                while (mask != 0)
                {
                    changes[written++] = value[offset + BitOperations.TrailingZeroCount(mask)];
                    mask &= mask - 1;
                }
            }
            return new UaSparseBody(basis, masks, changes);
        }
        finally
        {
            UaChunkReassembler.ReturnBody(scratch);
        }
    }

    /// <summary>按两段三十二字节比较生成差异位图，尾部和无向量支持的环境逐字节处理。</summary>
    private static ulong Differences(byte[] basis, ReadOnlySpan<byte> value, int offset)
    {
        var count = Math.Min(64, value.Length - offset);
        if (count == 64 && Vector256.IsHardwareAccelerated)
        {
            ref readonly var first = ref value[offset];
            ref var baseline = ref basis[offset];
            var low = Vector256.Equals(Vector256.LoadUnsafe(in first), Vector256.LoadUnsafe(ref baseline)).ExtractMostSignificantBits();
            var high = Vector256.Equals(Vector256.LoadUnsafe(in first, 32), Vector256.LoadUnsafe(ref baseline, 32)).ExtractMostSignificantBits();
            return ~((ulong)high << 32 | low);
        }
        ulong mask = 0;
        for (var index = 0; index < count; index++)
            if (basis[offset + index] != value[offset + index]) mask |= 1UL << index;
        return mask;
    }

    /// <summary>完整复制私有基准后覆盖已标记位置，目标属于公开调用者或本次同步解码租约。</summary>
    internal void CopyTo(Span<byte> destination)
    {
        _basis.AsSpan().CopyTo(destination);
        var read = 0;
        for (var group = 0; group < Masks.Length; group++)
        {
            var mask = Masks[group];
            while (mask != 0)
            {
                destination[group * 64 + BitOperations.TrailingZeroCount(mask)] = _changes[read++];
                mask &= mask - 1;
            }
        }
    }
}
