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
/// 将Part17声明编译为标准方法、分类绑定和强类型客户端，运行时不解析签名或反射创建协议模型。
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaAliasNamesGenerator : IIncrementalGenerator
{
    /// <summary>
    /// 整份声明失败时不输出部分可调用模型，错误身份与其他生成器保持独立。
    /// </summary>
    private static readonly DiagnosticDescriptor InvalidSchema = new("TGUA065", "Invalid UA alias names schema", "{0}", "Protocol", DiagnosticSeverity.Error, true);

    /// <summary>
    /// 同名输入作为整体编译，避免多个目录中的重复声明悄悄覆盖生成结果。
    /// </summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var inputs = context.AdditionalTextsProvider
            .Where(file => string.Equals(Path.GetFileName(file.Path), "AliasNames.xml", StringComparison.OrdinalIgnoreCase))
            .Select((file, token) => file.GetText(token)?.ToString() ?? string.Empty).Collect();
        context.RegisterSourceOutput(inputs, static (output, texts) => Generate(output, texts));
    }

    /// <summary>
    /// 参数形状、名称与分类完整验证后才生成目录和客户端，两者使用同一已验证参数顺序。
    /// </summary>
    private static void Generate(SourceProductionContext output, ImmutableArray<string> texts)
    {
        if (texts.IsEmpty) return;
        try
        {
            if (texts.Length != 1) throw new InvalidOperationException("Exactly one AliasNames.xml declaration is required.");
            using var source = new StringReader(texts[0]);
            using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            if (root.Name != "AliasNames" || root.HasAttributes || HasText(root))
                throw new InvalidOperationException("Expected an AliasNames declaration.");
            var methods = new List<string>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            var catalog = new StringBuilder(CatalogPrefix);
            var client = new StringBuilder(ClientPrefix);
            foreach (var method in root.Elements("Method"))
            {
                output.CancellationToken.ThrowIfCancellationRequested();
                var name = Identifier(method, "Name");
                var result = Identifier(method, "Result");
                var description = (string?)method.Attribute("Description");
                if (method.Attributes().Count() != 3 || HasText(method) || !names.Add(name)
                    || name is not ("FindAlias" or "FindAliasVerbose" or "AddAliasesToCategory" or "DeleteAliasesFromCategory")
                    || result != (name == "FindAlias" ? "AliasNameDataType" : name == "FindAliasVerbose" ? "AliasNameVerboseDataType" : "StatusCode")
                    || string.IsNullOrWhiteSpace(description) || description!.Any(value => char.IsControl(value) || value is '\u2028' or '\u2029'))
                    throw new InvalidOperationException("An alias method has invalid or duplicate metadata.");
                ValidateParameters(method, name);
                methods.Add(name);
                var inputs = new StringBuilder(); var outputs = new StringBuilder();
                var parameters = new StringBuilder(); var values = new StringBuilder();
                var arguments = new HashSet<string>(StringComparer.Ordinal);
                var outputCount = 0; var inputCount = 0;
                foreach (var argument in method.Elements())
                {
                    var parameter = Identifier(argument, "Name");
                    var type = Identifier(argument, "Type");
                    var rank = Identifier(argument, "Rank");
                    if (argument.Name != "Input" && argument.Name != "Output"
                        || argument.HasElements || HasText(argument) || argument.Attributes().Count() != 3
                        || !arguments.Add(parameter) || rank is not ("Scalar" or "OneDimension"))
                        throw new InvalidOperationException("Invalid or duplicate alias method parameter.");
                    if (argument.Name == "Output")
                    {
                        if (++outputCount != 1 || type != result || rank != "OneDimension")
                            throw new InvalidOperationException("An alias method must return its declared one-dimensional array.");
                        AppendArgument(outputs, parameter, type, rank);
                    }
                    else
                    {
                        if (outputCount != 0 || type is not ("String" or "NodeId" or "ExpandedNodeId")
                            || type == "NodeId" && rank != "Scalar" || type == "ExpandedNodeId" && rank != "OneDimension")
                            throw new InvalidOperationException("Invalid or out-of-order alias input parameter.");
                        inputCount++;
                        var variable = char.ToLowerInvariant(parameter[0]) + parameter.Substring(1);
                        if (variable is "categoryId" or "cancellationToken")
                            throw new InvalidOperationException("An alias input conflicts with a generated parameter.");
                        parameters.Append(type == "String" ? "string" : type == "NodeId" ? "UaNodeId" : "UaExpandedNodeId")
                            .Append(rank == "OneDimension" ? "[] " : type == "String" ? "? " : " ").Append(variable).Append(", ");
                        values.Append("new UaVariant(UaBuiltInType.").Append(type).Append(", ").Append(variable)
                            .Append(rank == "OneDimension" ? ", true), " : "), ");
                        AppendArgument(inputs, parameter, type, rank);
                    }
                }
                if (outputCount != 1 || inputCount != (name == "AddAliasesToCategory" ? 4 : 2))
                    throw new InvalidOperationException("The alias method argument count is invalid.");
                catalog.Append("        new(UaNodeIds.AliasNameCategoryType").Append(name).Append(", \"").Append(name)
                    .Append("\", UaNodeIds.AliasNameCategoryType").Append(name).Append("InputArguments, UaNodeIds.AliasNameCategoryType")
                    .Append(name).Append("OutputArguments, new Argument[] { ").Append(inputs).Append("}, new Argument[] { ").Append(outputs).Append("}),\n");
                client.Append("    /// <summary>\n    /// ").Append(Escape(description!)).Append("\n    /// </summary>\n    public async ValueTask<")
                    .Append(result == "StatusCode" ? "uint" : result).Append("[]> ").Append(name).Append("Async(UaNodeId categoryId, ")
                    .Append(parameters).Append("CancellationToken cancellationToken = default)\n    {\n");
                foreach (var input in method.Elements("Input").Where(input => (string?)input.Attribute("Rank") == "OneDimension"))
                {
                    var parameter = (string)input.Attribute("Name")!;
                    client.Append("        ArgumentNullException.ThrowIfNull(").Append(char.ToLowerInvariant(parameter[0])).Append(parameter.Substring(1)).Append(");\n");
                }
                client.Append("        var output = await CallAsync(categoryId, UaNodeIds.AliasNameCategoryType")
                    .Append(name).Append(", new UaVariant[] { ").Append(values).Append("}, cancellationToken).ConfigureAwait(false);\n");
                if (result == "StatusCode")
                    client.Append("        var statuses = Statuses(output);\n        if (statuses.Length != aliasNames.Length) throw InvalidResponse();\n        return statuses;\n");
                else client.Append("        return Structures<").Append(result).Append(">(output);\n");
                client.Append("    }\n\n");
            }
            if (methods.Count != 4) throw new InvalidOperationException("All four alias methods are required.");
            catalog.Append("    };\n\n    /// <summary>标准分类与所属实例参数身份在编译期固定。</summary>\n    internal static readonly UaAliasCategoryDeclaration[] Categories = new UaAliasCategoryDeclaration[]\n    {\n");
            var categories = new HashSet<string>(StringComparer.Ordinal);
            foreach (var category in root.Elements("Category"))
            {
                var name = Identifier(category, "Name"); var parent = Identifier(category, "Parent");
                if (category.Attributes().Count() != 2 || category.HasElements || HasText(category)
                    || name is not ("Aliases" or "TagVariables" or "Topics") || !categories.Add(name)
                    || parent != (name == "Aliases" ? "ObjectsFolder" : "Aliases"))
                    throw new InvalidOperationException("Invalid or duplicate standard alias category.");
                catalog.Append("        new(UaNodeIds.").Append(name).Append(", \"").Append(name).Append("\", UaNodeIds.")
                    .Append(parent).Append(", UaNodeIds.").Append(name).Append("LastChange, new UaAliasMethodBinding[] { ");
                foreach (var method in methods)
                    catalog.Append("new(UaNodeIds.AliasNameCategoryType").Append(method).Append(", UaNodeIds.").Append(name).Append(method)
                        .Append(", UaNodeIds.").Append(name).Append(method).Append("InputArguments, UaNodeIds.").Append(name).Append(method).Append("OutputArguments), ");
                catalog.Append("}),\n");
            }
            if (categories.Count != 3 || root.Elements().Count() != methods.Count + categories.Count)
                throw new InvalidOperationException("The standard alias category set is incomplete or contains unknown declarations.");
            catalog.Append("    };\n\n    /// <summary>后代分类占位声明仍保留独立的标准参数身份。</summary>\n    internal static readonly UaAliasMethodBinding[] PlaceholderMethods = new UaAliasMethodBinding[]\n    {\n");
            foreach (var method in methods)
                catalog.Append("        new(UaNodeIds.AliasNameCategoryType").Append(method)
                    .Append(", UaNodeIds.AliasNameCategoryTypeSubAliasNameCategoriesPlaceholder").Append(method)
                    .Append(", UaNodeIds.AliasNameCategoryTypeSubAliasNameCategoriesPlaceholder").Append(method).Append("InputArguments, UaNodeIds.AliasNameCategoryTypeSubAliasNameCategoriesPlaceholder")
                    .Append(method).Append("OutputArguments),\n");
            catalog.Append(CatalogSuffix); client.Append("}\n");
            output.AddSource("UaAliasDeclarations.g.cs", SourceText.From(catalog.ToString(), Encoding.UTF8));
            output.AddSource("UaAliasNamesClient.g.cs", SourceText.From(client.ToString(), Encoding.UTF8));
        }
        catch (Exception error) when (error is XmlException or InvalidOperationException or ArgumentException)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, error.Message));
        }
    }

    /// <summary>
    /// 只允许合法且非关键字的C#标识符，声明文本不能注入生成源码。
    /// </summary>
    private static string Identifier(XElement element, string attribute)
    {
        var value = (string?)element.Attribute(attribute);
        if (string.IsNullOrEmpty(value) || value![0] == '@' || !SyntaxFacts.IsValidIdentifier(value) || SyntaxFacts.GetKeywordKind(value) != SyntaxKind.None)
            throw new InvalidOperationException("An alias declaration contains an invalid identifier.");
        return value!;
    }

    /// <summary>
    /// 保留线参数名称、顺序与秩，方法类型和实例共享同一份签名来源。
    /// </summary>
    private static void AppendArgument(StringBuilder code, string name, string type, string rank)
        => code.Append("new Argument { Name = \"").Append(name).Append("\", DataType = UaNodeIds.").Append(type)
            .Append(", ValueRank = UaValueRanks.").Append(rank).Append(" }, ");

    /// <summary>
    /// 标准方法的参数名称和顺序也是线合同，不能只核对数量后生成一个错误的可调用入口。
    /// </summary>
    private static void ValidateParameters(XElement method, string name)
    {
        var expected = name switch
        {
            "FindAlias" => new[] { "Input:AliasNameSearchPattern:String:Scalar", "Input:ReferenceTypeFilter:NodeId:Scalar", "Output:AliasNodeList:AliasNameDataType:OneDimension" },
            "FindAliasVerbose" => new[] { "Input:AliasNameSearchPattern:String:Scalar", "Input:ReferenceTypeFilter:NodeId:Scalar", "Output:AliasNodeList:AliasNameVerboseDataType:OneDimension" },
            "AddAliasesToCategory" => new[] { "Input:AliasNames:String:OneDimension", "Input:TargetNodes:ExpandedNodeId:OneDimension", "Input:TargetServers:String:OneDimension", "Input:TargetReferenceType:NodeId:Scalar", "Output:ErrorCodes:StatusCode:OneDimension" },
            _ => new[] { "Input:AliasNames:String:OneDimension", "Input:TargetNodes:ExpandedNodeId:OneDimension", "Output:ErrorCodes:StatusCode:OneDimension" }
        };
        var actual = method.Elements().Select(argument => argument.Name + ":" + (string?)argument.Attribute("Name") + ":"
            + (string?)argument.Attribute("Type") + ":" + (string?)argument.Attribute("Rank"));
        if (!actual.SequenceEqual(expected, StringComparer.Ordinal))
            throw new InvalidOperationException("The alias method signature differs from the standard contract.");
    }

    /// <summary>
    /// 说明文本转为合法XML文档内容，不改变其中文含义。
    /// </summary>
    private static string Escape(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>
    /// 只允许格式空白，声明节点中的额外正文不能被解析器静默忽略。
    /// </summary>
    private static bool HasText(XElement element) => element.Nodes().OfType<XText>().Any(node => !string.IsNullOrWhiteSpace(node.Value));

    /// <summary>
    /// 元数据类型只在驱动内部消费，数组在方法构造边界再次复制。
    /// </summary>
    private const string CatalogPrefix = "#nullable enable\nusing TGateway.OpcUa.Protocol;\nnamespace TGateway.OpcUa;\n\n/// <summary>Part17的编译期方法及标准分类目录，不解析运行时XML。</summary>\ninternal static class UaAliasDeclarations\n{\n    /// <summary>四个标准方法的独立签名及类型身份。</summary>\n    internal static readonly UaAliasMethod[] Methods = new UaAliasMethod[]\n    {\n";

    /// <summary>
    /// 简单元数据记录与同一生成目录紧密关联，不携带独立资源或执行流程。
    /// </summary>
    private const string CatalogSuffix = "    };\n}\n\n/// <summary>一个标准方法的签名，实例绑定使用独立节点身份。</summary>\ninternal readonly record struct UaAliasMethod(UaNodeId Id, string Name, UaNodeId InputId, UaNodeId OutputId, Argument[] Inputs, Argument[] Outputs);\n/// <summary>类型方法与实例方法及参数节点的准确身份。</summary>\ninternal readonly record struct UaAliasMethodBinding(UaNodeId DeclarationId, UaNodeId Id, UaNodeId InputId, UaNodeId OutputId);\n/// <summary>标准分类在Objects或Aliases下的组织关系和方法节点。</summary>\ninternal readonly record struct UaAliasCategoryDeclaration(UaNodeId Id, string Name, UaNodeId ParentId, UaNodeId LastChangeId, UaAliasMethodBinding[] Methods);\n";

    /// <summary>
    /// 高层客户端借用既有服务传输，所有请求和结构编码均由编译期生成的协议实现处理。
    /// </summary>
    private const string ClientPrefix = "#nullable enable\nusing System;\nusing System.Threading;\nusing System.Threading.Tasks;\nusing TGateway.OpcUa.Protocol;\nnamespace TGateway.OpcUa;\n\npublic sealed partial class UaAliasNamesClient\n{\n";
}
