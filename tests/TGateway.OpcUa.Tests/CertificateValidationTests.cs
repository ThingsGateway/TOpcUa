using System;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 独立签名证书验证离线信任链、应用身份、用途、撤销状态及实例所有权。
/// </summary>
public sealed class CertificateValidationTests
{
    /// <summary>
    /// 当前测试类独占的真实三层链，测试不修改借用证书或密钥。
    /// </summary>
    private CertificateFixture _fixture = null!;

    /// <summary>
    /// 只生成一次角色身份，避免每个边界重复执行无关 RSA 密钥生成。
    /// </summary>
    [OneTimeSetUp]
    public void CreateCertificates()
    {
        _fixture = new CertificateFixture();
    }

    /// <summary>
    /// 释放测试类拥有的身份，不写系统信任库。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseCertificates()
    {
        _fixture.Dispose();
    }

    /// <summary>
    /// DNS 大小写、IPv4、IPv6 与客户端角色均须通过真实链，不假设名称等于 CN。
    /// </summary>
    [TestCase(null, TestName = "CertificateTrust_Client")]
    [TestCase(CertificateFixture.HostName, TestName = "CertificateTrust_ServerDns")]
    [TestCase("UA.EXAMPLE.TEST", TestName = "CertificateTrust_ServerDnsCase")]
    [TestCase("127.0.0.1", TestName = "CertificateTrust_ServerIpv4")]
    [TestCase("::1", TestName = "CertificateTrust_ServerIpv6")]
    public void TrustedRootValidatesTheExactApplicationRoleAndSan(string? host)
    {
        var validator = new UaCertificateValidator(_fixture.Options());
        Assert.DoesNotThrow(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri, host));
    }

    /// <summary>
    /// 显式签发者不授予信任，一个拒绝实例不污染另一个受信实例。
    /// </summary>
    [Test]
    public void IssuerSnapshotDoesNotGrantTrust()
    {
        var validator = new UaCertificateValidator(_fixture.Options(trusted: false));
        RequireStatus(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateUntrusted);
        Assert.DoesNotThrow(() => new UaCertificateValidator(_fixture.Options()).Validate(_fixture.Application, CertificateFixture.ApplicationUri));
        RequireStatus(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateUntrusted);
    }

    /// <summary>
    /// 直接信任叶仍检查完整链和撤销；缺失签发者不得变成无条件接受。
    /// </summary>
    [Test]
    public void DirectLeafTrustStillRequiresACompleteAuthenticatedChain()
    {
        var options = _fixture.Options();
        options.TrustedCertificates[0] = _fixture.Application;
        Assert.DoesNotThrow(() => new UaCertificateValidator(options).Validate(_fixture.Application, CertificateFixture.ApplicationUri));
        var incomplete = new UaCertificateValidator(new UaCertificateValidationOptions
        {
            TrustedCertificates = new[] { _fixture.Application },
            TimeProvider = new CertificateClock(CertificateFixture.Now)
        });
        RequireStatus(() => incomplete.Validate(_fixture.Application, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateChainIncomplete);
        var revoked = _fixture.Options();
        revoked.TrustedCertificates[0] = _fixture.Application;
        revoked.RevocationLists[0] = CertificateFixture.CreateCrl(_fixture.Issuer, _fixture.Application);
        RequireStatus(() => new UaCertificateValidator(revoked).Validate(_fixture.Application, CertificateFixture.ApplicationUri),
            UaStatusCodes.BadCertificateRevoked);
    }

    /// <summary>
    /// 受信自签应用仍验证真实自签名，不要求不存在的上级 CRL。
    /// </summary>
    [Test]
    public void TrustedSelfSignedApplicationRequiresItsRealSignature()
    {
        using var certificate = _fixture.CreateApplication(selfSigned: true);
        var validator = new UaCertificateValidator(new UaCertificateValidationOptions
        {
            TrustedCertificates = new[] { certificate },
            TimeProvider = new CertificateClock(CertificateFixture.Now)
        });
        Assert.DoesNotThrow(() => validator.Validate(certificate, CertificateFixture.ApplicationUri));
        var broken = certificate.RawData;
        broken[^1] ^= 1;
        using var tampered = X509CertificateLoader.LoadCertificate(broken);
        var invalid = new UaCertificateValidator(new UaCertificateValidationOptions
        {
            TrustedCertificates = new[] { tampered },
            TimeProvider = new CertificateClock(CertificateFixture.Now)
        });
        RequireStatus(() => invalid.Validate(tampered, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateInvalid);
    }

    /// <summary>
    /// 生效与失效前后各一秒及精确端点，直接信任仍不能绕过时间校验。
    /// </summary>
    [TestCase(-86401, false, TestName = "CertificateTime_BeforeNotBefore")]
    [TestCase(-86400, true, TestName = "CertificateTime_AtNotBefore")]
    [TestCase(86400, true, TestName = "CertificateTime_AtNotAfter")]
    [TestCase(86401, false, TestName = "CertificateTime_AfterNotAfter")]
    public void CertificateValidityIncludesBothExactEndpoints(int offset, bool accepted)
    {
        var options = _fixture.Options(now: CertificateFixture.Now.AddSeconds(offset), revocation: false);
        options.TrustedCertificates[0] = _fixture.Application;
        var validator = new UaCertificateValidator(options);
        if (accepted)
        {
            Assert.DoesNotThrow(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri));
        }
        else
        {
            RequireStatus(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateTimeInvalid);
        }
    }

    /// <summary>
    /// URI 使用精确大小写身份，缺失或其它合法 URI 都不能由 CN 代替。
    /// </summary>
    [TestCase(null, TestName = "CertificateUri_MissingSanUri")]
    [TestCase("urn:tgateway:certificate:other", TestName = "CertificateUri_DifferentApplication")]
    [TestCase("urn:tgateway:certificate:APPLICATION", TestName = "CertificateUri_CaseDiffers")]
    public void ApplicationUriMustMatchTheSanExactly(string? uri)
    {
        using var certificate = _fixture.CreateApplication(uri: uri);
        var validator = new UaCertificateValidator(_fixture.Options());
        RequireStatus(() => validator.Validate(certificate, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateUriInvalid);
        Assert.DoesNotThrow(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri));
    }

    /// <summary>
    /// 主机只取 SAN，拒绝错误 DNS/IP 和仅在 CN 出现的名称。
    /// </summary>
    [TestCase("other.example.test", true, TestName = "CertificateHost_WrongDns")]
    [TestCase("127.0.0.2", true, TestName = "CertificateHost_WrongIp")]
    [TestCase(CertificateFixture.HostName, false, TestName = "CertificateHost_CommonNameOnly")]
    public void EndpointHostCannotFallBackToTheSubject(string host, bool hasDnsSan)
    {
        using var certificate = _fixture.CreateApplication(host: hasDnsSan ? CertificateFixture.HostName : null);
        var validator = new UaCertificateValidator(_fixture.Options());
        RequireStatus(() => validator.Validate(certificate, CertificateFixture.ApplicationUri, host), UaStatusCodes.BadCertificateHostNameInvalid);
    }

    /// <summary>
    /// 错误签名/封装用途、角色和 CA 身份即使已受信也必须拒绝。
    /// </summary>
    [TestCase(X509KeyUsageFlags.DigitalSignature, true, true, false, false, TestName = "CertificateUsage_MissingEncipherment")]
    [TestCase(X509KeyUsageFlags.KeyEncipherment, true, true, false, false, TestName = "CertificateUsage_MissingSignature")]
    [TestCase(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true, false, false, true, TestName = "CertificateUsage_MissingServerRole")]
    [TestCase(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false, true, false, false, TestName = "CertificateUsage_MissingClientRole")]
    [TestCase(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true, true, true, false, TestName = "CertificateUsage_LeafIsCa")]
    public void TrustedApplicationStillRequiresTheCorrectUsage(X509KeyUsageFlags usage, bool client, bool server, bool authority, bool serverRole)
    {
        using var certificate = _fixture.CreateApplication(usage: usage, client: client, server: server, authority: authority);
        var options = _fixture.Options();
        options.TrustedCertificates[0] = certificate;
        RequireStatus(() => new UaCertificateValidator(options).Validate(certificate, CertificateFixture.ApplicationUri,
            serverRole ? CertificateFixture.HostName : null), UaStatusCodes.BadCertificateUseNotAllowed);
    }

    /// <summary>
    /// 已失效签发者返回独立状态，不能误报为应用叶失效。
    /// </summary>
    [Test]
    public void IssuerValidityIsCheckedIndependently()
    {
        using var issuer = CertificateFixture.CreateAuthority(_fixture.Root, "CN=Expired Issuer", notAfter: CertificateFixture.Now.AddSeconds(-1));
        using var application = _fixture.CreateApplication(issuer: issuer);
        var options = _fixture.Options(revocation: false);
        options.IssuerCertificates[0] = issuer;
        RequireStatus(() => new UaCertificateValidator(options).Validate(application, CertificateFixture.ApplicationUri),
            UaStatusCodes.BadCertificateIssuerTimeInvalid);
    }

    /// <summary>
    /// 真实签名的错误 CA/签发用途必须被产品拒绝，不能借夹具预检形成假通过。
    /// </summary>
    [TestCase(false, TestName = "CertificateIssuer_NotCa")]
    [TestCase(true, TestName = "CertificateIssuer_MissingCertificateSigning")]
    public void IssuerMustPermitCertificateSigning(bool authority)
    {
        using var issuer = CertificateFixture.CreateAuthority(_fixture.Root, "CN=Invalid Issuer", authority, X509KeyUsageFlags.CrlSign);
        using var application = _fixture.CreateApplication(issuer: issuer);
        var options = _fixture.Options(revocation: false);
        options.IssuerCertificates[0] = issuer;
        RequireStatus(() => new UaCertificateValidator(options).Validate(application, CertificateFixture.ApplicationUri),
            UaStatusCodes.BadCertificateIssuerUseNotAllowed);
    }

    /// <summary>
    /// CA 的扩展用途约束同样限制应用角色，叶同时声明两种用途不能越过中间 CA。
    /// </summary>
    [Test]
    public void IssuerExtendedUsageConstrainsTheApplicationRole()
    {
        using var issuer = CertificateFixture.CreateAuthority(_fixture.Root, "CN=Client Only Issuer", purpose: UaCertificateOids.ClientAuthentication);
        using var application = _fixture.CreateApplication(issuer: issuer);
        var options = _fixture.Options(revocation: false);
        options.IssuerCertificates[0] = issuer;
        var validator = new UaCertificateValidator(options);
        Assert.DoesNotThrow(() => validator.Validate(application, CertificateFixture.ApplicationUri));
        RequireStatus(() => validator.Validate(application, CertificateFixture.ApplicationUri, CertificateFixture.HostName),
            UaStatusCodes.BadCertificateIssuerUseNotAllowed);
    }

    /// <summary>
    /// 本地配置必须真正执行私钥签名及公钥验证，纯公开证书和弱 RSA 都不能用于启动。
    /// </summary>
    [Test]
    public void LocalIdentityRequiresAnAvailablePolicyCompliantPrivateKey()
    {
        var clock = new CertificateClock(CertificateFixture.Now);
        Assert.DoesNotThrow(() => UaCertificateValidator.ValidateLocalCertificate(_fixture.Application, CertificateFixture.ApplicationUri,
            CertificateFixture.HostName, clock));
        using var publicOnly = X509CertificateLoader.LoadCertificate(_fixture.Application.RawData);
        RequireStatus(() => UaCertificateValidator.ValidateLocalCertificate(publicOnly, CertificateFixture.ApplicationUri, timeProvider: clock),
            UaStatusCodes.BadCertificateInvalid);
        using var weak = _fixture.CreateApplication(keySize: 1024);
        RequireStatus(() => UaCertificateValidator.ValidateLocalCertificate(weak, CertificateFixture.ApplicationUri, timeProvider: clock),
            UaStatusCodes.BadCertificateUseNotAllowed);
        using var key = _fixture.Application.GetRSAPrivateKey()!;
        var signature = key.SignData("still-owned"u8, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var verifier = _fixture.Application.GetRSAPublicKey()!;
        Assert.That(verifier.VerifyData("still-owned"u8, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Is.True);
    }

    /// <summary>
    /// 每份链成员都验证真实签名，包括平台可能省略自签名检查的信任根。
    /// </summary>
    [TestCase(0, TestName = "CertificateSignature_TamperedLeaf")]
    [TestCase(1, TestName = "CertificateSignature_TamperedIssuer")]
    [TestCase(2, TestName = "CertificateSignature_TamperedTrustedRoot")]
    public void TamperedChainSignaturesCannotBecomeTrusted(int position)
    {
        var original = position == 0 ? _fixture.Application : position == 1 ? _fixture.Issuer : _fixture.Root;
        var encoded = original.RawData;
        encoded[^1] ^= 1;
        using var certificate = X509CertificateLoader.LoadCertificate(encoded);
        var options = _fixture.Options(revocation: false);
        if (position == 1)
        {
            options.IssuerCertificates[0] = certificate;
        }
        else if (position == 2)
        {
            options.TrustedCertificates[0] = certificate;
            options.IssuerCertificates[1] = certificate;
        }
        RequireStatus(() => new UaCertificateValidator(options).Validate(position == 0 ? certificate : _fixture.Application,
            CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateInvalid);
    }

    /// <summary>
    /// 叶与中间 CA 分别有准确的撤销/未知状态，不把缺失列表当成未撤销。
    /// </summary>
    [TestCase(false, false, TestName = "CertificateRevocation_LeafRevoked")]
    [TestCase(true, false, TestName = "CertificateRevocation_IssuerRevoked")]
    [TestCase(false, true, TestName = "CertificateRevocation_LeafUnknown")]
    [TestCase(true, true, TestName = "CertificateRevocation_IssuerUnknown")]
    public void RevocationAndUnknownStatusesRemainDistinct(bool issuer, bool missing)
    {
        var options = _fixture.Options();
        var index = issuer ? 1 : 0;
        options.RevocationLists[index] = missing ? options.RevocationLists[1 - index]
            : CertificateFixture.CreateCrl(issuer ? _fixture.Root : _fixture.Issuer, issuer ? _fixture.Issuer : _fixture.Application);
        var expected = missing
            ? issuer ? UaStatusCodes.BadCertificateIssuerRevocationUnknown : UaStatusCodes.BadCertificateRevocationUnknown
            : issuer ? UaStatusCodes.BadCertificateIssuerRevoked : UaStatusCodes.BadCertificateRevoked;
        RequireStatus(() => new UaCertificateValidator(options).Validate(_fixture.Application, CertificateFixture.ApplicationUri), expected);
    }

    /// <summary>
    /// 未生效、到期和签名损坏的列表不能提供任何未撤销证明。
    /// </summary>
    [TestCase(0, TestName = "CertificateCrl_Future")]
    [TestCase(1, TestName = "CertificateCrl_AtNextUpdate")]
    [TestCase(2, TestName = "CertificateCrl_Expired")]
    [TestCase(3, TestName = "CertificateCrl_InvalidSignature")]
    public void CrlAuthenticationAndFreshnessAreRequired(int condition)
    {
        var options = _fixture.Options();
        var crl = condition switch
        {
            0 => CertificateFixture.CreateCrl(_fixture.Issuer, thisUpdate: CertificateFixture.Now.AddSeconds(1)),
            1 => CertificateFixture.CreateCrl(_fixture.Issuer, nextUpdate: CertificateFixture.Now),
            2 => CertificateFixture.CreateCrl(_fixture.Issuer, nextUpdate: CertificateFixture.Now.AddSeconds(-1)),
            _ => CertificateFixture.CreateCrl(_fixture.Issuer)
        };
        if (condition == 3)
        {
            crl[^1] ^= 1;
        }
        options.RevocationLists[0] = crl;
        RequireStatus(() => new UaCertificateValidator(options).Validate(_fixture.Application, CertificateFixture.ApplicationUri),
            UaStatusCodes.BadCertificateRevocationUnknown);
    }

    /// <summary>
    /// 新版撤销或新版失效不能被旧空列表覆盖，数组顺序不能决定接受结果。
    /// </summary>
    [TestCase(false, false, TestName = "CertificateCrl_NewRevocationFirst")]
    [TestCase(false, true, TestName = "CertificateCrl_NewRevocationLast")]
    [TestCase(true, false, TestName = "CertificateCrl_NewExpiredFirst")]
    [TestCase(true, true, TestName = "CertificateCrl_NewExpiredLast")]
    public void OlderEmptyCrlCannotOverrideANewerAuthenticatedList(bool expired, bool reverse)
    {
        var old = CertificateFixture.CreateCrl(_fixture.Issuer, number: 1);
        var latest = CertificateFixture.CreateCrl(_fixture.Issuer, _fixture.Application, number: 2, nextUpdate: expired ? CertificateFixture.Now : null);
        var validator = new UaCertificateValidator(new UaCertificateValidationOptions
        {
            TrustedCertificates = new[] { _fixture.Root },
            IssuerCertificates = new[] { _fixture.Issuer },
            RevocationLists = new ReadOnlyMemory<byte>[] { reverse ? old : latest, reverse ? latest : old, CertificateFixture.CreateCrl(_fixture.Root) },
            TimeProvider = new CertificateClock(CertificateFixture.Now)
        });
        RequireStatus(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri),
            expired ? UaStatusCodes.BadCertificateRevocationUnknown : UaStatusCodes.BadCertificateRevoked);
    }

    /// <summary>
    /// 同编号同时间的不同合法签名正文必须拒绝，不能根据数组先后选择空列表。
    /// </summary>
    [TestCase(false, TestName = "CertificateCrl_ConflictEmptyFirst")]
    [TestCase(true, TestName = "CertificateCrl_ConflictRevokedFirst")]
    public void ConflictingCompleteCrlsCannotDependOnInputOrder(bool reverse)
    {
        var empty = CertificateFixture.CreateCrl(_fixture.Issuer);
        var revoked = CertificateFixture.CreateCrl(_fixture.Issuer, _fixture.Application);
        var validator = new UaCertificateValidator(new UaCertificateValidationOptions
        {
            TrustedCertificates = new[] { _fixture.Root },
            IssuerCertificates = new[] { _fixture.Issuer },
            RevocationLists = new ReadOnlyMemory<byte>[] { reverse ? revoked : empty, reverse ? empty : revoked, CertificateFixture.CreateCrl(_fixture.Root) },
            TimeProvider = new CertificateClock(CertificateFixture.Now)
        });
        RequireStatus(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateRevocationUnknown);
    }

    /// <summary>
    /// 真实签名的 delta、范围及未知关键扩展不能作为完整列表配置。
    /// </summary>
    [TestCase(UaCertificateOids.DeltaCrlIndicator, TestName = "CertificateCrl_DeltaRejected")]
    [TestCase(UaCertificateOids.IssuingDistributionPoint, TestName = "CertificateCrl_ScopeRejected")]
    [TestCase("1.2.3.4.5", TestName = "CertificateCrl_UnknownCriticalRejected")]
    public void UnsupportedSignedCrlExtensionsAreRejected(string oid)
    {
        var options = _fixture.Options();
        options.RevocationLists[0] = CertificateFixture.AddCrlExtension(CertificateFixture.CreateCrl(_fixture.Issuer),
            _fixture.Issuer, oid, true, new byte[] { 5, 0 });
        Assert.That(() => new UaCertificateValidator(options), Throws.ArgumentException);
    }

    /// <summary>
    /// DER 截断与附加尾部都拒绝，不能发布半份配置。
    /// </summary>
    [TestCase(false, TestName = "CertificateCrl_TruncatedDer")]
    [TestCase(true, TestName = "CertificateCrl_TrailingDer")]
    public void CrlDerMustBeConsumedExactly(bool trailing)
    {
        var options = _fixture.Options();
        var encoded = options.RevocationLists[0].ToArray();
        var invalid = new byte[encoded.Length + (trailing ? 1 : -1)];
        encoded.AsSpan(0, Math.Min(encoded.Length, invalid.Length)).CopyTo(invalid);
        options.RevocationLists[0] = invalid;
        Assert.That(() => new UaCertificateValidator(options), Throws.ArgumentException);
    }

    /// <summary>
    /// 修改原数组、原 CRL 字节和释放调用方证书都不能改变独占信任快照。
    /// </summary>
    [Test]
    public void ValidatorOwnsItsSnapshotWithoutTakingCallerHandles()
    {
        using var root = X509CertificateLoader.LoadCertificate(_fixture.Root.RawData);
        using var issuer = X509CertificateLoader.LoadCertificate(_fixture.Issuer.RawData);
        var encoded = CertificateFixture.CreateCrl(_fixture.Issuer);
        var options = new UaCertificateValidationOptions
        {
            TrustedCertificates = new[] { root },
            IssuerCertificates = new[] { issuer },
            RevocationLists = new ReadOnlyMemory<byte>[] { encoded, CertificateFixture.CreateCrl(_fixture.Root) },
            TimeProvider = new CertificateClock(CertificateFixture.Now)
        };
        var validator = new UaCertificateValidator(options);
        options.TrustedCertificates[0] = null!;
        options.IssuerCertificates[0] = null!;
        Array.Fill(encoded, byte.MaxValue);
        root.Dispose();
        issuer.Dispose();
        Assert.DoesNotThrow(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri, CertificateFixture.HostName));
        Assert.That(_fixture.Application.HasPrivateKey, Is.True);
    }

    /// <summary>
    /// 并发成功与拒绝使用独立链状态，未信实例不能影响另一个实例。
    /// </summary>
    [Test]
    public async Task ConcurrentValidationKeepsChainAndInstanceStateIndependent()
    {
        var trusted = new UaCertificateValidator(_fixture.Options());
        var untrusted = new UaCertificateValidator(_fixture.Options(trusted: false));
        var tasks = new Task[12];
        for (var index = 0; index < tasks.Length; index++)
        {
            var checkUntrusted = index % 2 != 0;
            tasks[index] = Task.Run(() =>
            {
                trusted.Validate(_fixture.Application, CertificateFixture.ApplicationUri, CertificateFixture.HostName);
                RequireStatus(() => trusted.Validate(_fixture.Application, "urn:another:application"), UaStatusCodes.BadCertificateUriInvalid);
                if (checkUntrusted)
                {
                    RequireStatus(() => untrusted.Validate(_fixture.Application, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateUntrusted);
                }
            });
        }
        await Task.WhenAll(tasks);
        Assert.DoesNotThrow(() => trusted.Validate(_fixture.Application, CertificateFixture.ApplicationUri));
    }

    /// <summary>
    /// CRL 的 RSA/ECDSA 与三个摘要分支都通过独立 BCL 签名，不能只验证 URI 或算法常量。
    /// </summary>
    [TestCase(false, "SHA256", TestName = "CertificateCrlSignature_RsaSha256")]
    [TestCase(false, "SHA384", TestName = "CertificateCrlSignature_RsaSha384")]
    [TestCase(false, "SHA512", TestName = "CertificateCrlSignature_RsaSha512")]
    [TestCase(true, "SHA256", TestName = "CertificateCrlSignature_EcdsaSha256")]
    [TestCase(true, "SHA384", TestName = "CertificateCrlSignature_EcdsaSha384")]
    [TestCase(true, "SHA512", TestName = "CertificateCrlSignature_EcdsaSha512")]
    public void CompleteCrlSignaturesUseTheActualIssuerAlgorithm(bool elliptic, string hashName)
    {
        using var root = elliptic ? CertificateFixture.CreateEllipticAuthority()
            : CertificateFixture.CreateAuthority(null, "CN=Signature Test Root");
        using var application = _fixture.CreateApplication(issuer: root);
        var hash = new HashAlgorithmName(hashName);
        var empty = CertificateFixture.CreateCrl(root, hash: hash);
        var options = new UaCertificateValidationOptions
        {
            TrustedCertificates = new[] { root },
            RevocationLists = new ReadOnlyMemory<byte>[] { empty },
            TimeProvider = new CertificateClock(CertificateFixture.Now)
        };
        Assert.DoesNotThrow(() => new UaCertificateValidator(options).Validate(application, CertificateFixture.ApplicationUri));
        var crl = new UaCertificateRevocationList(CertificateFixture.CreateCrl(root, application, hash: hash));
        Assert.That(crl.AuthenticatesIssuer(root), Is.True);
        Assert.That(crl.IsRevoked(application), Is.True);
        var encoded = CertificateFixture.CreateCrl(root, application, hash: hash);
        encoded[^1] ^= 1;
        Assert.That(new UaCertificateRevocationList(encoded).AuthenticatesIssuer(root), Is.False);
    }

    /// <summary>
    /// 同名另一个 CA 的合法签名不能认证当前签发者，AKI 也不能替代真实签名。
    /// </summary>
    [Test]
    public void CrlIssuerNameAndKeyIdentifierCannotReplaceSignatureVerification()
    {
        using var other = CertificateFixture.CreateAuthority(_fixture.Root, _fixture.Issuer.Subject);
        var signedByOther = CertificateFixture.CreateCrl(_fixture.Issuer, signingIdentity: other);
        var parsed = new UaCertificateRevocationList(signedByOther);
        Assert.That(parsed.AuthenticatesIssuer(_fixture.Issuer), Is.False);
        Assert.That(parsed.AuthenticatesIssuer(other), Is.False);
        var options = _fixture.Options();
        options.RevocationLists[0] = signedByOther;
        RequireStatus(() => new UaCertificateValidator(options).Validate(_fixture.Application, CertificateFixture.ApplicationUri),
            UaStatusCodes.BadCertificateRevocationUnknown);
    }

    /// <summary>
    /// 列表签发时刻包含在有效区间，缺少 CRLSign 的真实 CA 不能认证完整列表。
    /// </summary>
    [Test]
    public void CrlUpdateStartAndIssuerSigningPermissionAreEnforced()
    {
        var options = _fixture.Options();
        options.RevocationLists[0] = CertificateFixture.CreateCrl(_fixture.Issuer, thisUpdate: CertificateFixture.Now);
        Assert.DoesNotThrow(() => new UaCertificateValidator(options).Validate(_fixture.Application, CertificateFixture.ApplicationUri));
        using var issuer = CertificateFixture.CreateAuthority(_fixture.Root, "CN=No CRL Signing", usage: X509KeyUsageFlags.KeyCertSign);
        using var application = _fixture.CreateApplication(issuer: issuer);
        var validator = new UaCertificateValidator(new UaCertificateValidationOptions
        {
            TrustedCertificates = new[] { _fixture.Root },
            IssuerCertificates = new[] { issuer },
            RevocationLists = new ReadOnlyMemory<byte>[] { CertificateFixture.CreateCrl(issuer), CertificateFixture.CreateCrl(_fixture.Root) },
            TimeProvider = new CertificateClock(CertificateFixture.Now)
        });
        RequireStatus(() => validator.Validate(application, CertificateFixture.ApplicationUri), UaStatusCodes.BadCertificateRevocationUnknown);
    }

    /// <summary>
    /// AKI 的签发者名称与序列号绑定实际 CA 证书，合法签名不能覆盖错误引用。
    /// </summary>
    [Test]
    public void CrlAuthorityIssuerAndSerialMustIdentifyTheActualSigningCertificate()
    {
        using var other = CertificateFixture.CreateAuthority(_fixture.Root, _fixture.Issuer.Subject);
        var matching = CertificateFixture.CreateCrl(_fixture.Issuer, authorityIssuerAndSerial: true);
        var wrong = CertificateFixture.CreateCrl(_fixture.Issuer, authorityIssuerAndSerial: true, authorityIdentity: other);
        Assert.That(new UaCertificateRevocationList(matching).AuthenticatesIssuer(_fixture.Issuer), Is.True);
        Assert.That(new UaCertificateRevocationList(wrong).AuthenticatesIssuer(_fixture.Issuer), Is.False);
        var options = _fixture.Options();
        options.RevocationLists[0] = matching;
        Assert.DoesNotThrow(() => new UaCertificateValidator(options).Validate(_fixture.Application, CertificateFixture.ApplicationUri));
        options.RevocationLists[0] = wrong;
        RequireStatus(() => new UaCertificateValidator(options).Validate(_fixture.Application, CertificateFixture.ApplicationUri),
            UaStatusCodes.BadCertificateRevocationUnknown);
    }

    /// <summary>
    /// 已正确签名的 AKI 也必须完整解析，不能跳过重复、未知或未配对字段。
    /// </summary>
    [TestCase(0, TestName = "CertificateCrlAki_DuplicateKeyIdentifier")]
    [TestCase(1, TestName = "CertificateCrlAki_UnknownField")]
    [TestCase(2, TestName = "CertificateCrlAki_UnpairedSerial")]
    public void CrlAuthorityKeyIdentifierCannotHideUnparsedFields(int condition)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        writer.PushSequence();
        var keyTag = new Asn1Tag(TagClass.ContextSpecific, 0);
        writer.WriteOctetString(new byte[] { 1 }, keyTag);
        if (condition == 0)
        {
            writer.WriteOctetString(new byte[] { 2 }, keyTag);
        }
        else
        {
            writer.WriteInteger(1, new Asn1Tag(TagClass.ContextSpecific, condition == 1 ? 3 : 2));
        }
        writer.PopSequence();
        var options = _fixture.Options();
        options.RevocationLists[0] = CertificateFixture.AddCrlExtension(CertificateFixture.CreateCrl(_fixture.Issuer),
            _fixture.Issuer, UaCertificateOids.AuthorityKeyIdentifier, false, writer.Encode(), replace: true);
        Assert.That(() => new UaCertificateValidator(options), Throws.ArgumentException);
    }

    /// <summary>
    /// 只有显式关闭撤销时允许不提供 CRL，仍须通过真实链、时间及身份检查。
    /// </summary>
    [Test]
    public void ExplicitRevocationOptOutDoesNotDisableOtherValidation()
    {
        var options = new UaCertificateValidationOptions
        {
            TrustedCertificates = new[] { _fixture.Root },
            IssuerCertificates = new[] { _fixture.Issuer },
            CheckRevocation = false,
            TimeProvider = new CertificateClock(CertificateFixture.Now)
        };
        var validator = new UaCertificateValidator(options);
        Assert.DoesNotThrow(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri));
        RequireStatus(() => validator.Validate(_fixture.Application, "urn:wrong:identity"), UaStatusCodes.BadCertificateUriInvalid);
        RequireStatus(() => validator.Validate(_fixture.Application, CertificateFixture.ApplicationUri, "wrong.example.test"),
            UaStatusCodes.BadCertificateHostNameInvalid);
    }

    /// <summary>
    /// 拒绝断言精确检查协议状态，不能只检查抛异常而掩盖错误分支。
    /// </summary>
    private static void RequireStatus(Action action, uint status)
    {
        var exception = Assert.Throws<UaException>(action);
        Assert.That(exception!.StatusCode, Is.EqualTo(status));
    }
}
