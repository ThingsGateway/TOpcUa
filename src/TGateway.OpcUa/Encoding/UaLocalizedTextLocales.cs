using System;
using System.Threading;

namespace TGateway.OpcUa;

/// <summary>为短 ASCII 语言标记分配稳定编号；槽位只发布一次，已返回的本地化值不会因后续输入改变。</summary>
internal sealed class UaLocalizedTextLocales
{
    /// <summary>语言元数据的总容量固定，表满或碰撞超限时继续使用普通本地化值。</summary>
    private const int Capacity = 512;

    /// <summary>限制单次查找成本，禁止因远端提供大量不同语言而退化为全表扫描。</summary>
    private const int MaximumProbes = 4;

    /// <summary>仅短语言标记参与紧凑存储，较长值的读取和编码合同保持不变。</summary>
    private const int MaximumLocaleLength = 32;

    /// <summary>零表示缺失语言，一表示显式空语言，其余编号对应不会覆盖的槽位。</summary>
    private const int FirstLocaleToken = 2;

    /// <summary>完整字段仍按序数比较，散列只负责选择固定槽位。</summary>
    private const uint HashOffset = 2166136261, HashPrime = 16777619;

    /// <summary>首次处理带语言的紧凑值时建立共享表，仅保存语言，不保存正文、输入帧或连接。</summary>
    internal static readonly UaLocalizedTextLocales Shared = new();

    /// <summary>只发布不可变字符串引用，永久编号最多保留固定数量的短语言标记。</summary>
    private readonly string?[] _locales = new string?[Capacity];

    /// <summary>匹配现有编号或原子发布新语言；失败时调用方保留原始结构与完整字段。</summary>
    internal bool TryGetToken(string locale, out int token)
    {
        token = 0;
        if (locale.Length == 0)
        {
            token = FirstLocaleToken - 1;
            return true;
        }
        if (locale.Length > MaximumLocaleLength) return false;
        uint hash = HashOffset;
        foreach (var character in locale)
        {
            if (character > sbyte.MaxValue) return false;
            hash = unchecked((hash ^ character) * HashPrime);
        }
        for (var probe = 0; probe < MaximumProbes; probe++)
        {
            var slot = (int)((hash + (uint)probe) & (Capacity - 1));
            var stored = Volatile.Read(ref _locales[slot]);
            if (stored == null) stored = Interlocked.CompareExchange(ref _locales[slot], locale, null) ?? locale;
            if (!string.Equals(stored, locale, StringComparison.Ordinal)) continue;
            token = slot + FirstLocaleToken;
            return true;
        }
        return false;
    }

    /// <summary>只查找已经发布的语言，解码命中后仍由外层执行原有长度与分配配额检查。</summary>
    internal string? Find(ReadOnlySpan<byte> bytes, out int token)
    {
        token = -1;
        if (bytes.IsEmpty)
        {
            token = FirstLocaleToken - 1;
            return string.Empty;
        }
        if (bytes.Length > MaximumLocaleLength) return null;
        uint hash = HashOffset;
        foreach (var value in bytes)
        {
            if (value > sbyte.MaxValue) return null;
            hash = unchecked((hash ^ value) * HashPrime);
        }
        for (var probe = 0; probe < MaximumProbes; probe++)
        {
            var slot = (int)((hash + (uint)probe) & (Capacity - 1));
            var stored = Volatile.Read(ref _locales[slot]);
            if (stored == null) return null;
            if (UaBinaryReader.MatchesText(bytes, stored))
            {
                token = slot + FirstLocaleToken;
                return stored;
            }
        }
        return null;
    }

    /// <summary>只有成功取得的稳定编号进入 Variant；空语言与缺失语言始终分别还原。</summary>
    internal string GetLocale(int token) => token == FirstLocaleToken - 1 ? string.Empty : _locales[token - FirstLocaleToken]!;
}
