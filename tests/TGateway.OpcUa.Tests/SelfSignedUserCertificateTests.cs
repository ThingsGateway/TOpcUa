using System;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 独立签发自签用户叶并检查每次认证的时间、信任、扩展和自签名，防止优化路径跳过证书约束。
/// </summary>
public sealed class SelfSignedUserCertificateTests
{
    /// <summary>
    /// 私有测试扩展不具有平台已知语义，关键标记必须阻止认证，非关键标记可以保留。
    /// </summary>
    private const string UnknownExtensionOid = "1.3.6.1.4.1.55555.1";

    /// <summary>
    /// 三个必要扩展与标准 SKI 均可认证；额外用途、未知非关键扩展和其他长度 SKI 仍须由完整链检查接受。
    /// </summary>
    [TestCase("simple", TestName = "SelfSignedUser_ThreeExtensions")]
    [TestCase("ski", TestName = "SelfSignedUser_StandardSki")]
    [TestCase("other-ski", TestName = "SelfSignedUser_OtherSkiUsesChain")]
    [TestCase("extra-purpose", TestName = "SelfSignedUser_AdditionalPurposeUsesChain")]
    [TestCase("unknown", TestName = "SelfSignedUser_NoncriticalExtensionUsesChain")]
    public void TrustedSelfSignedLeavesPreserveAcceptedExtensionForms(string shape)
    {
        using var key = RSA.Create(UaBasic256Sha256Parameters.MinAsymmetricKeyLength);
        using var certificate = Create(key, shape);
        var validator = Validator(certificate, new CertificateClock(CertificateFixture.Now));
        Assert.DoesNotThrow(() => validator.ValidateUserCertificate(certificate));
        Assert.DoesNotThrow(() => validator.ValidateUserCertificate(certificate));
        Assert.That(certificate.HasPrivateKey, Is.True);
    }

    /// <summary>
    /// 首次成功不能缓存永久接受；NotAfter 当刻有效，下一刻必须在账户回调前拒绝。
    /// </summary>
    [TestCase("simple", TestName = "SelfSignedUser_TimeBoundaryWithoutSki")]
    [TestCase("ski", TestName = "SelfSignedUser_TimeBoundaryWithSki")]
    public void EveryValidationChecksTheCurrentTime(string shape)
    {
        using var key = RSA.Create(UaBasic256Sha256Parameters.MinAsymmetricKeyLength);
        using var certificate = Create(key, shape);
        var clock = new HandshakeClock();
        var validator = Validator(certificate, clock);
        Assert.DoesNotThrow(() => validator.ValidateUserCertificate(certificate));
        clock.Advance(certificate.NotAfter.ToUniversalTime() - clock.GetUtcNow().UtcDateTime);
        Assert.DoesNotThrow(() => validator.ValidateUserCertificate(certificate));
        clock.Advance(TimeSpan.FromTicks(1));
        RequireStatus(() => validator.ValidateUserCertificate(certificate), UaStatusCodes.BadCertificateTimeInvalid);
    }

    /// <summary>
    /// 同名同密钥重新签发仍是另一份身份，空信任和错误完整 DER 都不能沿用已接受叶的信任。
    /// </summary>
    [Test]
    public void TrustUsesTheExactCertificateAndTheCurrentValidator()
    {
        using var key = RSA.Create(UaBasic256Sha256Parameters.MinAsymmetricKeyLength);
        using var certificate = Create(key, "simple");
        using var other = Create(key, "simple");
        var accepted = Validator(certificate, new CertificateClock(CertificateFixture.Now));
        var rejected = new UaCertificateValidator(new UaCertificateValidationOptions { TimeProvider = new CertificateClock(CertificateFixture.Now) });
        Assert.DoesNotThrow(() => accepted.ValidateUserCertificate(certificate));
        RequireStatus(() => rejected.ValidateUserCertificate(certificate), UaStatusCodes.BadCertificateUntrusted);
        RequireStatus(() => accepted.ValidateUserCertificate(other), UaStatusCodes.BadCertificateUntrusted);
        Assert.DoesNotThrow(() => accepted.ValidateUserCertificate(certificate));
    }

    /// <summary>
    /// 有效的会话私钥证明不能掩盖损坏自签名或未知关键扩展；失败后合法身份仍可进入账户校验。
    /// </summary>
    [TestCase("simple", true, TestName = "SelfSignedUser_BadSignatureWithoutSki")]
    [TestCase("ski", true, TestName = "SelfSignedUser_BadSignatureWithSki")]
    [TestCase("critical", false, TestName = "SelfSignedUser_UnknownCriticalExtension")]
    public void ValidUserProofDoesNotBypassCertificateRejection(string shape, bool corrupt)
    {
        using var key = RSA.Create(UaBasic256Sha256Parameters.MinAsymmetricKeyLength);
        using var certificate = Create(key, shape);
        var bytes = certificate.RawData;
        if (corrupt)
            bytes[^1] ^= 1;
        using var rejected = X509CertificateLoader.LoadCertificate(bytes);
        var validator = Validator(rejected, new CertificateClock(CertificateFixture.Now));
        RequireStatus(() => validator.ValidateUserCertificate(rejected), UaStatusCodes.BadCertificateInvalid);
        var calls = 0;
        var authentication = new UaUserCertificateAuthentication
        {
            CertificateValidator = validator,
            Validator = _ => { calls++; return true; }
        };
        var server = certificate.RawData;
        var nonce = RandomNumberGenerator.GetBytes(UaBasic256Sha256Parameters.SecureChannelNonceLength);
        var data = new byte[server.Length + nonce.Length];
        server.CopyTo(data, 0);
        nonce.CopyTo(data, server.Length);
        var signature = new SignatureData
        {
            Algorithm = UaRsaSecurityPolicies.Basic256Sha256.SignatureUri,
            Signature = key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
        };
        RequireStatus(() => UaUserCertificateToken.Validate(new X509IdentityToken { CertificateData = bytes }, signature,
            UaRsaSecurityPolicies.Basic256Sha256, server, nonce, authentication), UaStatusCodes.BadIdentityTokenRejected);
        Assert.That(calls, Is.Zero);
        using var valid = Create(key, "simple");
        authentication = new UaUserCertificateAuthentication
        {
            CertificateValidator = Validator(valid, new CertificateClock(CertificateFixture.Now)),
            Validator = leaf => { calls++; return leaf.RawDataMemory.Span.SequenceEqual(valid.RawDataMemory.Span); }
        };
        var expiry = UaUserCertificateToken.Validate(new X509IdentityToken { CertificateData = valid.RawData }, signature,
            UaRsaSecurityPolicies.Basic256Sha256, server, nonce, authentication);
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(expiry, Is.EqualTo(valid.NotAfter.ToUniversalTime()));
    }

    /// <summary>
    /// 只更改独立的用途约束，受信和正确自签不能使 CA、无签名用途或仅服务器 EKU 变为用户身份。
    /// </summary>
    [TestCase("ca", TestName = "SelfSignedUser_RejectCa")]
    [TestCase("usage", TestName = "SelfSignedUser_RejectNoSigningUsage")]
    [TestCase("server", TestName = "SelfSignedUser_RejectServerOnlyEku")]
    public void TrustDoesNotOverrideUserCertificatePurpose(string shape)
    {
        using var key = RSA.Create(UaBasic256Sha256Parameters.MinAsymmetricKeyLength);
        using var certificate = Create(key, shape);
        var validator = Validator(certificate, new CertificateClock(CertificateFixture.Now));
        RequireStatus(() => validator.ValidateUserCertificate(certificate), UaStatusCodes.BadCertificateUseNotAllowed);
    }

    /// <summary>
    /// 由 BCL 独立产生完整自签名，形态参数仅控制当前测试所需的证书扩展。
    /// </summary>
    private static X509Certificate2 Create(RSA key, string shape)
    {
        var request = new CertificateRequest("CN=SelfSigned User", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(shape == "ca", false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(shape == "usage"
            ? X509KeyUsageFlags.KeyEncipherment : X509KeyUsageFlags.DigitalSignature, true));
        var purposes = new OidCollection { new Oid(shape == "server" ? UaCertificateOids.ServerAuthentication : UaCertificateOids.ClientAuthentication) };
        if (shape == "extra-purpose")
            purposes.Add(new Oid(UaCertificateOids.ServerAuthentication));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(purposes, false));
        if (shape == "ski")
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        if (shape == "other-ski")
        {
            var encoded = new AsnWriter(AsnEncodingRules.DER);
            encoded.WriteOctetString(new byte[SHA256.HashSizeInBytes]);
            request.CertificateExtensions.Add(new X509Extension(UaCertificateOids.SubjectKeyIdentifier, encoded.Encode(), false));
        }
        if (shape is "unknown" or "critical")
        {
            var encoded = new AsnWriter(AsnEncodingRules.DER);
            encoded.WriteNull();
            request.CertificateExtensions.Add(new X509Extension(UnknownExtensionOid, encoded.Encode(), shape == "critical"));
        }
        return request.CreateSelfSigned(CertificateFixture.Now.AddDays(-1), CertificateFixture.Now.AddDays(1));
    }

    /// <summary>
    /// 信任实例只保存当前叶的完整公开 DER，不使用本机证书存储或全局验证回调。
    /// </summary>
    private static UaCertificateValidator Validator(X509Certificate2 certificate, TimeProvider clock)
    {
        return new UaCertificateValidator(new UaCertificateValidationOptions { TrustedCertificates = new[] { certificate }, TimeProvider = clock });
    }

    /// <summary>
    /// 必须检出指定协议拒绝，不把密码 API、空引用或无异常误记为有效安全检查。
    /// </summary>
    private static void RequireStatus(Action operation, uint expected)
    {
        Assert.That(Assert.Throws<UaException>(operation)!.StatusCode, Is.EqualTo(expected));
    }
}
