using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace TGateway.OpcUa.Generators;

/// <summary>把证书组双告警的准确标准身份编译为静态布局，运行时不解析模型文件或推算编号。</summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaCertificateGroupAlarmGenerator : IIncrementalGenerator
{
    /// <summary>任一布局损坏都拒绝整份目录，不能安装身份不完整的标准告警。</summary>
    private static readonly DiagnosticDescriptor InvalidSchema = new("TGUA072", "Invalid UA certificate group alarms", "{0}", "Protocol", DiagnosticSeverity.Error, true);

    /// <summary>十级布局的顺序和拥有者封闭，列不能错位到另一证书组。</summary>
    private static readonly (string Name, string Owner)[] Layouts = {
        ("Group", "CertificateGroupType"), ("ApplicationFolder", "DefaultApplicationGroupFolderDeclaration"),
        ("HttpsFolder", "DefaultHttpsGroupFolderDeclaration"), ("UserFolder", "DefaultUserTokenGroupFolderDeclaration"),
        ("ApplicationDeclaration", "DefaultApplicationGroupDeclaration"), ("HttpsDeclaration", "DefaultHttpsGroupDeclaration"),
        ("UserDeclaration", "DefaultUserTokenGroupDeclaration"), ("Application", "DefaultApplicationGroup"),
        ("Https", "DefaultHttpsGroup"), ("User", "DefaultUserTokenGroup") };

    /// <summary>只订阅本清单，输入缺失时不影响未使用在线配置的生成器消费者。</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var inputs = context.AdditionalTextsProvider.Where(file => string.Equals(Path.GetFileName(file.Path), "CertificateGroupAlarms.xml", StringComparison.OrdinalIgnoreCase))
            .Select((file, token) => file.GetText(token)?.ToString() ?? string.Empty).Collect();
        context.RegisterSourceOutput(inputs, static (output, texts) => Generate(output, texts));
    }

    /// <summary>先完整验证所有列及路径，再同时输出具名身份和布局，错误输入不留下半份源码。</summary>
    private static void Generate(SourceProductionContext output, ImmutableArray<string> texts)
    {
        if (texts.IsEmpty) return;
        try
        {
            if (texts.Length != 1) throw new InvalidOperationException("Exactly one certificate group alarm manifest is required.");
            using var input = new StringReader(texts[0]);
            using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            if (root.Name != "CertificateGroupAlarms" || root.HasAttributes || HasText(root) || root.Elements().Count() != Layouts.Length + 2)
                throw new InvalidOperationException("The certificate group alarm manifest has an invalid root.");
            var elements = root.Elements().ToArray();
            for (var index = 0; index < Layouts.Length; index++)
            {
                var layout = elements[index];
                if (layout.Name != "Layout" || layout.HasElements || HasText(layout) || layout.Attributes().Count() != 3
                    || (string?)layout.Attribute("Name") != Layouts[index].Name || (string?)layout.Attribute("Owner") != Layouts[index].Owner
                    || (string?)layout.Attribute("Instance") != (index >= 7 ? "true" : "false"))
                    throw new InvalidOperationException("The certificate group alarm layout order or owner is invalid.");
            }
            var ids = new HashSet<uint>();
            var symbols = new HashSet<string>(StringComparer.Ordinal);
            var constants = new StringBuilder("#nullable enable\nnamespace TGateway.OpcUa;\n\n/// <summary>证书组告警及其字段和方法的标准身份，由清单生成。</summary>\npublic static class UaCertificateGroupAlarmIds\n{\n");
            var code = new StringBuilder("#nullable enable\nusing System.Collections.Generic;\nnamespace TGateway.OpcUa;\n\n/// <summary>声明和实例共享准确的静态布局，不向运行时引入XML或反射。</summary>\ninternal static class UaCertificateGroupAlarms\n{\n    /// <summary>所有可选声明及三个证书组实例，安装时按实际启用组筛选。</summary>\n    internal static readonly UaCertificateGroupAlarmLayout[] Layouts = {\n");
            foreach (var alarm in elements.Skip(Layouts.Length))
            {
                var certificate = alarm == elements[Layouts.Length];
                var name = certificate ? "CertificateExpired" : "TrustListOutOfDate";
                var type = certificate ? "CertificateExpirationAlarmType" : "TrustListOutOfDateAlarmType";
                if (alarm.Name != "Alarm" || HasText(alarm) || alarm.Attributes().Count() != 2 || (string?)alarm.Attribute("Name") != name
                    || (string?)alarm.Attribute("Type") != type || alarm.Elements().Count() != (certificate ? 166 : 165))
                    throw new InvalidOperationException("The certificate group alarm kind or member count is invalid.");
                var members = new Dictionary<string, (string Kind, uint[] Ids)>(StringComparer.Ordinal);
                foreach (var node in alarm.Elements())
                {
                    var path = (string?)node.Attribute("Path");
                    var kind = (string?)node.Attribute("Class");
                    if (node.Name != "Node" || node.HasElements || HasText(node) || node.Attributes().Count() != 3 || path == null
                        || path.Length != 0 && path.Split('/').Any(part => !SyntaxFacts.IsValidIdentifier(part))
                        || kind is not ("Object" or "Variable" or "Method") || members.ContainsKey(path))
                        throw new InvalidOperationException("An alarm member path or node class is invalid.");
                    var values = ((string?)node.Attribute("Ids") ?? string.Empty).Split(',');
                    if (values.Length != Layouts.Length) throw new InvalidOperationException("An alarm identity row must contain all layouts.");
                    var numbers = new uint[values.Length];
                    for (var index = 0; index < values.Length; index++)
                        if (!uint.TryParse(values[index], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[index]) || numbers[index] == 0 || !ids.Add(numbers[index]))
                            throw new InvalidOperationException("An alarm identity is invalid or duplicated.");
                    members.Add(path, (kind!, numbers));
                }
                if (!members.TryGetValue(string.Empty, out var condition) || condition.Kind != "Object")
                    throw new InvalidOperationException("An alarm requires an object root.");
                foreach (var member in members)
                {
                    var slash = member.Key.LastIndexOf('/');
                    if (slash >= 0 && (!members.TryGetValue(member.Key.Substring(0, slash), out var parent)
                        || parent.Kind == "Method" && member.Key.Substring(slash + 1) is not ("InputArguments" or "OutputArguments")))
                        throw new InvalidOperationException("An alarm member has no valid parent.");
                }
                foreach (var required in new[] { "EventId", "EventType", "SourceNode", "SourceName", "Time", "ReceiveTime", "Message", "Severity", "Retain", "EnabledState/Id",
                    "ActiveState/Id", "AckedState/Id", "Acknowledge", "Acknowledge/InputArguments", "ShelvingState", "ShelvingState/UnshelveTime",
                    certificate ? "ExpirationDate" : "LastUpdateTime", certificate ? "ExpirationLimit" : "UpdateFrequency" })
                    if (!members.ContainsKey(required)) throw new InvalidOperationException("A required alarm member is missing.");
                for (var index = 0; index < Layouts.Length; index++)
                {
                    output.CancellationToken.ThrowIfCancellationRequested();
                    var prefix = Layouts[index].Name + name;
                    var sourceName = index == 0 ? "CertificateGroup" : Layouts[index].Name.StartsWith("Https", StringComparison.Ordinal) ? "DefaultHttpsGroup"
                        : Layouts[index].Name.StartsWith("User", StringComparison.Ordinal) ? "DefaultUserTokenGroup" : "DefaultApplicationGroup";
                    code.Append("        new(UaServerConfigurationIds.").Append(Layouts[index].Owner).Append(", \"").Append(name)
                        .Append("\", \"").Append(sourceName).Append("\", UaNodeIds.").Append(type).Append(", ").Append(index >= 7 ? "true" : "false").Append(", new KeyValuePair<string, UaNodeId>[] {\n");
                    foreach (var member in members)
                    {
                        var symbol = prefix + member.Key.Replace("/", string.Empty);
                        if (!symbols.Add(symbol)) throw new InvalidOperationException("Alarm member names produce a duplicate generated symbol.");
                        constants.Append("    /// <summary>").Append(Layouts[index].Name).Append("布局的").Append(name).Append('/').Append(member.Key)
                            .Append("标准身份。</summary>\n    public static readonly UaNodeId ").Append(symbol).Append(" = new(")
                            .Append(member.Value.Ids[index].ToString(CultureInfo.InvariantCulture)).Append("u);\n");
                        code.Append("            new(\"").Append(member.Key).Append("\", UaCertificateGroupAlarmIds.").Append(symbol).Append("),\n");
                    }
                    code.Append("        }),\n");
                }
            }
            constants.Append("}\n"); code.Append("    };\n}\n");
            output.AddSource("UaCertificateGroupAlarmIds.g.cs", SourceText.From(constants.ToString(), Encoding.UTF8));
            output.AddSource("UaCertificateGroupAlarms.g.cs", SourceText.From(code.ToString(), Encoding.UTF8));
        }
        catch (Exception error) when (error is XmlException or InvalidOperationException or ArgumentException)
        { output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, error.Message)); }
    }

    /// <summary>只允许声明元素及空白，防止拼写错误的正文被生成器静默忽略。</summary>
    private static bool HasText(XElement node) => node.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value));
}
