using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace TGateway.OpcUa.Generators;

/// <summary>
/// 将无DataType编码身份的TCP握手声明生成为静态字段codec，避免运行时反射和伪造标准NodeId。
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaTcpProtocolGenerator : IIncrementalGenerator
{
    /// <summary>
    /// 无效握手声明必须使编译失败，不能生成部分可用的线格式。
    /// </summary>
    private static readonly DiagnosticDescriptor InvalidSchema = new("TGUA050", "Invalid UA TCP schema", "{0}", "Protocol", DiagnosticSeverity.Error, true);

    /// <summary>
    /// 仅在TCP声明文本变化时重新生成；取消由Roslyn负责传播。
    /// </summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var schemas = context.AdditionalTextsProvider
            .Where(file => file.Path.EndsWith("TcpMessages.xml", StringComparison.OrdinalIgnoreCase))
            .Select((file, cancellation) => file.GetText(cancellation)?.ToString() ?? string.Empty);
        context.RegisterSourceOutput(schemas, static (output, text) => Generate(output, text));
    }

    /// <summary>
    /// 整份声明验证成功后一次发布独立类型及直接Binary读写，不向标准类型注册表登记传输消息。
    /// </summary>
    private static void Generate(SourceProductionContext output, string text)
    {
        try
        {
            using var source = new StringReader(text);
            using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            if (root.Name != "TcpMessages" || root.HasAttributes || !root.HasElements)
                throw new InvalidOperationException("Expected a nonempty TcpMessages root.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            var models = new StringBuilder("#nullable enable\nnamespace TGateway.OpcUa;\n\n");
            var codec = new StringBuilder("/// <summary>按TCP声明直接读写字段，调用者负责帧头、配额及状态机。</summary>\ninternal static class UaTcpProtocolCodec\n{\n");
            foreach (var message in root.Elements())
            {
                output.CancellationToken.ThrowIfCancellationRequested();
                var name = Identifier(message, "Name");
                if (message.Name != "Message" || message.Attributes().Count() != 1 || name == "ProtocolCodec" || !names.Add(name) || !message.HasElements)
                    throw new InvalidOperationException("Invalid or duplicate UA TCP message.");
                var fields = new HashSet<string>(StringComparer.Ordinal);
                var write = new StringBuilder();
                var read = new StringBuilder();
                models.Append("/// <summary>TCP ").Append(name).Append(" 的独立字段容器，不属于服务ExtensionObject。</summary>\ninternal sealed class UaTcp").Append(name).Append("\n{\n");
                foreach (var field in message.Elements())
                {
                    var fieldName = Identifier(field, "Name");
                    var type = (string?)field.Attribute("Type");
                    if (field.Name != "Field" || field.Attributes().Count() != 2 || field.HasElements || fieldName == "UaTcp" + name || !fields.Add(fieldName)
                        || type is not ("String" or "UInt32"))
                        throw new InvalidOperationException("Invalid or duplicate UA TCP field.");
                    models.Append("    /// <summary>声明顺序中的").Append(fieldName).Append("字段，保留线格式的空值与宽度。</summary>\n    public ")
                        .Append(type == "String" ? "string?" : "uint").Append(' ').Append(fieldName).Append(" { get; init; }\n");
                    write.Append("        writer.Write").Append(type).Append("(value.").Append(fieldName).Append(");\n");
                    read.Append("        ").Append(fieldName).Append(" = reader.Read").Append(type).Append("(),\n");
                }
                models.Append("}\n\n");
                codec.Append("    /// <summary>写出").Append(name).Append("的全部字段，不附加服务编码身份。</summary>\n    internal static void Write")
                    .Append(name).Append("(ref UaBinaryWriter writer, UaTcp").Append(name).Append(" value)\n    {\n").Append(write).Append("    }\n\n")
                    .Append("    /// <summary>读取").Append(name).Append("字段，统一复用Binary配额与UTF-8校验。</summary>\n    internal static UaTcp")
                    .Append(name).Append(" Read").Append(name).Append("(ref UaBinaryReader reader) => new()\n    {\n").Append(read).Append("    };\n\n");
            }
            codec.Append("}\n");
            models.Append(codec);
            output.AddSource("UaTcpProtocol.g.cs", SourceText.From(models.ToString(), Encoding.UTF8));
        }
        catch (Exception exception) when (exception is XmlException or InvalidOperationException or ArgumentException)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, exception.Message));
        }
    }

    /// <summary>
    /// 仅接受非关键字的C#标识符，声明名称不能向生成源码注入表达式或注释。
    /// </summary>
    private static string Identifier(XElement element, string attribute)
    {
        var name = (string?)element.Attribute(attribute);
        if (string.IsNullOrEmpty(name) || name![0] == '@' || !SyntaxFacts.IsValidIdentifier(name) || SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None)
            throw new InvalidOperationException("A UA TCP declaration has an invalid identifier.");
        return name!;
    }
}
