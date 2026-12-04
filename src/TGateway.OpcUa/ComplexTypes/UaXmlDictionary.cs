using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace TGateway.OpcUa;

/// <summary>
/// 一次会话目录中读取的 XML 字典与描述节点绑定，正文和名称映射在返回后保持独立。
/// </summary>
public sealed class UaXmlDictionary
{
    /// <summary>
    /// 完整绑定在发布前复制，未知或重复描述名不影响其他字典。
    /// </summary>
    internal UaXmlDictionary(UaNodeId dictionaryId, UaXmlTypeDictionary schema, Dictionary<UaNodeId, string> descriptions)
    {
        DictionaryId = dictionaryId;
        Schema = schema;
        Descriptions = new ReadOnlyDictionary<UaNodeId, string>(new Dictionary<UaNodeId, string>(descriptions));
    }

    /// <summary>
    /// 服务器中发布 ByteString 正文的字典变量节点。
    /// </summary>
    public UaNodeId DictionaryId { get; }

    /// <summary>
    /// 有界读取的不可变 XSD 声明，不包含已编译 schema 或动态 CLR 类型。
    /// </summary>
    public UaXmlTypeDictionary Schema { get; }

    /// <summary>
    /// HasComponent 描述节点到实际 XSD 元素或类型名的只读映射。
    /// </summary>
    public ReadOnlyDictionary<UaNodeId, string> Descriptions { get; }

    /// <summary>
    /// 只有当前字典公布的描述节点可以查询到正文，未知节点返回 null。
    /// </summary>
    public byte[]? GetSchema(UaNodeId descriptionId) => Descriptions.TryGetValue(descriptionId, out var name) ? Schema.GetSchema(name) : null;
}
