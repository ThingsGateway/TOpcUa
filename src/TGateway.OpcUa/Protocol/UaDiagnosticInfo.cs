namespace TGateway.OpcUa;

/// <summary>
/// 保存服务诊断的索引存在位与嵌套诊断，解码深度受统一配额限制。
/// </summary>
public sealed class UaDiagnosticInfo
{
    /// <summary>五个数值字段共用存在位，完整 Int32 和 UInt32 数值均可独立保存。</summary>
    private const byte SymbolicIdFlag = 1 << 0, NamespaceUriFlag = 1 << 1,
        LocalizedTextFlag = 1 << 2, LocaleFlag = 1 << 3, InnerStatusCodeFlag = 1 << 4;

    /// <summary>只记录数值字段是否存在，零值及负索引不作为缺失哨兵。</summary>
    private byte _presence;

    /// <summary>符号索引的原始有符号值，存在状态由共享标记保存。</summary>
    private int _symbolicId;

    /// <summary>命名空间索引的原始值。</summary>
    private int _namespaceUri;

    /// <summary>本地化文本索引的原始值。</summary>
    private int _localizedText;

    /// <summary>语言索引的原始值。</summary>
    private int _locale;

    /// <summary>完整内部状态位，Good 也可作为明确存在的值。</summary>
    private uint _innerStatusCode;

    /// <summary>
    /// 符号标识在响应 StringTable 中的索引。
    /// </summary>
    public int? SymbolicId
    {
        get => (_presence & SymbolicIdFlag) != 0 ? _symbolicId : null;
        init
        {
            _symbolicId = value.GetValueOrDefault();
            SetPresence(SymbolicIdFlag, value.HasValue);
        }
    }

    /// <summary>
    /// 命名空间 URI 在响应 StringTable 中的索引。
    /// </summary>
    public int? NamespaceUri
    {
        get => (_presence & NamespaceUriFlag) != 0 ? _namespaceUri : null;
        init
        {
            _namespaceUri = value.GetValueOrDefault();
            SetPresence(NamespaceUriFlag, value.HasValue);
        }
    }

    /// <summary>
    /// 本地化文本在响应 StringTable 中的索引。
    /// </summary>
    public int? LocalizedText
    {
        get => (_presence & LocalizedTextFlag) != 0 ? _localizedText : null;
        init
        {
            _localizedText = value.GetValueOrDefault();
            SetPresence(LocalizedTextFlag, value.HasValue);
        }
    }

    /// <summary>
    /// 语言标签在响应 StringTable 中的索引。
    /// </summary>
    public int? Locale
    {
        get => (_presence & LocaleFlag) != 0 ? _locale : null;
        init
        {
            _locale = value.GetValueOrDefault();
            SetPresence(LocaleFlag, value.HasValue);
        }
    }

    /// <summary>
    /// 服务端提供的可空补充说明。
    /// </summary>
    public string? AdditionalInfo { get; init; }

    /// <summary>
    /// 内层错误状态，不存在时不编码。
    /// </summary>
    public uint? InnerStatusCode
    {
        get => (_presence & InnerStatusCodeFlag) != 0 ? _innerStatusCode : null;
        init
        {
            _innerStatusCode = value.GetValueOrDefault();
            SetPresence(InnerStatusCodeFlag, value.HasValue);
        }
    }

    /// <summary>
    /// 内层诊断，禁止无界递归。
    /// </summary>
    public UaDiagnosticInfo? InnerDiagnosticInfo { get; init; }

    /// <summary>初始化单个数值字段时只调整其存在位，其他字段的状态保持独立。</summary>
    private void SetPresence(byte flag, bool present)
    {
        if (present)
            _presence |= flag;
        else
            _presence &= (byte)~flag;
    }
}
