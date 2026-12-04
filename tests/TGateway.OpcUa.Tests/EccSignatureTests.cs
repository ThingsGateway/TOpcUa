using System;
using System.Linq;
using System.Security.Cryptography;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 用独立BCL签名和摘要验证线上P1363与应用挑战，不以产品签名和产品验签相互证明正确。
/// </summary>
public sealed class EccSignatureTests
{
    /// <summary>
    /// 每个曲线族的OPN签名必须可由独立BCL验证，反向亦然；截断、DER和被改写内容均拒绝。
    /// </summary>
    [TestCase(UaSecurityPolicies.ECC_nistP256, TestName = "EccSignature_Nist256_Wire")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, TestName = "EccSignature_Nist384_Wire")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, TestName = "EccSignature_Brainpool256_Wire")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, TestName = "EccSignature_Brainpool384_Wire")]
    public void WireSignatureMatchesIndependentP1363AndRejectsMalformedProofs(string uri)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        using var key = ECDsa.Create(Curve(uri));
        using var verifier = ECDsa.Create(key.ExportParameters(false));
        var data = RandomNumberGenerator.GetBytes(701);
        var before = data.ToArray();
        var hash = Hash(uri);
        var signature = UaEccSignature.Sign(key, data, policy);
        Assert.That(signature.Length, Is.EqualTo(key.KeySize / 8 * 2));
        Assert.That(verifier.VerifyData(data, signature, hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), Is.True);
        var independent = key.SignData(data, hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Assert.That(UaEccSignature.Verify(verifier, data, independent, policy), Is.True);
        Assert.That(UaEccSignature.Verify(verifier, data, independent[..^1], policy), Is.False);
        Assert.That(UaEccSignature.Verify(verifier, data, independent.Concat(new byte[] { 0 }).ToArray(), policy), Is.False);
        var der = key.SignData(data, hash, DSASignatureFormat.Rfc3279DerSequence);
        Assert.That(UaEccSignature.Verify(verifier, data, der, policy), Is.False);
        Assert.That(UaEccSignature.Verify(verifier, data, new byte[independent.Length], policy), Is.False);
        independent[^1] ^= 1;
        Assert.That(UaEccSignature.Verify(verifier, data, independent, policy), Is.False);
        data[0] ^= 1;
        Assert.That(UaEccSignature.Verify(verifier, data, signature, policy), Is.False);
        data[0] ^= 1;
        Assert.That(data, Is.EqualTo(before));
        Assert.That(UaEccSignature.Verify(verifier, data, signature, policy), Is.True);
    }

    /// <summary>
    /// 应用证明签的是原证书字节与会话nonce的精确串联，算法身份、任一输入及签名格式变化都不能通过。
    /// </summary>
    [TestCase(UaSecurityPolicies.ECC_nistP256, TestName = "EccSignature_Nist256_Application")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, TestName = "EccSignature_Nist384_Application")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, TestName = "EccSignature_Brainpool256_Application")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, TestName = "EccSignature_Brainpool384_Application")]
    public void ApplicationProofMatchesIndependentConcatenationAndBindsAllInputs(string uri)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        using var key = ECDsa.Create(Curve(uri));
        using var verifier = ECDsa.Create(key.ExportParameters(false));
        var certificate = RandomNumberGenerator.GetBytes(613);
        var nonce = RandomNumberGenerator.GetBytes(32);
        var data = certificate.Concat(nonce).ToArray();
        var hash = Hash(uri);
        var expectedUri = hash == HashAlgorithmName.SHA384
            ? "http://www.w3.org/2001/04/xmldsig-more#ecdsa-sha384"
            : "http://www.w3.org/2001/04/xmldsig-more#ecdsa-sha256";
        var signed = UaEccSignature.SignApplication(key, certificate, nonce, policy);
        Assert.That(signed.Algorithm, Is.EqualTo(expectedUri));
        Assert.That(verifier.VerifyData(data, signed.Signature!, hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), Is.True);
        var independent = new SignatureData { Algorithm = expectedUri,
            Signature = key.SignData(data, hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation) };
        Assert.DoesNotThrow(() => UaEccSignature.VerifyApplication(verifier, independent, certificate, nonce, policy));
        var invalid = new[]
        {
            new SignatureData { Algorithm = "http://www.w3.org/2001/04/xmldsig-more#rsa-sha256", Signature = independent.Signature },
            new SignatureData { Algorithm = expectedUri },
            new SignatureData { Algorithm = expectedUri, Signature = independent.Signature![..^1] },
            new SignatureData { Algorithm = expectedUri, Signature = key.SignData(data, hash, DSASignatureFormat.Rfc3279DerSequence) }
        };
        foreach (var proof in invalid)
            Assert.That(Assert.Throws<UaException>(() => UaEccSignature.VerifyApplication(verifier, proof, certificate, nonce, policy))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
        Assert.That(Assert.Throws<UaException>(() => UaEccSignature.VerifyApplication(verifier, null, certificate, nonce, policy))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
        certificate[^1] ^= 1;
        Assert.That(Assert.Throws<UaException>(() => UaEccSignature.VerifyApplication(verifier, independent, certificate, nonce, policy))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
        certificate[^1] ^= 1;
        nonce[0] ^= 1;
        Assert.That(Assert.Throws<UaException>(() => UaEccSignature.VerifyApplication(verifier, independent, certificate, nonce, policy))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
        nonce[0] ^= 1;
        Assert.DoesNotThrow(() => UaEccSignature.VerifyApplication(verifier, independent, certificate, nonce, policy));
    }

    /// <summary>
    /// P256通道可用同族P384证书签名，线上长度跟随证书；更弱、跨族及无关曲线不放宽接受。
    /// </summary>
    [TestCase(UaSecurityPolicies.ECC_nistP256, UaSecurityPolicies.ECC_nistP384, true, TestName = "EccSignature_Nist256_Accepts384")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, UaSecurityPolicies.ECC_brainpoolP384r1, true, TestName = "EccSignature_Brainpool256_Accepts384")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, UaSecurityPolicies.ECC_nistP256, false, TestName = "EccSignature_Nist384_Rejects256")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, UaSecurityPolicies.ECC_brainpoolP256r1, false, TestName = "EccSignature_Brainpool384_Rejects256")]
    [TestCase(UaSecurityPolicies.ECC_nistP256, UaSecurityPolicies.ECC_brainpoolP256r1, false, TestName = "EccSignature_Nist_RejectsBrainpool")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, UaSecurityPolicies.ECC_nistP256, false, TestName = "EccSignature_Brainpool_RejectsNist")]
    public void SigningCertificateCurveIsCheckedSeparatelyFromAgreementCurve(string policyUri, string signerUri, bool accepted)
    {
        var policy = UaEccSecurityPolicies.Get(policyUri)!;
        using var key = ECDsa.Create(Curve(signerUri));
        var data = RandomNumberGenerator.GetBytes(53);
        var nonce = RandomNumberGenerator.GetBytes(32);
        if (accepted)
        {
            var signature = UaEccSignature.Sign(key, data, policy);
            Assert.That(signature.Length, Is.EqualTo(96));
            Assert.That(key.VerifyData(data, signature, Hash(policyUri), DSASignatureFormat.IeeeP1363FixedFieldConcatenation), Is.True);
            Assert.That(UaEccSignature.Verify(key, data, signature, policy), Is.True);
            var application = UaEccSignature.SignApplication(key, data, nonce, policy);
            Assert.That(application.Signature, Has.Length.EqualTo(96));
            Assert.DoesNotThrow(() => UaEccSignature.VerifyApplication(key, application, data, nonce, policy));
        }
        else
        {
            Assert.That(Assert.Throws<UaException>(() => UaEccSignature.Sign(key, data, policy))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadCertificateUseNotAllowed));
            var signature = key.SignData(data, Hash(policyUri), DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            Assert.That(Assert.Throws<UaException>(() => UaEccSignature.Verify(key, data, signature, policy))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadCertificateUseNotAllowed));
        }
    }

    /// <summary>
    /// 会话挑战上下界独立于ECDH公钥长度，非法证书或nonce在签名之前拒绝，最长合法挑战仍可验证。
    /// </summary>
    [TestCase(UaSecurityPolicies.ECC_nistP256, TestName = "EccSignature_Nist256_ChallengeBounds")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, TestName = "EccSignature_Nist384_ChallengeBounds")]
    public void ApplicationChallengeBoundsDoNotReuseTheChannelNonceLength(string uri)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        using var key = ECDsa.Create(Curve(uri));
        var certificate = RandomNumberGenerator.GetBytes(128);
        foreach (var nonce in new[] { Array.Empty<byte>(), RandomNumberGenerator.GetBytes(31), new byte[32], RandomNumberGenerator.GetBytes(1025) })
        {
            Assert.That(Assert.Throws<UaException>(() => UaEccSignature.SignApplication(key, certificate, nonce, policy))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadNonceInvalid));
            Assert.That(Assert.Throws<UaException>(() => UaEccSignature.VerifyApplication(key, null, certificate, nonce, policy))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadNonceInvalid));
        }
        var validNonce = RandomNumberGenerator.GetBytes(32);
        foreach (var invalidCertificate in new[] { Array.Empty<byte>(), new byte[UaCertificateChain.MaximumEncodedLength + 1] })
            Assert.That(Assert.Throws<UaException>(() => UaEccSignature.SignApplication(key, invalidCertificate, validNonce, policy))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadCertificateInvalid));
        var longest = RandomNumberGenerator.GetBytes(1024);
        var signature = UaEccSignature.SignApplication(key, certificate, longest, policy);
        Assert.DoesNotThrow(() => UaEccSignature.VerifyApplication(key, signature, certificate, longest, policy));
        using var unsupported = ECDsa.Create(ECCurve.NamedCurves.nistP521);
        Assert.That(Assert.Throws<UaException>(() => UaEccSignature.Sign(unsupported, certificate, policy))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadCertificateUseNotAllowed));
    }

    /// <summary>
    /// 验证器直接指定标准曲线，不从待测计划读取曲线作为期望。
    /// </summary>
    private static ECCurve Curve(string uri) => uri switch
    {
        UaSecurityPolicies.ECC_nistP256 => ECCurve.NamedCurves.nistP256,
        UaSecurityPolicies.ECC_nistP384 => ECCurve.NamedCurves.nistP384,
        UaSecurityPolicies.ECC_brainpoolP256r1 => ECCurve.NamedCurves.brainpoolP256r1,
        UaSecurityPolicies.ECC_brainpoolP384r1 => ECCurve.NamedCurves.brainpoolP384r1,
        _ => throw new ArgumentOutOfRangeException(nameof(uri))
    };

    /// <summary>
    /// 独立选择规范摘要，捕获计划误配为较弱算法或错误曲线族的回归。
    /// </summary>
    private static HashAlgorithmName Hash(string uri) => uri is UaSecurityPolicies.ECC_nistP384 or UaSecurityPolicies.ECC_brainpoolP384r1
        ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256;
}
