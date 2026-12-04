namespace TGateway.OpcUa;

/// <summary>
/// 保存服务诊断的索引存在位与嵌套诊断，解码深度受统一配额限制。
/// </summary>
public sealed class UaDiagnosticInfo
{
    /// <summary>
    /// 符号标识在响应 StringTable 中的索引。
    /// </summary>
    public int? SymbolicId { get; init; }

    /// <summary>
    /// 命名空间 URI 在响应 StringTable 中的索引。
    /// </summary>
    public int? NamespaceUri { get; init; }

    /// <summary>
    /// 本地化文本在响应 StringTable 中的索引。
    /// </summary>
    public int? LocalizedText { get; init; }

    /// <summary>
    /// 语言标签在响应 StringTable 中的索引。
    /// </summary>
    public int? Locale { get; init; }

    /// <summary>
    /// 服务端提供的可空补充说明。
    /// </summary>
    public string? AdditionalInfo { get; init; }

    /// <summary>
    /// 内层错误状态，不存在时不编码。
    /// </summary>
    public uint? InnerStatusCode { get; init; }

    /// <summary>
    /// 内层诊断，禁止无界递归。
    /// </summary>
    public UaDiagnosticInfo? InnerDiagnosticInfo { get; init; }
}
