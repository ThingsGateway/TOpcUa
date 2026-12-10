using System;
using System.Collections.Generic;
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

/// <summary>
/// 从标准数据声明增量生成静态模型、Binary 编解码、类型注册与服务边界。
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaProtocolGenerator : IIncrementalGenerator
{
    /// <summary>
    /// 生成输入或声明不合法时使构建失败，禁止悄悄缺失协议能力。
    /// </summary>
    private static readonly DiagnosticDescriptor InvalidSchema = new("TGUA001", "Invalid UA protocol schema", "{0}", "Protocol", DiagnosticSeverity.Error, true);

    /// <summary>
    /// 内置类型的 CLR 表达、编码器后缀及最短线长度。
    /// </summary>
    internal static readonly Dictionary<string, BuiltInMapping> BuiltIns = new(StringComparer.Ordinal)
    {
        ["Boolean"] = new("bool", "Boolean", 1),
        ["SByte"] = new("sbyte", "SByte", 1),
        ["Byte"] = new("byte", "Byte", 1),
        ["Int16"] = new("short", "Int16", 2),
        ["UInt16"] = new("ushort", "UInt16", 2),
        ["Int32"] = new("int", "Int32", 4),
        ["UInt32"] = new("uint", "UInt32", 4),
        ["Int64"] = new("long", "Int64", 8),
        ["UInt64"] = new("ulong", "UInt64", 8),
        ["Float"] = new("float", "Float", 4),
        ["Double"] = new("double", "Double", 8),
        ["String"] = new("string?", "String", 4),
        ["DateTime"] = new("DateTime", "DateTime", 8),
        ["Guid"] = new("Guid", "Guid", 16),
        ["ByteString"] = new("byte[]?", "ByteString", 4),
        ["XmlElement"] = new("string?", "String", 4),
        ["NodeId"] = new("UaNodeId", "NodeId", 2),
        ["ExpandedNodeId"] = new("UaExpandedNodeId", "ExpandedNodeId", 2),
        ["StatusCode"] = new("uint", "UInt32", 4),
        ["QualifiedName"] = new("UaQualifiedName", "QualifiedName", 6),
        ["LocalizedText"] = new("UaLocalizedText", "LocalizedText", 1),
        ["ExtensionObject"] = new("UaExtensionObject", "ExtensionObject", 3),
        ["DataValue"] = new("UaDataValue", "DataValue", 1),
        ["Variant"] = new("UaVariant", "Variant", 1),
        ["DiagnosticInfo"] = new("UaDiagnosticInfo?", "DiagnosticInfo", 1)
    };

    /// <summary>
    /// 只有对应 AdditionalFile 改变时才重算其生成结果，取消令牌贯穿解析与输出。
    /// </summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var schemas = context.AdditionalTextsProvider
            .Where(file => file.Path.EndsWith("ProtocolSchema.xml", StringComparison.OrdinalIgnoreCase))
            .Select((file, cancellation) => file.GetText(cancellation)?.ToString() ?? string.Empty);
        context.RegisterSourceOutput(schemas, static (output, text) => Generate(output, text));
        var identifiers = context.AdditionalTextsProvider
            .Where(file => file.Path.EndsWith("StandardIdentifiers.xml", StringComparison.OrdinalIgnoreCase))
            .Select((file, cancellation) => file.GetText(cancellation)?.ToString() ?? string.Empty);
        context.RegisterSourceOutput(identifiers, static (output, text) => GenerateIdentifiers(output, text));
        var policies = context.AdditionalTextsProvider
            .Where(file => file.Path.EndsWith("SecurityPolicies.xml", StringComparison.OrdinalIgnoreCase))
            .Select((file, cancellation) => file.GetText(cancellation)?.ToString() ?? string.Empty);
        context.RegisterSourceOutput(policies, static (output, text) => GenerateSecurityPolicies(output, text));
    }

    /// <summary>
    /// 将受审查策略声明生成为静态 URI、尺寸与 BCL 算法选择，整份输入合法后才发布代码。
    /// </summary>
    private static void GenerateSecurityPolicies(SourceProductionContext output, string text)
    {
        try
        {
            using var input = new StringReader(text);
            using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            if (root.Name != "SecurityPolicies" || root.HasAttributes || !root.HasElements)
                throw new InvalidOperationException("Expected a nonempty SecurityPolicies root element.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            var uris = new HashSet<string>(StringComparer.Ordinal);
            var files = new List<KeyValuePair<string, string>>();
            var catalog = Header("TGateway.OpcUa");
            var rsaCatalog = Header("TGateway.OpcUa");
            AppendIdentifierDocumentation(rsaCatalog, "由完整RSA摘要与CBC声明创建的静态策略计划，未知URI不降级。", string.Empty);
            rsaCatalog.Append("internal static class UaRsaSecurityPolicies\n{\n");
            var rsaNames = new List<string>();
            var eccCatalog = Header("TGateway.OpcUa");
            AppendIdentifierDocumentation(eccCatalog, "完整ECC CBC声明生成的只读计划，密码组件不在运行时解析算法名字。", string.Empty);
            eccCatalog.Append("internal static class UaEccSecurityPolicies\n{\n");
            var eccNames = new List<string>();
            var dhCatalog = Header("TGateway.OpcUa");
            AppendIdentifierDocumentation(dhCatalog, "完整RSA-DH声明生成的静态增强计划，应用签名与有限域协商分别验证。", string.Empty);
            dhCatalog.Append("internal static class UaRsaDhSecurityPolicies\n{\n");
            var dhNames = new List<string>();
            AppendIdentifierClass(catalog, "UaSecurityPolicies", "标准安全策略 URI；声明身份不表示端点已经实现该策略。");
            foreach (var policy in root.Elements())
            {
                output.CancellationToken.ThrowIfCancellationRequested();
                var name = RequiredIdentifierAttribute(policy, "Name");
                var uri = RequiredIdentifierAttribute(policy, "Uri");
                var kind = policy.Attribute("Kind")?.Value;
                ValidateIdentifier(name);
                if (policy.Name != "Policy" || name == "UaSecurityPolicies" || !names.Add(name) || !uris.Add(uri)
                    || uri != "http://opcfoundation.org/UA/SecurityPolicy#" + name
                    || name[0] == '@' || policy.Attributes().Any(attribute => attribute.Name.Namespace != XNamespace.None
                        || attribute.Name.LocalName is not ("Name" or "Uri" or "Description" or "Kind" or "Base"))
                    || kind != null && kind is not ("RsaSha256" or "RsaSha1" or "EccCbc" or "EccAesGcm" or "EccChaChaPoly" or "RsaDhAesGcm" or "RsaDhChaChaPoly")
                    || policy.Attribute("Base") != null && kind is not ("EccAesGcm" or "EccChaChaPoly"))
                    throw new InvalidOperationException("Invalid or duplicate security policy: " + name);
                AppendIdentifierDocumentation(catalog, RequiredIdentifierAttribute(policy, "Description"));
                catalog.Append("    public const string ").Append(name).Append(" = ")
                    .Append(SymbolDisplay.FormatLiteral(uri, true)).Append(";\n\n");
                if (name == "None")
                {
                    if (policy.HasElements || kind != null)
                        throw new InvalidOperationException("The None policy cannot declare cryptographic parameters.");
                    continue;
                }
                var builder = Header("TGateway.OpcUa");
                AppendIdentifierDocumentation(builder, "策略 " + name + " 的固定密码参数；长度单位由各成员说明。", string.Empty);
                builder.Append("internal static class Ua").Append(name).Append("Parameters\n{\n");
                var members = new HashSet<string>(StringComparer.Ordinal);
                foreach (var member in policy.Elements())
                {
                    output.CancellationToken.ThrowIfCancellationRequested();
                    var memberName = RequiredIdentifierAttribute(member, "Name");
                    var value = RequiredIdentifierAttribute(member, "Value");
                    ValidateIdentifier(memberName);
                    if (!members.Add(memberName) || memberName[0] == '@' || memberName == "Ua" + name + "Parameters" || member.HasElements
                        || member.Attributes().Any(attribute => attribute.Name.Namespace != XNamespace.None
                            || attribute.Name.LocalName is not ("Name" or "Value" or "Description" or "Type")))
                        throw new InvalidOperationException("Invalid or duplicate security parameter: " + memberName);
                    AppendIdentifierDocumentation(builder, RequiredIdentifierAttribute(member, "Description"));
                    if (member.Name == "Parameter" && member.Attribute("Type") == null)
                    {
                        var number = int.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
                        if (number <= 0)
                            throw new InvalidOperationException("Security parameter must be positive: " + memberName);
                        builder.Append("    internal const int ").Append(memberName).Append(" = ")
                            .Append(number.ToString(CultureInfo.InvariantCulture)).Append(";\n\n");
                    }
                    else if (member.Name == "Uri" && member.Attribute("Type") == null)
                    {
                        if (!Uri.TryCreate(value, UriKind.Absolute, out var algorithmUri) || !algorithmUri.IsWellFormedOriginalString()
                            || algorithmUri.Scheme is not ("http" or "https"))
                            throw new InvalidOperationException("Invalid security algorithm URI: " + memberName);
                        builder.Append("    internal const string ").Append(memberName).Append(" = ")
                            .Append(SymbolDisplay.FormatLiteral(value, true)).Append(";\n\n");
                    }
                    else if (member.Name == "Algorithm")
                    {
                        var type = RequiredIdentifierAttribute(member, "Type");
                        var expression = (type, value) switch
                        {
                            ("HashAlgorithmName", "SHA1") => "HashAlgorithmName.SHA1",
                            ("HashAlgorithmName", "SHA256") => "HashAlgorithmName.SHA256",
                            ("HashAlgorithmName", "SHA384") => "HashAlgorithmName.SHA384",
                            ("ECCurve", "nistP256") => "ECCurve.NamedCurves.nistP256",
                            ("ECCurve", "nistP384") => "ECCurve.NamedCurves.nistP384",
                            ("ECCurve", "brainpoolP256r1") => "ECCurve.NamedCurves.brainpoolP256r1",
                            ("ECCurve", "brainpoolP384r1") => "ECCurve.NamedCurves.brainpoolP384r1",
                            ("RSASignaturePadding", "Pkcs1") => "RSASignaturePadding.Pkcs1",
                            ("RSASignaturePadding", "Pss") => "RSASignaturePadding.Pss",
                            ("RSAEncryptionPadding", "OaepSHA1") => "RSAEncryptionPadding.OaepSHA1",
                            ("RSAEncryptionPadding", "OaepSHA256") => "RSAEncryptionPadding.OaepSHA256",
                            ("RSAEncryptionPadding", "Pkcs1") => "RSAEncryptionPadding.Pkcs1",
                            _ => throw new InvalidOperationException("Unsupported security algorithm declaration: " + memberName)
                        };
                        builder.Append("    internal static global::System.Security.Cryptography.").Append(type).Append(' ')
                            .Append(memberName).Append(" => global::System.Security.Cryptography.").Append(expression).Append(";\n\n");
                    }
                    else
                        throw new InvalidOperationException("Unsupported security policy member: " + member.Name);
                }
                if (members.Count == 0)
                    throw new InvalidOperationException("A cryptographic policy must declare parameters: " + name);
                if (kind is "EccAesGcm" or "EccChaChaPoly")
                {
                    var basis = RequiredIdentifierAttribute(policy, "Base");
                    var chacha = kind == "EccChaChaPoly";
                    if (!eccNames.Contains(basis) || basis is not ("ECC_nistP256" or "ECC_nistP384" or "ECC_brainpoolP256r1" or "ECC_brainpoolP384r1")
                        || name != basis + (chacha ? "_ChaChaPoly" : "_AesGcm"))
                        throw new InvalidOperationException("An ECC AEAD policy requires its preceding CBC curve contract: " + name);
                    var expected = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["SymmetricEncryptionKeyLength"] = chacha || basis.Contains("384") ? "32" : "16",
                        ["InitializationVectorLength"] = "12",
                        ["SymmetricSignatureLength"] = "16"
                    };
                    if (members.Count != expected.Count || policy.Elements().Any(member => member.Name != "Parameter"
                        || member.Attribute("Type") != null || !expected.TryGetValue(member.Attribute("Name")!.Value, out var value)
                        || value != member.Attribute("Value")!.Value))
                        throw new InvalidOperationException("The ECC AEAD parameters do not match the algorithm contract: " + name);
                    eccNames.Add(name);
                    AppendIdentifierDocumentation(eccCatalog, "策略 " + name + " 的固定曲线和AEAD计划，增强通道不得退回CBC。");
                    eccCatalog.Append("    internal static UaEccSecurityPolicy ").Append(name)
                        .Append(" { get; } = new(UaSecurityPolicies.").Append(name).Append(", ").Append(basis);
                    foreach (var member in expected.Keys)
                        eccCatalog.Append(", Ua").Append(name).Append("Parameters.").Append(member);
                    eccCatalog.Append(chacha ? ", true);\n\n" : ", false);\n\n");
                }
                else if (kind is "RsaDhAesGcm" or "RsaDhChaChaPoly")
                {
                    var chacha = kind == "RsaDhChaChaPoly";
                    var expected = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["SymmetricEncryptionKeyLength"] = chacha ? "32" : "16",
                        ["InitializationVectorLength"] = "12",
                        ["SymmetricSignatureLength"] = "16",
                        ["SecureChannelNonceLength"] = "384",
                        ["SessionNonceLength"] = "32",
                        ["SymmetricBlockLength"] = "1",
                        ["CertificateThumbprintLength"] = "20",
                        ["MinAsymmetricKeyLength"] = "2048",
                        ["MaxAsymmetricKeyLength"] = "4096",
                        ["AsymmetricSignatureHash"] = "SHA256",
                        ["AsymmetricSignaturePadding"] = "Pkcs1",
                        ["AsymmetricSignatureUri"] = "http://www.w3.org/2001/04/xmldsig-more#rsa-sha256"
                    };
                    if (name != (chacha ? "RSA_DH_ChaChaPoly" : "RSA_DH_AesGcm") || members.Count != expected.Count)
                        throw new InvalidOperationException("An RSA-DH policy requires its complete fixed algorithm contract: " + name);
                    foreach (var member in policy.Elements())
                    {
                        var memberName = member.Attribute("Name")!.Value;
                        var expectedType = memberName == "AsymmetricSignatureHash" ? "HashAlgorithmName"
                            : memberName == "AsymmetricSignaturePadding" ? "RSASignaturePadding" : null;
                        var expectedKind = expectedType != null ? "Algorithm" : memberName == "AsymmetricSignatureUri" ? "Uri" : "Parameter";
                        if (!expected.TryGetValue(memberName, out var value) || value != member.Attribute("Value")!.Value
                            || member.Name != expectedKind || member.Attribute("Type")?.Value != expectedType)
                            throw new InvalidOperationException("The RSA-DH parameter does not match its fixed algorithm contract: " + memberName);
                    }
                    dhNames.Add(name);
                    AppendIdentifierDocumentation(dhCatalog, "策略 " + name + " 的完整RSA签名、FFDHE3072和AEAD计划，不在运行时解析密码元数据。");
                    dhCatalog.Append("    internal static UaRsaDhSecurityPolicy ").Append(name)
                        .Append(" { get; } = new(UaSecurityPolicies.").Append(name);
                    foreach (var member in expected.Keys)
                        dhCatalog.Append(",\n        Ua").Append(name).Append("Parameters.").Append(member);
                    dhCatalog.Append(chacha ? ", true);\n\n" : ", false);\n\n");
                }
                else if (kind is "RsaSha256" or "RsaSha1")
                {
                    var required = new[]
                    {
                        "DerivedSignatureKeyLength", "SymmetricEncryptionKeyLength", "InitializationVectorLength",
                        "SymmetricSignatureLength", "SecureChannelNonceLength", "MinAsymmetricKeyLength", "MaxAsymmetricKeyLength",
                        "AsymmetricEncryptionOverhead", "SymmetricBlockLength", "CertificateThumbprintLength", "ExtraPaddingKeyLength",
                        "AsymmetricSignatureHash", "AsymmetricSignaturePadding", "AsymmetricEncryptionPadding", "AsymmetricSignatureUri",
                        "AsymmetricEncryptionUri", "SessionNonceLength"
                    };
                    if (name == "Get" || members.Count != required.Length || required.Any(member => !members.Contains(member)))
                        throw new InvalidOperationException("An RSA CBC policy requires its complete parameter contract: " + name);
                    for (var index = 0; index < required.Length; index++)
                    {
                        var member = policy.Elements().Single(value => value.Attribute("Name")!.Value == required[index]);
                        var expectedKind = index < 11 || index == 16 ? "Parameter" : index >= 14 ? "Uri" : "Algorithm";
                        var expectedType = index switch
                        {
                            11 => "HashAlgorithmName",
                            12 => "RSASignaturePadding",
                            13 => "RSAEncryptionPadding",
                            _ => null
                        };
                        if (member.Name != expectedKind || member.Attribute("Type")?.Value != expectedType)
                            throw new InvalidOperationException("The RSA CBC parameter has an invalid kind: " + required[index]);
                    }
                    var values = policy.Elements().ToDictionary(member => member.Attribute("Name")!.Value,
                        member => member.Attribute("Value")!.Value, StringComparer.Ordinal);
                    var sha1 = kind == "RsaSha1";
                    var rsa15 = sha1 && name == "Basic128Rsa15";
                    if (sha1 && name is not ("Basic128Rsa15" or "Basic256")
                        || !sha1 && (name is "Basic128Rsa15" or "Basic256")
                        || values["AsymmetricSignatureHash"] != (sha1 ? "SHA1" : "SHA256")
                        || sha1 && (values["AsymmetricSignaturePadding"] != "Pkcs1"
                            || values["AsymmetricEncryptionPadding"] != (rsa15 ? "Pkcs1" : "OaepSHA1"))
                        || !sha1 && values["AsymmetricEncryptionPadding"] is not ("OaepSHA1" or "OaepSHA256")
                        || values["DerivedSignatureKeyLength"] != (sha1 ? rsa15 ? "16" : "24" : "32")
                        || values["SymmetricSignatureLength"] != (sha1 ? "20" : "32")
                        || values["SymmetricEncryptionKeyLength"] is not ("16" or "32")
                        || sha1 && values["SymmetricEncryptionKeyLength"] != (rsa15 ? "16" : "32")
                        || values["InitializationVectorLength"] != "16" || values["SymmetricBlockLength"] != "16"
                        || values["SecureChannelNonceLength"] != (rsa15 ? "16" : "32") || values["SessionNonceLength"] != "32"
                        || values["MinAsymmetricKeyLength"] != (sha1 ? "1024" : "2048") || values["MaxAsymmetricKeyLength"] != (sha1 ? "2048" : "4096")
                        || values["CertificateThumbprintLength"] != "20" || values["ExtraPaddingKeyLength"] != "2048"
                        || values["AsymmetricEncryptionOverhead"] != (rsa15 ? "11" : values["AsymmetricEncryptionPadding"] == "OaepSHA256" ? "66" : "42")
                        || values["AsymmetricSignatureUri"] != (sha1 ? "http://www.w3.org/2000/09/xmldsig#rsa-sha1" : values["AsymmetricSignaturePadding"] == "Pss"
                            ? "http://opcfoundation.org/UA/security/rsa-pss-sha2-256" : "http://www.w3.org/2001/04/xmldsig-more#rsa-sha256")
                        || values["AsymmetricEncryptionUri"] != (rsa15 ? "http://www.w3.org/2001/04/xmlenc#rsa-1_5" : values["AsymmetricEncryptionPadding"] == "OaepSHA256"
                            ? "http://opcfoundation.org/UA/security/rsa-oaep-sha2-256" : "http://www.w3.org/2001/04/xmlenc#rsa-oaep"))
                        throw new InvalidOperationException("The RSA CBC parameters do not match the implemented algorithm contract: " + name);
                    rsaNames.Add(name);
                    AppendIdentifierDocumentation(rsaCatalog, "策略 " + name + " 的共享只读计划，连接不分配独立元数据。");
                    rsaCatalog.Append("    internal static UaRsaSecurityPolicy ").Append(name)
                        .Append(" { get; } = new(UaSecurityPolicies.").Append(name);
                    foreach (var member in required)
                        rsaCatalog.Append(",\n        Ua").Append(name).Append("Parameters.").Append(member);
                    rsaCatalog.Append(");\n\n");
                }
                else if (kind == "EccCbc")
                {
                    var required = new[]
                    {
                        "DerivedSignatureKeyLength", "SymmetricEncryptionKeyLength", "InitializationVectorLength",
                        "SymmetricSignatureLength", "SecureChannelNonceLength", "SessionNonceLength", "SymmetricBlockLength",
                        "CertificateThumbprintLength", "AsymmetricSignatureHash", "KeyAgreementCurve", "CompatibleSignatureCurve",
                        "AsymmetricSignatureUri"
                    };
                    if (members.Count != required.Length || required.Any(member => !members.Contains(member)))
                        throw new InvalidOperationException("An ECC CBC policy requires its complete parameter contract: " + name);
                    for (var index = 0; index < required.Length; index++)
                    {
                        var member = policy.Elements().Single(value => value.Attribute("Name")!.Value == required[index]);
                        var expectedKind = index < 8 ? "Parameter" : index < 11 ? "Algorithm" : "Uri";
                        var expectedType = index == 8 ? "HashAlgorithmName" : index is 9 or 10 ? "ECCurve" : null;
                        if (member.Name != expectedKind || member.Attribute("Type")?.Value != expectedType)
                            throw new InvalidOperationException("The ECC CBC parameter has an invalid kind: " + required[index]);
                    }
                    var curve = name switch
                    {
                        "ECC_nistP256" => "nistP256",
                        "ECC_nistP384" => "nistP384",
                        "ECC_brainpoolP256r1" => "brainpoolP256r1",
                        "ECC_brainpoolP384r1" => "brainpoolP384r1",
                        _ => throw new InvalidOperationException("The ECC CBC policy is not implemented: " + name)
                    };
                    var highStrength = name is "ECC_nistP384" or "ECC_brainpoolP384r1";
                    var hash = highStrength ? "SHA384" : "SHA256";
                    var values = policy.Elements().ToDictionary(member => member.Attribute("Name")!.Value,
                        member => member.Attribute("Value")!.Value, StringComparer.Ordinal);
                    if (values["DerivedSignatureKeyLength"] != (highStrength ? "48" : "32")
                        || values["SymmetricEncryptionKeyLength"] != (highStrength ? "32" : "16")
                        || values["InitializationVectorLength"] != "16" || values["SymmetricBlockLength"] != "16"
                        || values["SymmetricSignatureLength"] != (highStrength ? "48" : "32")
                        || values["SecureChannelNonceLength"] != (highStrength ? "96" : "64") || values["SessionNonceLength"] != "32"
                        || values["CertificateThumbprintLength"] != "20"
                        || values["AsymmetricSignatureHash"] != hash || values["KeyAgreementCurve"] != curve
                        || values["CompatibleSignatureCurve"] != curve.Replace("256", "384")
                        || values["AsymmetricSignatureUri"] != "http://www.w3.org/2001/04/xmldsig-more#ecdsa-" + hash.ToLowerInvariant())
                        throw new InvalidOperationException("The ECC CBC parameters do not match the implemented algorithm contract: " + name);
                    eccNames.Add(name);
                    AppendIdentifierDocumentation(eccCatalog, "策略 " + name + " 的不可变曲线、摘要与长度计划，通道状态不进入共享实例。");
                    eccCatalog.Append("    internal static UaEccSecurityPolicy ").Append(name)
                        .Append(" { get; } = new(UaSecurityPolicies.").Append(name);
                    foreach (var member in required)
                        eccCatalog.Append(",\n        Ua").Append(name).Append("Parameters.").Append(member);
                    eccCatalog.Append(");\n\n");
                }
                files.Add(new KeyValuePair<string, string>("Ua" + name + "Parameters.g.cs", builder.Append("}\n").ToString()));
            }
            if (!names.Contains("None"))
                throw new InvalidOperationException("The security policy catalog must include None.");
            files.Add(new KeyValuePair<string, string>("UaSecurityPolicies.g.cs", catalog.Append("}\n").ToString()));
            if (rsaNames.Count != 0)
            {
                AppendIdentifierDocumentation(rsaCatalog, "只返回完整生成计划，不把 None、未知或空 URI 映射为其它策略。");
                rsaCatalog.Append("    internal static UaRsaSecurityPolicy? Get(string? uri) => uri switch\n    {\n");
                foreach (var name in rsaNames)
                    rsaCatalog.Append("        UaSecurityPolicies.").Append(name).Append(" => ").Append(name).Append(",\n");
                rsaCatalog.Append("        _ => null\n    };\n}\n");
                files.Add(new KeyValuePair<string, string>("UaRsaSecurityPolicies.g.cs", rsaCatalog.ToString()));
            }
            if (eccNames.Count != 0)
            {
                AppendIdentifierDocumentation(eccCatalog, "只返回完整生成的ECC CBC计划；声明存在不代表平台已支持或端点已接入。");
                eccCatalog.Append("    internal static UaEccSecurityPolicy? Get(string? uri) => uri switch\n    {\n");
                foreach (var name in eccNames)
                    eccCatalog.Append("        UaSecurityPolicies.").Append(name).Append(" => ").Append(name).Append(",\n");
                eccCatalog.Append("        _ => null\n    };\n}\n");
                files.Add(new KeyValuePair<string, string>("UaEccSecurityPolicies.g.cs", eccCatalog.ToString()));
            }
            if (dhNames.Count != 0)
            {
                AppendIdentifierDocumentation(dhCatalog, "只选择完整生成的RSA-DH计划，未知策略不会降级为CBC或另一种临时协商算法。");
                dhCatalog.Append("    internal static UaRsaDhSecurityPolicy? Get(string? uri) => uri switch\n    {\n");
                foreach (var name in dhNames)
                    dhCatalog.Append("        UaSecurityPolicies.").Append(name).Append(" => ").Append(name).Append(",\n");
                dhCatalog.Append("        _ => null\n    };\n}\n");
                files.Add(new KeyValuePair<string, string>("UaRsaDhSecurityPolicies.g.cs", dhCatalog.ToString()));
            }
            foreach (var file in files)
                output.AddSource(file.Key, SourceText.From(file.Value, Encoding.UTF8));
        }
        catch (OperationCanceledException) when (output.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, exception.Message));
        }
    }

    /// <summary>
    /// 将具名标准声明编译为常量，禁止重复名字、重复数值和不受支持的标识目录。
    /// </summary>
    private static void GenerateIdentifiers(SourceProductionContext output, string text)
    {
        try
        {
            using var input = new StringReader(text);
            using var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
            var root = XElement.Load(reader);
            if (root.Name != "Identifiers")
            {
                throw new InvalidOperationException("Expected Identifiers root element.");
            }

            var groups = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in root.Elements())
            {
                output.CancellationToken.ThrowIfCancellationRequested();
                var name = RequiredIdentifierAttribute(group, "Name");
                var type = RequiredIdentifierAttribute(group, "Type");
                ValidateIdentifier(name);
                if (group.Name != "Group" || !groups.Add(name) || type is not ("UInt32" or "Int32" or "NodeId"))
                {
                    throw new InvalidOperationException("Invalid or duplicate identifier group: " + name);
                }

                var builder = Header("TGateway.OpcUa");
                var numeric = type == "NodeId" ? Header("TGateway.OpcUa") : null;
                AppendIdentifierClass(builder, name, RequiredIdentifierAttribute(group, "Description"));
                if (numeric != null)
                {
                    if (name != "UaNodeIds" || !groups.Add("UaNodeIdValues"))
                    {
                        throw new InvalidOperationException("Invalid standard NodeId catalog.");
                    }

                    AppendIdentifierClass(numeric, "UaNodeIdValues", "标准节点的数值标识，供编译期常量模式与线格式比较使用。");
                }

                var names = new HashSet<string>(StringComparer.Ordinal);
                var values = new HashSet<long>();
                var symbols = name == "UaStatusCodes" ? new StringBuilder() : null;
                var nodeNames = numeric != null ? new StringBuilder() : null;
                var aggregateIds = numeric != null ? new StringBuilder() : null;
                var aggregateNames = numeric != null ? new StringBuilder() : null;
                if (nodeNames != null) names.Add("TryGetByName");
                if (symbols != null)
                {
                    if (type != "UInt32")
                        throw new InvalidOperationException("Status codes require UInt32 storage.");
                    names.Add("GetSymbol");
                }
                foreach (var identifier in group.Elements())
                {
                    output.CancellationToken.ThrowIfCancellationRequested();
                    var member = RequiredIdentifierAttribute(identifier, "Name");
                    var literal = RequiredIdentifierAttribute(identifier, "Value");
                    var description = RequiredIdentifierAttribute(identifier, "Description");
                    ValidateIdentifier(member);
                    var value = type == "Int32"
                        ? int.Parse(literal, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)
                        : (long)uint.Parse(literal.StartsWith("0x", StringComparison.Ordinal) ? literal.Substring(2) : literal,
                            literal.StartsWith("0x", StringComparison.Ordinal) ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                            CultureInfo.InvariantCulture);
                    if (identifier.Name != "Identifier" || !names.Add(member) || !values.Add(value)
                        || type == "NodeId" && value == 0)
                    {
                        throw new InvalidOperationException("Invalid or duplicate standard identifier: " + member);
                    }

                    AppendIdentifierDocumentation(builder, description);
                    if (numeric != null)
                    {
                        builder.Append("    public static readonly UaNodeId ").Append(member)
                            .Append(" = new(UaNodeIdValues.").Append(member).Append(");\n\n");
                        AppendIdentifierDocumentation(numeric, description);
                        numeric.Append("    public const uint ").Append(member).Append(" = ")
                            .Append(value.ToString(CultureInfo.InvariantCulture)).Append("u;\n\n");
                    }
                    else
                    {
                        builder.Append("    public const ").Append(type == "Int32" ? "int " : "uint ").Append(member)
                            .Append(" = ").Append(value.ToString(CultureInfo.InvariantCulture))
                            .Append(type == "Int32" ? ";\n\n" : "u;\n\n");
                    }
                    symbols?.Append("        ").Append(member).Append(" => nameof(").Append(member).Append("),\n");
                    nodeNames?.Append("            nameof(").Append(member).Append(") => ").Append(member).Append(",\n");
                    if (numeric != null && member.StartsWith("AggregateFunction", StringComparison.Ordinal) && member != "AggregateFunctionType")
                    {
                        aggregateIds!.Append("        UaNodeIdValues.").Append(member).Append(",\n");
                        aggregateNames!.Append("        UaNodeIdValues.").Append(member).Append(" => \"")
                            .Append(member.Substring("AggregateFunction".Length)).Append("\",\n");
                    }
                }

                if (symbols != null)
                {
                    AppendIdentifierDocumentation(builder, "由标准声明数值查找状态符号；未知厂商状态不猜测名称。");
                    builder.Append("    public static string? GetSymbol(uint value) => (value & UaStatusCodeMasks.CodeBits) switch\n    {\n")
                        .Append(symbols).Append("        _ => null\n    };\n");
                }
                if (nodeNames != null)
                {
                    AppendIdentifierDocumentation(builder, "由冻结标准名称解析节点身份，供模型别名使用，不扫描字段或创建反射工厂。");
                    builder.Append("    public static bool TryGetByName(string name, out UaNodeId value)\n    {\n        value = name switch\n        {\n")
                        .Append(nodeNames).Append("            _ => default\n        };\n        return !value.IsNull;\n    }\n");
                }
                output.AddSource(name + ".g.cs", SourceText.From(builder.Append("}\n").ToString(), Encoding.UTF8));
                if (numeric != null)
                {
                    output.AddSource("UaNodeIdValues.g.cs", SourceText.From(numeric.Append("}\n").ToString(), Encoding.UTF8));
                    if (aggregateIds!.Length != 0)
                    {
                        if (!groups.Add("UaStandardAggregates"))
                            throw new InvalidOperationException("The standard aggregate catalog name is reserved.");
                        var aggregates = Header("TGateway.OpcUa");
                        AppendIdentifierDocumentation(aggregates, "由标准身份声明生成的聚合目录，供实时能力与历史provider共用，不通过反射枚举常量。", string.Empty);
                        aggregates.Append("internal static class UaStandardAggregates\n{\n");
                        AppendIdentifierDocumentation(aggregates, "固定数值表由编译器保存为只读数据，枚举能力时不重复分配数组。");
                        aggregates.Append("    internal static global::System.ReadOnlySpan<uint> Identifiers =>\n    [\n")
                            .Append(aggregateIds).Append("    ];\n\n");
                        AppendIdentifierDocumentation(aggregates, "只解析标准命名空间的数值身份，未知或业务节点不能冒充标准聚合函数。");
                        aggregates.Append("    internal static string? GetName(UaNodeId id) => id.NamespaceIndex == 0 && id.Kind == 0\n")
                            .Append("        ? id.NumericIdentifier switch\n    {\n").Append(aggregateNames)
                            .Append("        _ => null\n    } : null;\n}\n");
                        output.AddSource("UaStandardAggregates.g.cs", SourceText.From(aggregates.ToString(), Encoding.UTF8));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (output.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, exception.Message));
        }
    }

    /// <summary>
    /// 常量输入的名字、数值与中文说明均为必填，错误时阻止生成不完整目录。
    /// </summary>
    private static string RequiredIdentifierAttribute(XElement element, string name)
    {
        var value = (string?)element.Attribute(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException("Missing identifier attribute: " + name);
        }

        return value!;
    }

    /// <summary>
    /// 为常量目录生成有明确用途的类型说明，输出格式与运行时文件一致。
    /// </summary>
    private static void AppendIdentifierClass(StringBuilder builder, string name, string description)
    {
        AppendIdentifierDocumentation(builder, description, string.Empty);
        builder.Append("public static class ").Append(name).Append("\n{\n");
    }

    /// <summary>
    /// 转义声明中的 XML 元字符并消除换行注入，保持生成注释为有效中文 XML 文档。
    /// </summary>
    private static void AppendIdentifierDocumentation(StringBuilder builder, string description, string indent = "    ")
    {
        var safe = description.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
            .Replace("\r", " ").Replace("\n", " ");
        builder.Append(indent).Append("/// <summary>\n").Append(indent).Append("/// ").Append(safe)
            .Append('\n').Append(indent).Append("/// </summary>\n");
    }

    /// <summary>
    /// 验证输入并发出完整的静态协议代码，异常转换为可定位构建诊断。
    /// </summary>
    private static void Generate(SourceProductionContext output, string text)
    {
        try
        {
            var model = ProtocolModel.Parse(text);
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var type in model.Types)
            {
                output.CancellationToken.ThrowIfCancellationRequested();
                ValidateIdentifier(type.Name);
                if (!names.Add(type.Name) || type.BinaryId == 0)
                    throw new InvalidOperationException("Duplicate type or missing encoding identifier: " + type.Name);
                var fields = model.Fields(type);
                if (type.Kind == "Union" && fields.Count != 0)
                    throw new InvalidOperationException("The standard Union root cannot declare branches: " + type.Name);
                if (type.SequenceEncoding && (fields.Count == 0 || fields.Any(static field => field.IsOptional)
                    || type.Kind == "Type" && fields.Any(static field => !field.IsArray)
                    || type.Kind is not ("Type" or "Response")))
                    throw new InvalidOperationException("Sequence encoding requires non-optional fields and an array-only structure or a service response: " + type.Name);
                if (type.SequenceDecoding)
                {
                    if (type.Kind != "Type" || fields.Count == 0 || fields.Any(static field => !field.IsArray || field.IsOptional))
                        throw new InvalidOperationException("Sequence decoding requires non-optional array fields: " + type.Name);
                    foreach (var field in fields) SequenceConsumerType(model, field.Type);
                }
                if (fields.Count(field => field.IsOptional) > sizeof(uint) * 8)
                    throw new InvalidOperationException("A standard structure exceeds the optional field mask width: " + type.Name);
                var members = new HashSet<string>(StringComparer.Ordinal) { type.Name, "BinaryEncodingId", "Encode", "UaTypeId", "EncodingMask" };
                foreach (var field in fields)
                {
                    ValidateIdentifier(field.Name);
                    ClrType(model, field.Type);
                    if (!members.Add(field.Name) || field.IsOptional && !members.Add("Has" + field.Name))
                        throw new InvalidOperationException("Duplicate or reserved protocol field: " + type.Name + "." + field.Name);
                }
                output.AddSource(type.Name + ".g.cs", SourceText.From(EmitType(model, type), Encoding.UTF8));
            }
            var sequenceRecords = new HashSet<string>(StringComparer.Ordinal);
            foreach (var type in model.Types.Where(static type => type.SequenceDecoding))
                foreach (var field in model.Fields(type))
                {
                    var row = model.Types.SingleOrDefault(item => item.Name == Resolve(model, field.Type));
                    if (row != null && model.Fields(row).All(static item => !item.IsArray) && sequenceRecords.Add(row.Name))
                        output.AddSource(row.Name + "ValueConsumer.g.cs", SourceText.From(EmitSequenceRecordConsumer(model, row), Encoding.UTF8));
                }
            foreach (var value in model.Enums.Values)
                output.AddSource(value.Name + ".g.cs", SourceText.From(EmitEnum(value), Encoding.UTF8));
            if (model.Types.Any(static type => type.Name == "RequestHeader"))
            {
                output.AddSource("UaRequestHeaderSnapshot.g.cs", SourceText.From(EmitRequestHeaderSnapshot(model), Encoding.UTF8));
                output.AddSource("IUaBinaryRequest.g.cs", SourceText.From(Header("TGateway.OpcUa")
                    .Append("/// <summary>\n/// 标准请求在同步编码期间借用本次调用的头快照，不为内部传输创建临时模型。\n/// </summary>\n")
                    .Append("internal interface IUaBinaryRequest\n{\n")
                    .Append("    /// <summary>\n    /// 完整编码当前请求，快照中的引用仅借用至本次同步编码结束。\n    /// </summary>\n")
                    .Append("    void Encode(ref UaBinaryWriter writer, in Protocol.UaRequestHeaderSnapshot requestHeader);\n}\n")
                    .ToString(), Encoding.UTF8));
            }
            output.AddSource("UaProtocolCodec.g.cs", SourceText.From(EmitCodec(model), Encoding.UTF8));
            output.AddSource("UaJsonProtocolCodec.g.cs", SourceText.From(UaJsonProtocolEmitter.EmitProtocol(model), Encoding.UTF8));
            output.AddSource("UaJsonVariantCodec.g.cs", SourceText.From(UaJsonProtocolEmitter.EmitVariants(), Encoding.UTF8));
            output.AddSource("UaJsonNodeValueCodec.g.cs", SourceText.From(UaJsonNodeValueEmitter.Emit(), Encoding.UTF8));
            output.AddSource("UaXmlProtocolCodec.g.cs", SourceText.From(UaXmlProtocolEmitter.EmitProtocol(model), Encoding.UTF8));
            output.AddSource("UaXmlVariantCodec.g.cs", SourceText.From(UaXmlProtocolEmitter.EmitVariants(), Encoding.UTF8));
            output.AddSource("UaXmlEncodingIds.g.cs", SourceText.From(UaXmlProtocolEmitter.EmitEncodingIds(model), Encoding.UTF8));
            output.AddSource("UaXmlKnownNames.g.cs", SourceText.From(UaXmlProtocolEmitter.EmitKnownNames(model), Encoding.UTF8));
            output.AddSource("UaProtocolIds.g.cs", SourceText.From(EmitProtocolIds(model), Encoding.UTF8));
            output.AddSource("UaStandardDataTypes.g.cs", SourceText.From(UaStandardTypeEmitter.Emit(model), Encoding.UTF8));
            if (model.Types.Any(type => type.Name == "SessionDiagnosticsDataType"))
                output.AddSource("UaDiagnostics.g.cs", SourceText.From(UaDiagnosticEmitter.Emit(model), Encoding.UTF8));
            if (model.DataTypeIds.ContainsKey("Decimal"))
            {
                output.AddSource("UaDecimal.g.cs", SourceText.From(UaDecimalEmitter.Emit(), Encoding.UTF8));
            }
            output.AddSource("UaServiceCatalog.g.cs", SourceText.From(EmitServices(model), Encoding.UTF8));
            output.AddSource("UaWebApiCatalog.g.cs", SourceText.From(UaWebApiEmitter.Emit(model), Encoding.UTF8));
            output.AddSource("UaVariantCodec.g.cs", SourceText.From(EmitVariantCodec(), Encoding.UTF8));
            output.AddSource("UaVariantScalars.g.cs", SourceText.From(EmitVariantScalars(), Encoding.UTF8));
            output.AddSource("UaValueOperations.g.cs", SourceText.From(EmitValueOperations(), Encoding.UTF8));
            output.AddSource("UaFilterConversions.g.cs", SourceText.From(EmitFilterConversions(), Encoding.UTF8));
        }
        catch (OperationCanceledException) when (output.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, exception.Message));
        }
    }

    /// <summary>
    /// 拒绝可把标准数据注入生成代码的非法标识符。
    /// </summary>
    private static void ValidateIdentifier(string name)
    {
        if (!SyntaxFacts.IsValidIdentifier(name) || SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None)
            throw new InvalidOperationException("Invalid protocol identifier: " + name);
    }

    /// <summary>
    /// 以文件范围命名空间和 Foundation 声明格式建立生成文件。
    /// </summary>
    private static StringBuilder Header(string ns = "TGateway.OpcUa.Protocol")
    {
        return new StringBuilder(
            "#nullable enable\n\nusing System;\nusing System.Buffers;\nusing System.Text.Json.Serialization;\nusing System.Threading;\nusing System.Threading.Tasks;\n\nnamespace " + ns + ";\n\n");
    }

    /// <summary>
    /// 解析标准别名；循环或不存在的声明使生成失败。
    /// </summary>
    internal static string Resolve(ProtocolModel model, string name)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (model.Aliases.TryGetValue(name, out var next))
        {
            if (!visited.Add(name))
                throw new InvalidOperationException("Cyclic protocol alias: " + name);
            if (name == "Decimal")
                return "ExtensionObject";
            name = next;
        }
        return name;
    }

    /// <summary>
    /// 选择编译时已知的 CLR 类型，未知声明不能退回 object 或反射。
    /// </summary>
    internal static string ClrType(ProtocolModel model, string name)
    {
        name = Resolve(model, name);
        if (BuiltIns.TryGetValue(name, out var builtIn))
            return builtIn.ClrType;
        if (model.Enums.ContainsKey(name) || model.Types.Any(type => type.Name == name))
            return name;
        throw new InvalidOperationException("Unknown protocol field type: " + name);
    }

    /// <summary>
    /// 生成无额外默认对象分配的消息模型；继承关系保留标准字段语义。
    /// </summary>
    private static string EmitType(ProtocolModel model, ProtocolType type)
    {
        var builder = Header();
        var contract = type.BaseName ?? (type.Kind == "Request" ? "IUaServiceRequest" : type.Kind == "Response" || type.Name == "ServiceFault" ? "IUaServiceResponse" : "IUaEncodable");
        var snapshot = type.Kind == "Request" && model.Types.Any(static item => item.Name == "RequestHeader");
        var members = new HashSet<string>(model.Fields(type).Select(static field => field.Name), StringComparer.Ordinal)
            { type.Name, "BinaryEncodingId", "Encode" };
        foreach (var field in model.Fields(type))
            if (field.IsOptional) members.Add("Has" + field.Name);
        builder.Append("/// <summary>\n/// 标准 ").Append(type.Name).Append(" 结构，字段按协议声明顺序编码。\n/// </summary>\npublic partial ")
            .Append(type.ValueRecord ? "struct " : "class ")
            .Append(type.Name).Append(" : ").Append(contract).Append(snapshot ? ", IUaBinaryRequest" : string.Empty).Append("\n{\n");
        foreach (var field in type.Fields)
        {
            var clr = ClrType(model, field.Type);
            var isReference = !BuiltIns.ContainsKey(Resolve(model, field.Type)) && !model.Enums.ContainsKey(Resolve(model, field.Type));
            if (!EmitInlineValueField(builder, model, field, members))
                builder.Append("    /// <summary>\n    /// 协议字段 ").Append(field.Name).Append("，保持原始值与存在状态。\n    /// </summary>\n    public ")
                    .Append(field.UsesPublicPage ? field.Storage + "?"
                        : clr + (field.IsArray ? "[]?" : field.IsOptional && isReference ? "?" : string.Empty)).Append(' ').Append(field.Name).Append(" { get; set; }")
                    .Append(!field.IsArray && isReference && !field.IsOptional ? " = null!;" : string.Empty).Append("\n\n");
            if (field.IsOptional)
                builder.Append("    /// <summary>\n    /// ").Append(field.Name).Append(" 的独立存在标记；false 时不编码该字段，true 保留 null、空值和默认值。\n    /// </summary>\n")
                    .Append("    public bool Has").Append(field.Name).Append(" { get; set; }\n\n");
        }
        builder.Append("    /// <summary>\n    /// 标准 BinaryEncoding 节点编号。\n    /// </summary>\n    public ")
            .Append(type.ValueRecord ? "readonly" : type.BaseName == null ? "virtual" : "override").Append(" uint BinaryEncodingId => ").Append(type.BinaryId).Append("u;\n\n")
            .Append("    /// <summary>\n    /// 通过编译期专用编码器写出结构正文。\n    /// </summary>\n    public ")
            .Append(type.ValueRecord ? "readonly" : type.BaseName == null ? "virtual" : "override").Append(" void Encode(ref UaBinaryWriter writer)\n    {\n        UaProtocolCodec.Write")
            .Append(type.Name).Append("(ref writer, this);\n    }\n");
        if (type.Kind == "Request")
        {
            builder.Append("\n    /// <summary>\n    /// 使用独占请求头编码，不修改调用方请求的共享属性。\n    /// </summary>\n")
                .Append("    public void Encode(ref UaBinaryWriter writer, RequestHeader requestHeader)\n    {\n        UaProtocolCodec.Write")
                .Append(type.Name).Append("(ref writer, this, requestHeader);\n    }\n");
            if (snapshot)
                builder.Append("\n    /// <summary>\n    /// 标准实例直接使用调用头快照；派生实例仍由其公开请求编码入口处理。\n    /// </summary>\n")
                    .Append("    void IUaBinaryRequest.Encode(ref UaBinaryWriter writer, in UaRequestHeaderSnapshot requestHeader)\n    {\n")
                    .Append("        if (GetType() == typeof(").Append(type.Name).Append("))\n            UaProtocolCodec.Write")
                    .Append(type.Name).Append("(ref writer, this, in requestHeader);\n        else\n")
                    .Append("            ((IUaServiceRequest)this).Encode(ref writer, requestHeader.ToModel());\n    }\n");
        }
        return builder.Append("}\n").ToString();
    }

    /// <summary>
    /// 已知内置复合值在模型内部展开存储以复用尾部填充，公开属性和协议顺序仍由原字段声明决定。
    /// </summary>
    private static bool EmitInlineValueField(StringBuilder builder, ProtocolModel model, ProtocolField field, HashSet<string> members)
    {
        if (field.IsArray) return false;
        var parts = Resolve(model, field.Type) switch
        {
            "ExpandedNodeId" => new[] { (Type: "UaNodeId", Name: "NodeId"), (Type: "string?", Name: "NamespaceUri"), (Type: "uint", Name: "ServerIndex") },
            "QualifiedName" => new[] { (Type: "ushort", Name: "NamespaceIndex"), (Type: "string?", Name: "Name") },
            _ => null
        };
        if (parts == null) return false;
        var prefix = "_" + char.ToLowerInvariant(field.Name[0]) + field.Name.Substring(1);
        while (parts.Any(part => members.Contains(prefix + part.Name))) prefix += "_";
        foreach (var part in parts)
        {
            var name = prefix + part.Name;
            members.Add(name);
            builder.Append("    /// <summary>\n    /// ").Append(field.Name).Append(" 的 ").Append(part.Name)
                .Append(" 存储，与公开值共享原始内容和所有权。\n    /// </summary>\n    private ")
                .Append(part.Type).Append(' ').Append(name).Append(";\n\n");
        }
        builder.Append("    /// <summary>\n    /// 协议字段 ").Append(field.Name)
            .Append("，保持原始值与存在状态。\n    /// </summary>\n    public ").Append(ClrType(model, field.Type)).Append(' ')
            .Append(field.Name).Append("\n    {\n        get => new(");
        builder.Append(string.Join(", ", parts.Select(part => prefix + part.Name))).Append(");\n        set\n        {\n");
        foreach (var part in parts)
            builder.Append("            ").Append(prefix).Append(part.Name).Append(" = value.").Append(part.Name).Append(";\n");
        builder.Append("        }\n    }\n\n");
        return true;
    }

    /// <summary>
    /// 从同一头声明生成调用内快照和外部编码器所需的独占模型，字段类型与存在状态只维护一次。
    /// </summary>
    private static string EmitRequestHeaderSnapshot(ProtocolModel model)
    {
        var header = model.Types.Single(static type => type.Name == "RequestHeader");
        var fields = model.Fields(header);
        var builder = Header();
        builder.Append("/// <summary>\n/// 同步编码期间的请求头值快照；认证和关联字段属于本次调用，引用字段仍由原模型拥有。\n/// </summary>\n")
            .Append("internal readonly struct UaRequestHeaderSnapshot\n{\n");
        foreach (var field in fields)
            builder.Append("    /// <summary>\n    /// 本次编码固定的 ").Append(field.Name).Append(" 协议字段。\n    /// </summary>\n")
                .Append("    internal ").Append(ClrType(model, field.Type)).Append(field.IsArray ? "[]?" : string.Empty)
                .Append(' ').Append(field.Name).Append(" { get; init; }\n\n");
        builder.Append("    /// <summary>\n    /// 读取调用方头的当前字段；缺失头对应协议默认值。\n    /// </summary>\n")
            .Append("    internal UaRequestHeaderSnapshot(RequestHeader? value)\n    {\n");
        foreach (var field in fields)
            builder.Append("        ").Append(field.Name).Append(" = value == null ? default : value.").Append(field.Name).Append(";\n");
        builder.Append("    }\n\n    /// <summary>\n    /// 为外部请求编码器创建可保留的独占头，避免将借用快照暴露为可复用模型。\n    /// </summary>\n")
            .Append("    internal RequestHeader ToModel() => new()\n    {\n");
        foreach (var field in fields)
            builder.Append("        ").Append(field.Name).Append(" = ").Append(field.Name).Append(",\n");
        return builder.Append("    };\n}\n").ToString();
    }

    /// <summary>
    /// 从同一标准数据发布数据类型与 Binary 身份常量，使用者无需在调用点抄写节点编号。
    /// </summary>
    private static string EmitProtocolIds(ProtocolModel model)
    {
        var builder = Header();
        builder.Append("/// <summary>\n/// 冻结标准数据中的数据类型节点编号，别名仍保留独立的标准身份。\n/// </summary>\npublic static class UaDataTypeIds\n{\n");
        foreach (var item in model.DataTypeIds)
        {
            ValidateIdentifier(item.Key);
            builder.Append("    /// <summary>\n    /// ").Append(item.Key).Append(" 的标准数据类型节点。\n    /// </summary>\n")
                .Append("    public const uint ").Append(item.Key).Append(" = ").Append(item.Value).Append("u;\n\n");
        }
        builder.Append("    /// <summary>\n    /// 解析标准数据类型名字，未知业务名字不降级为通用 Structure。\n    /// </summary>\n")
            .Append("    internal static bool TryGetByName(string name, out UaNodeId value)\n    {\n        var identifier = name switch\n        {\n");
        foreach (var item in model.DataTypeIds)
            builder.Append("            \"").Append(item.Key).Append("\" => ").Append(item.Key).Append(",\n");
        builder.Append("            _ => 0u\n        };\n        value = new UaNodeId(identifier);\n        return identifier != 0;\n    }\n");
        builder.Append("}\n\n/// <summary>\n/// 标准结构的默认 Binary 编码节点编号，与数据类型和 XML 身份分别维护。\n/// </summary>\npublic static class UaBinaryEncodingIds\n{\n");
        foreach (var type in model.Types)
            builder.Append("    /// <summary>\n    /// ").Append(type.Name).Append(" 的默认 Binary 编码节点。\n    /// </summary>\n")
                .Append("    public const uint ").Append(type.Name).Append(" = ").Append(type.BinaryId).Append("u;\n\n");
        return builder.Append("}\n").ToString();
    }

    /// <summary>
    /// 可选位按继承展开后的声明顺序构造，默认数值和 null 不影响存在状态。
    /// </summary>
    internal static string OptionalMaskExpression(IReadOnlyList<ProtocolField> fields)
    {
        return string.Join(" | ", fields.Where(field => field.IsOptional)
            .Select((field, index) => "(value.Has" + field.Name + " ? 1u << " + index.ToString(CultureInfo.InvariantCulture) + " : 0u)"));
    }

    /// <summary>
    /// 为每个标准枚举生成宽度正确且 AOT 兼容的泛型 JSON 转换器。
    /// </summary>
    private static string EmitEnum(ProtocolEnum value)
    {
        ValidateIdentifier(value.Name);
        if (!BuiltIns.TryGetValue(value.Storage, out var storage))
            throw new InvalidOperationException("Invalid enum storage: " + value.Storage);
        var builder = Header();
        builder.Append("/// <summary>\n/// 标准枚举 ").Append(value.Name).Append("，保留未知数值。\n/// </summary>\n");
        if (value.Flags)
            builder.Append("[Flags]\n");
        builder.Append("[JsonConverter(typeof(JsonStringEnumConverter<").Append(value.Name).Append(">))]\npublic enum ")
            .Append(value.Name).Append(" : ").Append(storage.ClrType).Append("\n{\n");
        foreach (var member in value.Values)
        {
            ValidateIdentifier(member.Name);
            builder.Append("    /// <summary>\n    /// 标准成员 ").Append(member.Name).Append("。\n    /// </summary>\n    ")
                .Append(member.Name).Append(" = ").Append(member.Number).Append(",\n");
        }
        return builder.Append("}\n").ToString();
    }

    /// <summary>
    /// 发出全套结构专用编解码与静态编号分派，不使用 Activator 或反射缓存。
    /// </summary>
    private static string EmitCodec(ProtocolModel model)
    {
        var builder = Header();
        builder.Append("/// <summary>\n/// 标准结构的静态 Binary 编解码与编码标识注册。\n/// </summary>\npublic static class UaProtocolCodec\n{\n");
        foreach (var type in model.Types)
        {
            var fields = model.Fields(type);
            var optional = fields.Where(field => field.IsOptional).ToArray();
            var snapshot = type.Kind == "Request" && model.Types.Any(static item => item.Name == "RequestHeader");
            builder.Append("    /// <summary>\n    /// 编码 ").Append(type.Name).Append(" 正文，并限制嵌套深度。\n    /// </summary>\n    public static void Write")
                .Append(type.Name).Append("(ref UaBinaryWriter writer, ").Append(type.Name).Append(" value")
                .Append(type.Kind == "Request" ? ", RequestHeader? requestHeader = null" : string.Empty).Append(")\n    {\n");
            if (snapshot)
                builder.Append("        ArgumentNullException.ThrowIfNull(value);\n")
                    .Append("        var header = new UaRequestHeaderSnapshot(requestHeader ?? value.RequestHeader);\n        Write")
                    .Append(type.Name).Append("(ref writer, value, in header);\n    }\n\n")
                    .Append("    /// <summary>\n    /// 直接编码本次调用的头快照，字段顺序与公开模型共用同一协议声明。\n    /// </summary>\n    internal static void Write")
                    .Append(type.Name).Append("(ref UaBinaryWriter writer, ").Append(type.Name)
                    .Append(" value, in UaRequestHeaderSnapshot requestHeader)\n    {\n");
            if (!type.ValueRecord) builder.Append("        ArgumentNullException.ThrowIfNull(value);\n");
            builder.Append("        writer.EnterStructure();\n        try\n        {\n");
            if (type.Kind == "Union") builder.Append("            writer.WriteUInt32(0);\n");
            if (optional.Length != 0)
                builder.Append("            writer.WriteUInt32(").Append(OptionalMaskExpression(fields)).Append(");\n");
            var index = 0;
            foreach (var field in fields)
            {
                if (type.Kind == "Request" && field.Name == "RequestHeader")
                    builder.Append(snapshot ? "            WriteRequestHeader(ref writer, in requestHeader);\n"
                        : "            WriteRequestHeader(ref writer, requestHeader ?? value.RequestHeader ?? new RequestHeader());\n");
                else
                {
                    if (field.IsOptional) builder.Append("            if (value.Has").Append(field.Name).Append(")\n            {\n");
                    EmitWriteField(builder, model, field, index);
                    if (field.IsOptional) builder.Append("            }\n");
                }
                index++;
            }
            builder.Append("        }\n        finally\n        {\n            writer.ExitStructure();\n        }\n    }\n\n")
                .Append("    /// <summary>\n    /// 解码 ").Append(type.Name).Append(" 正文；变长分配受消息总预算控制。\n    /// </summary>\n    public static ")
                .Append(type.Name).Append(" Read").Append(type.Name).Append("(ref UaBinaryReader reader)\n    {\n")
                .Append("        reader.EnterStructure();\n        try\n        {\n");
            if (type.Kind == "Union")
                builder.Append("            if (reader.ReadUInt32() != 0)\n")
                    .Append("                throw new UaException(UaStatusCodes.BadDecodingError, \"The standard Union root has no selectable branch.\");\n");
            if (optional.Length != 0)
            {
                builder.Append("            var mask = reader.ReadUInt32();\n");
                if (optional.Length < sizeof(uint) * 8)
                    builder.Append("            if ((mask >> ").Append(optional.Length).Append(") != 0)\n")
                        .Append("                throw new UaException(UaStatusCodes.BadDecodingError, \"The standard optional mask contains unknown bits.\");\n");
            }
            index = 0;
            var optionalIndex = 0;
            foreach (var field in fields)
                EmitReadField(builder, model, field, index++, field.IsOptional ? optionalIndex++ : -1, type.MetadataText);
            builder.Append("            return new ").Append(type.Name).Append("\n            {\n");
            index = 0;
            optionalIndex = 0;
            foreach (var field in fields)
            {
                builder.Append("                ").Append(field.Name).Append(" = field").Append(index++).Append(",\n");
                if (field.IsOptional)
                    builder.Append("                Has").Append(field.Name).Append(" = (mask & (1u << ").Append(optionalIndex++).Append(")) != 0,\n");
            }
            builder.Append("            };\n        }\n        finally\n        {\n            reader.ExitStructure();\n        }\n    }\n\n");
            if (type.SequenceEncoding)
            {
                EmitSequenceWriter(builder, model, type, fields);
                EmitSequenceWriter(builder, model, type, fields, true);
            }
            if (type.SequenceDecoding) EmitSequenceReader(builder, model, type, fields);
            if (type.Kind == "Type" && fields.Count(static field => field.IsArray) == 1
                && fields.Any(field => field.IsArray && Resolve(model, field.Type) == "DataValue")
                && fields.All(field => !field.IsOptional && (field.IsArray || BuiltIns.ContainsKey(Resolve(model, field.Type))
                    || model.Enums.ContainsKey(Resolve(model, field.Type)))))
                EmitEncodedDataValueWriter(builder, model, type, fields);
            if (type.Name == "RequestHeader")
            {
                builder.Append("    /// <summary>\n    /// 请求头快照与标准模型共享字段写法及嵌套配额，编码过程中不创建临时模型。\n    /// </summary>\n")
                    .Append("    internal static void WriteRequestHeader(ref UaBinaryWriter writer, in UaRequestHeaderSnapshot value)\n    {\n")
                    .Append("        writer.EnterStructure();\n        try\n        {\n");
                for (var field = 0; field < fields.Count; field++)
                    EmitWriteField(builder, model, fields[field], field);
                builder.Append("        }\n        finally\n        {\n            writer.ExitStructure();\n        }\n    }\n\n");
            }
        }
        builder.Append("    /// <summary>\n    /// 按标准编码编号静态创建模型，未知编号由调用方保留原始正文。\n    /// </summary>\n")
            .Append("    public static IUaEncodable? Decode(uint binaryEncodingId, ref UaBinaryReader reader)\n    {\n        return binaryEncodingId switch\n        {\n");
        foreach (var type in model.Types)
            builder.Append("            ").Append(type.BinaryId).Append("u => Read").Append(type.Name).Append("(ref reader),\n");
        if (model.DataTypeIds.ContainsKey("Decimal"))
            builder.Append("            UaDataTypeIds.Decimal => UaDecimalCodec.ReadBinary(ref reader),\n");
        builder.Append("            _ => null\n        };\n    }\n\n")
            .Append("    /// <summary>\n    /// 从已知 BinaryEncoding 取得数据类型身份，未知编号返回零而不创建模型。\n    /// </summary>\n")
            .Append("    public static uint DataTypeForEncoding(uint binaryEncodingId)\n    {\n        return binaryEncodingId switch\n        {\n");
        foreach (var type in model.Types)
        {
            builder.Append("            ").Append(type.BinaryId).Append("u => ").Append(type.DataTypeId).Append("u,\n");
        }
        if (model.DataTypeIds.ContainsKey("Decimal"))
            builder.Append("            UaDataTypeIds.Decimal => UaDataTypeIds.Decimal,\n");

        builder.Append("            _ => 0\n        };\n    }\n\n")
            .Append("    /// <summary>\n    /// 标准结构的数据类型父链由同一声明生成，不根据编码编号推测继承。\n    /// </summary>\n")
            .Append("    public static uint ParentDataType(uint dataTypeId)\n    {\n        return dataTypeId switch\n        {\n");
        foreach (var type in model.Types)
        {
            var parent = model.ParentDataTypeIds.TryGetValue(type.DataTypeId, out var declared) ? declared
                : type.BaseName == null ? 22u : model.Types.Single(item => item.Name == type.BaseName).DataTypeId;
            builder.Append("            ").Append(type.DataTypeId).Append("u => ").Append(parent).Append("u,\n");
        }
        foreach (var item in model.ParentDataTypeIds.Where(item => !model.Types.Any(type => type.DataTypeId == item.Key)))
            builder.Append("            ").Append(item.Key).Append("u => ").Append(item.Value).Append("u,\n");

        builder.Append("            _ => 0\n        };\n    }\n");
        EmitNamespaceMapping(builder, model);
        builder.Append("}\n");
        return builder.ToString();
    }

    /// <summary>
    /// 单值归档入口复用声明中的标量顺序，已编码值的所有权与内部合法性由调用方保证。
    /// </summary>
    private static void EmitEncodedDataValueWriter(StringBuilder builder, ProtocolModel model, ProtocolType type,
        IReadOnlyList<ProtocolField> fields)
    {
        builder.Append("    /// <summary>\n    /// 写入一个已按当前封装深度验证的 DataValue；标量和数组位置来自同一协议声明。\n    /// </summary>\n")
            .Append("    internal static void Write").Append(type.Name).Append("EncodedDataValue(ref UaBinaryWriter writer");
        for (var index = 0; index < fields.Count; index++)
            builder.Append(", ").Append(fields[index].IsArray ? "ReadOnlySpan<byte>" : ClrType(model, fields[index].Type))
                .Append(" field").Append(index);
        builder.Append(")\n    {\n        writer.EnterStructure();\n        try\n        {\n");
        for (var index = 0; index < fields.Count; index++)
            if (fields[index].IsArray)
                builder.Append("            writer.WriteArrayLength(1);\n            writer.WriteRaw(field").Append(index).Append(");\n");
            else
                builder.Append("            ").Append(WriteExpression(model, fields[index].Type,
                    "field" + index.ToString(CultureInfo.InvariantCulture))).Append('\n');
        builder.Append("        }\n        finally\n        {\n            writer.ExitStructure();\n        }\n    }\n\n");
    }

    /// <summary>
    /// 数组逐项来源与响应标量共享普通模型的字段顺序；借用元素在下一次回调前消费完毕。
    /// </summary>
    private static void EmitSequenceWriter(StringBuilder builder, ProtocolModel model, ProtocolType type, IReadOnlyList<ProtocolField> fields,
        bool stateful = false)
    {
        builder.Append("    /// <summary>\n    /// 同步编码 ").Append(type.Name)
            .Append(" 的逐项来源，回调返回的元素仅在当前项编码期间借用。\n    /// </summary>\n    internal static void Write")
            .Append(type.Name).Append(stateful ? "Sequence<TState>(ref UaBinaryWriter writer, TState state" : "Sequence(ref UaBinaryWriter writer");
        for (var index = 0; index < fields.Count; index++)
            if (fields[index].IsArray)
                builder.Append(", int count").Append(index).Append(stateful ? ", Func<TState, int, " : ", Func<int, ").Append(ClrType(model, fields[index].Type))
                    .Append("> source").Append(index);
            else
                builder.Append(", ").Append(ClrType(model, fields[index].Type)).Append(" field").Append(index);
        builder.Append(")\n    {\n");
        for (var index = 0; index < fields.Count; index++)
            if (fields[index].IsArray)
                builder.Append("        ArgumentNullException.ThrowIfNull(source").Append(index).Append(");\n");
        builder.Append("        writer.EnterStructure();\n        try\n        {\n");
        for (var index = 0; index < fields.Count; index++)
            if (fields[index].IsArray)
                builder.Append("            writer.WriteArrayLength(count").Append(index).Append(");\n")
                    .Append("            for (var index = 0; index < count").Append(index).Append("; index++)\n            {\n                ")
                    .Append(WriteExpression(model, fields[index].Type, "source" + index.ToString(CultureInfo.InvariantCulture)
                        + (stateful ? "(state, index)" : "(index)")))
                    .Append("\n            }\n");
            else
                builder.Append("            ").Append(WriteExpression(model, fields[index].Type,
                    "field" + index.ToString(CultureInfo.InvariantCulture))).Append("\n");
        builder.Append("        }\n        finally\n        {\n            writer.ExitStructure();\n        }\n    }\n\n");
    }

    /// <summary>
    /// 从现有字段声明选择逐项回调，拒绝需要共享可变模型或未声明掩码语义的结构。
    /// </summary>
    private static string SequenceConsumerType(ProtocolModel model, string type)
    {
        type = Resolve(model, type);
        if (BuiltIns.ContainsKey(type) || model.Enums.ContainsKey(type))
            return "Action<int, " + ClrType(model, type) + ">";
        var row = model.Types.SingleOrDefault(item => item.Name == type);
        var fields = row == null ? null : model.Fields(row);
        if (row?.Kind == "Type" && fields != null && fields.Count > 0 && fields.All(static field => !field.IsOptional))
        {
            if (fields.Count == 1 && fields[0].IsArray && BuiltIns.ContainsKey(Resolve(model, fields[0].Type)))
                return "UaSequenceValueConsumer<" + ClrType(model, fields[0].Type) + ">";
            if (fields.All(field => !field.IsArray && (BuiltIns.ContainsKey(Resolve(model, field.Type))
                || model.Enums.ContainsKey(Resolve(model, field.Type)))))
                return row.Name + "ValueConsumer";
        }
        throw new InvalidOperationException("Sequence decoding requires built-in values, a built-in array row or a scalar record: " + type);
    }

    /// <summary>
    /// 根据协议字段的声明顺序生成标量记录的具名构造参数。
    /// </summary>
    private static string EmitSequenceRecordConsumer(ProtocolModel model, ProtocolType row)
    {
        var builder = Header("TGateway.OpcUa.Protocol");
        builder.Append("/// <summary>\n/// 同步消费 ").Append(row.Name)
            .Append(" 的完整字段，索引从零开始；引用值归消费者所有，后继项不会修改已交付值。\n/// </summary>\n")
            .Append("public delegate void ").Append(row.Name).Append("ValueConsumer(int index");
        foreach (var field in model.Fields(row))
            builder.Append(", ").Append(ClrType(model, field.Type)).Append(" value").Append(field.Name);
        return builder.Append(");\n").ToString();
    }

    /// <summary>
    /// 各数组分别报告线上长度，负一表示空引用，不将独立字段强制归一为相同数量。
    /// </summary>
    private static string SequenceReturnType(IReadOnlyList<ProtocolField> fields)
    {
        return fields.Count == 1 ? "int" : "(" + string.Join(", ", fields.Select(static field => "int " + field.Name)) + ")";
    }

    /// <summary>
    /// 由结构声明生成逐项读取，回调和长度与字段同源，配额仍按完整逻辑内容扣除。
    /// </summary>
    private static void EmitSequenceReader(StringBuilder builder, ProtocolModel model, ProtocolType type, IReadOnlyList<ProtocolField> fields)
    {
        var returnType = SequenceReturnType(fields);
        var parameters = string.Join(", ", fields.Select(field => SequenceConsumerType(model, field.Type) + " "
            + (fields.Count == 1 ? "consume" : "consume" + field.Name)));
        var arguments = string.Join(", ", fields.Select(field => fields.Count == 1 ? "consume" : "consume" + field.Name));
        var checks = string.Concat(fields.Select(field => "        ArgumentNullException.ThrowIfNull("
            + (fields.Count == 1 ? "consume" : "consume" + field.Name) + ");\n"));
        builder.Append("    /// <summary>\n    /// 从完整 Binary 扩展正文同步消费 ").Append(type.Name)
            .Append("；返回前校验尾部，发生失败时已经交付的项不回滚。\n    /// </summary>\n")
            .Append("    public static ").Append(returnType).Append(" Read").Append(type.Name).Append("Sequence(UaExtensionObject value, ")
            .Append(parameters).Append(", UaEncodingLimits? limits = null, CancellationToken cancellationToken = default)\n    {\n")
            .Append(checks).Append("        cancellationToken.ThrowIfCancellationRequested();\n")
            .Append("        if (value.EncodingId != new UaNodeId(UaBinaryEncodingIds.").Append(type.Name)
            .Append(") || value.Encoding != UaExtensionObjectEncodings.Binary)\n")
            .Append("            throw new UaException(UaStatusCodes.BadDecodingError, \"The extension encoding does not match the binary sequence.\");\n")
            .Append("        if (value.DeferredBody is { } deferred && deferred.TryGetSequence(out var sequence))\n        {\n")
            .Append("            var segmented = new UaBinaryReader(sequence, limits);\n            var count = Read").Append(type.Name)
            .Append("Sequence(ref segmented, ").Append(arguments).Append(", cancellationToken);\n            segmented.EnsureEnd();\n            return count;\n        }\n")
            .Append("        if (value.EncodedBody is not { } body)\n")
            .Append("            throw new UaException(UaStatusCodes.BadDecodingError, \"The binary sequence body is missing.\");\n")
            .Append("        var reader = new UaBinaryReader(body.Span, limits);\n        var result = Read").Append(type.Name)
            .Append("Sequence(ref reader, ").Append(arguments).Append(", cancellationToken);\n        reader.EnsureEnd();\n        return result;\n    }\n\n");
        builder.Append("    /// <summary>\n    /// 同步消费 ").Append(type.Name)
            .Append(" 的各数组；行缓冲仅在回调内有效，分别返回原始数量并以负一保留空引用。\n    /// </summary>\n")
            .Append("    public static ").Append(returnType).Append(" Read").Append(type.Name)
            .Append("Sequence(ref UaBinaryReader reader, ").Append(parameters)
            .Append(", CancellationToken cancellationToken = default)\n    {\n")
            .Append(checks).Append("        cancellationToken.ThrowIfCancellationRequested();\n")
            .Append("        reader.EnterStructure();\n        try\n        {\n");
        for (var index = 0; index < fields.Count; index++)
            EmitSequenceArray(builder, model, fields[index], index, fields.Count == 1 ? "consume" : "consume" + fields[index].Name);
        var counts = string.Join(", ", Enumerable.Range(0, fields.Count).Select(static index => "count" + index.ToString(CultureInfo.InvariantCulture)));
        builder.Append("            return ").Append(fields.Count == 1 ? counts : "(" + counts + ")")
            .Append(";\n        }\n        finally\n        {\n            reader.ExitStructure();\n        }\n    }\n\n");
    }

    /// <summary>
    /// 内置值直接交付，单数组行复用字段缓冲，标量记录在同一深度内解码完整字段再调用消费者。
    /// </summary>
    private static void EmitSequenceArray(StringBuilder builder, ProtocolModel model, ProtocolField field, int fieldIndex, string consume)
    {
        var type = Resolve(model, field.Type);
        var row = model.Types.SingleOrDefault(item => item.Name == type);
        var rowFields = row == null ? null : model.Fields(row);
        var minimum = BuiltIns.TryGetValue(type, out var primitive) ? primitive.MinimumSize
            : model.Enums.TryGetValue(type, out var enumeration) ? BuiltIns[enumeration.Storage].MinimumSize : 0;
        builder.Append("            var count").Append(fieldIndex).Append(" = reader.ReadArrayLength(").Append(minimum).Append(");\n");
        if (rowFields is { Count: 1 } && rowFields[0].IsArray)
            builder.Append("            var buffer").Append(fieldIndex).Append(" = Array.Empty<").Append(ClrType(model, rowFields[0].Type)).Append(">();\n");
        builder.Append("            for (var index = 0; index < count").Append(fieldIndex).Append("; index++)\n            {\n")
            .Append("                cancellationToken.ThrowIfCancellationRequested();\n");
        if (rowFields == null)
        {
            builder.Append("                var value = ").Append(ReadExpression(model, field.Type, false)).Append(";\n")
                .Append("                cancellationToken.ThrowIfCancellationRequested();\n                ").Append(consume).Append("(index, value);\n")
                .Append("                cancellationToken.ThrowIfCancellationRequested();\n");
        }
        else
        {
            var buffered = rowFields.Count == 1 && rowFields[0].IsArray;
            var buffer = "buffer" + fieldIndex.ToString(CultureInfo.InvariantCulture);
            builder.Append("                reader.EnterStructure();\n");
            if (buffered) builder.Append("                var written = 0;\n");
            builder.Append("                try\n                {\n");
            if (buffered)
            {
                var valueField = rowFields[0];
                var element = ClrType(model, valueField.Type);
                builder.Append("                    var length = reader.ReadArrayLength(").Append(BuiltIns[Resolve(model, valueField.Type)].MinimumSize).Append(");\n")
                    .Append("                    if (length > ").Append(buffer).Append(".Length)\n                    {\n")
                    .Append("                        var capacity = Math.Max(length, (int)Math.Min(Array.MaxLength, (long)").Append(buffer).Append(".Length * 2));\n")
                    .Append("                        ").Append(buffer).Append(" = ").Append(ArrayCreation(element, "capacity")).Append(";\n                    }\n")
                    .Append("                    for (var field = 0; field < length; field++)\n                    {\n")
                    .Append("                        cancellationToken.ThrowIfCancellationRequested();\n                        ").Append(buffer).Append("[field] = ")
                    .Append(ReadExpression(model, valueField.Type, row!.MetadataText)).Append(";\n                        written++;\n                    }\n")
                    .Append("                    cancellationToken.ThrowIfCancellationRequested();\n                    ").Append(consume)
                    .Append("(index, length < 0, ").Append(buffer).Append(".AsSpan(0, Math.Max(0, length)));\n");
            }
            else
            {
                for (var index = 0; index < rowFields.Count; index++)
                    builder.Append("                    var value").Append(index).Append(" = ")
                        .Append(ReadExpression(model, rowFields[index].Type, row!.MetadataText)).Append(";\n");
                builder.Append("                    cancellationToken.ThrowIfCancellationRequested();\n                    ").Append(consume).Append("(index");
                for (var index = 0; index < rowFields.Count; index++) builder.Append(", value").Append(index);
                builder.Append(");\n");
            }
            builder.Append("                    cancellationToken.ThrowIfCancellationRequested();\n                }\n                finally\n                {\n");
            if (buffered) builder.Append("                    Array.Clear(").Append(buffer).Append(", 0, written);\n");
            builder.Append("                    reader.ExitStructure();\n                }\n");
        }
        builder.Append("            }\n");
    }

    /// <summary>
    /// 按真实标准字段生成身份重绑定，派生结构先匹配且包含继承字段，不访问未知业务 XML 或反射成员。
    /// </summary>
    private static void EmitNamespaceMapping(StringBuilder builder, ProtocolModel model)
    {
        var ordered = model.Types.OrderByDescending(type =>
        {
            var depth = 0;
            for (var parent = type.BaseName; parent != null; parent = model.Types.Single(item => item.Name == parent).BaseName) depth++;
            return depth;
        });
        builder.Append("\n    /// <summary>\n    /// 只修改本次解码独占的标准结构身份，未知实现必须由调用方明确拒绝。\n    /// </summary>\n")
            .Append("    internal static void RemapNamespaces(IUaEncodable value, UaNamespaceMapping mapping)\n    {\n        switch (value)\n        {\n");
        if (model.DataTypeIds.ContainsKey("Decimal"))
            builder.Append("            case UaDecimal: return;\n");
        foreach (var type in ordered)
        {
            builder.Append("            case ").Append(type.Name).Append(" item:\n");
            foreach (var field in model.Fields(type))
            {
                var resolved = Resolve(model, field.Type);
                var identity = resolved is "NodeId" or "ExpandedNodeId" or "QualifiedName" or "Variant" or "DataValue" or "ExtensionObject";
                if (!identity && (BuiltIns.ContainsKey(resolved) || model.Enums.ContainsKey(resolved))) continue;
                var property = "item." + field.Name;
                if (field.IsOptional) builder.Append("                if (item.Has").Append(field.Name).Append(")\n                {\n");
                if (field.IsArray)
                {
                    builder.Append("                if (").Append(property).Append(" != null)\n                    for (var index = 0; index < ")
                        .Append(property).Append(".Length; index++)\n                        ");
                    if (identity) builder.Append(property).Append("[index] = mapping.Map(").Append(property).Append("[index]);\n");
                    else builder.Append("mapping.MapModel(").Append(property).Append("[index]);\n");
                }
                else if (identity) builder.Append("                ").Append(property).Append(" = mapping.Map(").Append(property).Append(");\n");
                else builder.Append("                mapping.MapModel(").Append(property).Append(");\n");
                if (field.IsOptional) builder.Append("                }\n");
            }
            builder.Append("                return;\n");
        }
        builder.Append("            default: throw new UaException(UaStatusCodes.BadNotSupported, \"The extension model has no generated namespace mapping.\");\n        }\n    }\n");
    }

    /// <summary>
    /// 为标量生成直接调用，枚举按其声明宽度读写。
    /// </summary>
    private static string WriteExpression(ProtocolModel model, string type, string expression)
    {
        type = Resolve(model, type);
        if (BuiltIns.TryGetValue(type, out var builtIn))
            return "writer.Write" + builtIn.Suffix + "(" + expression + ");";
        if (model.Enums.TryGetValue(type, out var enumeration))
            return "writer.Write" + BuiltIns[enumeration.Storage].Suffix + "((" + BuiltIns[enumeration.Storage].ClrType + ")" + expression + ");";
        if (model.Types.Any(item => item.Name == type && item.ValueRecord))
            return "Write" + type + "(ref writer, " + expression + ");";
        return "Write" + type + "(ref writer, " + expression + " ?? new " + type + "());";
    }

    /// <summary>
    /// 为标量生成直接解码表达式，结构读取保持静态类型。
    /// </summary>
    private static string ReadExpression(ProtocolModel model, string type, bool metadataText)
    {
        type = Resolve(model, type);
        if (metadataText && type is "String" or "LocalizedText") return "reader.ReadMetadata" + type + "()";
        if (BuiltIns.TryGetValue(type, out var builtIn))
            return "reader.Read" + builtIn.Suffix + "()";
        if (model.Enums.TryGetValue(type, out var enumeration))
            return "(" + type + ")reader.Read" + BuiltIns[enumeration.Storage].Suffix + "()";
        return "Read" + type + "(ref reader)";
    }

    /// <summary>
    /// 固定宽度数值数组走批量复制；其他字段按声明顺序静态循环。
    /// </summary>
    private static void EmitWriteField(StringBuilder builder, ProtocolModel model, ProtocolField field, int index)
    {
        var type = Resolve(model, field.Type);
        if (!field.IsArray)
        {
            builder.Append("            ").Append(WriteExpression(model, field.Type, "value." + field.Name)).Append('\n');
            return;
        }
        if (IsBulk(type))
        {
            builder.Append("            writer.WriteUnmanagedArray(value.").Append(field.Name).Append(");\n");
            return;
        }
        if (type is "Guid" or "DateTime")
        {
            builder.Append("            writer.Write").Append(type).Append("Array(value.").Append(field.Name).Append(");\n");
            return;
        }
        if (type is "String" or "XmlElement")
        {
            builder.Append("            writer.WriteStringArray(value.").Append(field.Name).Append(");\n");
            return;
        }
        if (type == "QualifiedName")
        {
            builder.Append("            writer.WriteQualifiedNameArray(value.").Append(field.Name).Append(");\n");
            return;
        }
        if (type == "LocalizedText")
        {
            builder.Append("            writer.WriteLocalizedTextArray(value.").Append(field.Name).Append(");\n");
            return;
        }
        if (type == "ByteString")
        {
            builder.Append("            writer.WriteByteStringArray(value.").Append(field.Name).Append(");\n");
            return;
        }
        if (type == "ExtensionObject")
        {
            builder.Append("            writer.WriteExtensionObjectArray(value.").Append(field.Name).Append(");\n");
            return;
        }
        if (type == "ExpandedNodeId")
        {
            builder.Append("            writer.WriteExpandedNodeIdArray(value.").Append(field.Name).Append(");\n");
            return;
        }
        if (type == "NodeId")
        {
            builder.Append("            writer.WriteNodeIdArray(value.").Append(field.Name).Append(");\n");
            return;
        }
        if (type == "DataValue")
        {
            if (field.Storage == "UaHistoryValues")
                builder.Append("            if (value.").Append(field.Name).Append(" is { } values) values.Write(ref writer);\n")
                    .Append("            else writer.WriteArrayLength(-1);\n");
            else builder.Append("            writer.WriteDataValueArray(value.").Append(field.Name).Append(");\n");
            return;
        }
        builder.Append("            var array").Append(index).Append(" = value.").Append(field.Name).Append(";\n")
            .Append("            writer.WriteArrayLength(array").Append(index).Append("?.Length ?? -1);\n")
            .Append("            if (array").Append(index).Append(" != null)\n            {\n")
            .Append("                foreach (var element in array").Append(index).Append(")\n                {\n                    ")
            .Append(WriteExpression(model, field.Type, "element")).Append("\n                }\n            }\n");
    }

    /// <summary>
    /// 在容器分配前生成长度与最小线大小验证。
    /// </summary>
    private static void EmitReadField(StringBuilder builder, ProtocolModel model, ProtocolField field, int index, int optionalIndex,
        bool metadataText)
    {
        var type = Resolve(model, field.Type);
        var presence = optionalIndex < 0 ? null : "(mask & (1u << " + optionalIndex.ToString(CultureInfo.InvariantCulture) + ")) != 0";
        if (field.Storage is "UaHistoryValues" or "UaHistoryModifications" or "UaEventColumns")
        {
            builder.Append("            var field").Append(index).Append(" = ").Append(field.Storage).Append(".Read(ref reader);\n");
            return;
        }
        if (!field.IsArray || IsBulk(type))
        {
            builder.Append("            var field").Append(index).Append(" = ")
                .Append(presence == null ? string.Empty : presence + " ? ")
                .Append(field.IsArray ? "reader.ReadUnmanagedArray<" + ClrType(model, field.Type) + ">()" : ReadExpression(model, field.Type, metadataText))
                .Append(presence == null ? string.Empty : " : default(" + ClrType(model, field.Type) + (field.IsArray ? "[]?" : string.Empty) + ")")
                .Append(";\n");
            return;
        }
        var clr = ClrType(model, field.Type);
        var minimum = BuiltIns.TryGetValue(type, out var primitive) ? primitive.MinimumSize : model.Enums.TryGetValue(type, out var enumeration) ? BuiltIns[enumeration.Storage].MinimumSize : 0;
        builder.Append("            var length").Append(index).Append(" = ").Append(presence == null ? string.Empty : presence + " ? ")
            .Append("reader.ReadArrayLength(").Append(minimum).Append(')').Append(presence == null ? string.Empty : " : -1").Append(";\n            ")
            .Append(clr).Append("[]? field").Append(index).Append(" = null;\n            if (length").Append(index).Append(" >= 0)\n            {\n")
            .Append("                field").Append(index).Append(" = length").Append(index).Append(" == 0 ? Array.Empty<").Append(clr).Append(">() : ").Append(ArrayCreation(clr, "length" + index)).Append(";\n")
            .Append("                for (var element = 0; element < field").Append(index).Append(".Length; element++)\n                {\n")
            .Append("                    field").Append(index).Append("[element] = ").Append(ReadExpression(model, field.Type, metadataText)).Append(";\n                }\n            }\n");
    }

    /// <summary>
    /// 仅明确同 UA 线格式兼容的数值存储可批量复制。
    /// </summary>
    private static bool IsBulk(string type)
    {
        return type is "SByte" or "Byte" or "Int16" or "UInt16" or "Int32" or "UInt32"
            or "Int64" or "UInt64" or "Float" or "Double" or "StatusCode";
    }

    /// <summary>
    /// 只有最多六十四位且可完整保留原始位的内置标量参与紧凑存储。
    /// </summary>
    internal static bool IsInlineScalar(string type) => IsBulk(type) || type is "Boolean" or "DateTime";

    /// <summary>
    /// 为每个可内联类型生成独立标记、无装箱工厂和访问器，运行时不依赖反射或动态泛型闭包。
    /// </summary>
    private static string EmitVariantScalars()
    {
        var builder = Header("TGateway.OpcUa");
        builder.Append("/// <summary>\n/// 内置数值标量的静态存储入口，与 Binary 分派由同一类型表生成。\n/// </summary>\npublic readonly partial record struct UaVariant\n{\n");
        foreach (var item in BuiltIns)
        {
            if (!IsInlineScalar(item.Key))
            {
                continue;
            }

            var encode = item.Key switch
            {
                "Boolean" => "value ? 1UL : 0",
                "Float" => "BitConverter.SingleToUInt32Bits(value)",
                "Double" => "BitConverter.DoubleToUInt64Bits(value)",
                "DateTime" => "System.Runtime.CompilerServices.Unsafe.BitCast<DateTime, ulong>(value)",
                _ => "unchecked((ulong)value)"
            };
            var decode = item.Key switch
            {
                "Boolean" => "_bits != 0",
                "Float" => "BitConverter.UInt32BitsToSingle((uint)_bits)",
                "Double" => "BitConverter.UInt64BitsToDouble(_bits)",
                "DateTime" => "System.Runtime.CompilerServices.Unsafe.BitCast<ulong, DateTime>(_bits)",
                _ => "unchecked((" + item.Value.ClrType + ")_bits)"
            };
            builder.Append("    /// <summary>\n    /// 共享 ").Append(item.Key).Append(" 的静态类型标记，数值数据仍保存在各自结构中。\n    /// </summary>\n")
                .Append("    private static readonly UaVariantScalarTag ").Append(item.Key).Append("Tag = new(UaBuiltInType.").Append(item.Key).Append(");\n\n")
                .Append("    /// <summary>\n    /// 内联保存 ").Append(item.Key).Append(" 标量的完整位，不创建每项装箱对象。\n    /// </summary>\n")
                .Append("    public static UaVariant From").Append(item.Key).Append('(').Append(item.Value.ClrType).Append(" value) => new(")
                .Append(item.Key).Append("Tag, ").Append(encode).Append(");\n\n")
                .Append("    /// <summary>\n    /// 以静态类型读取 ").Append(item.Key).Append(" 标量；通用对象存储也接受相同 CLR 类型。\n    /// </summary>\n")
                .Append("    public ").Append(item.Value.ClrType).Append(" Get").Append(item.Key).Append("()\n    {\n")
                .Append("        if (ReferenceEquals(_storage, ").Append(item.Key).Append("Tag))\n        {\n            return ").Append(decode).Append(";\n        }\n\n")
                .Append("        if (Type != UaBuiltInType.").Append(item.Key).Append(" || IsArray)\n        {\n")
                .Append("            throw new InvalidCastException(\"Variant does not contain a ").Append(item.Key).Append(" scalar.\");\n        }\n\n")
                .Append("        return (").Append(item.Value.ClrType).Append(")Value!;\n    }\n\n");
        }

        builder.Append("    /// <summary>\n    /// 正文和稳定语言编号直接存入标量，无法取得语言编号时保留完整结构。\n    /// </summary>\n")
            .Append("    public static UaVariant FromLocalizedText(UaLocalizedText value) => value.Locale == null\n")
            .Append("        ? FromCompactLocalizedText(value.Text, 0)\n")
            .Append("        : UaLocalizedTextLocales.Shared.TryGetToken(value.Locale, out var token)\n")
            .Append("            ? FromCompactLocalizedText(value.Text, token)\n")
            .Append("            : new(UaBuiltInType.LocalizedText, value);\n\n")
            .Append("    /// <summary>\n    /// 接收已确认的稳定语言编号，避免解码后再次查找同一语言。\n    /// </summary>\n")
            .Append("    internal static UaVariant FromCompactLocalizedText(string? text, int localeToken)\n")
            .Append("        => new(text, (byte)UaBuiltInType.LocalizedText | TextOnlyLocalizedTextFlag | ((ulong)localeToken << LocalizedTextLocaleShift));\n\n")
            .Append("    /// <summary>\n    /// 直接读取完整本地化标量，区分缺失文本、空文本及显式语言，不经通用对象装箱。\n    /// </summary>\n")
            .Append("    public UaLocalizedText GetLocalizedText()\n    {\n")
            .Append("        if (Type != UaBuiltInType.LocalizedText || IsArray)\n")
            .Append("            throw new InvalidCastException(\"Variant does not contain a LocalizedText scalar.\");\n")
            .Append("        return HasCompactLocalizedText ? ReadCompactLocalizedText() : (UaLocalizedText)Value!;\n    }\n\n")
            .Append("    /// <summary>\n    /// 从当前标量恢复正文和稳定语言，编号零保留缺失语言。\n    /// </summary>\n")
            .Append("    private UaLocalizedText ReadCompactLocalizedText()\n    {\n")
            .Append("        var token = (int)(_bits >> LocalizedTextLocaleShift);\n")
            .Append("        return new UaLocalizedText((string?)_storage, token == 0 ? null : UaLocalizedTextLocales.Shared.GetLocale(token));\n    }\n\n")
            .Append("    /// <summary>\n    /// 读取合法本地化标量而不装箱；错误存储返回 false，维度载体仍按原值读取。\n    /// </summary>\n")
            .Append("    internal bool TryGetLocalizedText(out UaLocalizedText value)\n    {\n")
            .Append("        if (Type == UaBuiltInType.LocalizedText && !IsArray)\n        {\n")
            .Append("            if (HasCompactLocalizedText)\n            {\n                value = ReadCompactLocalizedText();\n                return true;\n            }\n")
            .Append("            if ((_storage is UaVariantDimensions matrix ? matrix.Value : _storage) is UaLocalizedText text)\n            {\n")
            .Append("                value = text;\n                return true;\n            }\n        }\n")
            .Append("        value = default;\n        return false;\n    }\n\n")
            .Append("    /// <summary>\n    /// 仅在通用对象入口被访问时物化标量，协议热路径使用静态访问器。\n    /// </summary>\n")
            .Append("    private object? BoxScalar() => Type switch\n    {\n        UaBuiltInType.Null => null,\n");
        foreach (var item in BuiltIns)
        {
            if (IsInlineScalar(item.Key))
            {
                builder.Append("        UaBuiltInType.").Append(item.Key).Append(" => Get").Append(item.Key).Append("(),\n");
            }
        }

        builder.Append("        _ => throw new InvalidOperationException(\"Invalid inline Variant type.\")\n    };\n\n")
            .Append("    /// <summary>\n    /// 同类型内联标量按 CLR 值比较，保留 NaN、负零及 DateTime 的值相等语义。\n    /// </summary>\n")
            .Append("    private bool ScalarEquals(UaVariant other) => Type switch\n    {\n        UaBuiltInType.Null => true,\n");
        foreach (var item in BuiltIns)
        {
            if (IsInlineScalar(item.Key))
            {
                builder.Append("        UaBuiltInType.").Append(item.Key).Append(" => Get").Append(item.Key)
                    .Append("().Equals(other.Get").Append(item.Key).Append("()),\n");
            }
        }

        builder.Append("        _ => throw new InvalidOperationException(\"Invalid inline Variant type.\")\n    };\n\n")
            .Append("    /// <summary>\n    /// 静态标量直接计算值哈希，与通用对象表示的组合结果一致且不物化装箱对象。\n    /// </summary>\n")
            .Append("    private int ScalarHashCode() => Type switch\n    {\n")
            .Append("        UaBuiltInType.Null => HashCode.Combine(Type, (object?)null, IsArray, Dimensions),\n");
        foreach (var item in BuiltIns)
        {
            if (IsInlineScalar(item.Key))
            {
                builder.Append("        UaBuiltInType.").Append(item.Key).Append(" => HashCode.Combine(Type, Get")
                    .Append(item.Key).Append("(), IsArray, Dimensions),\n");
            }
        }

        return builder.Append("        _ => throw new InvalidOperationException(\"Invalid inline Variant type.\")\n    };\n}\n").ToString();
    }

    /// <summary>
    /// 过滤数组转换与协议编解码共用内置表，静态读取源元素和创建目标数组，运行时不反射或逐项装箱数值。
    /// </summary>
    private static string EmitFilterConversions()
    {
        var builder = Header("TGateway.OpcUa");
        builder.Append("/// <summary>\n/// 过滤转换的静态数组分派，所有数值元素均使用源生成标量入口。\n/// </summary>\ninternal static partial class UaFilterConversions\n{\n")
            .Append("    /// <summary>\n    /// 读取实际类型数组中的一个元素，Variant 数组保留元素各自的标签。\n    /// </summary>\n")
            .Append("    private static UaVariant ReadElement(UaVariant value, int index)\n    {\n        return value.Type switch\n        {\n");
        foreach (var item in BuiltIns)
        {
            var element = "((" + item.Value.ClrType + "[])value.Value!)[index]";
            builder.Append("            UaBuiltInType.").Append(item.Key).Append(" => ");
            if (item.Key == "Variant")
                builder.Append(element);
            else if (IsInlineScalar(item.Key))
                builder.Append("UaVariant.From").Append(item.Key).Append('(').Append(element).Append(')');
            else
                builder.Append("new UaVariant(value.Type, ").Append(element).Append(')');
            builder.Append(",\n");
        }
        builder.Append("            _ => default\n        };\n    }\n\n")
            .Append("    /// <summary>\n    /// 逐元素转换全部成功才返回目标数组，并保持独占维度副本；任一元素失败则返回空结果。\n    /// </summary>\n")
            .Append("    private static UaVariant ConvertArray(UaVariant value, UaBuiltInType target)\n    {\n")
            .Append("        if (value.Value is not Array source)\n            return default;\n        switch (target)\n        {\n");
        foreach (var item in BuiltIns)
        {
            if (item.Key is "Variant" or "XmlElement" or "ExtensionObject" or "DataValue" or "DiagnosticInfo")
                continue;
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(":\n            {\n                var result = ")
                .Append(ArrayCreation(item.Value.ClrType, "source.Length")).Append(";\n")
                .Append("                for (var index = 0; index < result.Length; index++)\n                {\n")
                .Append("                    var converted = ConvertScalar(ReadElement(value, index), target);\n")
                .Append("                    if (converted.Type != target)\n                        return default;\n                    result[index] = ");
            if (IsInlineScalar(item.Key))
                builder.Append("converted.Get").Append(item.Key).Append("()");
            else
                builder.Append('(').Append(item.Value.ClrType).Append(")converted.Value!");
            builder.Append(";\n                }\n                return new UaVariant(target, result, true, value.Dimensions?.AsSpan().ToArray());\n            }\n");
        }
        return builder.Append("            default: return default;\n        }\n    }\n}\n").ToString();
    }

    /// <summary>
    /// 为可空字节串数组生成合法的锯齿数组创建表达式。
    /// </summary>
    internal static string ArrayCreation(string clrType, string length)
    {
        return clrType == "byte[]?"
            ? "new byte[" + length + "][]"
            : "new " + clrType + "[" + length + "]";
    }

    /// <summary>
    /// 生成所有服务的强类型调用、服务端默认拒绝及分派目录。
    /// </summary>
    private static string EmitServices(ProtocolModel model)
    {
        var builder = Header();
        builder.Append("/// <summary>\n/// 标准服务处理边界；未实现能力返回 BadServiceUnsupported。\n/// </summary>\npublic interface IUaServiceHandler\n{\n");
        foreach (var service in model.Services)
            builder.Append("    /// <summary>\n    /// 处理 ").Append(service).Append(" 服务，并保留取消与逐操作结果。\n    /// </summary>\n    ValueTask<")
                .Append(service).Append("Response> ").Append(service).Append("Async(").Append(service)
                .Append("Request request, CancellationToken cancellationToken)\n    {\n        return ValueTask.FromException<").Append(service)
                .Append("Response>(new UaException(UaStatusCodes.BadServiceUnsupported, \"UA service is not supported.\"));\n    }\n\n");
        builder.Append("}\n\n/// <summary>\n/// 通过统一传输执行编译期已知的标准服务。\n/// </summary>\npublic static class UaServices\n{\n");
        foreach (var service in model.Services)
            builder.Append("    /// <summary>\n    /// 调用 ").Append(service).Append(" 并使用专用静态响应解码器。\n    /// </summary>\n    public static ValueTask<")
                .Append(service).Append("Response> ").Append(service).Append("Async(this IUaServiceTransport transport, ").Append(service)
                .Append("Request request, CancellationToken cancellationToken = default)\n    {\n        return transport.InvokeAsync(request, UaProtocolCodec.Read")
                .Append(service).Append("Response, static response => (").Append(service).Append("Response)response, cancellationToken);\n    }\n\n");
        builder.Append("}\n\n/// <summary>\n/// 按静态请求类型分派，不通过方法名查找或反射调用。\n/// </summary>\npublic static class UaServiceDispatcher\n{\n")
            .Append("    /// <summary>\n    /// 将请求交给对应服务处理器。\n    /// </summary>\n    public static ValueTask<IUaServiceResponse> DispatchAsync(IUaServiceHandler handler, IUaServiceRequest request, CancellationToken cancellationToken)\n    {\n        return request switch\n        {\n");
        foreach (var service in model.Services)
            builder.Append("            ").Append(service).Append("Request value => AwaitResponse(handler.").Append(service).Append("Async(value, cancellationToken)),\n");
        builder.Append("            _ => ValueTask.FromException<IUaServiceResponse>(new UaException(UaStatusCodes.BadServiceUnsupported, \"Unknown UA service request.\"))\n        };\n    }\n\n")
            .Append("    /// <summary>\n    /// 保持响应类型并统一异步分派结果。\n    /// </summary>\n    private static async ValueTask<IUaServiceResponse> AwaitResponse<T>(ValueTask<T> response) where T : IUaServiceResponse\n    {\n        return await response.ConfigureAwait(false);\n    }\n}\n\n")
            .Append("/// <summary>\n/// 标准请求与响应的 BinaryEncoding 对应关系。\n/// </summary>\npublic static class UaServiceCatalog\n{\n")
            .Append("    /// <summary>\n    /// 在解码响应前验证请求对应的响应标识。\n    /// </summary>\n    public static uint ResponseEncodingId(uint requestEncodingId)\n    {\n        return requestEncodingId switch\n        {\n");
        foreach (var service in model.Services)
        {
            var request = model.Types.Single(type => type.Name == service + "Request");
            var response = model.Types.Single(type => type.Name == service + "Response");
            builder.Append("            ").Append(request.BinaryId).Append("u => ").Append(response.BinaryId).Append("u,\n");
        }
        return builder.Append("            _ => throw new UaException(UaStatusCodes.BadServiceUnsupported, \"Unknown UA service encoding.\")\n        };\n    }\n}\n").ToString();
    }

    /// <summary>
    /// 生成所有内置值与数组的静态 Variant 分支，避免 Array.GetValue 和每元素装箱。
    /// </summary>
    private static string EmitVariantCodec()
    {
        var builder = Header("TGateway.OpcUa");
        builder.Append("/// <summary>\n/// 内置 Variant 类型的静态值与数组分派。\n/// </summary>\ninternal static class UaVariantCodec\n{\n")
            .Append("    /// <summary>\n    /// 直接写入描述器字段的默认正文，不创建默认结构、装箱值或临时数组。\n    /// </summary>\n")
            .Append("    internal static void WriteDefaultBody(ref UaBinaryWriter writer, UaBuiltInType type, bool isArray)\n    {\n")
            .Append("        if (isArray) { writer.WriteArrayLength(-1); return; }\n        switch (type)\n        {\n");
        foreach (var item in BuiltIns)
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(": writer.Write").Append(item.Value.Suffix)
                .Append("(default(").Append(item.Value.ClrType).Append(")); break;\n");
        builder.Append("            default: throw new UaException(UaStatusCodes.BadEncodingError, \"Invalid default field type.\");\n        }\n    }\n\n")
            .Append("    /// <summary>\n    /// 写出经验证的 Variant 标量或数组正文。\n    /// </summary>\n    internal static void WriteBody(ref UaBinaryWriter writer, UaVariant value)\n    {\n        switch (value.Type)\n        {\n");
        foreach (var item in BuiltIns)
        {
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(":\n                if (value.IsArray)\n                {\n");
            if (IsBulk(item.Key))
                builder.Append("                    writer.WriteUnmanagedArray((").Append(item.Value.ClrType).Append("[]?)value.Value);\n");
            else if (item.Key is "Guid" or "DateTime")
                builder.Append("                    writer.Write").Append(item.Key).Append("Array((").Append(item.Key).Append("[]?)value.Value);\n");
            else if (item.Key is "String" or "XmlElement")
                builder.Append("                    writer.WriteStringArray((string?[]?)value.Value);\n");
            else if (item.Key == "QualifiedName")
                builder.Append("                    writer.WriteQualifiedNameArray((UaQualifiedName[]?)value.Value);\n");
            else if (item.Key == "LocalizedText")
                builder.Append("                    writer.WriteLocalizedTextArray((UaLocalizedText[]?)value.Value);\n");
            else if (item.Key == "ByteString")
                builder.Append("                    writer.WriteByteStringArray((byte[]?[]?)value.Value);\n");
            else if (item.Key == "ExtensionObject")
                builder.Append("                    writer.WriteExtensionObjectArray((UaExtensionObject[]?)value.Value);\n");
            else if (item.Key == "ExpandedNodeId")
                builder.Append("                    writer.WriteExpandedNodeIdArray((UaExpandedNodeId[]?)value.Value);\n");
            else if (item.Key == "NodeId")
                builder.Append("                    writer.WriteNodeIdArray((UaNodeId[]?)value.Value);\n");
            else if (item.Key == "DataValue")
                builder.Append("                    writer.WriteDataValueArray((UaDataValue[]?)value.Value);\n");
            else
                builder.Append("                    var array = (").Append(item.Value.ClrType).Append("[]?)value.Value;\n                    writer.WriteArrayLength(array?.Length ?? -1);\n                    if (array != null)\n                    {\n                        foreach (var element in array)\n                        {\n                            writer.Write").Append(item.Value.Suffix).Append("(element);\n                        }\n                    }\n");
            builder.Append("                }\n                else\n                {\n                    writer.Write").Append(item.Value.Suffix).Append('(');
            if (IsInlineScalar(item.Key) || item.Key is "LocalizedText" or "NodeId")
            {
                builder.Append("value.Get").Append(item.Key).Append("()");
            }
            else
            {
                builder.Append('(').Append(item.Value.ClrType).Append(")value.Value!");
            }

            builder.Append(");\n                }\n                break;\n");
        }
        builder.Append("            default: throw new UaException(UaStatusCodes.BadEncodingError, \"Invalid Variant type.\");\n        }\n    }\n\n")
            .Append("    /// <summary>\n    /// 以协议编号读取静态标量或自有数组，数值标量直接进入内联存储。\n    /// </summary>\n    internal static UaVariant ReadBody(ref UaBinaryReader reader, UaBuiltInType type, bool isArray)\n    {\n        switch (type)\n        {\n");
        foreach (var item in BuiltIns)
        {
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(":\n            {\n                if (!isArray)\n                {\n                    return ");
            if (item.Key == "NodeId")
            {
                builder.Append("reader.ReadNodeIdVariant();\n                }\n");
            }
            else if (item.Key == "LocalizedText")
            {
                builder.Append("reader.ReadLocalizedTextVariant();\n                }\n");
            }
            else
            {
                if (IsInlineScalar(item.Key))
                    builder.Append("UaVariant.From").Append(item.Key).Append('(');
                else
                    builder.Append("new UaVariant(type, ");
                builder.Append("reader.Read").Append(item.Value.Suffix).Append("());\n                }\n");
            }
            if (IsBulk(item.Key))
            {
                builder.Append("                return new UaVariant(type, reader.ReadUnmanagedArray<").Append(item.Value.ClrType).Append(">(), true);\n");
            }
            else
            {
                builder.Append("                var length = reader.ReadArrayLength(").Append(item.Value.MinimumSize).Append(");\n                if (length < 0)\n                {\n                    return new UaVariant(type, null, true);\n                }\n                ")
                    .Append(item.Value.ClrType).Append("[] array = length == 0 ? Array.Empty<").Append(item.Value.ClrType).Append(">() : ").Append(ArrayCreation(item.Value.ClrType, "length")).Append(";\n                for (var index = 0; index < length; index++)\n                {\n                    array[index] = reader.Read")
                    .Append(item.Value.Suffix).Append("();\n                }\n                return new UaVariant(type, array, true);\n");
            }
            builder.Append("            }\n");
        }
        builder.Append("            default: throw new UaException(UaStatusCodes.BadDecodingError, \"Invalid Variant type.\");\n        }\n    }\n\n");
        EmitElementCodec(builder);
        EmitRangeCodec(builder);
        EmitStorageValidation(builder);
        EmitFieldValidation(builder);
        return builder.Append("}\n").ToString();
    }

    /// <summary>
    /// 由内置类型表生成快照与内容比较，数值数组使用静态 Span 路径，嵌套值共享递归预算。
    /// </summary>
    private static string EmitValueOperations()
    {
        var builder = Header("TGateway.OpcUa");
        builder.Append("/// <summary>\n/// 编译期固定全部内置标量和数组的值操作，不依赖反射或运行时泛型实例化。\n/// </summary>\npublic static partial class UaValueOperations\n{\n")
            .Append("    /// <summary>\n    /// 已校验的值按静态存储类型复制，只有可变正文需要创建独占副本。\n    /// </summary>\n")
            .Append("    private static UaVariant CloneBody(ref UaValueOperationContext context, UaVariant value)\n    {\n")
            .Append("        if (value.Type == UaBuiltInType.Null || value.HasInlineScalar || value.HasCompactLocalizedText || value.HasCompactGuidNodeId)\n            return value;\n")
            .Append("        switch (value.Type)\n        {\n");
        foreach (var item in BuiltIns)
        {
            var suffix = ValueOperationSuffix(item.Key);
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(":\n            {\n")
                .Append("                if (!value.IsArray)\n                    return ");
            if (suffix == null)
                builder.Append("value;\n");
            else
                builder.Append("new UaVariant(value.Type, Clone").Append(suffix).Append("(ref context, (").Append(item.Value.ClrType)
                    .Append(")value.Value!));\n");
            builder.Append("                var dimensions = value.Dimensions;\n")
                .Append("                if (dimensions != null)\n                {\n                    context.CheckArray(dimensions.Length, sizeof(int));\n                    dimensions = dimensions.AsSpan().ToArray();\n                }\n");
            builder.Append("                var source = (").Append(item.Value.ClrType).Append("[]?)value.Value;\n")
                .Append("                if (source == null)\n                    return value with { Dimensions = dimensions };\n")
                .Append("                context.CheckArray(source.Length, global::System.Runtime.CompilerServices.Unsafe.SizeOf<").Append(item.Value.ClrType).Append(">());\n");
            if (suffix == null)
                builder.Append("                var copy = source.AsSpan().ToArray();\n");
            else
                builder.Append("                ").Append(item.Value.ClrType).Append("[] copy = ").Append(ArrayCreation(item.Value.ClrType, "source.Length")).Append(";\n")
                    .Append("                for (var index = 0; index < source.Length; index++)\n")
                    .Append("                    copy[index] = Clone").Append(suffix).Append("(ref context, source[index]);\n");
            builder.Append("                return new UaVariant(value.Type, copy, true, dimensions);\n            }\n");
        }
        builder.Append("            default: throw new UaException(UaStatusCodes.BadTypeMismatch, \"Unsupported Variant value type.\");\n        }\n    }\n\n")
            .Append("    /// <summary>\n    /// 同型同形的值按内容比较，不以数组引用或二进制浮点表示判断数值变化。\n    /// </summary>\n")
            .Append("    private static bool EqualBody(ref UaValueOperationContext context, UaVariant left, UaVariant right)\n    {\n")
            .Append("        if (left.Type == UaBuiltInType.Null)\n            return true;\n        switch (left.Type)\n        {\n");
        foreach (var item in BuiltIns)
        {
            var suffix = ValueOperationSuffix(item.Key);
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(":\n            {\n")
                .Append("                if (!left.IsArray)\n                    return ");
            if (suffix != null)
                builder.Append("Equal").Append(suffix).Append("(ref context, (").Append(item.Value.ClrType).Append(")left.Value!, (")
                    .Append(item.Value.ClrType).Append(")right.Value!);\n");
            else if (IsInlineScalar(item.Key) || item.Key is "LocalizedText" or "NodeId")
                builder.Append("left.Get").Append(item.Key).Append("().Equals(right.Get").Append(item.Key).Append("());\n");
            else
                builder.Append("global::System.Collections.Generic.EqualityComparer<").Append(item.Value.ClrType)
                    .Append(">.Default.Equals((").Append(item.Value.ClrType).Append(")left.Value!, (")
                    .Append(item.Value.ClrType).Append(")right.Value!);\n");
            builder.Append("                var first = (").Append(item.Value.ClrType).Append("[]?)left.Value;\n")
                .Append("                var second = (").Append(item.Value.ClrType).Append("[]?)right.Value;\n")
                .Append("                if (first == null || second == null)\n                    return ReferenceEquals(first, second);\n")
                .Append("                if (first.Length != second.Length)\n                    return false;\n");
            builder.Append("                context.CheckArray(first.Length, global::System.Runtime.CompilerServices.Unsafe.SizeOf<").Append(item.Value.ClrType).Append(">());\n")
                .Append("                context.CheckArray(second.Length, global::System.Runtime.CompilerServices.Unsafe.SizeOf<").Append(item.Value.ClrType).Append(">());\n");
            if (suffix == null)
                builder.Append("                return first.AsSpan().SequenceEqual(second);\n");
            else
                builder.Append("                for (var index = 0; index < first.Length; index++)\n")
                    .Append("                    if (!Equal").Append(suffix).Append("(ref context, first[index], second[index]))\n                        return false;\n")
                    .Append("                return true;\n");
            builder.Append("            }\n");
        }
        builder.Append("            default: throw new UaException(UaStatusCodes.BadTypeMismatch, \"Unsupported Variant value type.\");\n        }\n    }\n\n");
        EmitComparedClone(builder);
        EmitFieldValueOperations(builder);
        EmitRetainedValueSize(builder);
        EmitDeadbandComparison(builder);
        EmitHistoryInterpolation(builder);
        EmitAggregateNumbers(builder);
        return builder.Append("}\n").ToString();
    }

    /// <summary>平坦数组和单一字节串沿原复制预算校验全部正文，只复用已按内容匹配的独占快照，不保留外部引用。</summary>
    private static void EmitComparedClone(StringBuilder builder)
    {
        builder.Append("    /// <summary>\n    /// 当前输入已通过类型和形状校验；平坦正文匹配时沿原预算复用旧快照，其余类型继续深复制。\n    /// </summary>\n")
            .Append("    private static UaVariant CloneComparedBody(ref UaValueOperationContext context, UaVariant value, UaVariant previous)\n    {\n")
            .Append("        if (value.Type != previous.Type || value.IsArray != previous.IsArray || !EqualDimensions(value.Dimensions, previous.Dimensions))\n")
            .Append("            return CloneBody(ref context, value);\n        switch (value.Type)\n        {\n")
            .Append("            case UaBuiltInType.ByteString when !value.IsArray:\n            {\n")
            .Append("                var source = (byte[]?)value.Value;\n                var baseline = (byte[]?)previous.Value;\n")
            .Append("                if (source == null) return value;\n                context.CheckByteString(source.Length);\n")
            .Append("                return baseline != null && source.AsSpan().SequenceEqual(baseline) ? previous\n")
            .Append("                    : new UaVariant(value.Type, source.AsSpan().ToArray());\n            }\n");
        foreach (var item in BuiltIns)
        {
            if (ValueOperationSuffix(item.Key) != null) continue;
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(" when value.IsArray:\n            {\n")
                .Append("                var dimensions = value.Dimensions;\n")
                .Append("                if (dimensions != null) context.CheckArray(dimensions.Length, sizeof(int));\n")
                .Append("                var source = (").Append(item.Value.ClrType).Append("[]?)value.Value;\n")
                .Append("                var baseline = (").Append(item.Value.ClrType).Append("[]?)previous.Value;\n")
                .Append("                if (source == null) return baseline == null ? previous\n")
                .Append("                    : new UaVariant(value.Type, null, true, dimensions?.AsSpan().ToArray());\n")
                .Append("                context.CheckArray(source.Length, global::System.Runtime.CompilerServices.Unsafe.SizeOf<")
                .Append(item.Value.ClrType).Append(">());\n")
                .Append("                if (baseline != null && source.AsSpan().SequenceEqual(baseline)) return previous;\n")
                .Append("                return new UaVariant(value.Type, source.AsSpan().ToArray(), true, dimensions?.AsSpan().ToArray());\n            }\n");
        }
        builder.Append("            default: return CloneBody(ref context, value);\n        }\n    }\n\n");
    }

    /// <summary>
    /// 动态字段按同一内置类型表直接校验和操作，数组预算与递归沿用现有共享上下文。
    /// </summary>
    private static void EmitFieldValueOperations(StringBuilder builder)
    {
        builder.Append("    /// <summary>\n    /// 已知字段存储直接生成强类型复制，普通标量保留原有对象身份，数组与可变正文取得独占存储。\n    /// </summary>\n")
            .Append("    internal static object? CloneField(ref UaValueOperationContext context, UaBuiltInType storage, object? value, bool array)\n    {\n")
            .Append("        if (value == null) return null;\n        switch (storage)\n        {\n");
        foreach (var item in BuiltIns)
        {
            var type = item.Value.ClrType.TrimEnd('?');
            var suffix = ValueOperationSuffix(item.Key);
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(":\n            {\n")
                .Append("                if (!array)\n                {\n                    if (value is not ").Append(type).Append(" scalar)\n")
                .Append("                        throw new UaException(UaStatusCodes.BadTypeMismatch, \"The Variant storage does not match its declared type.\");\n")
                .Append("                    return ");
            if (suffix == null)
                builder.Append("value;\n");
            else
                builder.Append("Clone").Append(suffix).Append("(ref context, scalar);\n");
            builder.Append("                }\n                if (value is not ").Append(item.Value.ClrType).Append("[] source)\n")
                .Append("                    throw new UaException(UaStatusCodes.BadTypeMismatch, \"The Variant storage does not match its declared type.\");\n")
                .Append("                if (source.Length > context.Limits.MaxArrayLength)\n")
                .Append("                    throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, \"The value snapshot array exceeds its element limit.\");\n")
                .Append("                context.CheckArray(source.Length, global::System.Runtime.CompilerServices.Unsafe.SizeOf<").Append(item.Value.ClrType).Append(">());\n");
            if (suffix == null)
                builder.Append("                return source.AsSpan().ToArray();\n");
            else
                builder.Append("                ").Append(item.Value.ClrType).Append("[] copy = ").Append(ArrayCreation(item.Value.ClrType, "source.Length")).Append(";\n")
                    .Append("                for (var index = 0; index < source.Length; index++)\n                    copy[index] = Clone").Append(suffix).Append("(ref context, source[index]);\n")
                    .Append("                return copy;\n");
            builder.Append("            }\n");
        }
        builder.Append("            default: throw new UaException(UaStatusCodes.BadTypeMismatch, \"The Variant storage does not match its declared type.\");\n        }\n    }\n\n")
            .Append("    /// <summary>\n    /// 动态字段在直接类型检查后比较内容，维持不同长度数组的预检顺序及整次操作的共享预算。\n    /// </summary>\n")
            .Append("    internal static bool EqualField(ref UaValueOperationContext context, UaBuiltInType storage, object? left, object? right, bool array)\n    {\n")
            .Append("        if (left == null || right == null) return ReferenceEquals(left, right);\n        switch (storage)\n        {\n");
        foreach (var item in BuiltIns)
        {
            var type = item.Value.ClrType.TrimEnd('?');
            var suffix = ValueOperationSuffix(item.Key);
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(":\n            {\n")
                .Append("                if (!array)\n                {\n                    if (left is not ").Append(type).Append(" first || right is not ").Append(type).Append(" second)\n")
                .Append("                        throw new UaException(UaStatusCodes.BadTypeMismatch, \"The Variant storage does not match its declared type.\");\n")
                .Append("                    return ");
            if (suffix == null)
                builder.Append("global::System.Collections.Generic.EqualityComparer<").Append(item.Value.ClrType).Append(">.Default.Equals(first, second);\n");
            else
                builder.Append("Equal").Append(suffix).Append("(ref context, first, second);\n");
            builder.Append("                }\n                if (left is not ").Append(item.Value.ClrType).Append("[] firstArray)\n")
                .Append("                    throw new UaException(UaStatusCodes.BadTypeMismatch, \"The Variant storage does not match its declared type.\");\n")
                .Append("                if (firstArray.Length > context.Limits.MaxArrayLength)\n")
                .Append("                    throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, \"The value snapshot array exceeds its element limit.\");\n")
                .Append("                if (right is not ").Append(item.Value.ClrType).Append("[] secondArray)\n")
                .Append("                    throw new UaException(UaStatusCodes.BadTypeMismatch, \"The Variant storage does not match its declared type.\");\n")
                .Append("                if (secondArray.Length > context.Limits.MaxArrayLength)\n")
                .Append("                    throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, \"The value snapshot array exceeds its element limit.\");\n")
                .Append("                if (firstArray.Length != secondArray.Length) return false;\n")
                .Append("                context.CheckArray(firstArray.Length, global::System.Runtime.CompilerServices.Unsafe.SizeOf<").Append(item.Value.ClrType).Append(">());\n")
                .Append("                context.CheckArray(secondArray.Length, global::System.Runtime.CompilerServices.Unsafe.SizeOf<").Append(item.Value.ClrType).Append(">());\n");
            if (suffix == null)
                builder.Append("                return firstArray.AsSpan().SequenceEqual(secondArray);\n");
            else
                builder.Append("                for (var index = 0; index < firstArray.Length; index++)\n")
                    .Append("                    if (!Equal").Append(suffix).Append("(ref context, firstArray[index], secondArray[index])) return false;\n")
                    .Append("                return true;\n");
            builder.Append("            }\n");
        }
        builder.Append("            default: throw new UaException(UaStatusCodes.BadTypeMismatch, \"The Variant storage does not match its declared type.\");\n        }\n    }\n\n");
    }

    /// <summary>
    /// 按内置类型表生成已解码值的保留量，数组使用实际结构宽度并递归计入引用正文。
    /// </summary>
    private static void EmitRetainedValueSize(StringBuilder builder)
    {
        builder.Append("    /// <summary>\n    /// 已完成解码校验的快照按可达对象保守计量，共享引用允许重复计入，不能用于未校验或有循环的外部值。\n    /// </summary>\n")
            .Append("    internal static long RetainedBytes(UaVariant value)\n    {\n")
            .Append("        if (value.Type == UaBuiltInType.Null || value.HasInlineScalar) return 0;\n")
            .Append("        if (value.HasCompactLocalizedText) return ReferencedBytes(value.GetLocalizedText());\n")
            .Append("        if (value.HasCompactGuidNodeId) return ReferencedBytes(value.GetNodeId());\n")
            .Append("        long bytes = value.Dimensions is { } shape ? AlignRetainedBytes(RetainedObjectHeaderBytes + 2 * IntPtr.Size) + ArrayRetainedBytes(shape.Length, sizeof(int)) : 0;\n")
            .Append("        var body = value.Value;\n        if (body == null) return bytes;\n        switch (value.Type)\n        {\n");
        foreach (var item in BuiltIns)
        {
            var reference = item.Key is "String" or "XmlElement" or "ByteString" or "DiagnosticInfo";
            var nested = reference || item.Key is "NodeId" or "ExpandedNodeId" or "QualifiedName" or "LocalizedText" or "ExtensionObject" or "DataValue" or "Variant";
            var method = item.Key == "Variant" ? "RetainedBytes" : "ReferencedBytes";
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(":\n            {\n")
                .Append("                if (!value.IsArray) return bytes");
            if (!reference)
                builder.Append(" + AlignRetainedBytes(RetainedObjectHeaderBytes + global::System.Runtime.CompilerServices.Unsafe.SizeOf<").Append(item.Value.ClrType).Append(">())");
            if (nested)
                builder.Append(" + ").Append(method).Append("((").Append(item.Value.ClrType).Append(")body)");
            builder.Append(";\n                var values = (").Append(item.Value.ClrType).Append("[])body;\n")
                .Append("                bytes += ArrayRetainedBytes(values.Length, global::System.Runtime.CompilerServices.Unsafe.SizeOf<").Append(item.Value.ClrType).Append(">());\n");
            if (nested)
                builder.Append("                foreach (var element in values) bytes = checked(bytes + ").Append(method).Append("(element));\n");
            builder.Append("                return bytes;\n            }\n");
        }
        builder.Append("            default: throw new UaException(UaStatusCodes.BadTypeMismatch, \"Unsupported Variant value type.\");\n        }\n    }\n\n");
    }

    /// <summary>
    /// 历史插值按同一内置数值表生成直接入口，整数保留 Decimal 中间精度且不经过装箱或反射。
    /// </summary>
    private static void EmitHistoryInterpolation(StringBuilder builder)
    {
        builder.Append("    /// <summary>\n    /// 同类型数值标量按时间比例插值；整数使用偶数舍入，结果越界明确失败。\n    /// </summary>\n")
            .Append("    internal static UaVariant InterpolateNumber(UaVariant left, UaVariant right, decimal fraction)\n    {\n")
            .Append("        if (left.Type != right.Type || left.IsArray || right.IsArray)\n")
            .Append("            throw new UaException(UaStatusCodes.BadTypeMismatch, \"History interpolation requires matching numeric scalar types.\");\n")
            .Append("        switch (left.Type)\n        {\n");
        foreach (var item in BuiltIns)
        {
            if (item.Key is not ("SByte" or "Byte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64" or "Float" or "Double"))
                continue;
            var floating = item.Key is "Float" or "Double";
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(":\n            {\n")
                .Append("                ").Append(floating ? "double" : "decimal").Append(" a = left.Get").Append(item.Key)
                .Append("(), b = right.Get").Append(item.Key).Append("();\n");
            if (floating)
                builder.Append("                var f = (double)fraction;\n                var result = a * (1d - f) + b * f;\n")
                    .Append("                if (!double.IsFinite(result)").Append(item.Key == "Float" ? " || result > float.MaxValue || result < -float.MaxValue" : "")
                    .Append(") throw new UaException(UaStatusCodes.BadTypeMismatch, \"The interpolated number is not finite or representable.\");\n")
                    .Append("                return UaVariant.From").Append(item.Key).Append("((").Append(item.Value.ClrType).Append(")result);\n");
            else
                builder.Append("                var result = Math.Round(a + (b - a) * fraction, 0, MidpointRounding.ToEven);\n")
                    .Append("                return UaVariant.From").Append(item.Key).Append("(checked((").Append(item.Value.ClrType).Append(")result));\n");
            builder.Append("            }\n");
        }
        builder.Append("            default: throw new UaException(UaStatusCodes.BadTypeMismatch, \"History interpolation requires numeric scalar values.\");\n        }\n    }\n");
    }

    /// <summary>
    /// 聚合数值读取、比较与差值直接分派到静态类型，整数不通过装箱或 Double 比较丢失低位。
    /// </summary>
    private static void EmitAggregateNumbers(StringBuilder builder)
    {
        builder.Append("    /// <summary>\n    /// 数值聚合读取有限标量，状态持续时间也接受 Boolean 的零与一。\n    /// </summary>\n")
            .Append("    internal static bool TryGetAggregateNumber(UaVariant value, out double number)\n    {\n")
            .Append("        number = 0;\n        if (value.IsArray) return false;\n        switch (value.Type)\n        {\n")
            .Append("            case UaBuiltInType.Boolean: number = value.GetBoolean() ? 1d : 0d; break;\n");
        foreach (var item in BuiltIns)
        {
            if (item.Key is not ("SByte" or "Byte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64" or "Float" or "Double")) continue;
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(": number = value.Get").Append(item.Key).Append("(); break;\n");
        }
        builder.Append("            default: return false;\n        }\n        return double.IsFinite(number);\n    }\n\n")
            .Append("    /// <summary>\n    /// 相同数值类型按自身精度比较，跨数值类型使用有限 Double 公共域。\n    /// </summary>\n")
            .Append("    internal static int CompareAggregateNumbers(UaVariant left, UaVariant right)\n    {\n")
            .Append("        if (left.Type == right.Type && !left.IsArray && !right.IsArray)\n        {\n            switch (left.Type)\n            {\n");
        foreach (var item in BuiltIns)
        {
            if (item.Key is not ("Boolean" or "SByte" or "Byte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64" or "Float" or "Double")) continue;
            builder.Append("                case UaBuiltInType.").Append(item.Key).Append(": return left.Get").Append(item.Key)
                .Append("().CompareTo(right.Get").Append(item.Key).Append("());\n");
        }
        builder.Append("            }\n        }\n        if (!TryGetAggregateNumber(left, out var a) || !TryGetAggregateNumber(right, out var b))\n")
            .Append("            throw new UaException(UaStatusCodes.BadTypeMismatch, \"Aggregate comparison requires finite numeric scalars.\");\n")
            .Append("        return a.CompareTo(b);\n    }\n\n")
            .Append("    /// <summary>\n    /// 整数差值保留精确低位，越界时按有符号扩宽或极差 Double 回退交付。\n    /// </summary>\n")
            .Append("    internal static UaVariant SubtractAggregateNumbers(UaVariant left, UaVariant right, bool range)\n    {\n")
            .Append("        if (left.Type != right.Type || left.IsArray || right.IsArray)\n")
            .Append("            throw new UaException(UaStatusCodes.BadTypeMismatch, \"Aggregate subtraction requires matching numeric scalars.\");\n")
            .Append("        switch (left.Type)\n        {\n");
        foreach (var item in BuiltIns)
        {
            if (item.Key is not ("SByte" or "Byte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64" or "Float" or "Double")) continue;
            var floating = item.Key is "Float" or "Double";
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(":\n            {\n                ")
                .Append(floating ? "double" : "decimal").Append(" difference = (").Append(floating ? "double" : "decimal")
                .Append(")left.Get").Append(item.Key).Append("() - right.Get").Append(item.Key).Append("();\n");
            if (floating)
            {
                builder.Append("                if (!double.IsFinite(difference)) throw new UaException(UaStatusCodes.BadTypeMismatch, \"The aggregate difference is not finite.\");\n");
                if (item.Key == "Float")
                    builder.Append("                if (difference is > float.MaxValue or < -float.MaxValue)\n                {\n")
                        .Append("                    if (range) return UaVariant.FromDouble(difference);\n")
                        .Append("                    throw new UaException(UaStatusCodes.BadTypeMismatch, \"The aggregate delta exceeds Float storage.\");\n                }\n");
                builder.Append("                return UaVariant.From").Append(item.Key).Append("((").Append(item.Value.ClrType).Append(")difference);\n");
            }
            else
            {
                var widened = item.Key is "SByte" or "Byte" ? "Int16" : item.Key is "Int16" or "UInt16" ? "Int32" : item.Key is "Int32" or "UInt32" ? "Int64" : "Double";
                var wideClr = BuiltIns[widened].ClrType;
                builder.Append("                if (difference >= ").Append(item.Value.ClrType).Append(".MinValue && difference <= ").Append(item.Value.ClrType)
                    .Append(".MaxValue) return UaVariant.From").Append(item.Key).Append("((").Append(item.Value.ClrType).Append(")difference);\n")
                    .Append("                if (range) return UaVariant.FromDouble((double)difference);\n")
                    .Append("                return UaVariant.From").Append(widened).Append("((").Append(wideClr).Append(")difference);\n");
            }
            builder.Append("            }\n");
        }
        builder.Append("            default: throw new UaException(UaStatusCodes.BadTypeMismatch, \"Aggregate subtraction requires numeric scalars.\");\n        }\n    }\n");
    }

    /// <summary>
    /// 数值死区按全部静态数值类型生成，整数使用 Decimal 差值保留 UInt64 的相邻极值精度。
    /// </summary>
    private static void EmitDeadbandComparison(StringBuilder builder)
    {
        builder.Append("    /// <summary>\n    /// 按声明类型选择完整精度数值差值，形状变化始终产生数据变化。\n    /// </summary>\n")
            .Append("    internal static bool NumericDifferenceExceeds(UaVariant left, UaVariant right, double threshold)\n    {\n")
            .Append("        if (left.Type != right.Type || left.IsArray != right.IsArray || !EqualDimensions(left.Dimensions, right.Dimensions))\n            return true;\n")
            .Append("        switch (left.Type)\n        {\n");
        foreach (var item in BuiltIns)
        {
            if (item.Key is not ("SByte" or "Byte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64" or "Float" or "Double"))
                continue;
            var floating = item.Key is "Float" or "Double";
            var number = floating ? "double" : "decimal";
            var different = floating ? "!a.Equals(b) && (double.IsNaN(a) || double.IsNaN(b) || Math.Abs(a - b) > threshold)"
                : "threshold < (double)decimal.MaxValue && Math.Abs(a - b) > (decimal)threshold";
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(":\n            {\n")
                .Append("                if (!left.IsArray)\n                {\n                    ").Append(number).Append(" a = left.Get").Append(item.Key)
                .Append("(), b = right.Get").Append(item.Key).Append("();\n                    return ").Append(different).Append(";\n                }\n")
                .Append("                var first = (").Append(item.Value.ClrType).Append("[]?)left.Value;\n")
                .Append("                var second = (").Append(item.Value.ClrType).Append("[]?)right.Value;\n")
                .Append("                if (first == null || second == null)\n                    return !ReferenceEquals(first, second);\n")
                .Append("                if (first.Length != second.Length)\n                    return true;\n")
                .Append("                for (var index = 0; index < first.Length; index++)\n                {\n                    ")
                .Append(number).Append(" a = first[index], b = second[index];\n                    if (").Append(different)
                .Append(")\n                        return true;\n                }\n                return false;\n            }\n");
        }
        builder.Append("            default: throw new UaException(UaStatusCodes.BadFilterNotAllowed, \"A numeric deadband requires a numeric value.\");\n        }\n    }\n");
    }

    /// <summary>
    /// 可变内置类型使用专门的递归操作，其他类型的元素可直接复制或按自身数值比较。
    /// </summary>
    private static string? ValueOperationSuffix(string type) => type switch
    {
        "ByteString" => "ByteString",
        "ExtensionObject" => "Extension",
        "DiagnosticInfo" => "Diagnostic",
        "DataValue" => "DataValue",
        "Variant" => "Variant",
        _ => null
    };

    /// <summary>
    /// 生成变长字段的静态校验，数值数组仅检查元素上限，不进行逐项装箱或尝试编码。
    /// </summary>
    private static void EmitFieldValidation(StringBuilder builder)
    {
        builder.Append("\n    /// <summary>\n    /// 在存储类型校验之后检查字段和数组配额，仅遍历包含变长字段的数组。\n    /// </summary>\n")
            .Append("    internal static bool HasValidFields(UaVariant value, UaEncodingLimits limits)\n    {\n")
            .Append("        if (value.HasInlineScalar)\n        {\n            return true;\n        }\n")
            .Append("        if (value.IsArray && value.Value is Array array && array.Length > limits.MaxArrayLength)\n        {\n            return false;\n        }\n")
            .Append("        switch (value.Type)\n        {\n");
        foreach (var item in BuiltIns)
        {
            if (item.Key is not ("String" or "XmlElement" or "ByteString" or "NodeId" or "ExpandedNodeId"
                or "QualifiedName" or "LocalizedText" or "ExtensionObject"))
            {
                continue;
            }

            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(":\n")
                .Append("                if (value.IsArray)\n                {\n")
                .Append("                    if (value.Value is ").Append(item.Value.ClrType).Append("[] values)\n                    {\n")
                .Append("                        foreach (var element in values)\n                        {\n")
                .Append("                            if (!UaBinaryFieldValidation.IsValid(element, limits))\n                            {\n                                return false;\n                            }\n")
                .Append("                        }\n                    }\n                    return true;\n                }\n")
                .Append("                return UaBinaryFieldValidation.IsValid(");
            if (item.Key is "LocalizedText" or "NodeId")
                builder.Append("value.Get").Append(item.Key).Append("()");
            else
                builder.Append('(').Append(item.Value.ClrType).Append(")value.Value!");
            builder.Append(", limits);\n");
        }

        builder.Append("            default: return true;\n        }\n    }\n");
    }

    /// <summary>
    /// 为每种内置类型生成静态存储检查，业务参数验证无需反射或尝试序列化整个载荷。
    /// </summary>
    private static void EmitStorageValidation(StringBuilder builder)
    {
        builder.Append("\n    /// <summary>\n    /// 检查 Variant 标签与实际 CLR 存储的一致性，形状和业务类型由调用方验证。\n    /// </summary>\n")
            .Append("    internal static bool HasValidStorage(UaVariant value)\n    {\n        if (value.Type == UaBuiltInType.Null)\n        {\n")
            .Append("            return value.Value == null && !value.IsArray && value.Dimensions == null;\n        }\n")
            .Append("        if (value.HasInlineScalar || value.HasCompactLocalizedText || value.HasCompactGuidNodeId)\n        {\n            return true;\n        }\n")
            .Append("        if (value.IsArray)\n        {\n            return value.Type switch\n            {\n");
        foreach (var item in BuiltIns)
        {
            var element = item.Value.ClrType.TrimEnd('?');
            builder.Append("                UaBuiltInType.").Append(item.Key).Append(" => value.Value == null || value.Value is ")
                .Append(element).Append("[],\n");
        }

        builder.Append("                _ => false\n            };\n        }\n        if (value.Dimensions != null)\n        {\n")
            .Append("            return false;\n        }\n        return value.Type switch\n        {\n");
        foreach (var item in BuiltIns)
        {
            var element = item.Value.ClrType.TrimEnd('?');
            builder.Append("            UaBuiltInType.").Append(item.Key).Append(" => ");
            if (item.Value.ClrType.EndsWith("?", StringComparison.Ordinal))
            {
                builder.Append("value.Value == null || ");
            }

            builder.Append("value.Value is ").Append(element).Append(",\n");
        }

        builder.Append("            _ => false\n        };\n    }\n");
    }

    /// <summary>
    /// 由同一内置类型表生成范围读写分派，所有泛型数组闭包在编译时明确，支持 NativeAOT。
    /// </summary>
    private static void EmitRangeCodec(StringBuilder builder)
    {
        builder.Append("\n    /// <summary>\n    /// 按已知数组类型提取范围，标量仅允许文本与字节串。\n    /// </summary>\n")
            .Append("    internal static UaVariant ReadRange(UaVariant value, UaNumericRange range)\n    {\n")
            .Append("        if (!value.IsArray)\n        {\n            return range.ReadScalar(value);\n        }\n")
            .Append("        switch (value.Type)\n        {\n");
        foreach (var item in BuiltIns)
        {
            builder.Append("            case UaBuiltInType.").Append(item.Key)
                .Append(":\n                return range.ReadArray<").Append(item.Value.ClrType).Append(">(value);\n");
        }

        builder.Append("            default:\n                throw new UaException(UaStatusCodes.BadIndexRangeNoData, \"UA range selects no array data.\");\n        }\n    }\n")
            .Append("\n    /// <summary>\n    /// 编译期固定替换数组的元素类型，不通过反射创建数组或调用泛型方法。\n    /// </summary>\n")
            .Append("    internal static UaVariant ReplaceRange(UaVariant value, UaVariant replacement, UaNumericRange range)\n    {\n")
            .Append("        if (!value.IsArray)\n        {\n            return range.ReplaceScalar(value, replacement);\n        }\n")
            .Append("        switch (value.Type)\n        {\n");
        foreach (var item in BuiltIns)
        {
            builder.Append("            case UaBuiltInType.").Append(item.Key)
                .Append(":\n                return range.ReplaceArray<").Append(item.Value.ClrType).Append(">(value, replacement);\n");
        }

        builder.Append("            default:\n                throw new UaException(UaStatusCodes.BadIndexRangeNoData, \"UA range replacement has no array data.\");\n        }\n    }\n");
    }

    /// <summary>
    /// 为结构矩阵生成没有数组长度前缀的元素编解码，不使用反射数组访问或逐元素装箱。
    /// </summary>
    private static void EmitElementCodec(StringBuilder builder)
    {
        builder.Append("    /// <summary>\n    /// 按实际内置数组类型编码矩阵元素，维度由外层结构编码。\n    /// </summary>\n")
            .Append("    internal static void WriteElements(ref UaBinaryWriter writer, UaBuiltInType type, Array values)\n    {\n        switch (type)\n        {\n");
        foreach (var item in BuiltIns)
        {
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(":\n                foreach (var element in (")
                .Append(item.Value.ClrType).Append("[])values)\n                    writer.Write").Append(item.Value.Suffix)
                .Append("(element);\n                return;\n");
        }
        builder.Append("            default: throw new UaException(UaStatusCodes.BadEncodingError, \"Invalid matrix element type.\");\n        }\n    }\n\n")
            .Append("    /// <summary>\n    /// 按维度给定的元素数分配实际类型数组，读取前检查最短正文和共享预算。\n    /// </summary>\n")
            .Append("    internal static Array ReadElements(ref UaBinaryReader reader, UaBuiltInType type, int count)\n    {\n        switch (type)\n        {\n");
        foreach (var item in BuiltIns)
        {
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(":\n            {\n")
                .Append("                if (count > reader.Remaining / ").Append(item.Value.MinimumSize).Append(")\n")
                .Append("                    throw new UaException(UaStatusCodes.BadDecodingError, \"Truncated matrix elements.\");\n")
                .Append("                reader.ClaimAllocation((long)count * ").Append(Math.Max(8, item.Value.MinimumSize)).Append(");\n")
                .Append("                ").Append(item.Value.ClrType).Append("[] values = ").Append(ArrayCreation(item.Value.ClrType, "count")).Append(";\n")
                .Append("                for (var index = 0; index < count; index++)\n                    values[index] = reader.Read")
                .Append(item.Value.Suffix).Append("();\n                return values;\n            }\n");
        }
        builder.Append("            default: throw new UaException(UaStatusCodes.BadDecodingError, \"Invalid matrix element type.\");\n        }\n    }\n");
    }
}
