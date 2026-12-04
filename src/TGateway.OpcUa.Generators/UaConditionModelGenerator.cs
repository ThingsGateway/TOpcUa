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

/// <summary>将人工审查的条件类型及嵌套字段编译为静态模型，不在启动或AOT运行时解析XML。</summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaConditionModelGenerator : IIncrementalGenerator
{
    /// <summary>非法类型图和字段合同整体拒绝，防止发布只能部分浏览的事件类型。</summary>
    private static readonly DiagnosticDescriptor InvalidSchema = new("TGUA054", "Invalid UA condition model schema", "{0}", "Protocol", DiagnosticSeverity.Error, true);

    /// <summary>类型和字段合同独立增量编译，多个同名输入仍作为一个整体失败。</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var schemas = context.AdditionalTextsProvider
            .Where(file => string.Equals(Path.GetFileName(file.Path), "ConditionModel.xml", StringComparison.OrdinalIgnoreCase))
            .Select((file, cancellation) => file.GetText(cancellation)?.ToString() ?? string.Empty).Collect();
        context.RegisterSourceOutput(schemas, static (output, texts) => Generate(output, texts));
    }

    /// <summary>所有身份、基类型和字段都校验成功后才输出一个完整静态声明目录。</summary>
    private static void Generate(SourceProductionContext output, ImmutableArray<string> texts)
    {
        if (texts.IsEmpty) return;
        try
        {
            if (texts.Length != 1) throw new InvalidOperationException("Exactly one ConditionModel.xml declaration is allowed.");
            using var source = new StringReader(texts[0]);
            using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            if (root.Name != "ConditionModel" || root.HasAttributes || !root.HasElements || HasText(root))
                throw new InvalidOperationException("Expected a nonempty ConditionModel declaration.");
            var declarations = new Dictionary<string, XElement>(StringComparer.Ordinal);
            foreach (var type in root.Elements())
            {
                var name = Identifier(type, "Name");
                if (type.Name != "Type" || type.Attributes().Count() != 5 || HasText(type) || declarations.ContainsKey(name))
                    throw new InvalidOperationException("Invalid or duplicate condition type declaration.");
                declarations.Add(name, type);
            }
            var typeCode = new StringBuilder();
            var fieldCode = new StringBuilder();
            var stateCode = new StringBuilder();
            var transitionCode = new StringBuilder();
            var identities = new HashSet<string>(declarations.Keys, StringComparer.Ordinal);
            foreach (var pair in declarations)
            {
                output.CancellationToken.ThrowIfCancellationRequested();
                var type = pair.Value;
                var name = pair.Key;
                var parent = Identifier(type, "Base");
                var kind = Identifier(type, "Class");
                var dataType = DataType(type);
                var abstractValue = (string?)type.Attribute("Abstract");
                if (kind is not ("ObjectType" or "VariableType") || abstractValue is not ("true" or "false"))
                    throw new InvalidOperationException("Invalid condition type class or abstract flag.");
                var ancestors = new HashSet<string>(StringComparer.Ordinal) { name };
                var ancestor = parent;
                while (declarations.TryGetValue(ancestor, out var baseType))
                {
                    if (!ancestors.Add(ancestor) || Identifier(baseType, "Class") != kind)
                        throw new InvalidOperationException("Condition inheritance is cyclic or crosses node classes.");
                    ancestor = Identifier(baseType, "Base");
                }
                if (kind == "ObjectType" && ancestor is not ("BaseObjectType" or "BaseEventType" or "FolderType")
                    || kind == "VariableType" && ancestor != "BaseDataVariableType")
                    throw new InvalidOperationException("A condition type has an undeclared base.");
                typeCode.Append("        new(UaNodeIds.").Append(name).Append(", \"").Append(name).Append("\", UaNodeIds.")
                    .Append(parent).Append(", NodeClass.").Append(kind).Append(", UaNodeIds.").Append(dataType).Append(", ").Append(abstractValue).Append("),\n");
                foreach (var field in type.Elements().Where(field => field.Name != "State" && field.Name != "Transition"))
                    AppendField(fieldCode, field, name, name, string.Empty, identities, declarations, 0);
                AppendGraph(stateCode, transitionCode, type, name, kind, ancestors, identities);
            }
            var generated = new StringBuilder("#nullable enable\nusing TGateway.OpcUa.Protocol;\nnamespace TGateway.OpcUa;\n\n/// <summary>\n/// 静态条件模型声明，由服务器安装和实例字段构造共同消费。\n/// </summary>\ninternal static class UaConditionDeclarations\n{\n    /// <summary>\n    /// 类型目录先于字段安装，引用不依赖声明的文本顺序。\n    /// </summary>\n    internal static readonly UaConditionType[] Types = new UaConditionType[]\n    {\n")
                .Append(typeCode).Append("    };\n\n    /// <summary>\n    /// 完整限定路径在编译期固定，事件报告不重复分词或解析声明。\n    /// </summary>\n    internal static readonly UaConditionField[] Fields = new UaConditionField[]\n    {\n")
                .Append(fieldCode).Append("    };\n}\n\n/// <summary>\n/// 标准类型身份、继承与抽象约束。\n/// </summary>\ninternal readonly record struct UaConditionType(UaNodeId Id, string Name, UaNodeId Base, NodeClass Class, UaNodeId DataType, bool Abstract);\n\n/// <summary>\n/// 标准字段真实声明与无歧义路径，数组仅供驱动内部读取，类型专属属性不复制到实例。\n/// </summary>\ninternal readonly record struct UaConditionField(UaNodeId Owner, UaNodeId Id, UaNodeId Parent, string Name, string Path, NodeClass Class, UaNodeId DataType, UaNodeId TypeDefinition, UaNodeId Reference, int Rank, UaQualifiedName[] BrowsePath, bool TypeOnly = false);\n");
            var graph = new StringBuilder("\n/// <summary>状态对象及转换图在编译期固定，不向每个条件复制标准类型的声明对象。</summary>\ninternal static class UaConditionGraphs\n{\n    /// <summary>标准状态对象和准确的StateNumber。</summary>\n    internal static readonly UaConditionState[] States = new UaConditionState[]\n    {\n")
                .Append(stateCode).Append("    };\n    /// <summary>转换同时包含端点、方法原因和告警效果。</summary>\n    internal static readonly UaConditionTransition[] Transitions = new UaConditionTransition[]\n    {\n")
                .Append(transitionCode).Append("    };\n}\n\n/// <summary>状态对象身份和只读数值属性。</summary>\ninternal readonly record struct UaConditionState(UaNodeId Owner, UaNodeId Id, UaNodeId NumberId, string Name, uint Number);\n\n/// <summary>标准转换的身份、端点、原因方法和准确事件效果。</summary>\ninternal readonly record struct UaConditionTransition(UaNodeId Owner, UaNodeId Id, UaNodeId NumberId, string Name, uint Number, UaNodeId From, UaNodeId To, UaNodeId[] Causes, UaNodeId[] Effects);\n");
            output.AddSource("UaConditionDeclarations.g.cs", SourceText.From(generated.ToString() + graph, Encoding.UTF8));
        }
        catch (Exception exception) when (exception is XmlException or InvalidOperationException or ArgumentException)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, exception.Message));
        }
    }

    /// <summary>图声明仅属于有限状态机类型，端点、身份和数值唯一性在生成前全部验证。</summary>
    private static void AppendGraph(StringBuilder states, StringBuilder transitions, XElement type, string owner, string kind,
        HashSet<string> ancestors, HashSet<string> identities)
    {
        var nodes = type.Elements().Where(node => node.Name == "State" || node.Name == "Transition").ToArray();
        if (nodes.Length == 0) return;
        if (kind != "ObjectType" || !ancestors.Contains("FiniteStateMachineType"))
            throw new InvalidOperationException("Condition states and transitions require a finite state machine owner.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var stateNumbers = new HashSet<uint>();
        var transitionNumbers = new HashSet<uint>();
        foreach (var node in nodes)
        {
            var state = node.Name == "State";
            var name = Identifier(node, "Name");
            var id = owner + name;
            var numberName = state ? "StateNumber" : "TransitionNumber";
            if (node.HasElements || HasText(node) || node.Attributes().Count() != (state ? 2 : node.Attribute("Effects") == null ? 5 : 6)
                || !uint.TryParse((string?)node.Attribute("Number"), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                || number == 0 || !(state ? stateNumbers : transitionNumbers).Add(number)
                || !identities.Add(id) || !identities.Add(id + numberName))
                throw new InvalidOperationException("A condition state or transition identity, number, or shape is invalid.");
            if (state) names.Add(name);
        }
        foreach (var node in nodes)
        {
            var name = Identifier(node, "Name");
            var id = owner + name;
            var state = node.Name == "State";
            var number = uint.Parse((string)node.Attribute("Number")!, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            var text = state ? states : transitions;
            text.Append("        new(UaNodeIds.").Append(owner).Append(", UaNodeIds.").Append(id).Append(", UaNodeIds.").Append(id)
                .Append(state ? "StateNumber" : "TransitionNumber").Append(", \"").Append(name).Append("\", ").Append(number).Append('u');
            if (!state)
            {
                var from = Identifier(node, "From");
                var to = Identifier(node, "To");
                var causes = (string?)node.Attribute("Causes") ?? throw new InvalidOperationException("Transition causes must be explicit.");
                if (from == to || !names.Contains(from) || !names.Contains(to)
                    || node.Attributes().Any(attribute => attribute.Name != "Name" && attribute.Name != "Number" && attribute.Name != "From" && attribute.Name != "To" && attribute.Name != "Causes" && attribute.Name != "Effects"))
                    throw new InvalidOperationException("A condition transition endpoint or attribute is invalid.");
                text.Append(", UaNodeIds.").Append(owner).Append(from).Append(", UaNodeIds.").Append(owner).Append(to).Append(", new UaNodeId[] { ");
                var unique = new HashSet<string>(StringComparer.Ordinal);
                foreach (var cause in causes.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!unique.Add(cause) || !(owner == "ShelvedStateMachineType" && cause is ("TimedShelve" or "TimedShelve2" or "OneShotShelve" or "OneShotShelve2" or "Unshelve" or "Unshelve2")
                        || owner == "ProgramStateMachineType" && cause is ("Start" or "Suspend" or "Resume" or "Halt" or "Reset")))
                        throw new InvalidOperationException("A state machine transition cause is invalid or duplicated.");
                    text.Append("UaNodeIds.").Append(owner).Append(cause).Append(", ");
                }
                text.Append("}, new UaNodeId[] { ");
                unique.Clear();
                var effects = (string?)node.Attribute("Effects") ?? "AlarmConditionType";
                foreach (var effect in effects.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!unique.Add(effect) || !(owner is ("ShelvedStateMachineType" or "ExclusiveLimitStateMachineType") && effect == "AlarmConditionType"
                        || owner == "ProgramStateMachineType" && effect is ("ProgramTransitionEventType" or "AuditProgramTransitionEventType")))
                        throw new InvalidOperationException("A state machine transition effect is invalid or duplicated.");
                    text.Append("UaNodeIds.").Append(effect).Append(", ");
                }
                if (unique.Count == 0) throw new InvalidOperationException("A standard state transition requires its event effects.");
                text.Append('}');
            }
            text.Append("),\n");
        }
    }

    /// <summary>递归只发生在编译期且深度有界，标准身份由类型及完整路径派生以禁止别名覆盖。</summary>
    private static void AppendField(StringBuilder text, XElement field, string owner, string parent, string path,
        HashSet<string> identities, Dictionary<string, XElement> types, int depth)
    {
        if (depth > 8 || HasText(field) || field.Name != "Field" && field.Name != "Object"
            || field.Attributes().Any(attribute => attribute.Name != "Name" && attribute.Name != "Type" && attribute.Name != "Rank" && attribute.Name != "TypeDefinition" && attribute.Name != "TypeOnly"))
            throw new InvalidOperationException("Invalid condition field declaration or nesting depth.");
        var name = Identifier(field, "Name");
        var id = parent + name;
        if (!identities.Add(id)) throw new InvalidOperationException("A condition model identity is duplicated.");
        var fieldPath = path.Length == 0 ? name : path + "/" + name;
        var isObject = field.Name == "Object";
        var type = isObject ? "BaseDataType" : DataType(field, "Type");
        var rank = field.Attribute("Rank") == null ? "Scalar" : Identifier(field, "Rank");
        var definition = field.Attribute("TypeDefinition") == null ? "PropertyType" : Identifier(field, "TypeDefinition");
        var typeOnly = (string?)field.Attribute("TypeOnly") ?? "false";
        if (typeOnly is not ("true" or "false") || typeOnly == "true" && (depth != 0 || isObject || field.HasElements))
            throw new InvalidOperationException("A type-only condition property must be a direct leaf variable declaration.");
        if (rank is not ("Scalar" or "OneDimension") || isObject && (definition == "PropertyType" || field.Attribute("Type") != null || field.Attribute("Rank") != null)
            || definition != "PropertyType" && (definition != "BaseDataVariableType" || isObject) && (definition != "BaseObjectType" || !isObject) && (!types.TryGetValue(definition, out var declaration)
                || Identifier(declaration, "Class") != (isObject ? "ObjectType" : "VariableType")))
            throw new InvalidOperationException("A condition field has an invalid rank or type definition.");
        var reference = definition == "PropertyType" ? "HasProperty" : "HasComponent";
        text.Append("        new(UaNodeIds.").Append(owner).Append(", UaNodeIds.").Append(id).Append(", UaNodeIds.").Append(parent)
            .Append(", \"").Append(name).Append("\", \"").Append(fieldPath).Append("\", NodeClass.").Append(isObject ? "Object" : "Variable")
            .Append(", UaNodeIds.").Append(type).Append(", UaNodeIds.").Append(definition).Append(", UaNodeIds.").Append(reference)
            .Append(", UaValueRanks.").Append(rank).Append(", new UaQualifiedName[] { ");
        foreach (var segment in fieldPath.Split('/')) text.Append("new(0, \"").Append(segment).Append("\"), ");
        text.Append("}, ").Append(typeOnly).Append("),\n");
        foreach (var child in field.Elements()) AppendField(text, child, owner, id, fieldPath, identities, types, depth + 1);
    }

    /// <summary>只接受已接入真实条件、指标和汇总链路的数据类型，错误类型不能延迟到运行时读取才暴露。</summary>
    private static string DataType(XElement element, string attribute = "DataType")
    {
        var type = Identifier(element, attribute);
        if (type is not ("BaseDataType" or "Boolean" or "Byte" or "ByteString" or "AudioDataType" or "AlarmMask" or "ContentFilter" or "String" or "NodeId" or "QualifiedName" or "LocalizedText" or "StatusCode" or "DateTime" or "UtcTime" or "Duration" or "VersionTime" or "Int16" or "UInt16" or "UInt32" or "Int32" or "Double" or "Argument" or "ProgramDiagnostic2DataType" or "ServerDiagnosticsSummaryDataType" or "SessionDiagnosticsDataType" or "SessionSecurityDiagnosticsDataType" or "SubscriptionDiagnosticsDataType" or "ApplicationDescription" or "LocaleId" or "ServiceCounterDataType" or "MessageSecurityMode" or "BuildInfo" or "ServerStatusDataType" or "ServerState"))
            throw new InvalidOperationException("Unsupported condition model data type.");
        return type;
    }

    /// <summary>所有可执行名称必须是无转义非关键字标识符，XML文本不能成为源代码。</summary>
    private static string Identifier(XElement element, string attribute)
    {
        var value = (string?)element.Attribute(attribute);
        if (string.IsNullOrEmpty(value) || value![0] == '@' || !SyntaxFacts.IsValidIdentifier(value) || SyntaxFacts.GetKeywordKind(value) != SyntaxKind.None)
            throw new InvalidOperationException("A condition model contains an invalid identifier.");
        return value!;
    }

    /// <summary>不能静默忽略拼错的正文或嵌套字段内容。</summary>
    private static bool HasText(XElement element) => element.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value));
}
