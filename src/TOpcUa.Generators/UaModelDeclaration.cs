using System.Linq;
using System.Xml.Linq;

using Microsoft.CodeAnalysis.CSharp;

namespace TOpcUa.Generators;

/// <summary>校验协议模型的 XML 声明正文和用于生成 C# 成员的名称。</summary>
internal static class UaModelDeclaration
{
    /// <summary>声明名称必须是普通、未转义的 C# 标识符。</summary>
    internal static bool IsIdentifier(string? name) => !string.IsNullOrEmpty(name) && name![0] != '@'
        && SyntaxFacts.IsValidIdentifier(name) && SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None;

    /// <summary>检测元素自身的非空正文，子元素由各模型的解析器校验。</summary>
    internal static bool HasText(XElement element) => element.Nodes().OfType<XText>().Any(static text => !string.IsNullOrWhiteSpace(text.Value));
}
