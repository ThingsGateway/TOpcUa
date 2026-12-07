using System;
using System.Buffers;
using System.Text;
using System.Threading;

namespace TGateway.OpcUa;

/// <summary>客户端复用短端点元数据；固定槽位只保留不可变文本，不保存接收帧或认证正文。</summary>
internal sealed class UaMetadataTextCache : IDisposable
{
    /// <summary>固定槽位限制保留量，容量不随远端内容增长。</summary>
    private const int SlotCount = 64;

    /// <summary>少量邻接探测容纳常见端点字段碰撞，查找成本不随缓存大小增长。</summary>
    private const int MaximumProbes = 4;

    /// <summary>短元数据按UTF-8字节限长，含字符串对象及槽位的最大保留量小于三十五KiB。</summary>
    private const int MaximumTextBytes = 256;

    /// <summary>FNV-1a仅选择槽位，严格的完整内容比较决定是否命中。</summary>
    private const uint HashOffset = 2166136261, HashPrime = 16777619;

    /// <summary>首次有效元数据才创建槽位；空数组标识永久释放，迟到解码不能重新发布缓存。</summary>
    private string?[]? _texts;

    /// <summary>并行解码只原子替换字符串引用，碰撞最多降低命中率，输入始终逐字节核对。</summary>
    internal string Read(ReadOnlySpan<byte> bytes, Encoding encoding)
    {
        var texts = Volatile.Read(ref _texts);
        if (bytes.IsEmpty) return string.Empty;
        if (bytes.Length > MaximumTextBytes || texts is { Length: 0 }) return encoding.GetString(bytes);
        uint hash = HashOffset;
        foreach (var value in bytes) hash = unchecked((hash ^ value) * HashPrime);
        var slot = (int)(hash & (SlotCount - 1));
        if (texts != null)
        {
            for (var probe = 0; probe < MaximumProbes; probe++)
            {
                var cached = Volatile.Read(ref texts[(slot + probe) & (SlotCount - 1)]);
                if (cached != null && UaBinaryReader.MatchesText(bytes, cached)) return cached;
            }
        }
        var decoded = encoding.GetString(bytes);
        if (texts == null)
        {
            var created = new string?[SlotCount];
            texts = Interlocked.CompareExchange(ref _texts, created, null) ?? created;
            if (texts.Length == 0) return decoded;
        }
        for (var probe = 0; probe < MaximumProbes; probe++)
        {
            var candidate = (slot + probe) & (SlotCount - 1);
            if (Interlocked.CompareExchange(ref texts[candidate], decoded, null) == null) return decoded;
        }
        Volatile.Write(ref texts[slot], decoded);
        return decoded;
    }

    /// <summary>跨段短文本使用有固定上限的栈缓冲；长文本继续由严格编码器直接处理序列。</summary>
    internal string Read(in ReadOnlySequence<byte> bytes, Encoding encoding)
    {
        if (bytes.Length > MaximumTextBytes) return encoding.GetString(bytes);
        Span<byte> buffer = stackalloc byte[(int)bytes.Length];
        bytes.CopyTo(buffer);
        return Read(buffer, encoding);
    }

    /// <summary>释放全部缓存引用，已交付字符串及正在解码的局部引用保持有效。</summary>
    public void Dispose() => Interlocked.Exchange(ref _texts, Array.Empty<string>());
}
