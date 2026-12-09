namespace TGateway.OpcUa;

/// <summary>在当前消息内复用四个带语言的本地化标量载体，返回值仅共享不可变字段。</summary>
internal struct UaLocalizedVariantCache
{
    /// <summary>固定容量覆盖少量事件文本轮转，唯一值不会留下无界引用。</summary>
    private const int Capacity = 4;

    /// <summary>第一个近期本地化值，首次返回紧凑存储，重复时才保留共享装箱。</summary>
    private UaLocalizedVariantCacheEntry _first;

    /// <summary>第二个近期本地化值，重复后保留共享装箱。</summary>
    private UaLocalizedVariantCacheEntry _second;

    /// <summary>第三个近期本地化值，重复后保留共享装箱。</summary>
    private UaLocalizedVariantCacheEntry _third;

    /// <summary>第四个近期本地化值，重复后保留共享装箱。</summary>
    private UaLocalizedVariantCacheEntry _fourth;

    /// <summary>新载体仅覆盖一个字段，命中不写入任何缓存引用。</summary>
    private int _next;

    /// <summary>唯一值优先使用紧凑存储，重复值只装箱一次，保留通用对象消费的复用收益。</summary>
    internal UaVariant GetOrCreate(UaLocalizedText value, int localeToken)
    {
        if (value.Locale == null) return UaVariant.FromCompactLocalizedText(value.Text, 0);
        if (TryReuse(ref _first, value, out var first)) return first;
        if (TryReuse(ref _second, value, out var second)) return second;
        if (TryReuse(ref _third, value, out var third)) return third;
        if (TryReuse(ref _fourth, value, out var fourth)) return fourth;
        var created = localeToken >= 0 ? UaVariant.FromCompactLocalizedText(value.Text, localeToken)
            : new UaVariant(UaBuiltInType.LocalizedText, value);
        var entry = new UaLocalizedVariantCacheEntry { Value = value, Boxed = created.HasCompactLocalizedText ? null : created.Value };
        switch (_next)
        {
            case 0: _first = entry; break;
            case 1: _second = entry; break;
            case 2: _third = entry; break;
            default: _fourth = entry; break;
        }
        _next = (_next + 1) & (Capacity - 1);
        return created;
    }

    /// <summary>仅复用同一消息已经拥有的正文与语言引用，重复后固定共享装箱而不再逐次生成。</summary>
    private static bool TryReuse(ref UaLocalizedVariantCacheEntry entry, UaLocalizedText value, out UaVariant result)
    {
        if (ReferenceEquals(entry.Value.Text, value.Text) && ReferenceEquals(entry.Value.Locale, value.Locale))
        {
            entry.Boxed ??= value;
            result = new UaVariant(UaBuiltInType.LocalizedText, entry.Boxed);
            return true;
        }
        result = default;
        return false;
    }
}

/// <summary>在当前消息内保留原始只读字段及可选装箱，唯一值不会预先创建装箱对象。</summary>
internal struct UaLocalizedVariantCacheEntry
{
    /// <summary>用于直接比较的两个字段，避免命中检查重复还原 Variant 和语言编号。</summary>
    internal UaLocalizedText Value;

    /// <summary>重复值首次物化后复用同一对象，淘汰条目时同时解除引用。</summary>
    internal object? Boxed;
}
