using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace TOpcUa.Generators;

/// <summary>
/// 将Part5字段编译成公开配置、静态节点目录及双向值投影，运行时不解析XML或反射属性。
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaNamespaceMetadataGenerator : IIncrementalGenerator
{
    /// <summary>非法声明整体拒绝，不能生成字段缺失或可选性错误的成功模型。</summary>
    private static readonly DiagnosticDescriptor InvalidSchema = new("TOPCUA066", "Invalid UA namespace metadata schema", "{0}", "Protocol", DiagnosticSeverity.Error, true);

    /// <summary>标准字段名称、类型、秩及可选性构成固定线合同，描述文本不参与协议身份。</summary>
    private static readonly string[] Contracts = {
        "NamespaceUri:String:Scalar:false", "NamespaceVersion:String:Scalar:false", "NamespacePublicationDate:DateTime:Scalar:false",
        "IsNamespaceSubset:Boolean:Scalar:false", "StaticNodeIdTypes:IdType:OneDimension:false", "StaticNumericNodeIdRange:NumericRange:OneDimension:false",
        "StaticStringNodeIdPattern:String:Scalar:false", "DefaultRolePermissions:RolePermissionType:OneDimension:true",
        "DefaultUserRolePermissions:RolePermissionType:OneDimension:true", "DefaultAccessRestrictions:AccessRestrictionType:Scalar:true",
        "ConfigurationVersion:VersionTime:Scalar:true", "ModelVersion:SemanticVersionString:Scalar:true"
    };

    /// <summary>同名输入合并验证，增量删除输入时不保留上一次生成的配置。</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var inputs = context.AdditionalTextsProvider
            .Where(static file => string.Equals(Path.GetFileName(file.Path), "NamespaceMetadata.xml", StringComparison.OrdinalIgnoreCase))
            .Select(static (file, token) => file.GetText(token)?.ToString() ?? string.Empty).Collect();
        context.RegisterSourceOutput(inputs, static (output, texts) => Generate(output, texts));
    }

    /// <summary>完整核对字段后一次输出配置和投影，DTD、额外文本及未知属性均不能被静默忽略。</summary>
    private static void Generate(SourceProductionContext output, ImmutableArray<string> texts)
    {
        if (texts.IsEmpty) return;
        try
        {
            if (texts.Length != 1) throw new InvalidOperationException("Exactly one NamespaceMetadata.xml declaration is required.");
            using var source = new StringReader(texts[0]);
            using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            if (root.Name != "NamespaceMetadata" || root.HasAttributes || UaModelDeclaration.HasText(root))
                throw new InvalidOperationException("The namespace metadata root is invalid.");
            var fields = root.Elements("Field").ToArray();
            var method = root.Element("Method");
            if (fields.Length != Contracts.Length || root.Elements().Count() != Contracts.Length + 1 || method == null
                || method.Attributes().Count() != 3 || (string?)method.Attribute("Name") != "ExportNamespace"
                || (string?)method.Attribute("Inputs") != "0" || (string?)method.Attribute("Outputs") != "0" || method.HasElements || UaModelDeclaration.HasText(method))
                throw new InvalidOperationException("The namespace metadata field set or export method is incomplete.");
            var model = new StringBuilder("#nullable enable\nusing System;\nusing TOpcUa.Protocol;\nnamespace TOpcUa;\n\n/// <summary>独立命名空间元数据配置，安装及返回边界复制可变数组和角色正文。</summary>\npublic sealed record UaNamespaceMetadata\n{\n");
            var layout = new StringBuilder("#nullable enable\nusing System;\nusing TOpcUa.Protocol;\nnamespace TOpcUa;\n\n/// <summary>Part5字段的唯一编译期目录，配置、节点和客户端共用准确线形状。</summary>\ninternal static class UaNamespaceMetadataLayout\n{\n    /// <summary>必选和可选属性保留独立标准类型、占位及namespace0实例身份。</summary>\n    internal static readonly UaNamespaceMetadataField[] Fields = new UaNamespaceMetadataField[]\n    {\n");
            var read = new StringBuilder(); var present = new StringBuilder(); var decode = new StringBuilder();
            for (var index = 0; index < fields.Length; index++)
            {
                var field = fields[index];
                if (field.Name != "Field" || field.Attributes().Count() != 5 || field.HasElements || UaModelDeclaration.HasText(field)
                    || field.Attributes().Any(static attribute => attribute.Name.LocalName is not ("Name" or "Type" or "Rank" or "Optional" or "Description")))
                    throw new InvalidOperationException("A namespace metadata field contains unknown content.");
                var name = (string?)field.Attribute("Name"); var type = (string?)field.Attribute("Type");
                var rank = (string?)field.Attribute("Rank"); var optional = (string?)field.Attribute("Optional");
                var description = (string?)field.Attribute("Description");
                if (name + ":" + type + ":" + rank + ":" + optional != Contracts[index] || string.IsNullOrWhiteSpace(description)
                    || description!.IndexOfAny(new[] { '\r', '\n', '\u2028', '\u2029' }) >= 0)
                    throw new InvalidOperationException("A namespace metadata field differs from the standard contract.");
                var array = rank == "OneDimension"; var nullable = optional == "true";
                var clr = type switch
                {
                    "String" or "SemanticVersionString" or "NumericRange" => "string",
                    "Boolean" => "bool",
                    "DateTime" => "DateTime",
                    "VersionTime" => "uint",
                    _ => type!
                };
                model.Append("    /// <summary>").Append(Escape(description!)).Append("</summary>\n    public ").Append(clr)
                    .Append(array ? "[]" : string.Empty).Append(nullable ? "?" : string.Empty).Append(' ').Append(name).Append(" { get; init; }");
                if (!nullable) model.Append(array ? " = Array.Empty<" + clr + ">();" : clr == "string" ? " = string.Empty;"
                    : clr == "DateTime" ? " = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);" : string.Empty);
                model.Append('\n');
                layout.Append("        new(\"").Append(name).Append("\", UaNodeIds.").Append(type).Append(", UaValueRanks.").Append(rank)
                    .Append(", ").Append(optional).Append(", UaNodeIds.NamespaceMetadataType").Append(name)
                    .Append(", UaNodeIds.NamespacesTypeNamespaceIdentifierPlaceholder").Append(name).Append(", UaNodeIds.OPCUANamespaceMetadata").Append(name).Append("),\n");
                var value = "snapshot.Metadata." + name;
                var builtIn = type switch
                {
                    "NumericRange" or "SemanticVersionString" => "String",
                    "IdType" => "Int32",
                    "RolePermissionType" => "ExtensionObject",
                    "AccessRestrictionType" => "UInt16",
                    "VersionTime" => "UInt32",
                    _ => type!
                };
                var expression = type switch
                {
                    "IdType" => "Array.ConvertAll(" + value + ", static item => (int)item)",
                    "RolePermissionType" => "snapshot." + (name == "DefaultRolePermissions" ? "RolePermissions" : "UserRolePermissions") + "?.Encode()",
                    "AccessRestrictionType" => "(ushort)" + value + ".GetValueOrDefault()",
                    "VersionTime" => value + ".GetValueOrDefault()",
                    _ when array => value + ".AsSpan().ToArray()",
                    _ => value
                };
                read.Append("        \"").Append(name).Append("\" => new(UaBuiltInType.").Append(builtIn).Append(", ").Append(expression).Append(array ? ", true" : string.Empty).Append("),\n");
                present.Append("        \"").Append(name).Append("\" => ").Append(nullable ? "metadata." + name + " != null" : "true").Append(",\n");
                var decodeValue = type switch
                {
                    "IdType" => "UaNamespaceMetadataClient.Kinds(values[" + index + "])",
                    "RolePermissionType" => "UaNamespaceMetadataClient.Roles(values[" + index + "])",
                    "AccessRestrictionType" => "(AccessRestrictionType)UaNamespaceMetadataClient.Scalar<ushort>(values[" + index + "], UaBuiltInType.UInt16)",
                    _ => "UaNamespaceMetadataClient." + (array ? "Array" : "Scalar") + "<" + clr + ">(values[" + index + "], UaBuiltInType." + builtIn + ")"
                };
                decode.Append("        ").Append(name).Append(" = ").Append(nullable ? "present[" + index + "] ? " : string.Empty).Append(decodeValue)
                    .Append(nullable ? " : null" : string.Empty).Append(",\n");
            }
            model.Append("}\n");
            layout.Append("    };\n    /// <summary>可选属性只有显式配置时才进入模型，缺失和明确零值分别保留。</summary>\n    internal static bool IsPresent(UaNamespaceMetadata metadata, string name) => name switch\n    {\n")
                .Append(present).Append("        _ => false\n    };\n    /// <summary>按声明直接投影，响应取得独占数组而不反射配置成员。</summary>\n    internal static UaVariant Read(UaNamespaceMetadataSnapshot snapshot, string name) => name switch\n    {\n")
                .Append(read).Append("        _ => throw new UaException(UaStatusCodes.BadAttributeIdInvalid, \"Unknown namespace metadata field.\")\n    };\n    /// <summary>客户端按同一字段目录重建强类型配置，不把损坏可选值伪装成缺省值。</summary>\n    internal static UaNamespaceMetadata Decode(UaVariant[] values, bool[] present) => new()\n    {\n")
                .Append(decode).Append("    };\n    /// <summary>标准导出方法没有输入和输出，业务回调只接收真实调用上下文和取消。</summary>\n    internal static UaMethod BindExport(UaMethodHandler handler, bool executable = true) => new(Array.Empty<Argument>(), Array.Empty<Argument>(), handler) { Executable = executable };\n}\n\n/// <summary>一个字段的线形状及三套准确标准身份，不携带运行时资源。</summary>\ninternal readonly record struct UaNamespaceMetadataField(string Name, UaNodeId DataType, int Rank, bool Optional, UaNodeId TypeId, UaNodeId PlaceholderId, UaNodeId StandardId);\n");
            output.AddSource("UaNamespaceMetadata.g.cs", SourceText.From(model.ToString(), Encoding.UTF8));
            output.AddSource("UaNamespaceMetadataLayout.g.cs", SourceText.From(layout.ToString(), Encoding.UTF8));
        }
        catch (Exception exception) when (exception is XmlException or InvalidOperationException or ArgumentException)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, exception.Message));
        }
    }
    /// <summary>中文说明转为合法XML文档，不允许输入截断生成源码的注释。</summary>
    private static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}
