using System;
using System.Buffers;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 验证线上拼接证书链的完整解析、临时签发者来源及资源所有权。
/// </summary>
public sealed class CertificateChainTests
{
    /// <summary>
    /// 测试类只创建一次真实三层签发身份，不修改借用证书。
    /// </summary>
    private CertificateFixture _fixture = null!;

    /// <summary>
    /// 为真实信任与签名检查创建独立 BCL 身份。
    /// </summary>
    [OneTimeSetUp]
    public void CreateCertificates()
    {
        _fixture = new CertificateFixture();
    }

    /// <summary>
    /// 释放本测试类拥有的证书与私钥，不触及系统存储。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseCertificates()
    {
        _fixture.Dispose();
    }

    /// <summary>
    /// 初次 OPN 只接受唯一 SAN 应用 URI，缺失、重复或多个身份不能由顺序决定。
    /// </summary>
    [TestCase(0, true, TestName = "CertificateChain_UniqueApplicationUri")]
    [TestCase(1, false, TestName = "CertificateChain_MissingApplicationUri")]
    [TestCase(2, false, TestName = "CertificateChain_DuplicateApplicationUri")]
    [TestCase(3, false, TestName = "CertificateChain_AmbiguousApplicationUri")]
    public void InitialHandshakeRequiresExactlyOneApplicationUri(int input, bool accepted)
    {
        using var certificate = _fixture.CreateApplication(uri: input == 1 ? null : CertificateFixture.ApplicationUri,
            additionalUris: input < 2 ? null : new[] { input == 2 ? CertificateFixture.ApplicationUri : "urn:other:application" });
        using var chain = UaCertificateChain.Read(CertificateFixture.EncodeChain(certificate, _fixture.Issuer));
        if (accepted)
            Assert.That(chain.ReadApplicationUri(), Is.EqualTo(CertificateFixture.ApplicationUri));
        else
            RequireStatus(() => chain.ReadApplicationUri(), UaStatusCodes.BadCertificateUriInvalid);
    }

    /// <summary>
    /// 附带中间和可选根只补齐当前调用的建链，后续裸叶仍不能借用前一次临时来源。
    /// </summary>
    [TestCase(false, TestName = "CertificateChain_LeafAndIntermediate")]
    [TestCase(true, TestName = "CertificateChain_LeafIntermediateAndRoot")]
    public void PresentedIssuersDoNotBecomePersistentValidationInputs(bool includeRoot)
    {
        var validator = CreateValidator();
        RequireStatus(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateChainIncomplete);
        var encoded = includeRoot ? CertificateFixture.EncodeChain(_fixture.Application, _fixture.Issuer, _fixture.Root)
            : CertificateFixture.EncodeChain(_fixture.Application, _fixture.Issuer);
        Assert.DoesNotThrow(() => validator.ValidateChain(encoded, CertificateFixture.ApplicationUri, CertificateFixture.HostName));
        RequireStatus(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateChainIncomplete);
    }

    /// <summary>
    /// 线上附带根不能自授信任，单独受信叶也仍依赖完整签发链及撤销来源。
    /// </summary>
    [Test]
    public void PresentedRootsCannotGrantTrustAndDirectLeafTrustCannotOmitIssuers()
    {
        var encoded = CertificateFixture.EncodeChain(_fixture.Application, _fixture.Issuer, _fixture.Root);
        var untrusted = CreateValidator(trusted: false);
        RequireStatus(() => untrusted.ValidateChain(encoded, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateUntrusted);
        var options = _fixture.Options();
        var direct = new UaCertificateValidator(new UaCertificateValidationOptions
        {
            TrustedCertificates = new[] { _fixture.Application },
            RevocationLists = options.RevocationLists,
            TimeProvider = options.TimeProvider
        });
        Assert.DoesNotThrow(() => direct.ValidateChain(encoded, CertificateFixture.ApplicationUri));
        RequireStatus(() => direct.ValidateChain(_fixture.Application.RawData, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateChainIncomplete);
    }

    /// <summary>
    /// 错误 DER、重复、错序和预算输入均精确拒绝，后续完整链仍可成功。
    /// </summary>
    [TestCase(0, TestName = "CertificateChain_Empty")]
    [TestCase(1, TestName = "CertificateChain_TruncatedLeaf")]
    [TestCase(2, TestName = "CertificateChain_TruncatedIssuer")]
    [TestCase(3, TestName = "CertificateChain_TrailingNonCertificate")]
    [TestCase(4, TestName = "CertificateChain_Duplicate")]
    [TestCase(5, TestName = "CertificateChain_WrongOrder")]
    [TestCase(6, TestName = "CertificateChain_NonCertificateSequence")]
    [TestCase(7, TestName = "CertificateChain_TotalByteLimit")]
    public void MalformedChainIsRejectedWithoutChangingTheTrustSnapshot(int condition)
    {
        var complete = CertificateFixture.EncodeChain(_fixture.Application, _fixture.Issuer, _fixture.Root);
        byte[] invalid;
        if (condition == 0)
        {
            invalid = Array.Empty<byte>();
        }
        else if (condition is 1 or 2)
        {
            invalid = condition == 1 ? _fixture.Application.RawData[..^1] : complete[..^1];
        }
        else if (condition == 3)
        {
            var tail = new AsnWriter(AsnEncodingRules.DER);
            tail.WriteNull();
            invalid = new byte[complete.Length + tail.GetEncodedLength()];
            complete.CopyTo(invalid, 0);
            tail.Encode(invalid.AsSpan(complete.Length));
        }
        else if (condition == 4)
        {
            invalid = CertificateFixture.EncodeChain(_fixture.Application, _fixture.Issuer, _fixture.Issuer);
        }
        else if (condition == 5)
        {
            invalid = CertificateFixture.EncodeChain(_fixture.Application, _fixture.Root, _fixture.Issuer);
        }
        else if (condition == 6)
        {
            var writer = new AsnWriter(AsnEncodingRules.DER);
            writer.PushSequence();
            writer.PopSequence();
            invalid = writer.Encode();
        }
        else
        {
            invalid = new byte[UaCertificateChain.MaximumEncodedLength + 1];
        }
        var validator = CreateValidator();
        RequireStatus(() => validator.ValidateChain(invalid, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateInvalid);
        Assert.DoesNotThrow(() => validator.ValidateChain(complete, CertificateFixture.ApplicationUri));
    }

    /// <summary>
    /// 解析层的精确层数预算包含叶；构造同名独立序列号证书仅验证解析预算，不赋予链信任。
    /// </summary>
    [Test]
    public void ChainMemberLimitIncludesTheFirstApplicationCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Parser Budget", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var buffer = new ArrayBufferWriter<byte>();
        for (var index = 0; index < UaCertificateChain.MaximumCertificates; index++)
        {
            using var certificate = request.CreateSelfSigned(CertificateFixture.Now.AddDays(-1), CertificateFixture.Now.AddDays(1));
            buffer.Write(certificate.RawDataMemory.Span);
        }
        using var parsed = UaCertificateChain.Read(buffer.WrittenMemory);
        Assert.That(parsed.Issuers.Length, Is.EqualTo(UaCertificateChain.MaximumCertificates - 1));
        using var excess = request.CreateSelfSigned(CertificateFixture.Now.AddDays(-1), CertificateFixture.Now.AddDays(1));
        buffer.Write(excess.RawDataMemory.Span);
        RequireStatus(() => UaCertificateChain.Read(buffer.WrittenMemory).Dispose(), UaStatusCodes.BadCertificateInvalid);
    }

    /// <summary>
    /// 线上字节快照与加载句柄均由解析结果拥有，释放后不能关闭夹具或改变已复制身份。
    /// </summary>
    [Test]
    public void ParsedChainOwnsItsBytesAndHandlesWithoutTakingTheSourceCertificates()
    {
        var encoded = CertificateFixture.EncodeChain(_fixture.Application, _fixture.Issuer, _fixture.Root);
        var original = (byte[])encoded.Clone();
        var parsed = UaCertificateChain.Read(encoded);
        var certificate = parsed.Certificate;
        var issuer = parsed.Issuers[0];
        try
        {
            Array.Fill(encoded, byte.MaxValue);
            Assert.That(parsed.Encoded.Span.SequenceEqual(original), Is.True);
            Assert.That(certificate.RawDataMemory.Span.SequenceEqual(_fixture.Application.RawDataMemory.Span), Is.True);
            Assert.That(issuer.RawDataMemory.Span.SequenceEqual(_fixture.Issuer.RawDataMemory.Span), Is.True);
        }
        finally
        {
            parsed.Dispose();
        }
        Assert.That(certificate.Handle, Is.EqualTo(IntPtr.Zero));
        Assert.That(issuer.Handle, Is.EqualTo(IntPtr.Zero));
        Assert.That(_fixture.Application.Handle, Is.Not.EqualTo(IntPtr.Zero));
        Assert.That(_fixture.Application.HasPrivateKey, Is.True);
        Assert.DoesNotThrow(() => new UaCertificateValidator(_fixture.Options()).Validate(_fixture.Application, CertificateFixture.ApplicationUri));
    }

    /// <summary>
    /// 只有根在显式信任中，中间必须来自当前输入，CRL 与固定时间独立提供。
    /// </summary>
    private UaCertificateValidator CreateValidator(bool trusted = true)
    {
        var options = _fixture.Options();
        return new UaCertificateValidator(new UaCertificateValidationOptions
        {
            TrustedCertificates = trusted ? new[] { _fixture.Root } : Array.Empty<X509Certificate2>(),
            RevocationLists = options.RevocationLists,
            TimeProvider = options.TimeProvider
        });
    }

    /// <summary>
    /// 精确协议状态避免把错误解析路径或信任来源混为一般异常。
    /// </summary>
    private static void RequireStatus(Action action, uint status)
    {
        var exception = Assert.Throws<UaException>(action);
        Assert.That(exception!.StatusCode, Is.EqualTo(status));
    }
}
