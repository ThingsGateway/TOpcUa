using System;

namespace TGateway.OpcUa;

/// <summary>
/// 命名空间限定的节点名称，名称为空与空字符串分别保留。
/// </summary>
public readonly record struct UaQualifiedName(ushort NamespaceIndex, string? Name);

/// <summary>
/// 保留文本与语言标签各自的存在状态。
/// </summary>
public readonly record struct UaLocalizedText(string? Text, string? Locale = null);

