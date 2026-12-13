using System;
using System.Security.Cryptography;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 验证会话临时密钥的请求优先级、一次性交付以及拒绝或失败后的密钥状态。
/// </summary>
public sealed class EccSessionKeyTests
{
    /// <summary>
    /// 每组证书由独立签发者创建，不改全局信任。
    /// </summary>
    private CertificateFixture _issuer = null!;

    /// <summary>
    /// 固定合法证书时间，密钥轮换不依赖墙钟变化。
    /// </summary>
    private readonly TimeProvider _clock = new CertificateClock(CertificateFixture.Now);

    /// <summary>
    /// 创建本组使用的证书来源。
    /// </summary>
    [OneTimeSetUp]
    public void CreateIssuer() => _issuer = new CertificateFixture();

    /// <summary>
    /// 全部身份释放后关闭签发者。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseIssuer() => _issuer.Dispose();

    /// <summary>
    /// 请求只处理首个合法字符串，Create回显无关参数；后续重复策略不能生成或替换第二把密钥。
    /// </summary>
    [Test]
    public void FirstValidPolicyWinsAndOnlyCreateEchoesUnrelatedParameters()
    {
        using var certificate = _issuer.CreateEllipticApplication(ECCurve.NamedCurves.nistP256);
        using var identity = new UaApplicationIdentity(MessageSecurityMode.Sign, certificate, certificate.RawDataMemory,
            CertificateFixture.ApplicationUri, null, _clock, UaEccSecurityPolicies.ECC_nistP256);
        UaEphemeralSessionKey? current = null;
        try
        {
            var vendor = new Protocol.KeyValuePair
            {
                Key = new UaQualifiedName(1, UaEphemeralSessionKey.PolicyParameter),
                Value = new UaVariant(UaBuiltInType.String, "vendor")
            };
            var wrongType = new Protocol.KeyValuePair
            {
                Key = new UaQualifiedName(0, UaEphemeralSessionKey.PolicyParameter),
                Value = new UaVariant(UaBuiltInType.Int32, 1)
            };
            var header = Header(vendor, wrongType, Policy(UaSecurityPolicies.ECC_nistP256), Policy(UaSecurityPolicies.ECC_nistP384));
            var response = UaEphemeralSessionKey.Process(header, identity, ref current, true, false);
            var values = ((AdditionalParametersType)UaMessageEncoding.DecodeExtension(response)!).Parameters!;
            Assert.That(values, Has.Length.EqualTo(3));
            Assert.That(values[0].Key, Is.EqualTo(vendor.Key));
            Assert.That(values[0].Value.Value, Is.EqualTo("vendor"));
            Assert.That(values[1].Value.Value, Is.EqualTo(1));
            var first = UaEphemeralSessionKey.ReadResponse(response, UaEccSecurityPolicies.ECC_nistP256, certificate);
            Assert.That(first, Is.EqualTo(current!.Exchange.PublicKey.ToArray()));
            Assert.That(current.Policy.Uri, Is.EqualTo(UaSecurityPolicies.ECC_nistP256));
            Assert.That(UaEphemeralSessionKey.Process(Header(vendor, wrongType), identity, ref current, false, false), Is.EqualTo(default(UaExtensionObject)));
            Assert.That(current!.Exchange.PublicKey.ToArray(), Is.EqualTo(first));
        }
        finally
        {
            current?.Dispose();
        }
    }

    /// <summary>
    /// 被使用的私钥在策略拒绝后也立即退场，替代公钥只由下一次无策略请求的激活交付一次。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256, TestName = "EccSessionKey_UsedRejectedRsa")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, TestName = "EccSessionKey_UsedIncompatibleCurve")]
    public void UsedKeyIsReplacedEvenWhenRequestedPolicyIsRejected(string rejectedUri)
    {
        using var certificate = _issuer.CreateEllipticApplication(ECCurve.NamedCurves.nistP256);
        using var identity = new UaApplicationIdentity(MessageSecurityMode.Sign, certificate, certificate.RawDataMemory,
            CertificateFixture.ApplicationUri, null, _clock, UaEccSecurityPolicies.ECC_nistP256);
        UaEphemeralSessionKey? current = null;
        try
        {
            UaEphemeralSessionKey.Process(UaEphemeralSessionKey.Request(UaSecurityPolicies.ECC_nistP256), identity, ref current, true, false);
            var usedKey = current!;
            var original = usedKey.Exchange.PublicKey.ToArray();
            var rejection = UaEphemeralSessionKey.Process(UaEphemeralSessionKey.Request(rejectedUri), identity, ref current, false, true);
            var parameters = ((AdditionalParametersType)UaMessageEncoding.DecodeExtension(rejection)!).Parameters!;
            Assert.That(parameters, Has.Length.EqualTo(1));
            Assert.That(parameters[0].Value.Type, Is.EqualTo(UaBuiltInType.StatusCode));
            Assert.That(parameters[0].Value.Value, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
            Assert.That(current, Is.Not.SameAs(usedKey));
            Assert.That(current!.Exchange.PublicKey.ToArray(), Is.Not.EqualTo(original));
            using var peer = new UaEccKeyExchange(UaEccSecurityPolicies.ECC_nistP256);
            Assert.Throws<ObjectDisposedException>(() => usedKey.Exchange.DeriveSecretKey(peer.PublicKey.Span, new byte[32], false));
            var pending = current.Exchange.PublicKey.ToArray();
            var delivery = UaEphemeralSessionKey.Process(default, identity, ref current, false, false);
            Assert.That(UaEphemeralSessionKey.ReadResponse(delivery, UaEccSecurityPolicies.ECC_nistP256, certificate), Is.EqualTo(pending));
            Assert.That(UaEphemeralSessionKey.Process(default, identity, ref current, false, false), Is.EqualTo(default(UaExtensionObject)));
            Assert.That(current!.Exchange.PublicKey.ToArray(), Is.EqualTo(pending));
        }
        finally
        {
            current?.Dispose();
        }
    }

    /// <summary>
    /// 未使用密钥遭拒绝或解码失败时保持可用；有效后继轮换能继续签名并释放原来的私钥。
    /// </summary>
    [Test]
    public void RejectionAndMalformedHeaderPreserveUnusedKeyAndPermitLaterRotation()
    {
        using var certificate = _issuer.CreateEllipticApplication(ECCurve.NamedCurves.nistP256);
        using var identity = new UaApplicationIdentity(MessageSecurityMode.Sign, certificate, certificate.RawDataMemory,
            CertificateFixture.ApplicationUri, null, _clock, UaEccSecurityPolicies.ECC_nistP256);
        UaEphemeralSessionKey? current = null;
        try
        {
            UaEphemeralSessionKey.Process(UaEphemeralSessionKey.Request(UaSecurityPolicies.ECC_nistP256), identity, ref current, true, false);
            var original = current;
            UaEphemeralSessionKey.Process(UaEphemeralSessionKey.Request(UaSecurityPolicies.Basic256Sha256), identity, ref current, false, false);
            Assert.That(current, Is.SameAs(original));
            var malformed = new UaExtensionObject(new UaNodeId(new AdditionalParametersType().BinaryEncodingId),
                (byte)UaExtensionObjectEncodings.Binary, new byte[] { 1 });
            Assert.That(Assert.Throws<UaException>(() => UaEphemeralSessionKey.Process(malformed, identity, ref current, false, true))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadDecodingError));
            Assert.That(current, Is.SameAs(original));
            using var peer = new UaEccKeyExchange(UaEccSecurityPolicies.ECC_nistP256);
            var output = new byte[32];
            current!.Exchange.DeriveSecretKey(peer.PublicKey.Span, output, false);
            Assert.That(output, Is.Not.All.Zero);
            var rotated = UaEphemeralSessionKey.Process(default, identity, ref current, false, true);
            Assert.That(current, Is.Not.SameAs(original));
            Assert.That(UaEphemeralSessionKey.ReadResponse(rotated, UaEccSecurityPolicies.ECC_nistP256, certificate),
                Is.EqualTo(current!.Exchange.PublicKey.ToArray()));
            Assert.Throws<ObjectDisposedException>(() => original!.Exchange.DeriveSecretKey(peer.PublicKey.Span, output, false));
        }
        finally
        {
            current?.Dispose();
        }
    }

    /// <summary>
    /// 公钥回应必须唯一且有完整独立可验的签名，错误参数不能降级成未请求临时密钥。
    /// </summary>
    [TestCase("duplicate", TestName = "EccSessionKeyReject_DuplicateKey")]
    [TestCase("signature", TestName = "EccSessionKeyReject_BadSignature")]
    [TestCase("type", TestName = "EccSessionKeyReject_WrongVariant")]
    [TestCase("missing", TestName = "EccSessionKeyReject_Missing")]
    public void ClientRejectsInvalidKeyResponses(string fault)
    {
        using var certificate = _issuer.CreateEllipticApplication(ECCurve.NamedCurves.nistP256);
        using var identity = new UaApplicationIdentity(MessageSecurityMode.Sign, certificate, certificate.RawDataMemory,
            CertificateFixture.ApplicationUri, null, _clock, UaEccSecurityPolicies.ECC_nistP256);
        UaEphemeralSessionKey? current = null;
        try
        {
            var response = UaEphemeralSessionKey.Process(UaEphemeralSessionKey.Request(UaSecurityPolicies.ECC_nistP256), identity, ref current, true, false);
            var parameter = ((AdditionalParametersType)UaMessageEncoding.DecodeExtension(response)!).Parameters![0];
            if (fault == "signature")
            {
                var key = (EphemeralKeyType)UaMessageEncoding.DecodeExtension((UaExtensionObject)parameter.Value.Value!)!;
                key.Signature![0] ^= 1;
                parameter.Value = new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(key));
            }
            if (fault == "type") parameter.Value = new UaVariant(UaBuiltInType.String, "invalid");
            var invalid = fault == "duplicate" ? Header(parameter, parameter) : fault == "missing" ? default : Header(parameter);
            var exception = Assert.Throws<UaException>(() => UaEphemeralSessionKey.ReadResponse(invalid, UaEccSecurityPolicies.ECC_nistP256, certificate));
            Assert.That(exception!.StatusCode, Is.EqualTo(fault == "signature" ? UaStatusCodes.BadSecurityChecksFailed : UaStatusCodes.BadIdentityTokenInvalid));
            Assert.That(UaEphemeralSessionKey.ReadResponse(response, UaEccSecurityPolicies.ECC_nistP256, certificate),
                Is.EqualTo(current!.Exchange.PublicKey.ToArray()));
        }
        finally
        {
            current?.Dispose();
        }
    }

    /// <summary>
    /// 编码有序参数列表，支持重复和错误类型输入而不修改生产对象内部状态。
    /// </summary>
    private static UaExtensionObject Header(params Protocol.KeyValuePair[] values)
        => UaMessageEncoding.EncodeExtension(new AdditionalParametersType { Parameters = values });

    /// <summary>
    /// 生成规范命名空间零策略请求，厂商同名参数另行构造。
    /// </summary>
    private static Protocol.KeyValuePair Policy(string uri) => new()
    {
        Key = new UaQualifiedName(0, UaEphemeralSessionKey.PolicyParameter),
        Value = new UaVariant(UaBuiltInType.String, uri)
    };
}
