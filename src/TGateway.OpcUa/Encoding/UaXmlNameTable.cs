using System;
using System.Xml;

namespace TGateway.OpcUa;

/// <summary>
/// 标准词法名称复用编译期目录，外来名称只在当前 XML 读取器内保持原子化。
/// </summary>
internal sealed class UaXmlNameTable : XmlNameTable
{
    /// <summary>
    /// 未知字段、前缀及业务命名空间按消息隔离，标准文档不会创建该目录。
    /// </summary>
    private NameTable? _additional;

    /// <summary>
    /// 已知名称返回固定实例，未知字符串遵循当前消息的原子化身份。
    /// </summary>
    public override string Add(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return UaXmlKnownNames.Get(value.AsSpan()) ?? (_additional ??= new NameTable()).Add(value);
    }

    /// <summary>
    /// 已知字符片段直接匹配标准名称，只有首次出现的外来名称需要取得文本所有权。
    /// </summary>
    public override string Add(char[] key, int start, int len)
    {
        ArgumentNullException.ThrowIfNull(key);
        return UaXmlKnownNames.Get(key.AsSpan(start, len)) ?? (_additional ??= new NameTable()).Add(key, start, len);
    }

    /// <summary>
    /// 查找不创建外来目录，未登记名称保持 XML 名称表的缺失语义。
    /// </summary>
    public override string? Get(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return UaXmlKnownNames.Get(value.AsSpan()) ?? _additional?.Get(value);
    }

    /// <summary>
    /// 词法器查询字符片段时不创建中间字符串，也不跨消息保留未知内容。
    /// </summary>
    public override string? Get(char[] key, int start, int len)
    {
        ArgumentNullException.ThrowIfNull(key);
        return UaXmlKnownNames.Get(key.AsSpan(start, len)) ?? _additional?.Get(key, start, len);
    }
}
