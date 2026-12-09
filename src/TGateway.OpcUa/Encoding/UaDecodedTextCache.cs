using System;
using System.Buffers;
using System.Text;
using System.Threading;

namespace TGateway.OpcUa;

/// <summary>
/// 复用同一解码作用域的短文本，槽位和保留字节均有上限；并发读取可显式启用同步。
/// </summary>
internal sealed class UaDecodedTextCache : IDisposable
{
    /// <summary>小连接从少量槽位开始，仅随实际短身份数量增长。</summary>
    private const int InitialSlotCount = 64;
    /// <summary>低装载率下保留常见批量地址，槽位总数不随外部身份无界增长。</summary>
    private const int MaximumSlotCount = 4096;
    /// <summary>只复用短节点身份，长正文由当前请求拥有。</summary>
    private const int MaximumTextBytes = 128;
    /// <summary>估算文本对象和终止符后的累计保留上限，超出时整体释放原代文本。</summary>
    private const int MaximumRetainedBytes = 128 * 1024;
    /// <summary>单次查找探测次数固定，冲突不能产生按缓存规模线性扫描。</summary>
    private const int MaximumProbes = 16;
    /// <summary>至少观察一个批量读取窗口，再判断已满缓存是否长期没有复用。</summary>
    private const int MinimumTrialReads = 1024;
    /// <summary>低复用输入暂时直接解码；有限窗口结束后重新观察，允许后续固定输入恢复命中。</summary>
    private const int BypassReads = 8192;
    /// <summary>FNV-1a按协议字节计算桶位置，完整文本比较负责处理散列冲突。</summary>
    private const uint HashOffset = 2166136261, HashPrime = 16777619;
    /// <summary>惰性创建的有界槽位只保存不可变文本，不引用接收帧。</summary>
    private string?[]? _texts;
    /// <summary>字节散列先排除不相等候选，避免多数请求进入UTF解码比较。</summary>
    private uint[]? _hashes;
    /// <summary>包含对象头和对齐估算的文本保留量，槽位数组本身独立固定。</summary>
    private int _retainedBytes;
    /// <summary>已占槽位数决定扩容，重复地址不会触发预分配。</summary>
    private int _count;
    /// <summary>连续未命中计数在判断阈值处饱和，任意完整命中均重新开始观察。</summary>
    private int _misses;
    /// <summary>跳过无效查找的剩余短文本数，仍由严格编码器验证每个输入。</summary>
    private int _bypassRemaining;

    /// <summary>客户端的并发响应共享同一缓存；服务端串行接收不创建同步对象。</summary>
    private readonly object? _gate;

    /// <summary>释放后的迟到解码只生成自己的字符串，不能重新保留远端身份。</summary>
    private bool _disposed;

    /// <summary>延后解码正文只借用缓存的弱引用，保留响应不会延长整个会话文本表的寿命。</summary>
    private WeakReference<UaDecodedTextCache>? _reference;

    /// <summary>串行接收使用无锁缓存，容量只随短节点身份数量增长。</summary>
    internal UaDecodedTextCache()
    {
    }

    /// <summary>并发响应开启互斥，完整查找和扩容在同一边界提交。</summary>
    internal UaDecodedTextCache(bool concurrent)
    {
        if (concurrent) _gate = new();
    }

    /// <summary>同一作用域的扩展正文共享一个弱引用；并行首次访问只发布一个稳定引用。</summary>
    internal WeakReference<UaDecodedTextCache> Reference
    {
        get
        {
            var reference = Volatile.Read(ref _reference);
            if (reference != null) return reference;
            var created = new WeakReference<UaDecodedTextCache>(this);
            return Interlocked.CompareExchange(ref _reference, created, null) ?? created;
        }
    }

    /// <summary>
    /// 缓存命中时复用经过严格UTF校验的字符串；未命中仍由调用方提供的严格编码器解码。
    /// </summary>
    internal string Read(ReadOnlySpan<byte> bytes, Encoding encoding)
    {
        if (bytes.IsEmpty) return string.Empty;
        if (bytes.Length > MaximumTextBytes) return encoding.GetString(bytes);
        if (_gate == null) return ReadCore(bytes, encoding);
        lock (_gate) return ReadCore(bytes, encoding);
    }

    /// <summary>调用方持有并发门或串行接收资格，缓存命中与严格UTF解码保持相同完整字节语义。</summary>
    private string ReadCore(ReadOnlySpan<byte> bytes, Encoding encoding)
    {
        if (_disposed) return encoding.GetString(bytes);
        if (_bypassRemaining > 0)
        {
            _bypassRemaining--;
            return encoding.GetString(bytes);
        }
        uint hash = HashOffset;
        foreach (var value in bytes) hash = unchecked((hash ^ value) * HashPrime);
        _texts ??= new string?[InitialSlotCount];
        _hashes ??= new uint[InitialSlotCount];
        var slot = FindSlot(bytes, hash, out var matched);
        if (matched)
        {
            _misses = 0;
            return _texts[slot]!;
        }
        var decoded = encoding.GetString(bytes);
        if (_misses < MinimumTrialReads) _misses++;
        var retained = RetainedBytes(decoded);
        if (_misses >= MinimumTrialReads && (slot < 0 || retained > MaximumRetainedBytes - _retainedBytes))
        {
            Array.Clear(_texts);
            _retainedBytes = 0;
            _count = 0;
            _bypassRemaining = BypassReads;
            return decoded;
        }
        if (retained > MaximumRetainedBytes - _retainedBytes)
        {
            Array.Clear(_texts);
            _retainedBytes = 0;
            _count = 0;
            slot = (int)(hash & (_texts.Length - 1));
        }
        else if (_count >= _texts.Length / 2 && _texts.Length < MaximumSlotCount)
        {
            Grow();
            slot = FindSlot(bytes, hash, out _);
        }
        if (slot < 0) return decoded;
        _hashes[slot] = hash;
        _texts[slot] = decoded;
        _retainedBytes += retained;
        _count++;
        return decoded;
    }

    /// <summary>跨段短身份最多使用固定长度栈缓冲，长身份直接严格解码且不进入缓存。</summary>
    internal string Read(in ReadOnlySequence<byte> bytes, Encoding encoding)
    {
        if (bytes.Length > MaximumTextBytes) return encoding.GetString(bytes);
        Span<byte> buffer = stackalloc byte[(int)bytes.Length];
        bytes.CopyTo(buffer);
        return Read(buffer, encoding);
    }

    /// <summary>释放时与并发读取共用互斥，已交付不可变文本仍有效，迟到读取不会重新初始化缓存。</summary>
    public void Dispose()
    {
        if (_gate == null) Clear();
        else lock (_gate) Clear();
    }

    /// <summary>仅断开本缓存持有的引用，既有响应模型继续拥有自己的字符串。</summary>
    private void Clear()
    {
        _disposed = true;
        _texts = null;
        _hashes = null;
        _count = 0;
        _retainedBytes = 0;
        _misses = 0;
        _bypassRemaining = 0;
    }

    /// <summary>有限探测区分完整字节命中和可写空槽，冲突饱和时由请求独占新文本。</summary>
    private int FindSlot(ReadOnlySpan<byte> bytes, uint hash, out bool matched)
    {
        var texts = _texts!;
        var slot = (int)(hash & (texts.Length - 1));
        matched = false;
        for (var probe = 0; probe < MaximumProbes; probe++, slot = (slot + 1) & (texts.Length - 1))
        {
            if (texts[slot] is not { } text)
                return slot;
            if (_hashes![slot] == hash && UaBinaryReader.MatchesText(bytes, text))
            {
                matched = true;
                return slot;
            }
        }
        return -1;
    }

    /// <summary>低装载率扩容只搬移已验证字符串，超过固定探测范围的冲突项可以安全淘汰。</summary>
    private void Grow()
    {
        var previousTexts = _texts!;
        var previousHashes = _hashes!;
        var texts = new string?[previousTexts.Length * 2];
        var hashes = new uint[texts.Length];
        _count = 0;
        _retainedBytes = 0;
        for (var index = 0; index < previousTexts.Length; index++)
        {
            if (previousTexts[index] is not { } text) continue;
            var hash = previousHashes[index];
            var slot = (int)(hash & (texts.Length - 1));
            for (var probe = 0; probe < MaximumProbes; probe++, slot = (slot + 1) & (texts.Length - 1))
            {
                if (texts[slot] != null) continue;
                texts[slot] = text;
                hashes[slot] = hash;
                _count++;
                _retainedBytes += RetainedBytes(text);
                break;
            }
        }
        _texts = texts;
        _hashes = hashes;
    }

    /// <summary>文本保留量包含对象头、终止符和八字节对齐，不混用UTF字节长度。</summary>
    private static int RetainedBytes(string text) => (24 + text.Length * sizeof(char) + 7) & -8;
}
