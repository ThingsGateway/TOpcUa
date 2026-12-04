using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 真实运行安全策略增量管线，编译静态参数及算法选择，非法批次必须整体拒绝。
/// </summary>
public sealed class SecurityPolicyGeneratorTests
{
    /// <summary>
    /// 只编译生成器的 BCL 依赖，不引用待测库的同名生成目录。
    /// </summary>
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(System.IO.Path.PathSeparator)
        .Where(path => !string.Equals(System.IO.Path.GetFileNameWithoutExtension(path), "TGateway.OpcUa", StringComparison.OrdinalIgnoreCase))
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    /// <summary>
    /// 将输入真正编译为常量表达式和直接 BCL 选择，转义说明文本不能注入额外类型。
    /// </summary>
    [Test]
    public void GeneratedPolicyParametersCompileAndUseStaticAlgorithms()
    {
        const string schema = """
            <SecurityPolicies>
              <Policy Name="None" Uri="http://opcfoundation.org/UA/SecurityPolicy#None" Description="无密码策略。" />
              <Policy Name="Probe" Uri="http://opcfoundation.org/UA/SecurityPolicy#Probe" Description="参数生成验收。">
                <Parameter Name="BlockBytes" Value="16" Description="块&lt;长度&gt;&amp;边界&#10;class Injected {}" />
                <Algorithm Name="SignatureHash" Type="HashAlgorithmName" Value="SHA256" Description="固定摘要。" />
                <Algorithm Name="SignaturePadding" Type="RSASignaturePadding" Value="Pkcs1" Description="固定签名填充。" />
                <Algorithm Name="EncryptionPadding" Type="RSAEncryptionPadding" Value="OaepSHA1" Description="固定加密填充。" />
                <Uri Name="SignatureAlgorithm" Value="http://www.w3.org/2001/04/xmldsig-more#rsa-sha256" Description="线上签名算法身份。" />
              </Policy>
            </SecurityPolicies>
            """;
        const string consumer = """
            namespace TGateway.OpcUa;
            /// <summary>
            /// 实际编译消费生成常量和 BCL 算法选择。
            /// </summary>
            internal static class Consumer
            {
                /// <summary>
                /// 常量表达式不依赖反射或运行时 XML。
                /// </summary>
                internal const int TwoBlocks = UaProbeParameters.BlockBytes * 2;
                /// <summary>
                /// URI 保持编译期字符串。
                /// </summary>
                internal const string Policy = UaSecurityPolicies.Probe;
                /// <summary>
                /// 会话签名算法同样为源生成编译期常量。
                /// </summary>
                internal const string SignatureAlgorithm = UaProbeParameters.SignatureAlgorithm;
                /// <summary>
                /// 消费具体 BCL 类型而非反射算法工厂。
                /// </summary>
                internal static System.Security.Cryptography.RSAEncryptionPadding Encryption => UaProbeParameters.EncryptionPadding;
            }
            """;
        var compilation = CSharpCompilation.Create("SecurityConsumer", new[] { CSharpSyntaxTree.ParseText(consumer) }, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("SecurityPolicies.xml", schema) });
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(generated.GetDiagnostics().Where(value => value.Severity == DiagnosticSeverity.Error), Is.Empty);
        var consumerType = generated.GetTypeByMetadataName("TGateway.OpcUa.Consumer")!;
        Assert.That(((IFieldSymbol)consumerType.GetMembers("TwoBlocks").Single()).ConstantValue, Is.EqualTo(32));
        Assert.That(((IFieldSymbol)consumerType.GetMembers("Policy").Single()).ConstantValue, Is.EqualTo("http://opcfoundation.org/UA/SecurityPolicy#Probe"));
        Assert.That(((IFieldSymbol)consumerType.GetMembers("SignatureAlgorithm").Single()).ConstantValue,
            Is.EqualTo("http://www.w3.org/2001/04/xmldsig-more#rsa-sha256"));
        Assert.That(generated.GetTypeByMetadataName("TGateway.OpcUa.Injected"), Is.Null);
        Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(2));
    }

    /// <summary>
    /// 真实生产声明生成的完整注册目录与实际业务描述类型一同发射，构造参数及 BCL 选择都必须可用。
    /// </summary>
    [Test]
    public void CompleteRsaRegistryCompilesAgainstTheActualPolicyContract()
    {
        var schema = ReadProductionPolicySchema().ToString();
        const string consumer = """
            namespace TGateway.OpcUa;
            /// <summary>
            /// 实际消费生成注册计划及其 BCL 算法，不能由只有 URI 的目录代替。
            /// </summary>
            internal static class RegistryConsumer
            {
                /// <summary>
                /// 构造目录必须把 PSS 策略绑定到真实描述类型。
                /// </summary>
                internal static System.Security.Cryptography.RSAEncryptionPadding? Cipher =>
                    UaRsaSecurityPolicies.Get(UaSecurityPolicies.Aes256_Sha256_RsaPss)?.EncryptionPadding;
                /// <summary>
                /// ECC目录同样消费真实运行时计划，Sign派生长度不能包含AES和IV。
                /// </summary>
                internal static int? EccSigningBytes =>
                    UaEccSecurityPolicies.Get(UaSecurityPolicies.ECC_brainpoolP384r1)?.KeyMaterialLength(Protocol.MessageSecurityMode.Sign);
                /// <summary>
                /// RSA-DH目录必须构造真实临时协商计划，完整秘密不能被对称tag尺寸替代。
                /// </summary>
                internal static int? DhSecretBytes =>
                    UaRsaDhSecurityPolicies.Get(UaSecurityPolicies.RSA_DH_AesGcm)?.SharedSecretLength;
            }
            """;
        var references = References.Append(MetadataReference.CreateFromFile(typeof(UaClient).Assembly.Location));
        var compilation = CSharpCompilation.Create("TGateway.OpcUa.Tests", new[] { CSharpSyntaxTree.ParseText(consumer) }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("SecurityPolicies.xml", schema) });
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        using var emitted = new MemoryStream();
        var result = generated.Emit(emitted);
        Assert.That(result.Diagnostics.Where(value => value.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(result.Success, Is.True);
        Assert.That(emitted.Length, Is.GreaterThan(0));
        Assert.That(driver.GetRunResult().GeneratedTrees, Has.Length.EqualTo(23));
    }

    /// <summary>
    /// 缺字段、错误成员类型、非法算法和不一致尺寸都在发布任何源码前拒绝，合法前缀不能部分留下。
    /// </summary>
    [TestCase("missing", TestName = "RsaRegistry_MissingParameter")]
    [TestCase("kind", TestName = "RsaRegistry_WrongParameterKind")]
    [TestCase("unknownKind", TestName = "RsaRegistry_UnknownPolicyKind")]
    [TestCase("algorithm", TestName = "RsaRegistry_UnknownSignatureAlgorithm")]
    [TestCase("overhead", TestName = "RsaRegistry_OaepOverheadMismatch")]
    [TestCase("signatureUri", TestName = "RsaRegistry_SignatureUriMismatch")]
    [TestCase("encryptionUri", TestName = "RsaRegistry_EncryptionUriMismatch")]
    [TestCase("aesLength", TestName = "RsaRegistry_UnsupportedAesLength")]
    [TestCase("signatureLength", TestName = "RsaRegistry_TruncatedSignature")]
    [TestCase("extra", TestName = "RsaRegistry_UnexpectedParameter")]
    [TestCase("methodCollision", TestName = "RsaRegistry_MethodNameCollision")]
    [TestCase("noneKind", TestName = "RsaRegistry_NoneCannotUseRsaKind")]
    public void InvalidRsaContractsCannotPublishPartialRegistry(string mutation)
    {
        var schema = ReadProductionPolicySchema();
        var policy = schema.Elements("Policy").Single(value => value.Attribute("Name")!.Value == "Aes256_Sha256_RsaPss");
        var overhead = policy.Elements().Single(value => value.Attribute("Name")!.Value == "AsymmetricEncryptionOverhead");
        switch (mutation)
        {
            case "missing": overhead.Remove(); break;
            case "kind": overhead.Name = "Uri"; overhead.SetAttributeValue("Value", "http://example.test/incorrect"); break;
            case "unknownKind": policy.SetAttributeValue("Kind", "RsaSha512"); break;
            case "algorithm": policy.Elements().Single(value => value.Attribute("Name")!.Value == "AsymmetricSignaturePadding").SetAttributeValue("Value", "Unsupported"); break;
            case "overhead": overhead.SetAttributeValue("Value", "42"); break;
            case "signatureUri": policy.Elements().Single(value => value.Attribute("Name")!.Value == "AsymmetricSignatureUri").SetAttributeValue("Value", "http://www.w3.org/2001/04/xmldsig-more#rsa-sha256"); break;
            case "encryptionUri": policy.Elements().Single(value => value.Attribute("Name")!.Value == "AsymmetricEncryptionUri").SetAttributeValue("Value", "http://www.w3.org/2001/04/xmlenc#rsa-oaep"); break;
            case "aesLength": policy.Elements().Single(value => value.Attribute("Name")!.Value == "SymmetricEncryptionKeyLength").SetAttributeValue("Value", "24"); break;
            case "signatureLength": policy.Elements().Single(value => value.Attribute("Name")!.Value == "SymmetricSignatureLength").SetAttributeValue("Value", "16"); break;
            case "extra": policy.Add(new XElement("Parameter", new XAttribute("Name", "Unexpected"), new XAttribute("Value", "1"), new XAttribute("Description", "额外参数。"))); break;
            case "methodCollision": policy.SetAttributeValue("Name", "Get"); policy.SetAttributeValue("Uri", "http://opcfoundation.org/UA/SecurityPolicy#Get"); break;
            case "noneKind": schema.Elements("Policy").Single(value => value.Attribute("Name")!.Value == "None").SetAttributeValue("Kind", "RsaSha256"); break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }
        AssertInvalidSchema(schema.ToString());
    }

    /// <summary>
    /// 构建时嵌入的实际声明用于生成验收，不从工作目录重新寻找或拼出较弱的替代契约。
    /// </summary>
    private static XElement ReadProductionPolicySchema()
    {
        using var stream = typeof(SecurityPolicyGeneratorTests).Assembly.GetManifestResourceStream("SecurityPolicies.xml")
            ?? throw new InvalidOperationException("The production policy schema resource is missing.");
        return XElement.Load(stream);
    }

    /// <summary>
    /// 传统策略的摘要、MAC、密钥和挑战独立约束，不能把现代算法或通道尺寸混入身份相同的计划。
    /// </summary>
    [TestCase("Basic128Rsa15", "AsymmetricSignatureHash", "SHA256", TestName = "LegacyRegistry_RejectModernHash")]
    [TestCase("Basic128Rsa15", "DerivedSignatureKeyLength", "20", TestName = "LegacyRegistry_RejectDigestAsKey")]
    [TestCase("Basic256", "DerivedSignatureKeyLength", "32", TestName = "LegacyRegistry_RejectModernSigningKey")]
    [TestCase("Basic128Rsa15", "SymmetricSignatureLength", "16", TestName = "LegacyRegistry_RejectTruncatedMac")]
    [TestCase("Basic256", "SymmetricEncryptionKeyLength", "16", TestName = "LegacyRegistry_RejectWrongAesKey")]
    [TestCase("Basic128Rsa15", "SecureChannelNonceLength", "32", TestName = "LegacyRegistry_RejectWrongChannelNonce")]
    [TestCase("Basic128Rsa15", "SessionNonceLength", "16", TestName = "LegacyRegistry_RejectShortSessionNonce")]
    [TestCase("Basic128Rsa15", "AsymmetricEncryptionOverhead", "42", TestName = "LegacyRegistry_RejectOaepOverhead")]
    [TestCase("Basic128Rsa15", "AsymmetricEncryptionPadding", "OaepSHA1", TestName = "LegacyRegistry_RejectOaepPadding")]
    [TestCase("Basic256", "AsymmetricEncryptionPadding", "Pkcs1", TestName = "LegacyRegistry_RejectPkcsEncryption")]
    [TestCase("Basic256", "AsymmetricSignaturePadding", "Pss", TestName = "LegacyRegistry_RejectPssSignature")]
    [TestCase("Basic128Rsa15", "AsymmetricSignatureUri", "http://www.w3.org/2001/04/xmldsig-more#rsa-sha256", TestName = "LegacyRegistry_RejectModernSignatureUri")]
    [TestCase("Basic128Rsa15", "AsymmetricEncryptionUri", "http://www.w3.org/2001/04/xmlenc#rsa-oaep", TestName = "LegacyRegistry_RejectOaepEncryptionUri")]
    [TestCase("Basic256", "MaxAsymmetricKeyLength", "4096", TestName = "LegacyRegistry_RejectOversizedKey")]
    [TestCase("Basic256Sha256", "AsymmetricSignatureHash", "SHA1", TestName = "LegacyRegistry_ModernRejectsSha1")]
    [TestCase("Basic128Rsa15", "Kind", "RsaSha256", TestName = "LegacyRegistry_RejectModernKind")]
    public void MixedLegacyAlgorithmContractsCannotPublishSources(string name, string member, string value)
    {
        var schema = ReadProductionPolicySchema();
        var policy = schema.Elements("Policy").Single(element => element.Attribute("Name")!.Value == name);
        if (member == "Kind")
            policy.SetAttributeValue(member, value);
        else
            policy.Elements().Single(element => element.Attribute("Name")!.Value == member).SetAttributeValue("Value", value);
        AssertInvalidSchema(schema.ToString());
    }

    /// <summary>
    /// ECC曲线族、摘要、模式尺寸及成员类型必须一起合法，任一字段错误不能留下可消费的半份策略目录。
    /// </summary>
    [TestCase("ECC_nistP256", "KeyAgreementCurve", "brainpoolP256r1", TestName = "EccRegistry_RejectCrossFamilyAgreement")]
    [TestCase("ECC_nistP384", "KeyAgreementCurve", "nistP256", TestName = "EccRegistry_RejectWeakerAgreement")]
    [TestCase("ECC_brainpoolP256r1", "CompatibleSignatureCurve", "nistP384", TestName = "EccRegistry_RejectCrossFamilySigner")]
    [TestCase("ECC_brainpoolP384r1", "CompatibleSignatureCurve", "brainpoolP256r1", TestName = "EccRegistry_RejectWeakerSigner")]
    [TestCase("ECC_nistP256", "AsymmetricSignatureHash", "SHA384", TestName = "EccRegistry_RejectDifferentHash")]
    [TestCase("ECC_nistP384", "AsymmetricSignatureHash", "SHA256", TestName = "EccRegistry_RejectWeakerHash")]
    [TestCase("ECC_nistP256", "DerivedSignatureKeyLength", "16", TestName = "EccRegistry_RejectShortSigningKey")]
    [TestCase("ECC_nistP384", "SymmetricSignatureLength", "32", TestName = "EccRegistry_RejectTruncatedMac")]
    [TestCase("ECC_nistP256", "SymmetricEncryptionKeyLength", "32", TestName = "EccRegistry_RejectDifferentAesKey")]
    [TestCase("ECC_nistP384", "InitializationVectorLength", "32", TestName = "EccRegistry_RejectDifferentIv")]
    [TestCase("ECC_nistP256", "SecureChannelNonceLength", "65", TestName = "EccRegistry_RejectSec1Nonce")]
    [TestCase("ECC_nistP384", "SessionNonceLength", "96", TestName = "EccRegistry_RejectChannelAsSessionNonce")]
    [TestCase("ECC_nistP256", "SymmetricBlockLength", "32", TestName = "EccRegistry_RejectDifferentBlock")]
    [TestCase("ECC_nistP384", "CertificateThumbprintLength", "48", TestName = "EccRegistry_RejectUserSecretHashAsOpenThumbprint")]
    [TestCase("ECC_nistP256", "AsymmetricSignatureUri", "http://www.w3.org/2001/04/xmldsig-more#ecdsa-sha384", TestName = "EccRegistry_RejectDifferentSignatureUri")]
    [TestCase("ECC_nistP256", "missing", "", TestName = "EccRegistry_RejectMissingMember")]
    [TestCase("ECC_nistP256", "kind", "", TestName = "EccRegistry_RejectWrongMemberKind")]
    [TestCase("ECC_nistP256", "extra", "", TestName = "EccRegistry_RejectUnexpectedMember")]
    [TestCase("ECC_nistP256", "name", "", TestName = "EccRegistry_RejectUnimplementedPolicyName")]
    public void InvalidEccContractsCannotPublishPartialRegistry(string name, string member, string value)
    {
        var schema = ReadProductionPolicySchema();
        var policy = schema.Elements("Policy").Single(element => element.Attribute("Name")!.Value == name);
        var curve = policy.Elements().Single(element => element.Attribute("Name")!.Value == "KeyAgreementCurve");
        switch (member)
        {
            case "missing": curve.Remove(); break;
            case "kind": curve.Name = "Parameter"; curve.Attribute("Type")!.Remove(); curve.SetAttributeValue("Value", "32"); break;
            case "extra": policy.Add(new XElement("Parameter", new XAttribute("Name", "Unexpected"), new XAttribute("Value", "1"), new XAttribute("Description", "额外参数。"))); break;
            case "name": policy.SetAttributeValue("Name", "ECC_Unknown"); policy.SetAttributeValue("Uri", "http://opcfoundation.org/UA/SecurityPolicy#ECC_Unknown"); break;
            default: policy.Elements().Single(element => element.Attribute("Name")!.Value == member).SetAttributeValue("Value", value); break;
        }
        AssertInvalidSchema(schema.ToString());
    }

    /// <summary>
    /// RSA-DH必须整体匹配有限域、摘要、签名及AEAD合同，错误声明不能发布任何部分目录。
    /// </summary>
    [TestCase("RSA_DH_AesGcm", "SymmetricEncryptionKeyLength", "32", TestName = "RsaDhRegistry_RejectDifferentAesKey")]
    [TestCase("RSA_DH_ChaChaPoly", "SymmetricEncryptionKeyLength", "16", TestName = "RsaDhRegistry_RejectShortChaChaKey")]
    [TestCase("RSA_DH_AesGcm", "InitializationVectorLength", "16", TestName = "RsaDhRegistry_RejectCbcIv")]
    [TestCase("RSA_DH_AesGcm", "SymmetricSignatureLength", "32", TestName = "RsaDhRegistry_RejectHashAsTag")]
    [TestCase("RSA_DH_AesGcm", "SecureChannelNonceLength", "256", TestName = "RsaDhRegistry_RejectDifferentDomain")]
    [TestCase("RSA_DH_ChaChaPoly", "SessionNonceLength", "384", TestName = "RsaDhRegistry_RejectDhAsSessionNonce")]
    [TestCase("RSA_DH_AesGcm", "SymmetricBlockLength", "16", TestName = "RsaDhRegistry_RejectCbcPadding")]
    [TestCase("RSA_DH_ChaChaPoly", "CertificateThumbprintLength", "32", TestName = "RsaDhRegistry_RejectSessionHashAsOpenThumbprint")]
    [TestCase("RSA_DH_AesGcm", "MinAsymmetricKeyLength", "1024", TestName = "RsaDhRegistry_RejectWeakRsa")]
    [TestCase("RSA_DH_ChaChaPoly", "MaxAsymmetricKeyLength", "8192", TestName = "RsaDhRegistry_RejectUnboundedRsa")]
    [TestCase("RSA_DH_AesGcm", "AsymmetricSignatureHash", "SHA384", TestName = "RsaDhRegistry_RejectDifferentHash")]
    [TestCase("RSA_DH_ChaChaPoly", "AsymmetricSignaturePadding", "Pss", TestName = "RsaDhRegistry_RejectPss")]
    [TestCase("RSA_DH_AesGcm", "AsymmetricSignatureUri", "http://www.w3.org/2001/04/xmldsig-more#ecdsa-sha256", TestName = "RsaDhRegistry_RejectEcdsaUri")]
    [TestCase("RSA_DH_ChaChaPoly", "missing", "", TestName = "RsaDhRegistry_RejectMissingMember")]
    [TestCase("RSA_DH_AesGcm", "kind", "", TestName = "RsaDhRegistry_RejectWrongMemberKind")]
    [TestCase("RSA_DH_ChaChaPoly", "extra", "", TestName = "RsaDhRegistry_RejectUnexpectedMember")]
    [TestCase("RSA_DH_AesGcm", "name", "", TestName = "RsaDhRegistry_RejectUnknownPolicy")]
    [TestCase("RSA_DH_AesGcm", "policyKind", "RsaDhChaChaPoly", TestName = "RsaDhRegistry_RejectMismatchedAlgorithmKind")]
    [TestCase("RSA_DH_ChaChaPoly", "base", "ECC_nistP256", TestName = "RsaDhRegistry_RejectCurveBasis")]
    public void InvalidRsaDhContractsCannotPublishPartialRegistry(string name, string member, string value)
    {
        var schema = ReadProductionPolicySchema();
        var policy = schema.Elements("Policy").Single(element => element.Attribute("Name")!.Value == name);
        var hash = policy.Elements().Single(element => element.Attribute("Name")!.Value == "AsymmetricSignatureHash");
        switch (member)
        {
            case "missing": hash.Remove(); break;
            case "kind": hash.Name = "Uri"; hash.Attribute("Type")!.Remove(); hash.SetAttributeValue("Value", "http://example.test/wrong"); break;
            case "extra": policy.Add(new XElement("Parameter", new XAttribute("Name", "Unexpected"), new XAttribute("Value", "1"), new XAttribute("Description", "额外参数。"))); break;
            case "name": policy.SetAttributeValue("Name", "RSA_DH_Unknown"); policy.SetAttributeValue("Uri", "http://opcfoundation.org/UA/SecurityPolicy#RSA_DH_Unknown"); break;
            case "policyKind": policy.SetAttributeValue("Kind", value); break;
            case "base": policy.SetAttributeValue("Base", value); break;
            default: policy.Elements().Single(element => element.Attribute("Name")!.Value == member).SetAttributeValue("Value", value); break;
        }
        AssertInvalidSchema(schema.ToString());
    }

    /// <summary>
    /// 首个策略合法也不能在后续声明错误时留下可编译的半份目录，所有错误保留为构建诊断。
    /// </summary>
    [TestCase("<Policy Name='None' Uri='http://opcfoundation.org/UA/SecurityPolicy#None' Description='重复' />", TestName = "SecurityInput_DuplicatePolicy")]
    [TestCase("<Policy Name='Probe' Uri='http://opcfoundation.org/UA/SecurityPolicy#None' Description='错误URI' />", TestName = "SecurityInput_MismatchedUri")]
    [TestCase("<Policy Name='bad-name' Uri='http://opcfoundation.org/UA/SecurityPolicy#bad-name' Description='非法名字' />", TestName = "SecurityInput_InvalidName")]
    [TestCase("<Policy Name='Probe' Uri='http://opcfoundation.org/UA/SecurityPolicy#Probe' Description='空策略' />", TestName = "SecurityInput_EmptyCryptographicPolicy")]
    [TestCase("<Policy Name='Probe' Uri='http://opcfoundation.org/UA/SecurityPolicy#Probe' Description='参数'><Parameter Name='Length' Value='0' Description='零'/></Policy>", TestName = "SecurityInput_ZeroLength")]
    [TestCase("<Policy Name='Probe' Uri='http://opcfoundation.org/UA/SecurityPolicy#Probe' Description='参数'><Parameter Name='Length' Value='2147483648' Description='溢出'/></Policy>", TestName = "SecurityInput_OverflowLength")]
    [TestCase("<Policy Name='Probe' Uri='http://opcfoundation.org/UA/SecurityPolicy#Probe' Description='参数'><Parameter Name='Length' Value='1' Description='甲'/><Parameter Name='Length' Value='2' Description='乙'/></Policy>", TestName = "SecurityInput_DuplicateParameter")]
    [TestCase("<Policy Name='Probe' Uri='http://opcfoundation.org/UA/SecurityPolicy#Probe' Description='参数'><Algorithm Name='Cipher' Type='Type' Value='UnsafeFactory' Description='非法算法'/></Policy>", TestName = "SecurityInput_UnsupportedAlgorithm")]
    [TestCase("<Policy Name='Probe' Uri='http://opcfoundation.org/UA/SecurityPolicy#Probe' Description='参数'><Unknown Name='Length' Value='1' Description='未知'/></Policy>", TestName = "SecurityInput_UnknownMember")]
    [TestCase("<Policy Name='Probe' Uri='http://opcfoundation.org/UA/SecurityPolicy#Probe' Description='参数' Unexpected='true' />", TestName = "SecurityInput_UnknownAttribute")]
    [TestCase("<Policy Name='Probe' Uri='http://opcfoundation.org/UA/SecurityPolicy#Probe' Description='参数'><Uri Name='Algorithm' Value='relative' Description='相对地址'/></Policy>", TestName = "SecurityInput_RelativeAlgorithmUri")]
    [TestCase("<Policy Name='Probe' Uri='http://opcfoundation.org/UA/SecurityPolicy#Probe' Description='参数'><Uri Name='Algorithm' Value='file:///private' Description='本地地址'/></Policy>", TestName = "SecurityInput_LocalAlgorithmUri")]
    [TestCase("<Policy Name='Probe' Uri='http://opcfoundation.org/UA/SecurityPolicy#Probe' Description='参数'><Uri Name='Algorithm' Value='https://example.test/a b' Description='非规范地址'/></Policy>", TestName = "SecurityInput_MalformedAlgorithmUri")]
    [TestCase("<Policy Name='@Probe' Uri='http://opcfoundation.org/UA/SecurityPolicy#@Probe' Description='转义名字'><Parameter Name='Length' Value='1' Description='长度'/></Policy>", TestName = "SecurityInput_EscapedTypeName")]
    [TestCase("<Policy Name='UaSecurityPolicies' Uri='http://opcfoundation.org/UA/SecurityPolicy#UaSecurityPolicies' Description='目录类型冲突'><Parameter Name='Length' Value='1' Description='长度'/></Policy>", TestName = "SecurityInput_CatalogTypeCollision")]
    [TestCase("<Policy Name='Probe' Uri='http://opcfoundation.org/UA/SecurityPolicy#Probe' Description='参数' xmlns:x='urn:invalid' x:Description='忽略字段'><Parameter Name='Length' Value='1' Description='长度'/></Policy>", TestName = "SecurityInput_NamespacedAttribute")]
    public void InvalidSecurityInputRejectsTheWholeBatch(string invalidPolicy)
    {
        var schema = "<SecurityPolicies><Policy Name='None' Uri='http://opcfoundation.org/UA/SecurityPolicy#None' Description='合法前缀'/>"
            + invalidPolicy + "</SecurityPolicies>";
        AssertInvalidSchema(schema);
    }

    /// <summary>
    /// 必需的 None、非空根和外部实体分别受约束，不允许从编译环境读取额外数据。
    /// </summary>
    [TestCase("<SecurityPolicies/>", TestName = "SecurityInput_EmptyCatalog")]
    [TestCase("<SecurityPolicies><Policy Name='None' Uri='http://opcfoundation.org/UA/SecurityPolicy#None' Description='不应包含密码'><Parameter Name='Length' Value='1' Description='长度'/></Policy></SecurityPolicies>", TestName = "SecurityInput_NoneWithCryptographicParameters")]
    [TestCase("<SecurityPolicies><Policy Name='Probe' Uri='http://opcfoundation.org/UA/SecurityPolicy#Probe' Description='参数'><Parameter Name='Length' Value='1' Description='长度'/></Policy></SecurityPolicies>", TestName = "SecurityInput_MissingNone")]
    [TestCase("<!DOCTYPE SecurityPolicies [<!ENTITY external SYSTEM 'file:///not-readable'>]><SecurityPolicies>&external;</SecurityPolicies>", TestName = "SecurityInput_ExternalEntity")]
    public void InvalidSecurityCatalogCannotPublishSources(string schema)
    {
        AssertInvalidSchema(schema);
    }

    /// <summary>
    /// AEAD的曲线基计划、尺寸、属性和顺序共同构成生成合同，错误不能留下合法前缀产物。
    /// </summary>
    [TestCase("basis", TestName = "EccAeadRegistry_UnknownBasis")]
    [TestCase("order", TestName = "EccAeadRegistry_BasisNotYetDeclared")]
    [TestCase("key", TestName = "EccAeadRegistry_WrongKeyLength")]
    [TestCase("tag", TestName = "EccAeadRegistry_TruncatedTag")]
    [TestCase("iv", TestName = "EccAeadRegistry_WrongNonceLength")]
    [TestCase("baseOnCbc", TestName = "EccAeadRegistry_BaseOnCbc")]
    [TestCase("extra", TestName = "EccAeadRegistry_ExtraParameter")]
    public void InvalidAeadContractsCannotPublishPartialRegistry(string mutation)
    {
        var schema = ReadProductionPolicySchema();
        var policy = schema.Elements("Policy").Single(value => value.Attribute("Name")!.Value == "ECC_nistP256_AesGcm");
        switch (mutation)
        {
            case "basis": policy.SetAttributeValue("Base", "ECC_nistP384"); break;
            case "order": policy.Remove(); schema.AddFirst(policy); break;
            case "key": policy.Elements().Single(value => value.Attribute("Name")!.Value == "SymmetricEncryptionKeyLength").SetAttributeValue("Value", "32"); break;
            case "tag": policy.Elements().Single(value => value.Attribute("Name")!.Value == "SymmetricSignatureLength").SetAttributeValue("Value", "12"); break;
            case "iv": policy.Elements().Single(value => value.Attribute("Name")!.Value == "InitializationVectorLength").SetAttributeValue("Value", "16"); break;
            case "baseOnCbc": schema.Elements("Policy").Single(value => value.Attribute("Name")!.Value == "ECC_nistP256").SetAttributeValue("Base", "ECC_nistP384"); break;
            case "extra": policy.Add(new XElement("Parameter", new XAttribute("Name", "Unused"), new XAttribute("Value", "1"), new XAttribute("Description", "不支持的输入。"))); break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }
        AssertInvalidSchema(schema.ToString());
    }

    /// <summary>
    /// 驱动的诊断、异常和实际生成树同时核对，不能仅靠诊断数量掩盖部分发布。
    /// </summary>
    private static void AssertInvalidSchema(string schema)
    {
        var compilation = CSharpCompilation.Create("InvalidSecurityConsumer", references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaProtocolGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("SecurityPolicies.xml", schema) });
        var result = driver.RunGenerators(compilation).GetRunResult();
        Assert.That(result.Diagnostics, Has.Length.EqualTo(1));
        Assert.That(result.Diagnostics[0].Id, Is.EqualTo("TGUA001"));
        Assert.That(result.Diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Error));
        Assert.That(result.Results[0].Exception, Is.Null);
        Assert.That(result.GeneratedTrees, Is.Empty);
    }
}
