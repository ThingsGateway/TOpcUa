using System;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 显式接纳陌生证书只改变信任归属，逐项验证完整链、身份、签名及撤销仍生效。
/// </summary>
public sealed class UntrustedCertificateTests
{
    /// <summary>平台未知的扩展用于验证关键约束不能随信任开关被忽略。</summary>
    private const string UnknownExtensionOid = "1.3.6.1.4.1.55555.7";

    /// <summary>独立三层签发链与私钥由当前测试类拥有。</summary>
    private CertificateFixture _fixture = null!;

    /// <summary>只共享不可变证书输入，不共享验证器或运行时信任状态。</summary>
    [OneTimeSetUp]
    public void CreateCertificates() => _fixture = new CertificateFixture();

    /// <summary>测试类结束时释放全部签发身份。</summary>
    [OneTimeTearDown]
    public void ReleaseCertificates() => _fixture.Dispose();

    /// <summary>陌生自签和完整链仅被显式开启的实例接受，不更新任何验证器的信任目录。</summary>
    [TestCase(false, TestName = "Untrusted_CompleteChain_IsInstanceScoped")]
    [TestCase(true, TestName = "Untrusted_SelfSigned_IsInstanceScoped")]
    public void ValidUnknownIdentityRequiresExplicitInstanceChoice(bool selfSigned)
    {
        using var certificate = selfSigned ? _fixture.CreateApplication(selfSigned: true)
            : X509CertificateLoader.LoadCertificate(_fixture.Application.RawDataMemory.Span);
        var accepting = CreateValidator();
        var rejecting = CreateValidator(accept: false);
        RequireStatus(() => rejecting.Validate(certificate, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateUntrusted);
        Assert.DoesNotThrow(() => accepting.Validate(certificate, CertificateFixture.ApplicationUri, CertificateFixture.HostName));
        Assert.DoesNotThrow(() => accepting.Validate(certificate, CertificateFixture.ApplicationUri));
        Assert.That(accepting.ExportTrustList().TrustedCertificates, Is.Empty);
        RequireStatus(() => rejecting.Validate(certificate, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateUntrusted);
    }

    /// <summary>线上补充的签发者仅服务当前验证，开启信任选择仍不能借用平台或上次调用补链。</summary>
    [Test]
    public void PresentedCompleteChainDoesNotPersistItsIssuers()
    {
        var validator = CreateValidator(issuers: Array.Empty<X509Certificate2>());
        RequireStatus(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateChainIncomplete);
        Assert.DoesNotThrow(() => validator.ValidateChain(
            CertificateFixture.EncodeChain(_fixture.Application, _fixture.Issuer, _fixture.Root),
            CertificateFixture.ApplicationUri, CertificateFixture.HostName));
        RequireStatus(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateChainIncomplete);
        Assert.That(validator.ExportTrustList().IssuerCertificates, Is.Empty);
    }

    /// <summary>完整链的信任放宽不改变 SAN 身份、主机和叶证书的期限、密钥或用途。</summary>
    [TestCase("uri", UaStatusCodes.BadCertificateUriInvalid)]
    [TestCase("host", UaStatusCodes.BadCertificateHostNameInvalid)]
    [TestCase("expired", UaStatusCodes.BadCertificateTimeInvalid)]
    [TestCase("future", UaStatusCodes.BadCertificateTimeInvalid)]
    [TestCase("usage", UaStatusCodes.BadCertificateUseNotAllowed)]
    [TestCase("role", UaStatusCodes.BadCertificateUseNotAllowed)]
    [TestCase("authority", UaStatusCodes.BadCertificateUseNotAllowed)]
    [TestCase("key", UaStatusCodes.BadCertificateUseNotAllowed)]
    public void AcceptingUnknownRootsPreservesLeafConstraints(string fault, uint status)
    {
        using var certificate = _fixture.CreateApplication(
            uri: fault == "uri" ? "urn:untrusted:wrong" : CertificateFixture.ApplicationUri,
            host: fault == "host" ? "wrong.example.test" : CertificateFixture.HostName,
            notBefore: fault == "future" ? CertificateFixture.Now.AddHours(1) : null,
            notAfter: fault == "expired" ? CertificateFixture.Now.AddHours(-1) : null,
            usage: fault == "usage" ? X509KeyUsageFlags.DigitalSignature
                : X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            server: fault != "role", authority: fault == "authority",
            keySize: fault == "key" ? UaBasic256Sha256Parameters.MinAsymmetricKeyLength / 2
                : UaBasic256Sha256Parameters.MinAsymmetricKeyLength);
        var validator = CreateValidator();
        RequireStatus(() => validator.Validate(certificate, CertificateFixture.ApplicationUri, CertificateFixture.HostName), status);
        Assert.DoesNotThrow(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri));
    }

    /// <summary>根与中间证书的 CA、签发用途、角色和时间约束在陌生链上继续逐层检查。</summary>
    [TestCase("expired", UaStatusCodes.BadCertificateIssuerTimeInvalid)]
    [TestCase("authority", UaStatusCodes.BadCertificateIssuerUseNotAllowed)]
    [TestCase("usage", UaStatusCodes.BadCertificateIssuerUseNotAllowed)]
    [TestCase("role", UaStatusCodes.BadCertificateIssuerUseNotAllowed)]
    public void AcceptingUnknownRootsPreservesIssuerConstraints(string fault, uint status)
    {
        using var issuer = CertificateFixture.CreateAuthority(_fixture.Root, "CN=Unknown Restricted Issuer",
            authority: fault != "authority", usage: fault == "usage" ? X509KeyUsageFlags.CrlSign
                : X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            notAfter: fault == "expired" ? CertificateFixture.Now.AddHours(-1) : null,
            purpose: fault == "role" ? UaCertificateOids.ClientAuthentication : null);
        using var certificate = _fixture.CreateApplication(issuer: issuer);
        var validator = CreateValidator(issuers: new[] { issuer, _fixture.Root }, checkRevocation: false);
        RequireStatus(() => validator.Validate(certificate, CertificateFixture.ApplicationUri, CertificateFixture.HostName), status);
    }

    /// <summary>签名破坏同时覆盖叶、中间和自签根，不能仅信任平台给出的未知根状态。</summary>
    [TestCase("leaf")]
    [TestCase("issuer")]
    [TestCase("root")]
    [TestCase("selfSigned")]
    public void AcceptingUnknownRootsStillChecksEverySignature(string changed)
    {
        using var selfSigned = _fixture.CreateApplication(selfSigned: true);
        var original = changed switch
        {
            "issuer" => _fixture.Issuer,
            "root" => _fixture.Root,
            "selfSigned" => selfSigned,
            _ => _fixture.Application
        };
        var bytes = original.RawData;
        bytes[^1] ^= 1;
        using var corrupt = X509CertificateLoader.LoadCertificate(bytes);
        var validator = CreateValidator(issuers: new[]
        {
            changed == "issuer" ? corrupt : _fixture.Issuer,
            changed == "root" ? corrupt : _fixture.Root
        });
        RequireStatus(() => validator.Validate(changed is "leaf" or "selfSigned" ? corrupt : _fixture.Application,
            CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateInvalid);
    }

    /// <summary>平台不认识的非关键扩展可保留，关键扩展与用户叶自签名错误仍必须拒绝。</summary>
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public void UnknownUserCertificatesPreserveCriticalExtensionsAndSignatures(bool critical, bool corrupt)
    {
        using var key = RSA.Create(UaBasic256Sha256Parameters.MinAsymmetricKeyLength);
        var request = new CertificateRequest("CN=Unknown User", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid(UaCertificateOids.ClientAuthentication) }, false));
        var extension = new AsnWriter(AsnEncodingRules.DER);
        extension.WriteNull();
        request.CertificateExtensions.Add(new X509Extension(UnknownExtensionOid, extension.Encode(), critical));
        using var certificate = request.CreateSelfSigned(CertificateFixture.Now.AddDays(-1), CertificateFixture.Now.AddDays(1));
        var bytes = certificate.RawData;
        if (corrupt) bytes[^1] ^= 1;
        using var presented = X509CertificateLoader.LoadCertificate(bytes);
        var accepting = CreateValidator();
        if (critical || corrupt)
            RequireStatus(() => accepting.ValidateUserCertificate(presented), UaStatusCodes.BadCertificateInvalid);
        else
        {
            Assert.DoesNotThrow(() => accepting.ValidateUserCertificate(presented));
            RequireStatus(() => CreateValidator(accept: false).ValidateUserCertificate(presented), UaStatusCodes.BadCertificateUntrusted);
        }
    }

    /// <summary>撤销、缺失列表、失效列表和坏签名列表不被信任选择吞掉，只有独立关闭撤销检查才能省略列表。</summary>
    [TestCase("leaf", UaStatusCodes.BadCertificateRevoked)]
    [TestCase("issuer", UaStatusCodes.BadCertificateIssuerRevoked)]
    [TestCase("missing", UaStatusCodes.BadCertificateRevocationUnknown)]
    [TestCase("expired", UaStatusCodes.BadCertificateRevocationUnknown)]
    [TestCase("signature", UaStatusCodes.BadCertificateRevocationUnknown)]
    public void AcceptingUnknownRootsPreservesConfiguredRevocation(string fault, uint status)
    {
        var first = fault switch
        {
            "leaf" => CertificateFixture.CreateCrl(_fixture.Issuer, _fixture.Application),
            "expired" => CertificateFixture.CreateCrl(_fixture.Issuer, nextUpdate: CertificateFixture.Now.AddMinutes(-1)),
            "signature" => CertificateFixture.CreateCrl(_fixture.Issuer, signingIdentity: _fixture.Root),
            _ => CertificateFixture.CreateCrl(_fixture.Issuer)
        };
        var lists = fault == "missing" ? Array.Empty<ReadOnlyMemory<byte>>() : new ReadOnlyMemory<byte>[]
        {
            first, CertificateFixture.CreateCrl(_fixture.Root, fault == "issuer" ? _fixture.Issuer : null)
        };
        var validator = CreateValidator(revocations: lists);
        RequireStatus(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri), status);
        Assert.DoesNotThrow(() => CreateValidator(revocations: Array.Empty<ReadOnlyMemory<byte>>(), checkRevocation: false)
            .Validate(_fixture.Application, CertificateFixture.ApplicationUri));
    }

    /// <summary>在线目录复制保留各实例的信任选择、验证时钟和撤销策略，并冻结新目录输入。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void TrustListReplacementKeepsExplicitChoiceAndOtherValidation(bool accept)
    {
        var clock = new HandshakeClock();
        var original = CreateValidator(accept: accept, clock: clock);
        var replacement = original.ExportTrustList();
        var updated = original.WithTrustList(replacement);
        replacement.IssuerCertificates![0] = Array.Empty<byte>();
        if (accept)
            Assert.DoesNotThrow(() => updated.Validate(_fixture.Application, CertificateFixture.ApplicationUri));
        else
            RequireStatus(() => updated.Validate(_fixture.Application, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateUntrusted);
        using var malformed = _fixture.CreateApplication(host: "wrong.example.test");
        RequireStatus(() => updated.Validate(malformed, CertificateFixture.ApplicationUri, CertificateFixture.HostName), UaStatusCodes.BadCertificateHostNameInvalid);
        clock.Advance(TimeSpan.FromDays(2));
        RequireStatus(() => updated.Validate(_fixture.Application, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateTimeInvalid);
        Assert.That(updated.ExportTrustList().TrustedCertificates, Is.Empty);
    }

    /// <summary>应用和用户证书只消费各自验证器的选择，不因另一角色启用陌生根而扩大信任。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ApplicationAndUserInstancesNeverShareTheirChoice(bool acceptApplications)
    {
        var application = CreateValidator(accept: acceptApplications);
        var user = CreateValidator(accept: !acceptApplications);
        if (acceptApplications)
        {
            Assert.DoesNotThrow(() => application.Validate(_fixture.Application, CertificateFixture.ApplicationUri));
            RequireStatus(() => user.ValidateUserCertificate(_fixture.Application), UaStatusCodes.BadCertificateUntrusted);
        }
        else
        {
            RequireStatus(() => application.Validate(_fixture.Application, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateUntrusted);
            Assert.DoesNotThrow(() => user.ValidateUserCertificate(_fixture.Application));
        }
    }

    /// <summary>所有变体沿公共配置创建独立快照，默认继续检查有效完整 CRL。</summary>
    private UaCertificateValidator CreateValidator(bool accept = true, X509Certificate2[]? issuers = null,
        ReadOnlyMemory<byte>[]? revocations = null, bool checkRevocation = true, TimeProvider? clock = null)
    {
        return new UaCertificateValidator(new UaCertificateValidationOptions
        {
            AcceptUntrustedCertificates = accept,
            IssuerCertificates = issuers ?? new[] { _fixture.Issuer, _fixture.Root },
            RevocationLists = revocations ?? new ReadOnlyMemory<byte>[]
            {
                CertificateFixture.CreateCrl(_fixture.Issuer), CertificateFixture.CreateCrl(_fixture.Root)
            },
            CheckRevocation = checkRevocation,
            TimeProvider = clock ?? new CertificateClock(CertificateFixture.Now)
        });
    }

    /// <summary>精确状态排除无关异常或没有进入实际证书校验的假通过。</summary>
    private static void RequireStatus(Action operation, uint expected)
        => Assert.That(Assert.Throws<UaException>(operation)!.StatusCode, Is.EqualTo(expected));
}
