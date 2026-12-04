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
/// 从独立标准方法声明生成文件模型的静态签名，实例绑定与类型声明不重复手写参数数组。
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaFileMethodGenerator : IIncrementalGenerator
{
    /// <summary>非法声明使编译失败，禁止将部分文件方法作为完整标准模型发布。</summary>
    private static readonly DiagnosticDescriptor InvalidSchema = new("TGUA051", "Invalid UA file method schema", "{0}", "Protocol", DiagnosticSeverity.Error, true);

    /// <summary>仅跟踪文件方法声明，静态代码不依赖运行时XML、反射或动态编译。</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var input = context.AdditionalTextsProvider
            .Where(file => file.Path.EndsWith("FileMethods.xml", StringComparison.OrdinalIgnoreCase))
            .Select((file, cancellation) => file.GetText(cancellation)?.ToString() ?? string.Empty);
        context.RegisterSourceOutput(input, static (output, text) => Generate(output, text));
    }

    /// <summary>全部身份和签名验证后一次输出固定表；同一表同时驱动类型安装及真实文件实例方法。</summary>
    private static void Generate(SourceProductionContext output, string text)
    {
        try
        {
            using var source = new StringReader(text);
            using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            if (root.Name != "FileMethods" || root.HasAttributes || !root.HasElements)
                throw new InvalidOperationException("Expected a nonempty FileMethods declaration.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.Ordinal);
            var generated = new StringBuilder("#nullable enable\nusing TGateway.OpcUa.Protocol;\nnamespace TGateway.OpcUa;\n\n/// <summary>标准文件方法的编译期签名表，数组仅供内部绑定器复制。</summary>\ninternal static class UaFileMethods\n{\n    /// <summary>类型声明和实例绑定共享相同参数身份与顺序。</summary>\n    internal static readonly UaFileMethod[] All = new UaFileMethod[]\n    {\n");
            foreach (var method in root.Elements())
            {
                output.CancellationToken.ThrowIfCancellationRequested();
                var type = Identifier(method, "Type");
                var id = Identifier(method, "Id");
                var name = Identifier(method, "Name");
                var input = Identifier(method, "InputId");
                var outputId = method.Attribute("OutputId") == null ? null : Identifier(method, "OutputId");
                if (method.Name != "Method" || type is not ("FileType" or "FileDirectoryType" or "TemporaryFileTransferType")
                    || method.Attributes().Any(item => item.Name.LocalName is not ("Type" or "Id" or "Name" or "InputId" or "OutputId"))
                    || !id.StartsWith(type, StringComparison.Ordinal) || !ids.Add(id) || !ids.Add(input)
                    || outputId != null && !ids.Add(outputId) || !names.Add(type + ":" + name))
                    throw new InvalidOperationException("Invalid or duplicate file method identity.");
                var inputs = new StringBuilder();
                var outputs = new StringBuilder();
                var parameters = new HashSet<string>(StringComparer.Ordinal);
                var foundOutput = false;
                foreach (var argument in method.Elements())
                {
                    var parameter = Identifier(argument, "Name");
                    var dataType = Identifier(argument, "Type");
                    if (argument.Name.LocalName is not ("Input" or "Output") || argument.HasElements || argument.Attributes().Count() != 2
                        || dataType is not ("Byte" or "UInt32" or "UInt64" or "Int32" or "ByteString" or "String" or "Boolean" or "NodeId" or "BaseDataType")
                        || !parameters.Add(argument.Name.LocalName + ":" + parameter) || argument.Name == "Input" && foundOutput)
                        throw new InvalidOperationException("Invalid, duplicate, or out-of-order file method parameter.");
                    foundOutput |= argument.Name == "Output";
                    (foundOutput ? outputs : inputs).Append("new Argument { Name = \"").Append(parameter)
                        .Append("\", DataType = UaNodeIds.").Append(dataType).Append(", ValueRank = UaValueRanks.Scalar }, ");
                }
                if (inputs.Length == 0 || (outputs.Length == 0) != (outputId == null))
                    throw new InvalidOperationException("File method metadata identities do not match its parameter lists.");
                generated.Append("        new(UaNodeIds.").Append(type).Append(", UaNodeIds.").Append(id)
                    .Append(", \"").Append(name).Append("\", UaNodeIds.").Append(input).Append(", ")
                    .Append(outputId == null ? "default" : "UaNodeIds." + outputId).Append(", new Argument[] { ").Append(inputs)
                    .Append("}, new Argument[] { ").Append(outputs).Append("}),\n");
            }
            generated.Append("    };\n}\n\n/// <summary>一个标准文件方法的静态元数据，实际handler由独立挂载拥有。</summary>\ninternal readonly record struct UaFileMethod(UaNodeId TypeId, UaNodeId Id, string Name, UaNodeId InputId, UaNodeId OutputId, Argument[] Inputs, Argument[] Outputs);\n");
            output.AddSource("UaFileMethods.g.cs", SourceText.From(generated.ToString(), Encoding.UTF8));
        }
        catch (Exception exception) when (exception is XmlException or InvalidOperationException or ArgumentException)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, exception.Message));
        }
    }

    /// <summary>声明名称只允许非关键字C#标识符，不能借属性值注入生成代码。</summary>
    private static string Identifier(XElement element, string attribute)
    {
        var name = (string?)element.Attribute(attribute);
        if (string.IsNullOrEmpty(name) || name![0] == '@' || !SyntaxFacts.IsValidIdentifier(name) || SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None)
            throw new InvalidOperationException("A file method declaration contains an invalid identifier.");
        return name!;
    }
}
