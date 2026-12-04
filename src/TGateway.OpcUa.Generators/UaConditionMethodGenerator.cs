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
/// 将条件方法合同编译为静态签名及完整强类型客户端，运行时不解析声明、不查找反射成员。
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaConditionMethodGenerator : IIncrementalGenerator
{
    /// <summary>任意非法合同都阻止整份输出，避免客户端与服务器只得到部分标准方法。</summary>
    private static readonly DiagnosticDescriptor InvalidSchema = new("TGUA053", "Invalid UA condition method schema", "{0}", "Protocol", DiagnosticSeverity.Error, true);

    /// <summary>独立增量输入只订阅条件方法声明，重复文件也进入统一校验。</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var declarations = context.AdditionalTextsProvider
            .Where(file => string.Equals(Path.GetFileName(file.Path), "ConditionMethods.xml", StringComparison.OrdinalIgnoreCase))
            .Select((file, cancellation) => file.GetText(cancellation)?.ToString() ?? string.Empty).Collect();
        context.RegisterSourceOutput(declarations, static (output, texts) => Generate(output, texts));
    }

    /// <summary>先完整解析并生成到私有缓冲，再一起提交目录与客户端，错误不会留下半份源码。</summary>
    private static void Generate(SourceProductionContext output, ImmutableArray<string> texts)
    {
        if (texts.IsEmpty) return;
        try
        {
            if (texts.Length != 1) throw new InvalidOperationException("Exactly one ConditionMethods.xml declaration is allowed.");
            using var source = new StringReader(texts[0]);
            using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            if (root.Name != "ConditionMethods" || root.HasAttributes || !root.HasElements || HasText(root))
                throw new InvalidOperationException("Expected a nonempty ConditionMethods declaration.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            var bindings = new StringBuilder();
            var methods = new StringBuilder();
            foreach (var element in root.Elements())
            {
                output.CancellationToken.ThrowIfCancellationRequested();
                if (element.Name != "Method" || element.Attributes().Count() != 3 || HasText(element))
                    throw new InvalidOperationException("A condition method has unknown or missing metadata.");
                var owner = Identifier(element, "Owner");
                var name = Identifier(element, "Name");
                var description = (string?)element.Attribute("Description");
                var clientName = owner == "AlarmMetricsType" ? "ResetMetrics" : name;
                if (owner is not ("ConditionType" or "AcknowledgeableConditionType" or "AlarmConditionType" or "ShelvedStateMachineType" or "DialogConditionType" or "AlarmMetricsType")
                    || owner == "AlarmMetricsType" && name != "Reset" || !names.Add(clientName) || string.IsNullOrWhiteSpace(description) || description!.Any(char.IsControl))
                    throw new InvalidOperationException("A condition method owner, name, or description is invalid or duplicated.");
                var inputs = new List<(string Name, string Type)>();
                var outputCount = 0;
                var parameters = new StringBuilder();
                var arguments = new StringBuilder();
                var argumentNames = new HashSet<string>(StringComparer.Ordinal);
                var parameterNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var argument in element.Elements())
                {
                    if (argument.Name != "Input" && argument.Name != "Output" || argument.HasElements || HasText(argument)
                        || argument.Attributes().Count() != 3)
                        throw new InvalidOperationException("Invalid condition method parameter metadata.");
                    var argumentName = Identifier(argument, "Name");
                    var type = Identifier(argument, "Type");
                    var rank = Identifier(argument, "Rank");
                    if (!argumentNames.Add(argumentName)) throw new InvalidOperationException("A condition method parameter name is duplicated.");
                    if (argument.Name == "Output")
                    {
                        if (++outputCount != 1 || type != "NodeId" || rank != "OneDimension")
                            throw new InvalidOperationException("Condition methods only return a single NodeId group array.");
                    }
                    else
                    {
                        if (outputCount != 0 || rank != "Scalar" || type is not ("ByteString" or "LocalizedText" or "UInt32" or "Double" or "Int32"))
                            throw new InvalidOperationException("Invalid or out-of-order condition input parameter.");
                        inputs.Add((argumentName, type));
                    }
                }
                if (owner == "AlarmMetricsType" && (inputs.Count != 0 || outputCount != 0))
                    throw new InvalidOperationException("The alarm metrics Reset method has no parameters.");
                var refresh = name is "ConditionRefresh" or "ConditionRefresh2";
                if (refresh && owner != "ConditionType") throw new InvalidOperationException("Refresh methods must belong to ConditionType.");
                var target = owner == "ShelvedStateMachineType" ? "shelvingStateId" : owner == "AlarmMetricsType" ? "metricsId" : "conditionId";
                if (!refresh) parameters.Append("UaNodeId ").Append(target).Append(", ");
                foreach (var input in inputs)
                {
                    var parameter = Parameter(input.Name);
                    if (parameter is "conditionId" or "shelvingStateId" or "metricsId" or "cancellationToken" || !parameterNames.Add(parameter))
                        throw new InvalidOperationException("A condition input conflicts with a generated parameter.");
                    parameters.Append(ClrType(input.Type)).Append(' ').Append(parameter).Append(", ");
                    arguments.Append(Variant(input.Type, parameter)).Append(", ");
                }
                var identity = owner + name;
                bindings.Append("        new(UaNodeIds.").Append(owner).Append(", UaNodeIds.").Append(identity).Append(", \"").Append(name)
                    .Append("\", ").Append(inputs.Count == 0 ? "default" : "UaNodeIds." + identity + "InputArguments")
                    .Append(", ").Append(outputCount == 0 ? "default" : "UaNodeIds." + identity + "OutputArguments")
                    .Append(", new Argument[] { ");
                foreach (var input in inputs) AppendArgument(bindings, input.Name, input.Type, "Scalar");
                bindings.Append("}, new Argument[] { ");
                if (outputCount != 0) AppendArgument(bindings, Identifier(element.Elements("Output").Single(), "Name"), "NodeId", "OneDimension");
                bindings.Append("}),\n");
                methods.Append("    /// <summary>").Append(EscapeComment(description!)).Append("</summary>\n    public async ValueTask")
                    .Append(outputCount == 0 ? " " : "<ReadOnlyMemory<UaNodeId>> ").Append(clientName).Append("Async(").Append(parameters)
                    .Append("CancellationToken cancellationToken = default)\n    {\n");
                if (!refresh) methods.Append("        if (").Append(target).Append(".IsNull) throw new ArgumentException(\"A non-null method object is required.\", nameof(").Append(target).Append("));\n");
                methods.Append(outputCount == 0 ? "        _ = " : "        var result = ")
                    .Append("await CallAsync(").Append(refresh ? "UaNodeIds.ConditionType" : target).Append(", UaNodeIds.").Append(identity)
                    .Append(", ").Append(inputs.Count == 0 ? "Array.Empty<UaVariant>()" : "new UaVariant[] { " + arguments + "}")
                    .Append(", ").Append(outputCount).Append(", cancellationToken).ConfigureAwait(false);\n");
                if (outputCount != 0) methods.Append("        return Groups(result.OutputArguments![0]);\n");
                methods.Append("    }\n\n");
            }
            var catalog = new StringBuilder("#nullable enable\nusing TGateway.OpcUa.Protocol;\nnamespace TGateway.OpcUa;\n\n/// <summary>\n/// 标准条件方法的编译期目录，每台宿主只安装一次独立签名。\n/// </summary>\ninternal static class UaConditionMethods\n{\n    /// <summary>\n    /// 返回独立可安装签名，不持有会话或运行时委托查找结果。\n    /// </summary>\n    internal static UaConditionMethod[] Create() => new UaConditionMethod[]\n    {\n")
                .Append(bindings).Append("    };\n}\n\n/// <summary>\n/// 标准条件方法及参数属性的真实身份。\n/// </summary>\ninternal readonly record struct UaConditionMethod(UaNodeId Owner, UaNodeId Id, string Name, UaNodeId InputId, UaNodeId OutputId, Argument[] Inputs, Argument[] Outputs);\n");
            output.AddSource("UaConditionMethods.g.cs", SourceText.From(catalog.ToString(), Encoding.UTF8));
            output.AddSource("UaConditionClient.g.cs", SourceText.From(ClientPrefix + methods + ClientSuffix, Encoding.UTF8));
        }
        catch (Exception exception) when (exception is XmlException or InvalidOperationException or ArgumentException)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, exception.Message));
        }
    }

    /// <summary>方法签名只引用生成的标准数据类型与秩常量，数字身份不进入业务代码。</summary>
    private static void AppendArgument(StringBuilder text, string name, string type, string rank)
        => text.Append("new Argument { Name = \"").Append(name).Append("\", DataType = UaNodeIds.").Append(type)
            .Append(", ValueRank = UaValueRanks.").Append(rank).Append(" }, ");

    /// <summary>参数名统一转成普通标识符，关键字使用语言转义而不改动协议名称。</summary>
    private static string Parameter(string name)
    {
        var result = char.ToLowerInvariant(name[0]) + name.Substring(1);
        return SyntaxFacts.GetKeywordKind(result) == SyntaxKind.None ? result : "@" + result;
    }

    /// <summary>受限输入集合均具有静态CLR类型，ByteString在调用前转为独占正文。</summary>
    private static string ClrType(string type) => type switch
    {
        "ByteString" => "ReadOnlyMemory<byte>", "LocalizedText" => "UaLocalizedText", "UInt32" => "uint",
        "Double" => "double", "Int32" => "int", _ => throw new InvalidOperationException("Unsupported condition parameter type.")
    };

    /// <summary>内联数值使用生成的无装箱工厂，只有引用值使用普通Variant构造。</summary>
    private static string Variant(string type, string name) => type switch
    {
        "ByteString" => "new UaVariant(UaBuiltInType.ByteString, " + name + ".ToArray())",
        "LocalizedText" => "new UaVariant(UaBuiltInType.LocalizedText, " + name + ")",
        _ => "UaVariant.From" + type + "(" + name + ")"
    };

    /// <summary>声明名称禁止代码注入、转义名称与关键字，不能通过XML拼接生成任意C#正文。</summary>
    private static string Identifier(XElement element, string attribute)
    {
        var value = (string?)element.Attribute(attribute);
        if (string.IsNullOrEmpty(value) || value![0] == '@' || !SyntaxFacts.IsValidIdentifier(value) || SyntaxFacts.GetKeywordKind(value) != SyntaxKind.None)
            throw new InvalidOperationException("A condition declaration contains an invalid identifier.");
        return value!;
    }

    /// <summary>非空文本不得被静默丢弃，避免拼错的参数声明看似成功。</summary>
    private static bool HasText(XElement element) => element.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value));

    /// <summary>中文用途说明只作为XML注释文本输出，不允许结束标签注入生成源码。</summary>
    private static string EscapeComment(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>生成客户端仅借用调用者已建立的传输，不创建连接或接管会话。</summary>
    private const string ClientPrefix = """
        #nullable enable
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using TGateway.OpcUa.Protocol;
        namespace TGateway.OpcUa;

        /// <summary>标准条件方法客户端，全部签名由同一声明生成，不依赖反射或动态代码。</summary>
        public sealed class UaConditionClient
        {
            /// <summary>现有服务传输始终归调用者拥有。</summary>
            private readonly IUaServiceTransport _transport;

            /// <summary>绑定已经建立的服务通道，不创建附加会话。</summary>
            public UaConditionClient(IUaServiceTransport transport)
            {
                ArgumentNullException.ThrowIfNull(transport);
                _transport = transport;
            }

        """;

    /// <summary>统一严格验证服务及逐方法包络，保留准确远端错误和取消。</summary>
    private const string ClientSuffix = """
            /// <summary>完整检查单次Call的服务、逐方法、输入和输出包络，不返回默认成功值。</summary>
            private async ValueTask<CallMethodResult> CallAsync(UaNodeId target, UaNodeId method, UaVariant[] inputs, int outputs, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var response = await _transport.CallAsync(new CallRequest { MethodsToCall = new[]
                {
                    new CallMethodRequest { ObjectId = target, MethodId = method, InputArguments = inputs }
                } }, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (response.ResponseHeader == null) throw InvalidResponse();
                RequireGood(response.ResponseHeader.ServiceResult);
                if (response.Results is not { Length: 1 } || response.Results[0] is not { } result) throw InvalidResponse();
                RequireGood(result.StatusCode);
                if ((result.OutputArguments?.Length ?? 0) != outputs
                    || result.InputArgumentResults is { Length: > 0 } statuses && statuses.Length != inputs.Length
                    || result.InputArgumentDiagnosticInfos is { Length: > 0 } diagnostics && diagnostics.Length != inputs.Length
                    || response.DiagnosticInfos is { Length: > 1 }) throw InvalidResponse();
                if (result.InputArgumentResults != null)
                    foreach (var status in result.InputArgumentResults) RequireGood(status);
                return result;
            }

            /// <summary>组成员接受标准空数组及准确的一维尺寸，标量、错类型和矩阵一律拒绝。</summary>
            private static ReadOnlyMemory<UaNodeId> Groups(UaVariant value)
            {
                if (value.Type != UaBuiltInType.NodeId || !value.IsArray || value.Value is not (null or UaNodeId[])) throw InvalidResponse();
                var groups = (UaNodeId[]?)value.Value ?? Array.Empty<UaNodeId>();
                if (value.Dimensions != null && (value.Dimensions.Length != 1 || value.Dimensions[0] != groups.Length)) throw InvalidResponse();
                return groups;
            }

            /// <summary>方法与输入错误保持服务器原始状态码，便于调用者识别旧事件及重复确认。</summary>
            private static void RequireGood(uint status)
            {
                if ((status & UaStatusCodeMasks.BadSeverity) != 0) throw new UaException(status, "The standard condition method failed.");
            }

            /// <summary>格式错误的成功响应不能冒充已完成操作或空组目录。</summary>
            private static UaException InvalidResponse() => new(UaStatusCodes.BadDecodingError, "The condition response does not match its standard signature.");
        }
        """;
}
