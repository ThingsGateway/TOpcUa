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

/// <summary>将标准用户管理身份、四属性、四方法签名与强类型客户端编译到实际运行链路。</summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaUserManagementGenerator : IIncrementalGenerator
{
    /// <summary>声明错误整体拒绝，不留下缺失参数或沿用旧数字身份的生成结果。</summary>
    private static readonly DiagnosticDescriptor InvalidSchema = new("TOPCUA068", "Invalid UA user management schema", "{0}", "Protocol", DiagnosticSeverity.Error, true);

    /// <summary>属性的类型、秩与可选性固定，具体数字身份通过独立冻结资料核对。</summary>
    private static readonly string[] FieldContracts = {
        "Users:UserManagementDataType:OneDimension:false", "PasswordLength:Range:Scalar:false",
        "PasswordOptions:PasswordOptionsMask:Scalar:false", "PasswordRestrictions:LocalizedText:Scalar:true"
    };

    /// <summary>线参数顺序包含Modify选择位，不能由客户端便利参数覆盖标准方法合同。</summary>
    private static readonly string[] MethodContracts = {
        "AddUser:UserName.String,Password.String,UserConfiguration.UserConfigurationMask,Description.String",
        "ModifyUser:UserName.String,ModifyPassword.Boolean,Password.String,ModifyUserConfiguration.Boolean,UserConfiguration.UserConfigurationMask,ModifyDescription.Boolean,Description.String",
        "RemoveUser:UserName.String", "ChangePassword:OldPassword.String,NewPassword.String"
    };

    /// <summary>只观察具名AdditionalFile，删除、替换和重复输入都进入同一增量输出门禁。</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var inputs = context.AdditionalTextsProvider
            .Where(static file => string.Equals(Path.GetFileName(file.Path), "UserManagement.xml", StringComparison.OrdinalIgnoreCase))
            .Select(static (file, token) => file.GetText(token)?.ToString() ?? string.Empty).Collect();
        context.RegisterSourceOutput(inputs, static (output, texts) => Generate(output, texts));
    }

    /// <summary>全部节点和签名验证成功后才AddSource，运行时不需要XML、反射或动态代码。</summary>
    private static void Generate(SourceProductionContext output, ImmutableArray<string> texts)
    {
        if (texts.IsEmpty) return;
        try
        {
            if (texts.Length != 1) throw new InvalidOperationException("Exactly one UserManagement.xml declaration is required.");
            using var source = new StringReader(texts[0]);
            using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            Validate(root, "UserManagement", "TypeId", "InstanceId", "ConfigurationTypeId", "ConfigurationId");
            var fields = root.Elements("Field").ToArray(); var methods = root.Elements("Method").ToArray();
            if (fields.Length != FieldContracts.Length || methods.Length != MethodContracts.Length || root.Elements().Count() != fields.Length + methods.Length)
                throw new InvalidOperationException("The user management declaration is incomplete.");
            const string prefix = "#nullable enable\nusing System;\nusing System.Threading;\nusing System.Threading.Tasks;\nusing TOpcUa.Protocol;\nnamespace TOpcUa;\n\n";
            var ids = new HashSet<uint>();
            var constants = new StringBuilder(prefix + "/// <summary>标准用户管理节点的具名身份，类型、声明和实例分别保存。</summary>\npublic static class UaUserManagementIds\n{\n");
            foreach (var attribute in root.Attributes()) Constant(constants, attribute.Name.LocalName, attribute.Value, ids);
            var catalog = new StringBuilder(prefix + "/// <summary>用户管理字段与四方法的源生成运行目录。</summary>\ninternal static class UaUserManagementDeclarations\n{\n    /// <summary>标准字段用于模型安装与客户端批量读取。</summary>\n    internal static readonly UaUserManagementField[] Fields = new UaUserManagementField[]\n    {\n");
            foreach (var field in fields)
            {
                Validate(field, "Field", "Name", "Type", "Rank", "Optional", "DeclarationId", "InstanceId");
                var index = Array.IndexOf(fields, field); var name = field.Attribute("Name")!.Value;
                if (field.HasElements || string.Join(":", new[] { "Name", "Type", "Rank", "Optional" }.Select(key => field.Attribute(key)!.Value)) != FieldContracts[index])
                    throw new InvalidOperationException("A user management field differs from its standard contract.");
                Constant(constants, name + "DeclarationId", field.Attribute("DeclarationId")!.Value, ids);
                Constant(constants, name + "InstanceId", field.Attribute("InstanceId")!.Value, ids);
                catalog.Append("        new(\"").Append(name).Append("\", UaUserManagementIds.").Append(name).Append("DeclarationId, UaUserManagementIds.").Append(name)
                    .Append("InstanceId, ").Append(DataType(field.Attribute("Type")!.Value)).Append(", UaValueRanks.").Append(field.Attribute("Rank")!.Value)
                    .Append(", ").Append(field.Attribute("Optional")!.Value).Append("),\n");
            }
            catalog.Append("    };\n    /// <summary>方法的三组身份和有序Argument共同约束客户端与服务端。</summary>\n    internal static readonly UaUserManagementMethod[] Methods = new UaUserManagementMethod[]\n    {\n");
            var client = new StringBuilder(prefix + "/// <summary>用户管理的强类型方法入口由同一标准签名生成。</summary>\npublic sealed partial class UaUserManagementClient\n{\n");
            for (var index = 0; index < methods.Length; index++)
            {
                var method = methods[index]; Validate(method, "Method", "Name", "TypeId", "InputTypeId", "DeclarationId", "InputDeclarationId", "InstanceId", "InputInstanceId");
                var name = method.Attribute("Name")!.Value; var arguments = method.Elements().ToArray();
                if (name + ":" + string.Join(",", arguments.Select(static argument => argument.Attribute("Name")?.Value + "." + argument.Attribute("Type")?.Value)) != MethodContracts[index])
                    throw new InvalidOperationException("A user management method differs from its standard contract.");
                foreach (var key in new[] { "TypeId", "InputTypeId", "DeclarationId", "InputDeclarationId", "InstanceId", "InputInstanceId" })
                    Constant(constants, name + key, method.Attribute(key)!.Value, ids);
                catalog.Append("        new(\"").Append(name).Append("\", ");
                foreach (var key in new[] { "TypeId", "InputTypeId", "DeclarationId", "InputDeclarationId", "InstanceId", "InputInstanceId" })
                    catalog.Append("UaUserManagementIds.").Append(name).Append(key).Append(", ");
                catalog.Append("new Argument[] { ");
                var parameters = new List<string>(); var values = new List<string>();
                foreach (var argument in arguments)
                {
                    Validate(argument, "Input", "Name", "Type");
                    if (argument.HasElements) throw new InvalidOperationException("A user management argument cannot contain child elements.");
                    var argumentName = argument.Attribute("Name")!.Value; var type = argument.Attribute("Type")!.Value;
                    var parameter = char.ToLowerInvariant(argumentName[0]) + argumentName.Substring(1);
                    parameters.Add((type == "String" ? "string?" : type == "Boolean" ? "bool" : "UserConfigurationMask") + " " + parameter);
                    values.Add(type == "String" ? "new UaVariant(UaBuiltInType.String, " + parameter + ")" : type == "Boolean"
                        ? "UaVariant.FromBoolean(" + parameter + ")" : "UaVariant.FromUInt32((uint)" + parameter + ")");
                    catalog.Append("new() { Name = \"").Append(argumentName).Append("\", DataType = ").Append(DataType(type)).Append(", ValueRank = UaValueRanks.Scalar }, ");
                }
                catalog.Append("}),\n");
                client.Append("    /// <summary>按标准有序参数执行").Append(name).Append("，变更只发送一次并核对全部结果。</summary>\n    public ValueTask ")
                    .Append(name).Append("Async(").Append(string.Join(", ", parameters)).Append(", CancellationToken cancellationToken = default)\n        => CallAsync(UaUserManagementDeclarations.Methods[")
                    .Append(index.ToString(CultureInfo.InvariantCulture)).Append("], new UaVariant[] { ").Append(string.Join(", ", values)).Append(" }, cancellationToken);\n\n");
            }
            constants.Append("}\n"); catalog.Append("    };\n}\n"); client.Append("}\n");
            output.AddSource("UaUserManagementIds.g.cs", SourceText.From(constants.ToString(), Encoding.UTF8));
            output.AddSource("UaUserManagementDeclarations.g.cs", SourceText.From(catalog.ToString(), Encoding.UTF8));
            output.AddSource("UaUserManagementClient.g.cs", SourceText.From(client.ToString(), Encoding.UTF8));
        }
        catch (Exception exception) when (exception is XmlException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, exception.Message));
        }
    }

    /// <summary>所有标准数字必须非零且唯一，调用处只使用生成后的具名NodeId。</summary>
    private static void Constant(StringBuilder output, string name, string text, HashSet<uint> ids)
    {
        var value = uint.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
        if (value == 0 || !ids.Add(value)) throw new InvalidOperationException("User management node identifiers must be unique and nonzero.");
        output.Append("    /// <summary>标准").Append(name).Append("节点身份。</summary>\n    public static readonly UaNodeId ").Append(name)
            .Append(" = new(").Append(value.ToString(CultureInfo.InvariantCulture)).Append("u);\n");
    }

    /// <summary>业务标准类型来自协议生成的具名数据类型目录，基础类型仍复用标准节点目录。</summary>
    private static string DataType(string name) => name is "UserManagementDataType" or "PasswordOptionsMask" or "UserConfigurationMask"
        ? "new UaNodeId(UaDataTypeIds." + name + ")" : "UaNodeIds." + name;

    /// <summary>未知属性、命名空间和非空文本不能被误当作允许的扩展输入。</summary>
    private static void Validate(XElement element, string name, params string[] attributes)
    {
        if (element.Name != name || element.Attributes().Count() != attributes.Length || attributes.Any(attribute => element.Attribute(attribute) == null)
            || element.Nodes().OfType<XText>().Any(static text => !string.IsNullOrWhiteSpace(text.Value)))
            throw new InvalidOperationException("The user management declaration contains an unexpected element or attribute.");
    }
}
