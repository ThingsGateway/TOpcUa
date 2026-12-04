using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 使用独立 BCL 的完整原文签名验证会话应用身份和随机数绑定，避免产品自回环假通过。
/// </summary>
public sealed class ApplicationSignatureTests
{
    /// <summary>
    /// 独立签发的真实身份用于证书字节和错误公钥分区。
    /// </summary>
    private CertificateFixture _fixture = null!;

    /// <summary>
    /// 只在测试类开始时生成三层链，测量外的随机证书不决定预期算法。
    /// </summary>
    [OneTimeSetUp]
    public void CreateCertificates()
    {
        _fixture = new CertificateFixture();
    }

    /// <summary>
    /// 释放测试类独占的密钥和证书。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseCertificates()
    {
        _fixture.Dispose();
    }

    /// <summary>
    /// 策略最小、中间和最大 RSA 尺寸均匹配独立完整原文 PKCS1/SHA256 签名。
    /// </summary>
    [TestCase(2048, TestName = "ApplicationSignature_Rsa2048")]
    [TestCase(3072, TestName = "ApplicationSignature_Rsa3072")]
    [TestCase(4096, TestName = "ApplicationSignature_Rsa4096")]
    public void SessionSignatureMatchesIndependentCertificateAndNonceBytes(int keySize)
    {
        using var certificate = _fixture.CreateApplication(keySize: keySize);
        using var key = certificate.GetRSAPrivateKey()!;
        using var publicKey = certificate.GetRSAPublicKey()!;
        var encoded = CertificateFixture.EncodeChain(_fixture.Application, _fixture.Issuer);
        var nonce = RandomNumberGenerator.GetBytes(64);
        var input = Concat(encoded, nonce);
        var expected = key.SignData(input, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var actual = UaApplicationSignature.Sign(key, encoded, nonce);
        Assert.That(actual.Algorithm, Is.EqualTo("http://www.w3.org/2001/04/xmldsig-more#rsa-sha256"));
        Assert.That(actual.Signature, Is.EqualTo(expected));
        Assert.That(publicKey.VerifyData(input, actual.Signature!, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Is.True);
        Assert.DoesNotThrow(() => UaApplicationSignature.Verify(publicKey, new SignatureData
        {
            Algorithm = "http://www.w3.org/2001/04/xmldsig-more#rsa-sha256",
            Signature = expected
        }, encoded, nonce));
        Assert.That(key.SignData(input, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Is.EqualTo(expected));
    }

    /// <summary>
    /// 证书、nonce、公钥、算法及签名每个输入都属于认证范围，拒绝后原始签名仍可验证。
    /// </summary>
    [TestCase(0, TestName = "ApplicationSignature_ChangedCertificate")]
    [TestCase(1, TestName = "ApplicationSignature_ChangedNonce")]
    [TestCase(2, TestName = "ApplicationSignature_WrongPublicKey")]
    [TestCase(3, TestName = "ApplicationSignature_WrongAlgorithm")]
    [TestCase(4, TestName = "ApplicationSignature_MissingSignature")]
    [TestCase(5, TestName = "ApplicationSignature_TruncatedSignature")]
    [TestCase(6, TestName = "ApplicationSignature_TamperedSignature")]
    public void SessionSignatureAuthenticatesEveryIdentityInputAndRecovers(int condition)
    {
        using var key = _fixture.Application.GetRSAPrivateKey()!;
        using var verifier = _fixture.Application.GetRSAPublicKey()!;
        using var other = _fixture.Root.GetRSAPublicKey()!;
        var encoded = _fixture.Application.RawData;
        var nonce = RandomNumberGenerator.GetBytes(32);
        var signature = key.SignData(Concat(encoded, nonce), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var data = new SignatureData { Algorithm = "http://www.w3.org/2001/04/xmldsig-more#rsa-sha256", Signature = (byte[])signature.Clone() };
        var changedCertificate = (byte[])encoded.Clone();
        var changedNonce = (byte[])nonce.Clone();
        if (condition == 0)
        {
            changedCertificate[^1] ^= 1;
        }
        else if (condition == 1)
        {
            changedNonce[^1] ^= 1;
        }
        else if (condition == 3)
        {
            data.Algorithm = "urn:other:signature";
        }
        else if (condition == 4)
        {
            data.Signature = null;
        }
        else if (condition == 5)
        {
            data.Signature = data.Signature![..^1];
        }
        else if (condition == 6)
        {
            data.Signature![^1] ^= 1;
        }
        RequireStatus(() => UaApplicationSignature.Verify(condition == 2 ? other : verifier, data, changedCertificate, changedNonce),
            UaStatusCodes.BadApplicationSignatureInvalid);
        Assert.DoesNotThrow(() => UaApplicationSignature.Verify(verifier, new SignatureData
        {
            Algorithm = "http://www.w3.org/2001/04/xmldsig-more#rsa-sha256",
            Signature = signature
        }, encoded, nonce));
    }

    /// <summary>
    /// 随机数长度的两端和相邻错误有精确断言，最小长度不要求固定等于最大允许长度。
    /// </summary>
    [TestCase(0, false, TestName = "ApplicationNonce_Empty")]
    [TestCase(31, false, TestName = "ApplicationNonce_BelowMinimum")]
    [TestCase(32, true, TestName = "ApplicationNonce_AtMinimum")]
    [TestCase(1024, true, TestName = "ApplicationNonce_AtMaximum")]
    [TestCase(1025, false, TestName = "ApplicationNonce_AboveMaximum")]
    public void ApplicationNonceLengthUsesBothExactBoundaries(int length, bool accepted)
    {
        var nonce = new byte[length];
        if (length > 0)
        {
            nonce[0] = 1;
        }
        if (accepted)
        {
            Assert.DoesNotThrow(() => UaApplicationSignature.ValidateNonce(nonce));
        }
        else
        {
            RequireStatus(() => UaApplicationSignature.ValidateNonce(nonce), UaStatusCodes.BadNonceInvalid);
        }
    }

    /// <summary>
    /// 全零与上一轮重用被拒绝，独立副本同样重用，改变长度或字节可作为新输入。
    /// </summary>
    [Test]
    public void ApplicationNonceRejectsZeroAndReuseWithoutMutatingBorrowedInputs()
    {
        var nonce = RandomNumberGenerator.GetBytes(32);
        var saved = (byte[])nonce.Clone();
        RequireStatus(() => UaApplicationSignature.ValidateNonce(new byte[32]), UaStatusCodes.BadNonceInvalid);
        RequireStatus(() => UaApplicationSignature.ValidateNonce(nonce, saved), UaStatusCodes.BadNonceInvalid);
        var changed = (byte[])nonce.Clone();
        changed[^1] ^= 1;
        Assert.DoesNotThrow(() => UaApplicationSignature.ValidateNonce(changed, saved));
        var longer = Concat(nonce, new byte[] { 1 });
        Assert.DoesNotThrow(() => UaApplicationSignature.ValidateNonce(longer, saved));
        Assert.That(nonce, Is.EqualTo(saved));
    }

    /// <summary>
    /// 实际 Sign 和 Verify 都检查随机数，不能把长度助手测试当成调用链已经验证。
    /// </summary>
    [Test]
    public void BothSignatureDirectionsRejectInvalidNonceAndWeakKeys()
    {
        using var key = _fixture.Application.GetRSAPrivateKey()!;
        using var weak = RSA.Create(1024);
        var certificate = _fixture.Application.RawData;
        var nonce = RandomNumberGenerator.GetBytes(32);
        var signature = UaApplicationSignature.Sign(key, certificate, nonce);
        RequireStatus(() => UaApplicationSignature.Sign(key, certificate, new byte[31]), UaStatusCodes.BadNonceInvalid);
        RequireStatus(() => UaApplicationSignature.Verify(key, signature, certificate, new byte[31]), UaStatusCodes.BadNonceInvalid);
        RequireStatus(() => UaApplicationSignature.Sign(weak, certificate, nonce), UaStatusCodes.BadCertificateUseNotAllowed);
        RequireStatus(() => UaApplicationSignature.Verify(weak, signature, certificate, nonce), UaStatusCodes.BadCertificateUseNotAllowed);
        Assert.DoesNotThrow(() => UaApplicationSignature.Verify(key, signature, certificate, nonce));
    }

    /// <summary>
    /// 会话签名要求非空且有界的精确证书输入，不为超大内容创建串联数组。
    /// </summary>
    [TestCase(false, TestName = "ApplicationSignature_EmptyCertificate")]
    [TestCase(true, TestName = "ApplicationSignature_OversizedCertificate")]
    public void BothSignatureDirectionsRequireBoundedCertificateBytes(bool oversized)
    {
        using var key = _fixture.Application.GetRSAPrivateKey()!;
        var nonce = RandomNumberGenerator.GetBytes(32);
        var invalid = oversized ? new byte[UaCertificateChain.MaximumEncodedLength + 1] : Array.Empty<byte>();
        var signature = UaApplicationSignature.Sign(key, _fixture.Application.RawData, nonce);
        RequireStatus(() => UaApplicationSignature.Sign(key, invalid, nonce), UaStatusCodes.BadCertificateInvalid);
        RequireStatus(() => UaApplicationSignature.Verify(key, signature, invalid, nonce), UaStatusCodes.BadCertificateInvalid);
    }

    /// <summary>
    /// 独立参考实现显式拼接原文，与产品的分段摘要路径相互验证。
    /// </summary>
    private static byte[] Concat(byte[] certificate, byte[] nonce)
    {
        var result = new byte[certificate.Length + nonce.Length];
        certificate.CopyTo(result, 0);
        nonce.CopyTo(result, certificate.Length);
        return result;
    }

    /// <summary>
    /// 每个安全拒绝检查精确状态，不能只断言任意异常。
    /// </summary>
    private static void RequireStatus(Action action, uint expected)
    {
        var exception = Assert.Throws<UaException>(action);
        Assert.That(exception!.StatusCode, Is.EqualTo(expected));
    }
}
