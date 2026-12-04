namespace TGateway.OpcUa;

/// <summary>
/// 命名空间限定的节点名称，名称为空与空字符串分别保留。
/// </summary>
public readonly record struct UaQualifiedName(ushort NamespaceIndex, string? Name);

/// <summary>
/// 保留文本与语言标签各自的存在状态。
/// </summary>
public readonly record struct UaLocalizedText(string? Text, string? Locale = null);

/// <summary>
/// 使用 URI 时在线编码中的命名空间索引归零，服务器索引单独保留。
/// </summary>
public readonly record struct UaExpandedNodeId(UaNodeId NodeId, string? NamespaceUri = null, uint ServerIndex = 0);

/// <summary>
/// 原样保留扩展正文，None/Binary/XML可进入Binary线格式，Json仅保存文本专有的未知完整对象。
/// </summary>
public readonly record struct UaExtensionObject(UaNodeId EncodingId, byte Encoding = 0, byte[]? Body = null);

