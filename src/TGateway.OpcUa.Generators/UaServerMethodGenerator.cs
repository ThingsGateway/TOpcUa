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

/// <summary>
/// 将服务器标准方法声明编译为有序签名及强类型委托绑定，运行时不解析声明或查找方法名称。
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaServerMethodGenerator : IIncrementalGenerator
{
    /// <summary>
    /// 声明身份或参数合同错误必须终止生成，不能发布一部分可调用的标准模型。
    /// </summary>
    private static readonly DiagnosticDescriptor InvalidSchema = new("TGUA052", "Invalid UA server method schema", "{0}", "Protocol", DiagnosticSeverity.Error, true);

    /// <summary>
    /// 仅订阅独立服务器方法声明，多个同名输入文件按整体错误处理。
    /// </summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var declarations = context.AdditionalTextsProvider
            .Where(file => string.Equals(Path.GetFileName(file.Path), "ServerMethods.xml", StringComparison.OrdinalIgnoreCase))
            .Select((file, cancellation) => file.GetText(cancellation)?.ToString() ?? string.Empty)
            .Collect();
        context.RegisterSourceOutput(declarations, static (output, texts) => Generate(output, texts));
    }

    /// <summary>
    /// 完整校验类型和实例的独立身份、参数顺序及秩后，一次生成普通静态构造代码。
    /// </summary>
    private static void Generate(SourceProductionContext output, ImmutableArray<string> texts)
    {
        if (texts.IsEmpty) return;
        try
        {
            if (texts.Length != 1)
                throw new InvalidOperationException("Exactly one ServerMethods.xml declaration is allowed.");
            using var source = new StringReader(texts[0]);
            using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            if (root.Name != "ServerMethods" || root.HasAttributes || !root.HasElements || HasText(root))
                throw new InvalidOperationException("Expected a nonempty ServerMethods declaration.");
            var identities = new HashSet<string>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.Ordinal);
            var parameters = new StringBuilder();
            var bindings = new StringBuilder();
            foreach (var method in root.Elements())
            {
                output.CancellationToken.ThrowIfCancellationRequested();
                var name = Identifier(method, "Name");
                if (method.Name != "Method" || HasText(method) || !names.Add(name)
                    || method.Attributes().Any(item => item.Name != "Name" && item.Name != "TypeId" && item.Name != "Id"
                        && item.Name != "TypeInputId" && item.Name != "InputId" && item.Name != "TypeOutputId" && item.Name != "OutputId"))
                    throw new InvalidOperationException("Invalid or duplicate server method declaration.");
                var typeId = Identity(method, "TypeId", "ServerType" + name, identities);
                var id = Identity(method, "Id", "Server" + name, identities);
                var typeInput = Identity(method, "TypeInputId", typeId + "InputArguments", identities);
                var input = Identity(method, "InputId", id + "InputArguments", identities);
                var typeOutput = method.Attribute("TypeOutputId") == null ? null
                    : Identity(method, "TypeOutputId", typeId + "OutputArguments", identities);
                var outputId = method.Attribute("OutputId") == null ? null
                    : Identity(method, "OutputId", id + "OutputArguments", identities);
                var inputs = new StringBuilder();
                var outputs = new StringBuilder();
                var argumentNames = new HashSet<string>(StringComparer.Ordinal);
                var foundOutput = false;
                foreach (var argument in method.Elements())
                {
                    var argumentName = Identifier(argument, "Name");
                    var dataType = Identifier(argument, "Type");
                    var rank = Identifier(argument, "Rank");
                    if (argument.Name != "Input" && argument.Name != "Output" || argument.HasElements || HasText(argument)
                        || argument.Attributes().Count() != 3 || argument.Attribute("Name") == null
                        || argument.Attribute("Type") == null || argument.Attribute("Rank") == null
                        || dataType is not ("UInt32" or "UInt64" or "Int32" or "Double" or "Boolean" or "String" or "NodeId" or "ByteString")
                        || rank is not ("Scalar" or "OneDimension")
                        || !argumentNames.Add(argument.Name.LocalName + ":" + argumentName) || foundOutput && argument.Name == "Input")
                        throw new InvalidOperationException("Invalid, duplicate, or out-of-order server method parameter.");
                    foundOutput |= argument.Name == "Output";
                    (foundOutput ? outputs : inputs).Append("new Argument { Name = \"").Append(argumentName)
                        .Append("\", DataType = UaNodeIds.").Append(dataType).Append(", ValueRank = UaValueRanks.").Append(rank).Append(" }, ");
                }
                if (inputs.Length == 0 || (outputs.Length == 0) != (typeOutput == null) || (outputs.Length == 0) != (outputId == null))
                    throw new InvalidOperationException("Server method argument identities do not match its parameter lists.");
                if (parameters.Length != 0) parameters.Append(", ");
                parameters.Append("UaMethodHandler handle").Append(name);
                bindings.Append("        new(UaNodeIds.").Append(typeId).Append(", UaNodeIds.").Append(id)
                    .Append(", \"").Append(name).Append("\", UaNodeIds.").Append(typeInput).Append(", UaNodeIds.").Append(input)
                    .Append(", ").Append(typeOutput == null ? "default" : "UaNodeIds." + typeOutput)
                    .Append(", ").Append(outputId == null ? "default" : "UaNodeIds." + outputId)
                    .Append(", new Argument[] { ").Append(inputs).Append("}, new Argument[] { ").Append(outputs)
                    .Append("}, handle").Append(name).Append("),\n");
            }
            var generated = new StringBuilder("#nullable enable\nusing TGateway.OpcUa.Protocol;\nnamespace TGateway.OpcUa;\n\n/// <summary>\n/// 编译期服务器方法合同，每台服务器只在初始化时构造一次绑定。\n/// </summary>\ninternal static class UaServerMethods\n{\n    /// <summary>\n    /// 参数委托由编译器直接绑定，类型及实例共享相同顺序的独立签名。\n    /// </summary>\n    internal static UaServerMethod[] Bind(")
                .Append(parameters).Append(") => new UaServerMethod[]\n    {\n").Append(bindings)
                .Append("    };\n}\n\n/// <summary>\n/// 一个服务器标准方法的双重身份、签名和实例处理委托，不持有会话或运行时反射成员。\n/// </summary>\ninternal readonly record struct UaServerMethod(UaNodeId TypeId, UaNodeId Id, string Name, UaNodeId TypeInputId, UaNodeId InputId, UaNodeId TypeOutputId, UaNodeId OutputId, Argument[] Inputs, Argument[] Outputs, UaMethodHandler Handler);\n");
            output.AddSource("UaServerMethods.g.cs", SourceText.From(generated.ToString(), Encoding.UTF8));
        }
        catch (Exception exception) when (exception is XmlException or InvalidOperationException or ArgumentException)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, exception.Message));
        }
    }

    /// <summary>
    /// XML 中的可执行名称只能是非关键字标识符，禁止通过属性内容注入源代码。
    /// </summary>
    private static string Identifier(XElement element, string attribute)
    {
        var name = (string?)element.Attribute(attribute);
        if (string.IsNullOrEmpty(name) || name![0] == '@' || !SyntaxFacts.IsValidIdentifier(name) || SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None)
            throw new InvalidOperationException("A server method declaration contains an invalid identifier.");
        return name!;
    }

    /// <summary>
    /// 类型、实例及参数属性必须使用对应标准常量，且整份声明不能复用同一身份。
    /// </summary>
    private static string Identity(XElement method, string attribute, string expected, HashSet<string> identities)
    {
        var identity = Identifier(method, attribute);
        if (identity != expected || !identities.Add(identity))
            throw new InvalidOperationException("A server method identity is inconsistent or duplicated.");
        return identity;
    }

    /// <summary>
    /// 声明只接受元素及空白，不能静默丢弃拼错的参数正文。
    /// </summary>
    private static bool HasText(XElement element) => element.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value));
}
