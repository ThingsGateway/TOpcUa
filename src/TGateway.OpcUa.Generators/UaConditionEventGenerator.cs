using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace TGateway.OpcUa.Generators;

/// <summary>把客户端条件事件选择合同编译为固定索引和独占过滤子句，避免运行时查找或拆解字段路径。</summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaConditionEventGenerator : IIncrementalGenerator
{
    /// <summary>选择顺序或字段合同无效时拒绝整份布局，不能留下解析器误用的部分索引。</summary>
    private static readonly DiagnosticDescriptor InvalidSchema = new("TGUA055", "Invalid UA condition event schema", "{0}", "Protocol", DiagnosticSeverity.Error, true);

    /// <summary>只有事件选择声明变化才重建布局，重复输入仍统一判为错误。</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var schemas = context.AdditionalTextsProvider.Where(file => string.Equals(Path.GetFileName(file.Path), "ConditionEvents.xml", StringComparison.OrdinalIgnoreCase))
            .Select((file, cancellation) => file.GetText(cancellation)?.ToString() ?? string.Empty).Collect();
        context.RegisterSourceOutput(schemas, static (output, texts) => Generate(output, texts));
    }

    /// <summary>先验证全部列再提交源代码，恶意名称、重复目标及外部实体都不能进入编译输出。</summary>
    private static void Generate(SourceProductionContext output, ImmutableArray<string> texts)
    {
        if (texts.IsEmpty) return;
        try
        {
            if (texts.Length != 1) throw new InvalidOperationException("Exactly one ConditionEvents.xml declaration is allowed.");
            using var source = new StringReader(texts[0]);
            using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            if (root.Name != "ConditionEvents" || root.HasAttributes || !root.HasElements || HasText(root) || root.Elements().Count() > 64)
                throw new InvalidOperationException("Expected a bounded nonempty ConditionEvents declaration.");
            var indices = new StringBuilder();
            var clauses = new StringBuilder();
            var names = new HashSet<string>(StringComparer.Ordinal) { "Count", "CreateClauses" };
            var paths = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var column in root.Elements())
            {
                output.CancellationToken.ThrowIfCancellationRequested();
                if (column.Name != "Column" || column.HasElements || HasText(column) || column.Attributes().Count() != 5)
                    throw new InvalidOperationException("A condition event column has invalid metadata.");
                var name = Identifier((string?)column.Attribute("Name"));
                var owner = Identifier((string?)column.Attribute("Owner"));
                var attribute = Identifier((string?)column.Attribute("Attribute"));
                var type = Identifier((string?)column.Attribute("Type"));
                var path = (string?)column.Attribute("Path") ?? throw new InvalidOperationException("An event path must be explicit.");
                if (!names.Add(name) || !paths.Add(owner + ":" + attribute + ":" + path)
                    || owner is not ("BaseEventType" or "ConditionType" or "AcknowledgeableConditionType" or "AlarmConditionType")
                    || attribute is not ("Value" or "NodeId") || type is not ("NodeId" or "ByteString" or "Boolean" or "UInt16" or "LocalizedText" or "DateTime" or "StatusCode")
                    || attribute == "NodeId" && (path.Length != 0 || type != "NodeId" || owner != "ConditionType")
                    || attribute == "Value" && path.Length == 0 || index == 0 && (name != "EventType" || owner != "BaseEventType" || path != "EventType" || attribute != "Value" || type != "NodeId"))
                    throw new InvalidOperationException("A condition event column identity, owner, or shape is invalid.");
                var segments = path.Length == 0 ? Array.Empty<string>() : path.Split('/');
                if (segments.Length > 8) throw new InvalidOperationException("A condition event path exceeds the nesting limit.");
                foreach (var segment in segments) _ = Identifier(segment);
                indices.Append("    /// <summary>固定选择列：").Append(name).Append("。</summary>\n    internal const int ").Append(name).Append(" = ").Append(index++).Append(";\n");
                clauses.Append("        new() { TypeDefinitionId = UaNodeIds.").Append(owner).Append(", AttributeId = UaAttributeIds.").Append(attribute)
                    .Append(", BrowsePath = new UaQualifiedName[] { ");
                foreach (var segment in segments) clauses.Append("new(0, \"").Append(segment).Append("\"), ");
                clauses.Append("} },\n");
            }
            var generated = new StringBuilder("using TGateway.OpcUa.Protocol;\nnamespace TGateway.OpcUa;\n\n/// <summary>条件缓存固定事件布局，所有索引与过滤选择由同一声明生成。</summary>\ninternal static class UaConditionEventLayout\n{\n")
                .Append(indices).Append("    /// <summary>完整选择结果的准确列数。</summary>\n    internal const int Count = ").Append(index)
                .Append(";\n    /// <summary>每次请求返回独占子句和路径，外部修改不能污染其他订阅。</summary>\n    internal static SimpleAttributeOperand[] CreateClauses() => new SimpleAttributeOperand[]\n    {\n")
                .Append(clauses).Append("    };\n}\n");
            output.AddSource("UaConditionEventLayout.g.cs", SourceText.From(generated.ToString(), Encoding.UTF8));
        }
        catch (Exception exception) when (exception is XmlException or InvalidOperationException or ArgumentException)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, exception.Message));
        }
    }

    /// <summary>所有嵌入源码的名称只能是普通非关键字标识符，XML转义不等于C#安全标识符。</summary>
    private static string Identifier(string? value)
    {
        if (string.IsNullOrEmpty(value) || value![0] == '@' || !SyntaxFacts.IsValidIdentifier(value) || SyntaxFacts.GetKeywordKind(value) != SyntaxKind.None)
            throw new InvalidOperationException("A condition event declaration contains an invalid identifier.");
        return value!;
    }

    /// <summary>拼错或注入的正文不能被XML解析器静默忽略。</summary>
    private static bool HasText(XElement element) => element.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value));
}
