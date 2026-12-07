using System.Text;

namespace TGateway.OpcUa;

/// <summary>
/// 检查业务产生的变长 Binary 字段，不创建编码正文；类型和递归深度由上层静态验证。
/// </summary>
internal static class UaBinaryFieldValidation
{
    /// <summary>
    /// 与线上编码保持相同的严格 UTF-8 语义，不用替换字符掩盖孤立代理项。
    /// </summary>
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>
    /// 按实际 UTF-8 字节数检查文本，空引用和空字符串均合法且不分配临时数组。
    /// </summary>
    internal static bool IsValid(string? value, UaEncodingLimits limits)
    {
        return TryGetStringLength(value, limits, out _);
    }

    /// <summary>
    /// 共用严格 UTF-8 字节长度事实，容量预检与业务值验证使用相同的字段配额。
    /// </summary>
    internal static bool TryGetStringLength(string? value, UaEncodingLimits limits, out int length)
    {
        length = 0;
        if (value == null)
        {
            return true;
        }

        if (value.Length > limits.MaxByteStringLength)
        {
            return false;
        }

        try
        {
            length = Utf8.GetByteCount(value);
            return length <= limits.MaxByteStringLength;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>
    /// 二进制字段保持原始所有权，仅检查长度，不为验证复制载荷。
    /// </summary>
    internal static bool IsValid(byte[]? value, UaEncodingLimits limits)
    {
        return value == null || value.Length <= limits.MaxByteStringLength;
    }

    /// <summary>
    /// 字符串与不透明节点标识遵守相同字段预算，数值和 GUID 不需要遍历。
    /// </summary>
    internal static bool IsValid(UaNodeId value, UaEncodingLimits limits)
    {
        return value.Kind switch
        {
            0 or 2 => true,
            1 => IsValid(value.StringIdentifier, limits),
            3 => value.OpaqueIdentifier.Length <= limits.MaxByteStringLength,
            _ => false
        };
    }

    /// <summary>
    /// 扩展节点的 URI 和节点标识分别遵守字段预算。
    /// </summary>
    internal static bool IsValid(UaExpandedNodeId value, UaEncodingLimits limits)
    {
        return IsValid(value.NodeId, limits) && IsValid(value.NamespaceUri, limits);
    }

    /// <summary>
    /// 限定名称中的文本使用实际编码字节数，命名空间索引不影响长度。
    /// </summary>
    internal static bool IsValid(UaQualifiedName value, UaEncodingLimits limits)
    {
        return IsValid(value.Name, limits);
    }

    /// <summary>
    /// 本地化文本的语言标签与正文均可能来自业务，必须分别检查。
    /// </summary>
    internal static bool IsValid(UaLocalizedText value, UaEncodingLimits limits)
    {
        return IsValid(value.Text, limits) && IsValid(value.Locale, limits);
    }

    /// <summary>
    /// 未知扩展正文仍按原样保留，编码身份与不透明载荷不能突破字段配额。
    /// </summary>
    internal static bool IsValid(UaExtensionObject value, UaEncodingLimits limits)
    {
        return IsValid(value.EncodingId, limits) && IsValid(value.Body, limits);
    }
}
