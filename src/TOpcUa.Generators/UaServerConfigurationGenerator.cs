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

/// <summary>把在线配置的具名身份、完整签名和强类型调用编译到客户端及服务器的真实链路。</summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaServerConfigurationGenerator : IIncrementalGenerator
{
    /// <summary>错误声明整体拒绝，防止生成器留下可调用的半份配置合同。</summary>
    private static readonly DiagnosticDescriptor InvalidSchema = new("TOPCUA069", "Invalid UA server configuration schema", "{0}", "Protocol", DiagnosticSeverity.Error, true);
    /// <summary>标准属性的固定顺序和线类型，数字身份从声明输入进入具名目录。</summary>
    private static readonly string[] Fields = { "ServerCapabilities.String.true|false", "SupportedPrivateKeyFormats.String.true|true", "MaxTrustListSize.UInt32.false|true", "MulticastDnsEnabled.Boolean.false|false",
        "ApplicationUri.UriString.false|true", "ProductUri.UriString.false|true", "ApplicationType.ApplicationType.false|true", "ApplicationNames.LocalizedText.true|true", "HasSecureElement.Boolean.false|true",
        "SupportsTransactions.Boolean.false|true", "InApplicationSetup.Boolean.false|true" };
    /// <summary>标准事务诊断六字段使用同一有序合同，三个布局不允许缺字段或换序。</summary>
    private static readonly string[] DiagnosticFields = { "StartTime", "EndTime", "Result", "AffectedTrustLists", "AffectedCertificateGroups", "Errors" };
    /// <summary>所有运行时必需身份形成封闭目录，缺项和额外身份不能生成半份模型。</summary>
    private static readonly string[] Identifiers = { "CertificateGroupsType", "CertificateGroupType", "CertificateGroupsDeclaration", "CertificateGroups",
        "DefaultApplicationGroupDeclaration", "DefaultApplicationGroup", "CertificateTypesDeclaration", "CertificateTypes",
        "CertificateTypesGroupDeclaration", "DefaultApplicationGroupFolderDeclaration", "CertificateTypesFolderDeclaration",
        "RsaSha256ApplicationCertificateType", "RsaMinApplicationCertificateType", "CertificateType", "ApplicationCertificateType", "EccApplicationCertificateType", "EccNistP256ApplicationCertificateType", "EccNistP384ApplicationCertificateType",
        "EccBrainpoolP256r1ApplicationCertificateType", "EccBrainpoolP384r1ApplicationCertificateType",
        "PurposeGroupDeclaration", "PurposeFolderDeclaration", "PurposeDeclaration", "Purpose",
        "DefaultUserTokenGroupFolderDeclaration", "DefaultUserTokenGroupDeclaration", "DefaultUserTokenGroup", "UserCertificateTypesFolderDeclaration",
        "UserCertificateTypesDeclaration", "UserCertificateTypes", "UserPurposeFolderDeclaration", "UserPurposeDeclaration", "UserPurpose", "UserCertificateType",
        "DefaultHttpsGroupFolderDeclaration", "DefaultHttpsGroupDeclaration", "DefaultHttpsGroup", "HttpsCertificateTypesFolderDeclaration",
        "HttpsCertificateTypesDeclaration", "HttpsCertificateTypes", "HttpsPurposeFolderDeclaration", "HttpsPurposeDeclaration", "HttpsPurpose", "HttpsCertificateType" };
    /// <summary>完整有序参数防止删项、重排及错误数组形状生成可编译但不兼容的API。</summary>
    private static readonly string[] Methods = {
        "UpdateCertificate|CertificateGroupId.NodeId.false,CertificateTypeId.NodeId.false,Certificate.ByteString.false,IssuerCertificates.ByteString.true,PrivateKeyFormat.String.false,PrivateKey.ByteString.false|ApplyChangesRequired.Boolean.false|true",
        "CreateSigningRequest|CertificateGroupId.NodeId.false,CertificateTypeId.NodeId.false,SubjectName.String.false,RegeneratePrivateKey.Boolean.false,Nonce.ByteString.false|CertificateRequest.ByteString.false|true",
        "ApplyChanges|||false", "GetRejectedList||Certificates.ByteString.true|false", "GetCertificates|CertificateGroupId.NodeId.false|CertificateTypeIds.NodeId.true,Certificates.ByteString.true|false",
        "CancelChanges|||false", "ResetToServerDefaults|||false",
        "CreateSelfSignedCertificate|CertificateGroupId.NodeId.false,CertificateTypeId.NodeId.false,SubjectName.String.false,DnsNames.String.true,IpAddresses.String.true,LifetimeInDays.UInt16.false,KeySizeInBits.UInt16.false|Certificate.ByteString.false|false",
        "DeleteCertificate|CertificateGroupId.NodeId.false,CertificateTypeId.NodeId.false||false"
    };

    /// <summary>对应AdditionalFile的重复、删除和替换均触发一次完整增量计算。</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var inputs = context.AdditionalTextsProvider.Where(static file => string.Equals(Path.GetFileName(file.Path), "ServerConfiguration.xml", StringComparison.OrdinalIgnoreCase))
            .Select(static (file, token) => file.GetText(token)?.ToString() ?? string.Empty).Collect();
        context.RegisterSourceOutput(inputs, static (output, inputs) => Generate(output, inputs));
    }

    /// <summary>整份模型验证后才发布源码，运行时不需要XML、反射或动态代码。</summary>
    private static void Generate(SourceProductionContext output, ImmutableArray<string> inputs)
    {
        if (inputs.IsEmpty) return;
        try
        {
            if (inputs.Length != 1) throw new InvalidOperationException("Exactly one ServerConfiguration.xml declaration is required.");
            using var text = new StringReader(inputs[0]);
            using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            Validate(root, "ServerConfiguration", "TypeId", "InstanceId");
            var fields = root.Elements("Field").ToArray(); var methods = root.Elements("Method").ToArray(); var identifiers = root.Elements("Identifier").ToArray();
            var diagnostics = root.Elements("Diagnostics").ToArray(); var groupRejected = root.Elements("GroupRejected").ToArray();
            if (fields.Length != Fields.Length || methods.Length != Methods.Length
                || !diagnostics.Select(static item => item.Attribute("Name")?.Value).SequenceEqual(new[] { "Type", "Declaration", "Instance" })
                || !identifiers.Select(static item => item.Attribute("Name")?.Value).SequenceEqual(Identifiers)
                || !groupRejected.Select(static item => item.Attribute("Name")?.Value).SequenceEqual(new[] { "Group", "Folder", "Declaration", "Instance", "UserFolder", "UserDeclaration", "UserInstance", "HttpsFolder", "HttpsDeclaration", "HttpsInstance" })
                || root.Elements().Count() != fields.Length + methods.Length + identifiers.Length + diagnostics.Length + groupRejected.Length)
                throw new InvalidOperationException("The server configuration declaration is incomplete.");
            const string prefix = "#nullable enable\nusing System;\nusing System.Threading;\nusing System.Threading.Tasks;\nusing TOpcUa.Protocol;\nnamespace TOpcUa;\n\n";
            var constants = new StringBuilder(prefix + "/// <summary>在线配置的标准节点身份，调用方无需散写数字NodeId。</summary>\npublic static class UaServerConfigurationIds\n{\n");
            var catalog = new StringBuilder(prefix + "/// <summary>客户端和服务端共同使用的静态配置合同。</summary>\ninternal static class UaServerConfigurationDeclarations\n{\n    /// <summary>标准配置属性的声明和实例。</summary>\n    internal static readonly UaServerConfigurationField[] Fields = new UaServerConfigurationField[]\n    {\n");
            var client = new StringBuilder(prefix + "/// <summary>标准在线配置方法的强类型入口，不自动重放请求。</summary>\npublic sealed partial class UaServerConfigurationClient\n{\n");
            var ids = new HashSet<uint>(); var names = new HashSet<string>(StringComparer.Ordinal);
            Constant(constants, "TypeId", root.Attribute("TypeId")!.Value, ids, names);
            Constant(constants, "InstanceId", root.Attribute("InstanceId")!.Value, ids, names);
            for (var index = 0; index < fields.Length; index++)
            {
                var field = fields[index]; Validate(field, "Field", "Name", "Type", "Array", "DeclarationId", "InstanceId", "Optional");
                if (field.HasElements || Contract(field) + "|" + field.Attribute("Optional")!.Value != Fields[index]) throw new InvalidOperationException("A configuration field differs from its standard contract.");
                var name = field.Attribute("Name")!.Value;
                Constant(constants, name + "DeclarationId", field.Attribute("DeclarationId")!.Value, ids, names);
                Constant(constants, name + "InstanceId", field.Attribute("InstanceId")!.Value, ids, names);
                catalog.Append("        new(\"").Append(name).Append("\", UaServerConfigurationIds.").Append(name).Append("DeclarationId, UaServerConfigurationIds.").Append(name)
                    .Append("InstanceId, ").Append(Argument(field)).Append(", ").Append(field.Attribute("Optional")!.Value).Append("),\n");
            }
            catalog.Append("    };\n    /// <summary>完整有序输入输出及消息保护要求。</summary>\n    internal static readonly UaServerConfigurationMethod[] Methods = new UaServerConfigurationMethod[]\n    {\n");
            for (var index = 0; index < methods.Length; index++)
            {
                var method = methods[index]; Validate(method, "Method", "Name", "TypeId", "InputTypeId", "OutputTypeId", "DeclarationId", "InputDeclarationId", "OutputDeclarationId", "InstanceId", "InputInstanceId", "OutputInstanceId", "Encrypted");
                var name = method.Attribute("Name")!.Value; var input = method.Elements("Input").ToArray(); var result = method.Elements("Output").ToArray();
                if (name + "|" + string.Join(",", input.Select(Contract)) + "|" + string.Join(",", result.Select(Contract)) + "|" + method.Attribute("Encrypted")!.Value != Methods[index]
                    || method.Elements().Count() != input.Length + result.Length)
                    throw new InvalidOperationException("A configuration method differs from its standard contract.");
                foreach (var argument in method.Elements())
                {
                    Validate(argument, argument.Name.LocalName, "Name", "Type", "Array");
                    if (argument.HasElements) throw new InvalidOperationException("A configuration argument cannot contain child elements.");
                }
                foreach (var key in new[] { "TypeId", "InputTypeId", "OutputTypeId", "DeclarationId", "InputDeclarationId", "OutputDeclarationId", "InstanceId", "InputInstanceId", "OutputInstanceId" })
                {
                    var value = method.Attribute(key)!.Value;
                    var absent = key.EndsWith("TypeId", StringComparison.Ordinal) && name is "ApplyChanges" or "CancelChanges" or "ResetToServerDefaults"
                        || key.StartsWith("Input", StringComparison.Ordinal) && input.Length == 0 || key.StartsWith("Output", StringComparison.Ordinal) && result.Length == 0;
                    if (absent) { if (value != "0") throw new InvalidOperationException("An absent argument property requires a null identifier."); }
                    else Constant(constants, name + key, value, ids, names);
                }
                catalog.Append("        new(\"").Append(name).Append("\", ");
                foreach (var key in new[] { "TypeId", "InputTypeId", "OutputTypeId", "DeclarationId", "InputDeclarationId", "OutputDeclarationId", "InstanceId", "InputInstanceId", "OutputInstanceId" })
                    catalog.Append(method.Attribute(key)!.Value == "0" ? "default" : "UaServerConfigurationIds." + name + key).Append(", ");
                catalog.Append("new Argument[] { ").Append(string.Join(", ", input.Select(Argument))).Append(" }, new Argument[] { ")
                    .Append(string.Join(", ", result.Select(Argument))).Append(" }, ").Append(method.Attribute("Encrypted")!.Value).Append("),\n");
                EmitClient(client, name, index, input, result);
            }
            foreach (var identifier in identifiers)
            {
                Validate(identifier, "Identifier", "Name", "Value");
                if (identifier.HasElements) throw new InvalidOperationException("A configuration identifier cannot contain child elements.");
                Constant(constants, identifier.Attribute("Name")!.Value, identifier.Attribute("Value")!.Value, ids, names);
            }
            catalog.Append("    };\n    /// <summary>根与组方法共享标准拒绝列表合同，不由运行时代码猜测数组槽位。</summary>\n    internal static readonly UaServerConfigurationMethod RejectedListMethod = Methods[3];\n    /// <summary>事务诊断的标准类型、声明和实例使用完整六字段布局。</summary>\n    internal static readonly UaServerConfigurationDiagnosticLayout[] Diagnostics = new UaServerConfigurationDiagnosticLayout[]\n    {\n");
            foreach (var layout in diagnostics)
            {
                Validate(layout, "Diagnostics", "Name", "Id", "StartTime", "EndTime", "Result", "AffectedTrustLists", "AffectedCertificateGroups", "Errors");
                if (layout.HasElements) throw new InvalidOperationException("A diagnostics layout cannot contain child elements.");
                var name = layout.Attribute("Name")!.Value; var prefixName = "TransactionDiagnostics" + name;
                Constant(constants, prefixName + "Id", layout.Attribute("Id")!.Value, ids, names);
                catalog.Append("        new(\"").Append(name).Append("\", UaServerConfigurationIds.").Append(prefixName).Append("Id, new UaServerConfigurationField[] { ");
                foreach (var field in DiagnosticFields)
                {
                    var fieldName = prefixName + field + "Id"; Constant(constants, fieldName, layout.Attribute(field)!.Value, ids, names);
                    var type = field is "StartTime" or "EndTime" ? "UaNodeIds.UtcTime" : field == "Result" ? "UaNodeIds.StatusCode"
                        : field == "Errors" ? "new UaNodeId(UaDataTypeIds.TransactionErrorType)" : "UaNodeIds.NodeId";
                    var array = field is "AffectedTrustLists" or "AffectedCertificateGroups" or "Errors";
                    catalog.Append("new(\"").Append(field).Append("\", UaServerConfigurationIds.").Append(fieldName).Append(", UaServerConfigurationIds.").Append(fieldName)
                        .Append(", new Argument { Name = \"").Append(field).Append("\", DataType = ").Append(type).Append(", ValueRank = UaValueRanks.")
                        .Append(array ? "OneDimension" : "Scalar").Append(" }, false), ");
                }
                catalog.Append("}),\n");
            }
            catalog.Append("    };\n    /// <summary>各级证书组拒绝列表使用完整静态输出合同，只有实例绑定真实业务。</summary>\n    internal static readonly UaServerConfigurationGroupRejectedMethod[] GroupRejected = new UaServerConfigurationGroupRejectedMethod[]\n    {\n");
            var groupOwners = new[] { "CertificateGroupType", "DefaultApplicationGroupFolderDeclaration", "DefaultApplicationGroupDeclaration", "DefaultApplicationGroup",
                "DefaultUserTokenGroupFolderDeclaration", "DefaultUserTokenGroupDeclaration", "DefaultUserTokenGroup",
                "DefaultHttpsGroupFolderDeclaration", "DefaultHttpsGroupDeclaration", "DefaultHttpsGroup" };
            for (var index = 0; index < groupRejected.Length; index++)
            {
                var item = groupRejected[index]; Validate(item, "GroupRejected", "Name", "Owner", "MethodId", "OutputId");
                if (item.HasElements || item.Attribute("Owner")!.Value != groupOwners[index])
                    throw new InvalidOperationException("A rejected-list method has an invalid certificate group owner.");
                var name = item.Attribute("Name")!.Value; var constant = name + "GetRejectedList";
                Constant(constants, constant + "Id", item.Attribute("MethodId")!.Value, ids, names);
                Constant(constants, constant + "OutputId", item.Attribute("OutputId")!.Value, ids, names);
                catalog.Append("        new(\"").Append(name).Append("\", UaServerConfigurationIds.").Append(groupOwners[index])
                    .Append(", UaServerConfigurationIds.").Append(constant).Append("Id, UaServerConfigurationIds.").Append(constant)
                    .Append("OutputId, RejectedListMethod.Outputs),\n");
            }
            constants.Append("}\n"); catalog.Append("    };\n}\n"); client.Append("}\n");
            output.AddSource("UaServerConfigurationIds.g.cs", SourceText.From(constants.ToString(), Encoding.UTF8));
            output.AddSource("UaServerConfigurationDeclarations.g.cs", SourceText.From(catalog.ToString(), Encoding.UTF8));
            output.AddSource("UaServerConfigurationClient.g.cs", SourceText.From(client.ToString(), Encoding.UTF8));
        }
        catch (Exception error) when (error is XmlException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, error.Message));
        }
    }

    /// <summary>常量同时检查标识符和数值唯一性，零值不能被冒充为标准节点。</summary>
    private static void Constant(StringBuilder output, string name, string raw, HashSet<uint> ids, HashSet<string> names)
    {
        var id = uint.Parse(raw, CultureInfo.InvariantCulture);
        if (!Microsoft.CodeAnalysis.CSharp.SyntaxFacts.IsValidIdentifier(name) || !names.Add(name) || id == 0 || !ids.Add(id))
            throw new InvalidOperationException("Configuration node identifiers must have unique valid names and nonzero values.");
        output.Append("    /// <summary>标准").Append(name).Append("节点身份。</summary>\n    public static readonly UaNodeId ").Append(name).Append(" = new(")
            .Append(id.ToString(CultureInfo.InvariantCulture)).Append("u);\n");
    }

    /// <summary>字段完整形状参与固定合同比较，错误布尔文本不能降级为标量。</summary>
    private static string Contract(XElement element) => element.Attribute("Name")?.Value + "." + element.Attribute("Type")?.Value + "." + element.Attribute("Array")?.Value;
    /// <summary>基本类型生成标准Argument，ByteString数组仍与单个Byte数组明确区分。</summary>
    private static string Argument(XElement element) => "new Argument { Name = \"" + element.Attribute("Name")!.Value + "\", DataType = "
        + (element.Attribute("Type")!.Value is "ApplicationType" or "UriString" ? "new UaNodeId(UaDataTypeIds." + element.Attribute("Type")!.Value + ")" : "UaNodeIds." + element.Attribute("Type")!.Value)
        + ", ValueRank = UaValueRanks." + (element.Attribute("Array")!.Value == "true" ? "OneDimension" : "Scalar") + " }";

    /// <summary>输入、Variant和返回类型来自同一签名，多个输出保持标准平行顺序。</summary>
    private static void EmitClient(StringBuilder output, string name, int index, XElement[] inputs, XElement[] results)
    {
        var returnType = results.Length == 0 ? string.Empty : results.Length == 2 ? "UaConfiguredCertificates" : Clr(results[0], false);
        output.Append("    /// <summary>执行标准").Append(name).Append("，仅发送一次并完整校验响应。</summary>\n    public async ValueTask")
            .Append(returnType.Length == 0 ? string.Empty : "<" + returnType + ">").Append(' ').Append(name).Append("Async(");
        var parameters = inputs.Select(static input => Clr(input, true) + " " + Parameter(input)).ToList(); parameters.Add("CancellationToken cancellationToken = default");
        output.Append(string.Join(", ", parameters)).Append(")\n    {\n        ").Append(results.Length == 0 ? string.Empty : "var outputs = ")
            .Append("await CallAsync(UaServerConfigurationDeclarations.Methods[").Append(index.ToString(CultureInfo.InvariantCulture)).Append("], new UaVariant[] { ");
        output.Append(string.Join(", ", inputs.Select(static input => "new UaVariant(UaBuiltInType." + input.Attribute("Type")!.Value + ", " + Parameter(input)
            + (input.Attribute("Array")!.Value == "true" ? ", true" : string.Empty) + ")"))).Append(" }, cancellationToken).ConfigureAwait(false);\n");
        if (results.Length == 2) output.Append("        var types = (UaNodeId[]?)outputs[0].Value ?? Array.Empty<UaNodeId>();\n        var certificates = (byte[][]?)outputs[1].Value ?? Array.Empty<byte[]>();\n        if (types.Length != certificates.Length) throw InvalidResponse();\n        return new(types, certificates);\n");
        else if (results.Length == 1)
            output.Append("        return (").Append(returnType).Append(")outputs[0].Value!").Append(results[0].Attribute("Array")!.Value == "true" ? " ?? Array.Empty<byte[]>()" : string.Empty).Append(";\n");
        output.Append("    }\n\n");
    }

    /// <summary>输入保留协议null，输出空数组由生成入口明确处理。</summary>
    private static string Clr(XElement argument, bool nullable)
    {
        var type = argument.Attribute("Type")!.Value switch { "NodeId" => "UaNodeId", "Boolean" => "bool", "UInt16" => "ushort", "ByteString" => "byte[]", "String" => "string", _ => throw new InvalidOperationException("The configuration argument type is unsupported.") };
        if (argument.Attribute("Array")!.Value == "true") type += "[]";
        return nullable && type != "UaNodeId" && type != "bool" && type != "ushort" ? type + "?" : type;
    }
    /// <summary>标准参数名通过合同验证后才参与生成，保留调用方明确的参数顺序。</summary>
    private static string Parameter(XElement argument)
    {
        var name = argument.Attribute("Name")!.Value;
        return char.ToLowerInvariant(name[0]) + name.Substring(1);
    }
    /// <summary>未知命名空间、属性和非空文本不能产生隐含扩展合同。</summary>
    private static void Validate(XElement element, string name, params string[] attributes)
    {
        if (element.Name != name || element.Attributes().Count() != attributes.Length || attributes.Any(attribute => element.Attribute(attribute) == null)
            || element.Nodes().OfType<XText>().Any(static text => !string.IsNullOrWhiteSpace(text.Value)))
            throw new InvalidOperationException("The server configuration declaration contains an unexpected element or attribute.");
    }
}
