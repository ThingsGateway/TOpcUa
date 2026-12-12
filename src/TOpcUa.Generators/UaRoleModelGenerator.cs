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
using Microsoft.CodeAnalysis.Text;

namespace TOpcUa.Generators;

/// <summary>将角色标准身份、字段和方法一次编译为静态目录，运行时不解析声明或反射构造参数。</summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaRoleModelGenerator : IIncrementalGenerator
{
    /// <summary>任意声明损坏都拒绝整个角色模型，避免发布不完整管理入口。</summary>
    private static readonly DiagnosticDescriptor InvalidSchema = new("TOPCUA067", "Invalid UA role model", "{0}", "Protocol", DiagnosticSeverity.Error, true);

    /// <summary>六属性顺序与每个Owner的数字目录一致，类型、秩和可写性共同构成固定合同。</summary>
    private static readonly string[] Fields = {
        "Identities:IdentityMappingRuleType:OneDimension:false:false", "ApplicationsExclude:Boolean:Scalar:true:true",
        "Applications:String:OneDimension:false:true", "EndpointsExclude:Boolean:Scalar:true:true",
        "Endpoints:EndpointType:OneDimension:false:true", "CustomConfiguration:Boolean:Scalar:false:true"
    };

    /// <summary>八方法的有序参数完整冻结；标准数字身份另由独立声明检查器核对。</summary>
    private static readonly string[] Methods = {
        "AddRole:RoleSet:Input.RoleName.String,Input.NamespaceUri.String,Output.RoleNodeId.NodeId",
        "RemoveRole:RoleSet:Input.RoleNodeId.NodeId", "AddIdentity:Role:Input.Rule.IdentityMappingRuleType",
        "RemoveIdentity:Role:Input.Rule.IdentityMappingRuleType", "AddApplication:Role:Input.ApplicationUri.String",
        "RemoveApplication:Role:Input.ApplicationUri.String", "AddEndpoint:Role:Input.Endpoint.EndpointType",
        "RemoveEndpoint:Role:Input.Endpoint.EndpointType"
    };

    /// <summary>仅消费角色模型，重复同名输入不能以最后一次覆盖代替完整诊断。</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var inputs = context.AdditionalTextsProvider.Where(static file => string.Equals(Path.GetFileName(file.Path), "RoleModel.xml", StringComparison.OrdinalIgnoreCase))
            .Select(static (file, token) => file.GetText(token)?.ToString() ?? string.Empty).Collect();
        context.RegisterSourceOutput(inputs, static (output, texts) => Generate(output, texts));
    }

    /// <summary>先验证全部声明再输出源码，DTD、未知属性、重复数字及不完整Owner均不能部分成功。</summary>
    private static void Generate(SourceProductionContext output, ImmutableArray<string> texts)
    {
        if (texts.IsEmpty) return;
        try
        {
            if (texts.Length != 1) throw new InvalidOperationException("Exactly one RoleModel.xml declaration is required.");
            using var source = new StringReader(texts[0]);
            using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            Validate(root, "RoleModel", "RoleSetType", "RoleSet", "AuditType", "ServerTypeServerCapabilities", "ServerTypeRoleSet", "ServerCapabilitiesTypeRoleSet");
            var fields = root.Elements("Field").ToArray(); var methods = root.Elements("Method").ToArray(); var owners = root.Elements("Owner").ToArray();
            if (fields.Length != Fields.Length || methods.Length != Methods.Length || owners.Length != 11
                || root.Elements().Count() != fields.Length + methods.Length + owners.Length)
                throw new InvalidOperationException("The role model declaration is incomplete.");
            var ids = new HashSet<uint>();
            var constants = new StringBuilder(Prefix + "/// <summary>标准角色节点的具名身份，所有数字仅由冻结声明生成。</summary>\npublic static class UaRoleIds\n{\n");
            foreach (var attribute in root.Attributes()) Constant(constants, attribute.Name.LocalName, Number(attribute.Value, ids));
            var catalog = new StringBuilder(Prefix + "/// <summary>角色字段、方法及标准实例的唯一编译期目录。</summary>\ninternal static class UaRoleDeclarations\n{\n    /// <summary>字段投影与标准节点共享精确类型及秩。</summary>\n    internal static readonly UaRoleField[] Fields = new UaRoleField[]\n    {\n");
            for (var index = 0; index < fields.Length; index++)
            {
                var field = fields[index]; Validate(field, "Field", "Name", "Type", "Rank", "Writable", "Optional");
                var shape = string.Join(":", new[] { "Name", "Type", "Rank", "Writable", "Optional" }.Select(name => (string?)field.Attribute(name)));
                if (shape != Fields[index] || field.HasElements) throw new InvalidOperationException("A role field differs from its standard contract.");
                catalog.Append("        new(\"").Append(field.Attribute("Name")!.Value).Append("\", UaNodeIds.").Append(field.Attribute("Type")!.Value)
                    .Append(", UaValueRanks.").Append(field.Attribute("Rank")!.Value).Append(", ").Append(field.Attribute("Writable")!.Value)
                    .Append(", ").Append(field.Attribute("Optional")!.Value).Append("),\n");
            }
            catalog.Append("    };\n    /// <summary>标准方法保留有序静态签名和独立的方法类型身份。</summary>\n    internal static readonly UaRoleMethod[] Methods = new UaRoleMethod[]\n    {\n");
            for (var index = 0; index < methods.Length; index++)
            {
                var method = methods[index]; var name = method.Attribute("Name")?.Value; var owner = method.Attribute("Owner")?.Value;
                var args = method.Elements().ToArray();
                var shape = name + ":" + owner + ":" + string.Join(",", args.Select(static argument => argument.Name.LocalName + "." + argument.Attribute("Name")?.Value + "." + argument.Attribute("Type")?.Value));
                if (shape != Methods[index]) throw new InvalidOperationException("A role method differs from its standard contract.");
                var attributes = new List<string> { "Name", "Owner", "TypeId", "InputId" };
                if (index == 0) attributes.Add("OutputId");
                if (owner == "RoleSet") { attributes.Add("DeclarationIds"); attributes.Add("InstanceIds"); attributes.Add("ServerDeclarationIds"); attributes.Add("CapabilitiesDeclarationIds"); }
                Validate(method, "Method", attributes.ToArray());
                foreach (var attribute in new[] { "TypeId", "InputId", "OutputId" })
                    if (method.Attribute(attribute) is { } value) Constant(constants, name + attribute, Number(value.Value, ids));
                var inputs = Arguments(args.Where(static argument => argument.Name == "Input"));
                var outputs = Arguments(args.Where(static argument => argument.Name == "Output"));
                var declaration = "Array.Empty<UaNodeId>()"; var instance = declaration; var serverDeclaration = declaration; var capabilitiesDeclaration = declaration;
                if (owner == "RoleSet")
                {
                    declaration = IdArray(constants, name + "Declaration", method.Attribute("DeclarationIds")!.Value, index == 0 ? 3 : 2, ids);
                    instance = IdArray(constants, name + "Instance", method.Attribute("InstanceIds")!.Value, index == 0 ? 3 : 2, ids);
                    serverDeclaration = IdArray(constants, name + "ServerDeclaration", method.Attribute("ServerDeclarationIds")!.Value, index == 0 ? 3 : 2, ids);
                    capabilitiesDeclaration = IdArray(constants, name + "CapabilitiesDeclaration", method.Attribute("CapabilitiesDeclarationIds")!.Value, index == 0 ? 3 : 2, ids);
                }
                catalog.Append("        new(\"").Append(name).Append("\", ").Append(owner == "RoleSet" ? "true" : "false")
                    .Append(", UaRoleIds.").Append(name).Append("TypeId, UaRoleIds.").Append(name).Append("InputId, ")
                    .Append(index == 0 ? "UaRoleIds.AddRoleOutputId" : "default").Append(", ").Append(inputs).Append(", ").Append(outputs)
                    .Append(", ").Append(declaration).Append(", ").Append(instance).Append(", ").Append(serverDeclaration).Append(", ").Append(capabilitiesDeclaration).Append("),\n");
            }
            catalog.Append("    };\n    /// <summary>类型、占位与九种标准角色的身份互不混用。</summary>\n    internal static readonly UaRoleOwner[] Owners = new UaRoleOwner[]\n    {\n");
            var ownerNames = new[] { "RoleType", "RoleNamePlaceholder", "Anonymous", "AuthenticatedUser", "TrustedApplication", "Observer", "Operator", "Engineer", "Supervisor", "ConfigureAdmin", "SecurityAdmin" };
            for (var index = 0; index < owners.Length; index++)
            {
                var owner = owners[index]; Validate(owner, "Owner", "Name", "StandardName", "Declaration", "Reserved", "Ids");
                if (owner.HasElements || owner.Attribute("Name")!.Value != ownerNames[index]
                    || owner.Attribute("Declaration")!.Value != (index < 2 ? "true" : "false")
                    || owner.Attribute("Reserved")!.Value != (index is >= 2 and <= 4 ? "true" : "false")
                    || owner.Attribute("StandardName")!.Value != (index == 0 ? "RoleType" : index == 1 ? "RoleSetType_RoleName_Placeholder" : "WellKnownRole_" + ownerNames[index]))
                    throw new InvalidOperationException("A role owner differs from the standard catalog.");
                var values = owner.Attribute("Ids")!.Value.Split(',');
                if (values.Length != 19) throw new InvalidOperationException("A role owner has an incomplete identity list.");
                var names = new List<string> { ownerNames[index] };
                foreach (var field in fields) names.Add(ownerNames[index] + field.Attribute("Name")!.Value);
                foreach (var method in methods.Skip(2)) { names.Add(ownerNames[index] + method.Attribute("Name")!.Value); names.Add(names[names.Count - 1] + "InputArguments"); }
                for (var position = 0; position < values.Length; position++) Constant(constants, names[position], Number(values[position], ids));
                catalog.Append("        new(\"").Append(ownerNames[index]).Append("\", UaRoleIds.").Append(ownerNames[index]).Append(", ")
                    .Append(Array(names.Skip(1).Take(fields.Length))).Append(", ").Append(Array(names.Skip(7).Where(static (_, position) => position % 2 == 0)))
                    .Append(", ").Append(Array(names.Skip(7).Where(static (_, position) => position % 2 != 0))).Append(", ")
                    .Append(owner.Attribute("Declaration")!.Value).Append(", ").Append(owner.Attribute("Reserved")!.Value).Append("),\n");
            }
            constants.Append("}\n"); catalog.Append("    };\n}\n\n/// <summary>一个角色属性的声明形状，不持有运行时正文。</summary>\ninternal readonly record struct UaRoleField(string Name, UaNodeId DataType, int Rank, bool Writable, bool Optional);\n\n/// <summary>方法类型、签名与RoleSet固定身份，角色实例另用Owner身份。</summary>\ninternal readonly record struct UaRoleMethod(string Name, bool RoleSet, UaNodeId TypeId, UaNodeId InputId, UaNodeId OutputId, Argument[] Inputs, Argument[] Outputs, UaNodeId[] DeclarationIds, UaNodeId[] InstanceIds, UaNodeId[] ServerDeclarationIds, UaNodeId[] CapabilitiesDeclarationIds);\n\n/// <summary>标准所有者的一组独立字段和方法身份。</summary>\ninternal readonly record struct UaRoleOwner(string Name, UaNodeId Id, UaNodeId[] Fields, UaNodeId[] Methods, UaNodeId[] Inputs, bool Declaration, bool Reserved);\n");
            output.AddSource("UaRoleIds.g.cs", SourceText.From(constants.ToString(), Encoding.UTF8));
            output.AddSource("UaRoleDeclarations.g.cs", SourceText.From(catalog.ToString(), Encoding.UTF8));
            output.AddSource("UaRoleClient.Methods.g.cs", SourceText.From(Client(methods), Encoding.UTF8));
        }
        catch (Exception exception) when (exception is XmlException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, exception.Message));
        }
    }

    /// <summary>生成文件明确使用普通静态BCL类型和既有协议目录。</summary>
    private const string Prefix = "#nullable enable\nusing System;\nusing TOpcUa.Protocol;\nnamespace TOpcUa;\n\n";

    /// <summary>元素只接受指定属性和格式空白，扩展拼写不能被静默忽略。</summary>
    private static void Validate(XElement element, string name, params string[] attributes)
    {
        if (element.Name != name || element.Attributes().Count() != attributes.Length
            || attributes.Any(attribute => element.Attribute(attribute) == null)
            || element.Nodes().OfType<XText>().Any(static text => !string.IsNullOrWhiteSpace(text.Value)))
            throw new InvalidOperationException("The role model contains unknown or missing content.");
    }

    /// <summary>标准数字必须为非零UInt32且整份目录唯一，避免后继声明悄悄覆盖前项。</summary>
    private static uint Number(string value, HashSet<uint> ids)
    {
        if (!uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result) || result == 0 || !ids.Add(result))
            throw new InvalidOperationException("A role identifier is invalid or duplicated.");
        return result;
    }

    /// <summary>具名常量是运行时唯一数字入口，中文文档说明其标准身份用途。</summary>
    private static void Constant(StringBuilder output, string name, uint value)
        => output.Append("    /// <summary>标准角色目录中").Append(name).Append("的固定节点身份。</summary>\n    public static readonly UaNodeId ")
            .Append(name).Append(" = new(").Append(value.ToString(CultureInfo.InvariantCulture)).Append("u);\n");

    /// <summary>固定RoleSet方法的独立实例与声明数字转为具名引用数组。</summary>
    private static string IdArray(StringBuilder output, string prefix, string values, int count, HashSet<uint> ids)
    {
        var parts = values.Split(','); if (parts.Length != count) throw new InvalidOperationException("A role method identity list is incomplete.");
        var names = new string[count]; var suffixes = new[] { "Method", "InputArguments", "OutputArguments" };
        for (var index = 0; index < count; index++) { names[index] = prefix + suffixes[index]; Constant(output, names[index], Number(parts[index], ids)); }
        return Array(names);
    }

    /// <summary>有序身份列表在编译期展开，不在运行时用偏移计算标准编号。</summary>
    private static string Array(IEnumerable<string> names) => "new UaNodeId[] { " + string.Join(", ", names.Select(static name => "UaRoleIds." + name)) + " }";

    /// <summary>方法参数直接引用已源生成的协议数据类型，不保存XML或反射元数据。</summary>
    private static string Arguments(IEnumerable<XElement> arguments)
    {
        var result = new StringBuilder("new Argument[] { ");
        foreach (var argument in arguments)
        {
            Validate(argument, argument.Name.LocalName, "Name", "Type");
            if (argument.HasElements) throw new InvalidOperationException("A role method parameter contains nested content.");
            result.Append("new Argument { Name = \"").Append(argument.Attribute("Name")!.Value).Append("\", DataType = UaNodeIds.")
                .Append(argument.Attribute("Type")!.Value).Append(", ValueRank = UaValueRanks.Scalar }, ");
        }
        return result.Append('}').ToString();
    }

    /// <summary>同一声明直接生成八个强类型客户端方法，结构参数走协议静态编解码而不转换为字符串。</summary>
    private static string Client(XElement[] methods)
    {
        var output = new StringBuilder(Prefix + "public sealed partial class UaRoleClient\n{\n");
        foreach (var method in methods)
        {
            var name = method.Attribute("Name")!.Value; var roleSet = method.Attribute("Owner")!.Value == "RoleSet";
            var parameters = new StringBuilder(); var values = new StringBuilder();
            if (!roleSet) parameters.Append("UaNodeId roleId, ");
            foreach (var argument in method.Elements("Input"))
            {
                var argumentName = argument.Attribute("Name")!.Value; var type = argument.Attribute("Type")!.Value;
                var variable = char.ToLowerInvariant(argumentName[0]) + argumentName.Substring(1);
                var clr = type == "String" ? "string?" : type == "NodeId" ? "UaNodeId" : type;
                parameters.Append(clr).Append(' ').Append(variable).Append(", ");
                values.Append(type is "IdentityMappingRuleType" or "EndpointType"
                    ? "new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(" + variable + "))"
                    : "new UaVariant(UaBuiltInType." + type + ", " + variable + ")").Append(", ");
            }
            output.Append("    /// <summary>按标准").Append(name).Append("签名提交一次请求，错误和取消保持远端实际结果，不重放变更。</summary>\n    public async System.Threading.Tasks.ValueTask")
                .Append(name == "AddRole" ? "<UaNodeId>" : string.Empty).Append(' ').Append(name).Append("Async(").Append(parameters)
                .Append("System.Threading.CancellationToken cancellationToken = default)\n    {\n        var result = await CallAsync(")
                .Append(roleSet ? "UaRoleIds.RoleSet, UaRoleIds." + name + "InstanceMethod" : "roleId, UaRoleIds.RoleType" + name)
                .Append(", new UaVariant[] { ").Append(values).Append("}, ").Append(name == "AddRole" ? "1" : "0")
                .Append(", cancellationToken).ConfigureAwait(false);\n");
            if (name == "AddRole") output.Append("        if (result[0].Type != UaBuiltInType.NodeId || result[0].IsArray || result[0].Dimensions != null || result[0].Value is not UaNodeId id || id.IsNull) throw InvalidResponse();\n        return id;\n");
            output.Append("    }\n");
        }
        return output.Append("}\n").ToString();
    }
}
