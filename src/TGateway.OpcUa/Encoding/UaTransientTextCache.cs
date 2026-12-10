using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Threading;

namespace TGateway.OpcUa;

/// <summary>相邻独立读取器短暂共享文本，静态入口只弱引用整表，活动读取器结束后可由GC整体回收。</summary>
internal sealed class UaTransientTextCache
{
    /// <summary>全进程仅共享固定槽位，文本长度和候选数同时受限。</summary>
    private const int Capacity = 512;

    /// <summary>按三十二槽一页分配，只有少量短文本的读取器无需建立整张表。</summary>
    private const int PageSize = 32;

    /// <summary>短名称和事件消息可复用，较长正文直接交付独立字符串。</summary>
    internal const int MaximumByteLength = 64;

    /// <summary>连续未命中后当前消息停止共享查找，稳定工作集在后续消息重新探测。</summary>
    internal const int MaximumConsecutiveMisses = 8;

    /// <summary>最多检查两个候选，满槽时替换首槽，不按容量扫描。</summary>
    private const int MaximumProbes = 2;

    /// <summary>静态弱根不会延长整张表的寿命，当前同步读取器持有自己的活动引用。</summary>
    private static readonly WeakReference<UaTransientTextCache> Shared = new(null!);

    /// <summary>仅协调整表首次发布，逐字段读取不取得全局锁。</summary>
    private static readonly object Gate = new();

    /// <summary>页在首次写入时发布，整表仍由原弱根管理，最多保留五百一十二个短文本。</summary>
    private readonly string?[]?[] _pages = new string?[Capacity / PageSize][];

    /// <summary>读取器首次需要短文本时取得当前表；若上一张已回收则发布新表。</summary>
    internal static UaTransientTextCache GetCurrent()
    {
        if (Shared.TryGetTarget(out var current)) return current;
        lock (Gate)
        {
            if (Shared.TryGetTarget(out current)) return current;
            current = new UaTransientTextCache();
            Shared.SetTarget(current);
            return current;
        }
    }

    /// <summary>完整匹配才能复用；未命中严格解码后发布，非法输入不能污染候选。</summary>
    internal string Read(ReadOnlySpan<byte> bytes, Encoding encoding, ref int consecutiveMisses)
    {
        if (bytes.Length > MaximumByteLength) return encoding.GetString(bytes);
        var slot = (int)(Hash(bytes) & (Capacity - 1));
        var available = slot;
        for (var probe = 0; probe < MaximumProbes; probe++)
        {
            var candidate = (slot + probe) & (Capacity - 1);
            var page = Volatile.Read(ref _pages[candidate / PageSize]);
            var text = page == null ? null : Volatile.Read(ref page[candidate % PageSize]);
            if (text == null) available = candidate;
            else if (UaBinaryReader.MatchesText(bytes, text))
            {
                consecutiveMisses = 0;
                return text;
            }
        }
        consecutiveMisses++;
        var decoded = encoding.GetString(bytes);
        ref var target = ref _pages[available / PageSize];
        var destination = Volatile.Read(ref target);
        if (destination == null)
        {
            var created = new string?[PageSize];
            destination = Interlocked.CompareExchange(ref target, created, null) ?? created;
        }
        Volatile.Write(ref destination[available % PageSize], decoded);
        return decoded;
    }

    /// <summary>按整数块计算候选位置，CRC仅用于固定探测定位，完整文本比较仍决定是否命中。</summary>
    private static uint Hash(ReadOnlySpan<byte> bytes)
    {
        var hash = (uint)bytes.Length;
        while (bytes.Length >= sizeof(ulong))
        {
            hash = BitOperations.Crc32C(hash, BinaryPrimitives.ReadUInt64LittleEndian(bytes));
            bytes = bytes[sizeof(ulong)..];
        }
        if (bytes.Length >= sizeof(uint))
        {
            hash = BitOperations.Crc32C(hash, BinaryPrimitives.ReadUInt32LittleEndian(bytes));
            bytes = bytes[sizeof(uint)..];
        }
        if (bytes.Length >= sizeof(ushort))
        {
            hash = BitOperations.Crc32C(hash, BinaryPrimitives.ReadUInt16LittleEndian(bytes));
            bytes = bytes[sizeof(ushort)..];
        }
        if (!bytes.IsEmpty) hash = BitOperations.Crc32C(hash, bytes[0]);
        return hash;
    }
}
