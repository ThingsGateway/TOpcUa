using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace TGateway.OpcUa.Generators;

/// <summary>把标准程序控制原型和明确原因映射编译成共享合同及客户端入口，运行时不解析XML或反射方法。</summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaProgramMethodGenerator : IIncrementalGenerator
{
    /// <summary>无效控制原型整份拒绝，不能留下只生成部分客户端或服务端方法的合同。</summary>
    private static readonly DiagnosticDescriptor InvalidSchema = new("TGUA056", "Invalid UA program methods", "{0}", "Protocol", DiagnosticSeverity.Error, true);

    /// <summary>同名声明必须唯一，仅该声明变化时重建五种标准控制入口。</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var inputs = context.AdditionalTextsProvider.Where(file => string.Equals(Path.GetFileName(file.Path), "ProgramMethods.xml", StringComparison.OrdinalIgnoreCase))
            .Select((file, cancellation) => file.GetText(cancellation)?.ToString() ?? string.Empty).Collect();
        context.RegisterSourceOutput(inputs, static (output, texts) => Generate(output, texts));
    }

    /// <summary>允许省略可选方法，但每个已声明方法必须具有对应标准映射；文本不能成为可执行名称。</summary>
    private static void Generate(SourceProductionContext output, ImmutableArray<string> texts)
    {
        if (texts.IsEmpty) return;
        try
        {
            if (texts.Length != 1) throw new InvalidOperationException("Exactly one ProgramMethods.xml declaration is allowed.");
            using var source = new StringReader(texts[0]);
            using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            if (root.Name != "ProgramMethods" || root.HasAttributes || !root.HasElements || HasText(root))
                throw new InvalidOperationException("Expected a nonempty ProgramMethods declaration.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            var declarations = new StringBuilder();
            var methods = new StringBuilder();
            foreach (var element in root.Elements())
            {
                output.CancellationToken.ThrowIfCancellationRequested();
                var name = (string?)element.Attribute("Name");
                var expected = name switch
                {
                    "Start" => "ReadyToRunning", "Suspend" => "RunningToSuspended", "Resume" => "SuspendedToRunning",
                    "Halt" => "RunningToHalted SuspendedToHalted ReadyToHalted", "Reset" => "HaltedToReady SuspendedToReady", _ => null
                };
                var description = (string?)element.Attribute("Description");
                if (element.Name != "Method" || element.HasElements || HasText(element) || element.Attributes().Count() != 3 || expected == null
                    || !names.Add(name!) || (string?)element.Attribute("Transitions") != expected || string.IsNullOrWhiteSpace(description)
                    || description!.IndexOfAny(new[] { '<', '>', '\r', '\n', '\u0085', '\u2028', '\u2029' }) >= 0)
                    throw new InvalidOperationException("A program method name, cause mapping, or description is invalid or duplicated.");
                declarations.Append("        new(UaNodeIds.ProgramStateMachineType").Append(name).Append(", \"").Append(name).Append("\", new UaNodeId[] { ");
                foreach (var transition in expected.Split(' ')) declarations.Append("UaNodeIds.ProgramStateMachineType").Append(transition).Append(", ");
                declarations.Append("}),\n");
                methods.Append("    /// <summary>").Append(description).Append("</summary>\n    public System.Threading.Tasks.ValueTask<CallMethodResult> ")
                    .Append(name).Append("Async(UaNodeId programId, UaVariant[]? inputArguments = null, System.Threading.CancellationToken cancellationToken = default)\n")
                    .Append("        => InvokeAsync(programId, UaNodeIds.ProgramStateMachineType").Append(name).Append(", inputArguments, cancellationToken);\n");
            }
            var code = new StringBuilder("#nullable enable\nusing TGateway.OpcUa.Protocol;\nnamespace TGateway.OpcUa;\n\n/// <summary>标准程序原型与运行原因映射由同一声明生成。</summary>\ninternal static class UaProgramMethods\n{\n    /// <summary>声明顺序固定，方法允许的转换使用标准规范身份。</summary>\n    internal static readonly UaProgramMethod[] Declarations = new UaProgramMethod[]\n    {\n")
                .Append(declarations).Append("    };\n}\n\n/// <summary>一个标准方法原型及其无歧义的原因映射。</summary>\ninternal readonly record struct UaProgramMethod(UaNodeId Id, string Name, UaNodeId[] Transitions);\n\n/// <summary>借用现有会话的程序标准控制方法，派生参数按实际签名传入。</summary>\npublic sealed partial class UaProgramClient\n{\n")
                .Append(methods).Append("}\n");
            output.AddSource("UaProgramMethods.g.cs", SourceText.From(code.ToString(), Encoding.UTF8));
        }
        catch (Exception exception) when (exception is XmlException or InvalidOperationException or ArgumentException)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, exception.Message));
        }
    }

    /// <summary>声明正文只允许元素和空白，避免拼错参数或注入文本被静默丢弃。</summary>
    private static bool HasText(XElement element) => element.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value));
}
