using System;
using System.Buffers;
using System.Formats.Asn1;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TGateway.OpcUa.Verification;

/// <summary>
/// 使用 BCL 独立签发真实 CA、应用证书及完整 CRL，不从产品结果生成预期身份。
/// </summary>
internal sealed class CertificateFixture : IDisposable
{
    /// <summary>
    /// 固定验收时刻独立于实际执行日期，所有证书及列表均围绕它建立边界。
    /// </summary>
    internal static readonly DateTimeOffset Now = new(2030, 6, 15, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// 验收应用唯一 URI，与 Subject/CN 和 DNS 明确分开。
    /// </summary>
    internal const string ApplicationUri = "urn:tgateway:certificate:application";

    /// <summary>
    /// 服务器备用 DNS 名称，产品不得通过 Subject/CN 兜底。
    /// </summary>
    internal const string HostName = "ua.example.test";

    /// <summary>
    /// 独立签发的根证书，只有显式加入 TrustedCertificates 才授予信任。
    /// </summary>
    internal X509Certificate2 Root { get; }

    /// <summary>
    /// 中间 CA 在显式签发者集合中提供，撤销由根完整列表决定。
    /// </summary>
    internal X509Certificate2 Issuer { get; }

    /// <summary>
    /// 同时具有客户端和服务器 EKU 的 RSA 应用证书，包含 URI、DNS、IPv4 及 IPv6 SAN。
    /// </summary>
    internal X509Certificate2 Application { get; }

    /// <summary>
    /// 创建独占三层证书链；签发者名称按实例隔离平台同名证书查找，初始化失败时释放已有身份。
    /// </summary>
    internal CertificateFixture()
    {
        var identity = Guid.NewGuid().ToString("N");
        Root = CreateAuthority(null, "CN=Certificate Test Root " + identity);
        try
        {
            Issuer = CreateAuthority(Root, "CN=Certificate Test Issuer " + identity);
            try
            {
                Application = CreateApplication();
            }
            catch
            {
                Issuer.Dispose();
                throw;
            }
        }
        catch
        {
            Root.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 创建独立 CA；允许构造错误用途供验证器拒绝，不用签发 API 的前置检查代替产品校验。
    /// </summary>
    internal static X509Certificate2 CreateAuthority(X509Certificate2? issuer, string subject,
        bool authority = true, X509KeyUsageFlags usage = X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
        DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null, string? purpose = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(authority, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        if (purpose != null)
        {
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(purpose) }, false));
        }
        if (issuer == null)
        {
            return request.CreateSelfSigned(notBefore ?? Now.AddYears(-2), notAfter ?? Now.AddYears(3));
        }
        using var issued = Issue(request, issuer, notBefore ?? Now.AddYears(-1), notAfter ?? Now.AddYears(2));
        return issued.CopyWithPrivateKey(key);
    }

    /// <summary>
    /// ECDSA 根可签发 RSA 应用证书，独立验证链和撤销签名不误用应用密钥算法。
    /// </summary>
    internal static X509Certificate2 CreateEllipticAuthority()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Elliptic Certificate Root", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(Now.AddYears(-2), Now.AddYears(3));
    }

    /// <summary>
    /// 签发可定制身份/用途/有效期的真实叶证书，保留独立私钥供本地配置检查。
    /// </summary>
    internal X509Certificate2 CreateApplication(string? uri = ApplicationUri, string? host = HostName,
        X509KeyUsageFlags usage = X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
        bool client = true, bool server = true, bool authority = false, int keySize = 2048,
        DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null, X509Certificate2? issuer = null, bool selfSigned = false,
        string[]? additionalUris = null)
    {
        using var key = RSA.Create(keySize);
        var request = new CertificateRequest("CN=" + HostName, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(authority, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var purpose = new OidCollection();
        if (client)
        {
            purpose.Add(new Oid(UaCertificateOids.ClientAuthentication));
        }
        if (server)
        {
            purpose.Add(new Oid(UaCertificateOids.ServerAuthentication));
        }
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(purpose, false));
        var san = new SubjectAlternativeNameBuilder();
        if (uri != null)
        {
            san.AddUri(new Uri(uri));
        }
        foreach (var additionalUri in additionalUris ?? Array.Empty<string>())
        {
            san.AddUri(new Uri(additionalUri));
        }
        if (host != null)
        {
            san.AddDnsName(host);
        }
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        request.CertificateExtensions.Add(san.Build());
        if (selfSigned)
        {
            return request.CreateSelfSigned(notBefore ?? Now.AddDays(-1), notAfter ?? Now.AddDays(1));
        }
        using var issued = Issue(request, issuer ?? Issuer, notBefore ?? Now.AddDays(-1), notAfter ?? Now.AddDays(1));
        return issued.CopyWithPrivateKey(key);
    }

    /// <summary>
    /// 独立BCL签发ECC应用或签名用户叶，RSA签发者与ECC叶公钥使用不同算法以验证职责边界。
    /// </summary>
    internal X509Certificate2 CreateEllipticApplication(ECCurve curve, string? uri = ApplicationUri,
        X509KeyUsageFlags usage = X509KeyUsageFlags.DigitalSignature, bool client = true, bool server = true,
        bool selfSigned = false)
    {
        using var key = ECDsa.Create(curve);
        var request = new CertificateRequest("CN=" + HostName, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var purpose = new OidCollection();
        if (client)
            purpose.Add(new Oid(UaCertificateOids.ClientAuthentication));
        if (server)
            purpose.Add(new Oid(UaCertificateOids.ServerAuthentication));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(purpose, false));
        var san = new SubjectAlternativeNameBuilder();
        if (uri != null)
            san.AddUri(new Uri(uri));
        san.AddDnsName(HostName);
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        if (selfSigned)
            return request.CreateSelfSigned(Now.AddDays(-1), Now.AddDays(1));
        using var issued = Issue(request, Issuer, Now.AddDays(-1), Now.AddDays(1));
        return issued.CopyWithPrivateKey(key);
    }

    /// <summary>
    /// 使用显式签名生成器签发，错误 CA 用途由待测验证器而非夹具 API 判定。
    /// </summary>
    private static X509Certificate2 Issue(CertificateRequest request, X509Certificate2 issuer,
        DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        using var key = issuer.GetRSAPrivateKey();
        using var elliptic = key == null ? issuer.GetECDsaPrivateKey() : null;
        var signature = key != null ? X509SignatureGenerator.CreateForRSA(key, RSASignaturePadding.Pkcs1)
            : X509SignatureGenerator.CreateForECDsa(elliptic!);
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] = 1;
        return request.Create(issuer.SubjectName, signature, notBefore, notAfter, serial);
    }

    /// <summary>
    /// BCL 独立构造完整列表，默认未撤销任何证书；支持精确编号及有效区间。
    /// </summary>
    internal static byte[] CreateCrl(X509Certificate2 issuer, X509Certificate2? revoked = null, int number = 1,
        DateTimeOffset? thisUpdate = null, DateTimeOffset? nextUpdate = null, HashAlgorithmName? hash = null,
        X509Certificate2? signingIdentity = null, bool authorityIssuerAndSerial = false, X509Certificate2? authorityIdentity = null)
    {
        var builder = new CertificateRevocationListBuilder();
        if (revoked != null)
        {
            builder.AddEntry(revoked, Now.AddHours(-2), X509RevocationReason.KeyCompromise);
        }
        using var key = (signingIdentity ?? issuer).GetRSAPrivateKey();
        using var elliptic = key == null ? (signingIdentity ?? issuer).GetECDsaPrivateKey() : null;
        var generator = key != null ? X509SignatureGenerator.CreateForRSA(key, RSASignaturePadding.Pkcs1)
            : X509SignatureGenerator.CreateForECDsa(elliptic!);
        return builder.Build(issuer.SubjectName, generator, new BigInteger(number), nextUpdate ?? Now.AddHours(1),
            hash ?? HashAlgorithmName.SHA256, X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authorityIdentity ?? issuer,
                !authorityIssuerAndSerial, authorityIssuerAndSerial),
            thisUpdate ?? Now.AddHours(-1));
    }

    /// <summary>
    /// 为负向验收加入或替换真实签名覆盖的 CRL 扩展，不把签名损坏误当成格式校验已覆盖。
    /// </summary>
    internal static byte[] AddCrlExtension(byte[] crl, X509Certificate2 issuer, string oid, bool critical, byte[] value, bool replace = false)
    {
        var original = new AsnReader(crl, AsnEncodingRules.DER).ReadSequence();
        var signed = new AsnReader(original.ReadEncodedValue(), AsnEncodingRules.DER).ReadSequence();
        var algorithm = original.ReadEncodedValue();
        var writer = new AsnWriter(AsnEncodingRules.DER);
        writer.PushSequence();
        var tag = new Asn1Tag(TagClass.ContextSpecific, 0, true);
        while (signed.HasData && !signed.PeekTag().HasSameClassAndValue(tag))
        {
            writer.WriteEncodedValue(signed.ReadEncodedValue().Span);
        }
        writer.PushSequence(tag);
        writer.PushSequence();
        if (signed.HasData)
        {
            var extensions = signed.ReadSequence(tag).ReadSequence();
            while (extensions.HasData)
            {
                var encoded = extensions.ReadEncodedValue();
                var existingOid = new AsnReader(encoded, AsnEncodingRules.DER).ReadSequence().ReadObjectIdentifier();
                if (!replace || existingOid != oid)
                {
                    writer.WriteEncodedValue(encoded.Span);
                }
            }
        }
        writer.PushSequence();
        writer.WriteObjectIdentifier(oid);
        if (critical)
        {
            writer.WriteBoolean(true);
        }
        writer.WriteOctetString(value);
        writer.PopSequence();
        writer.PopSequence();
        writer.PopSequence(tag);
        writer.PopSequence();
        var body = writer.Encode();
        using var key = issuer.GetRSAPrivateKey()!;
        var signature = key.SignData(body, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var envelope = new AsnWriter(AsnEncodingRules.DER);
        envelope.PushSequence();
        envelope.WriteEncodedValue(body);
        envelope.WriteEncodedValue(algorithm.Span);
        envelope.WriteBitString(signature);
        envelope.PopSequence();
        return envelope.Encode();
    }

    /// <summary>
    /// 每次提供新的配置与完整列表，调用方可改写输入以验证快照所有权。
    /// </summary>
    internal UaCertificateValidationOptions Options(bool trusted = true, bool revocation = true,
        DateTimeOffset? now = null)
    {
        return new UaCertificateValidationOptions
        {
            TrustedCertificates = trusted ? new[] { Root } : Array.Empty<X509Certificate2>(),
            IssuerCertificates = new[] { Issuer, Root },
            RevocationLists = new ReadOnlyMemory<byte>[] { CreateCrl(Issuer), CreateCrl(Root) },
            CheckRevocation = revocation,
            TimeProvider = new CertificateClock(now ?? Now)
        };
    }

    /// <summary>
    /// 按指定顺序拼接原始 DER，用独立编码构造线上身份及错序/重复边界。
    /// </summary>
    internal static byte[] EncodeChain(params X509Certificate2[] certificates)
    {
        var buffer = new ArrayBufferWriter<byte>();
        foreach (var certificate in certificates)
        {
            buffer.Write(certificate.RawDataMemory.Span);
        }
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// 只释放当前夹具拥有的私钥与证书，不修改系统信任库或用户配置。
    /// </summary>
    public void Dispose()
    {
        Application.Dispose();
        Issuer.Dispose();
        Root.Dispose();
    }
}
