using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 应用及用户证书的离线验证器；信任快照不可变，密钥范围逐次绑定明确选择的安全策略。
/// </summary>
public sealed class UaCertificateValidator
{
    /// <summary>
    /// 显式配置允许的证书总数，不从系统证书库补齐未知签发者。
    /// </summary>
    private const int MaximumConfiguredCertificates = 256;

    /// <summary>
    /// 单个证书的最大 DER 字节数，限制配置和链验证的解析规模。
    /// </summary>
    private const int MaximumCertificateLength = 64 * 1024;

    /// <summary>
    /// 单个实例允许的完整撤销列表数量，配置复制前检查。
    /// </summary>
    private const int MaximumRevocationLists = 64;

    /// <summary>
    /// 证书与撤销输入的总快照预算，避免多个最大项绕过单项限制。
    /// </summary>
    private const int MaximumConfigurationLength = 32 * 1024 * 1024;

    /// <summary>
    /// 每条链最多保留的层级，避免错误交叉签名造成过深验证。
    /// </summary>
    private const int MaximumChainLength = 16;
    /// <summary>TLS客户端的EC签名叶采用至少256位公钥，服务器槽仍遵循标准HttpsCertificateType的RSA约束。</summary>
    private const int MinimumTlsEcKeyBits = 256;

    /// <summary>
    /// 简单用户叶只处理 X.509 第三版，外层属性从一计数，DER 版本字段从零计数。
    /// </summary>
    private const int UserCertificateVersion = 3, EncodedUserCertificateVersion = UserCertificateVersion - 1;

    /// <summary>
    /// 窄路径必须包含基本约束、签名用途和客户端 EKU，最多再包含一个非关键 SKI。
    /// </summary>
    private const int MinimumUserExtensions = 3, MaximumUserExtensions = MinimumUserExtensions + 1;

    /// <summary>
    /// 一个 DER 空序列占用标签与长度两个字节，不能作为有效用户主体。
    /// </summary>
    private const int EmptyDerSequenceLength = 2;

    /// <summary>
    /// RFC 5280 的正序列号编码最多占二十字节，最高位表示带符号整数的负号。
    /// </summary>
    private const int MaximumSerialLength = 20, IntegerSignMask = 0x80;

    /// <summary>
    /// 单字节签名用途仅设置最高位，其余七位必须明确标记为未使用。
    /// </summary>
    private const int SigningUsageUnusedBits = 7;

    /// <summary>
    /// 第三版版本号与扩展列表的显式标签，出现唯一身份字段等其他形态时回到完整链验证。
    /// </summary>
    private static readonly Asn1Tag CertificateVersionTag = new(TagClass.ContextSpecific, 0, true),
        CertificateExtensionsTag = new(TagClass.ContextSpecific, 3, true);

    /// <summary>
    /// SAN 的 URI GeneralName 隐式标签，不能使用 CN 代替应用身份。
    /// </summary>
    private static readonly Asn1Tag UriTag = new(TagClass.ContextSpecific, 6);

    /// <summary>
    /// 显式根或叶信任，仅保存公开 DER 字节，不持有调用方证书句柄。
    /// </summary>
    private readonly byte[][] _trusted;

    /// <summary>
    /// 构建完整链的显式签发者集合，不隐含授予信任。
    /// </summary>
    private readonly byte[][] _issuers;

    /// <summary>
    /// 构造时完成严格解析的不可变完整撤销列表。
    /// </summary>
    private readonly UaCertificateRevocationList[] _revocations;

    /// <summary>
    /// 当前实例可显式放宽完整有效链的信任归属，不跳过其他证书约束。
    /// </summary>
    private readonly bool _acceptUntrustedCertificates;

    /// <summary>
    /// 显式配置的撤销检查开关，默认开启。
    /// </summary>
    private readonly bool _checkRevocation;

    /// <summary>
    /// 验证时钟属于当前实例，不使用全局可变时间或测试状态。
    /// </summary>
    private readonly TimeProvider _timeProvider;

    /// <summary>不可变信任代次的轻量身份，空闲会话只保留此标记而不延长完整旧目录的寿命。</summary>
    public object Epoch { get; } = new();

    /// <summary>
    /// 构造独占快照；配置无效时不发布半份信任状态，未明确选择时拒绝未知证书。
    /// </summary>
    public UaCertificateValidator(UaCertificateValidationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.TrustedCertificates);
        ArgumentNullException.ThrowIfNull(options.IssuerCertificates);
        ArgumentNullException.ThrowIfNull(options.RevocationLists);
        ArgumentNullException.ThrowIfNull(options.TimeProvider);
        if ((long)options.TrustedCertificates.Length + options.IssuerCertificates.Length > MaximumConfiguredCertificates
            || options.RevocationLists.Length > MaximumRevocationLists)
        {
            throw new ArgumentException("The certificate validation configuration exceeds its item limit.", nameof(options));
        }
        var bytes = 0L;
        _trusted = Snapshot(options.TrustedCertificates, ref bytes);
        _issuers = Snapshot(options.IssuerCertificates, ref bytes);
        _revocations = new UaCertificateRevocationList[options.RevocationLists.Length];
        for (var index = 0; index < _revocations.Length; index++)
        {
            bytes += options.RevocationLists[index].Length;
            if (bytes > MaximumConfigurationLength)
            {
                throw new ArgumentException("The certificate validation configuration exceeds its byte limit.", nameof(options));
            }
            try
            {
                _revocations[index] = new UaCertificateRevocationList(options.RevocationLists[index]);
            }
            catch (Exception exception) when (exception is AsnContentException or CryptographicException)
            {
                throw new ArgumentException("A configured complete CRL is invalid or unsupported.", nameof(options), exception);
            }
        }
        _acceptUntrustedCertificates = options.AcceptUntrustedCertificates;
        _checkRevocation = options.CheckRevocation;
        _timeProvider = options.TimeProvider;
    }

    /// <summary>导出独立公开信任快照；原配置没有分组CRL信息时放在TrustedCrls，验证仍检查两组的并集。</summary>
    internal TrustListDataType ExportTrustList() => new()
    {
        SpecifiedLists = (uint)TrustListMasks.All,
        TrustedCertificates = Array.ConvertAll(_trusted, static item => item.AsSpan().ToArray()),
        IssuerCertificates = Array.ConvertAll(_issuers, static item => item.AsSpan().ToArray()),
        TrustedCrls = Array.ConvertAll(_revocations, static item => item.Encoded.ToArray()),
        IssuerCrls = Array.Empty<byte[]>()
    };

    /// <summary>从完整公开目录构造新不可变验证器，保留原信任选择、撤销策略和时钟，不更改共享调用方实例。</summary>
    internal UaCertificateValidator WithTrustList(TrustListDataType value, CancellationToken cancellationToken = default)
    {
        var trusted = LoadTrustCertificates(value.TrustedCertificates); X509Certificate2[] issuers = Array.Empty<X509Certificate2>();
        try
        {
            issuers = LoadTrustCertificates(value.IssuerCertificates);
            var first = value.TrustedCrls ?? Array.Empty<byte[]>(); var second = value.IssuerCrls ?? Array.Empty<byte[]>();
            var crls = new ReadOnlyMemory<byte>[checked(first.Length + second.Length)];
            for (var index = 0; index < first.Length; index++) crls[index] = first[index];
            for (var index = 0; index < second.Length; index++) crls[first.Length + index] = second[index];
            var validator = new UaCertificateValidator(new()
            {
                TrustedCertificates = trusted,
                IssuerCertificates = issuers,
                RevocationLists = crls,
                AcceptUntrustedCertificates = _acceptUntrustedCertificates,
                CheckRevocation = _checkRevocation,
                TimeProvider = _timeProvider
            });
            validator.ValidateTrustContent(trusted, issuers, cancellationToken);
            return validator;
        }
        finally { foreach (var certificate in trusted) certificate.Dispose(); foreach (var certificate in issuers) certificate.Dispose(); }
    }

    /// <summary>
    /// Part12目录验证仅借用目录自身的签发者，允许可抑制的时间、用途和信任错误，但拒绝断链、坏签名及明确撤销。
    /// </summary>
    /// <remarks>先核对链元素属于候选目录，再解释平台状态；系统缓存补出的已删除根不能把必要签发者缺失误报为其它策略错误。</remarks>
    private void ValidateTrustContent(X509Certificate2[] trusted, X509Certificate2[] issuers, CancellationToken token)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.Zero;
        chain.ChainPolicy.VerificationTime = _timeProvider.GetUtcNow().UtcDateTime;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority | X509VerificationFlags.IgnoreNotTimeValid
            | X509VerificationFlags.IgnoreNotTimeNested | X509VerificationFlags.IgnoreWrongUsage;
        var pool = new X509Certificate2[trusted.Length + issuers.Length];
        trusted.CopyTo(pool, 0); issuers.CopyTo(pool, trusted.Length);
        foreach (var issuer in issuers)
            if (!IsTrustAuthority(issuer)) throw new UaException(UaStatusCodes.BadCertificateInvalid, "The issuer list contains a certificate without CA signing usage.");
        foreach (var certificate in pool)
        {
            token.ThrowIfCancellationRequested();
            if (certificate.Version != UserCertificateVersion)
                throw new UaException(UaStatusCodes.BadCertificateInvalid, "A trust list certificate must use X.509 version 3.");
            chain.ChainPolicy.ExtraStore.Add(certificate);
            if (IsTrustAuthority(certificate) && certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData))
                chain.ChainPolicy.CustomTrustStore.Add(certificate);
        }
        foreach (var crl in _revocations)
        {
            token.ThrowIfCancellationRequested(); var verified = false;
            foreach (var issuer in pool)
                if (IsTrustAuthority(issuer) && crl.AuthenticatesIssuer(issuer)) { verified = true; break; }
            if (!verified) throw new UaException(UaStatusCodes.BadCertificateInvalid, "A trust list CRL has no authenticated CA issuer in the resulting directory.");
        }
        foreach (var certificate in pool)
        {
            token.ThrowIfCancellationRequested(); _ = chain.Build(certificate);
            if (chain.ChainElements.Count == 0 || chain.ChainElements.Count > MaximumChainLength
                || !chain.ChainElements[^1].Certificate.SubjectName.RawData.AsSpan().SequenceEqual(chain.ChainElements[^1].Certificate.IssuerName.RawData))
                throw new UaException(UaStatusCodes.BadCertificateChainIncomplete, "A trust list certificate has no complete issuer chain.");
            for (var index = 0; index < chain.ChainElements.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                if (!Contains(pool, chain.ChainElements[index].Certificate.RawDataMemory.Span))
                    throw new UaException(UaStatusCodes.BadCertificateChainIncomplete, "A trust list chain requires an issuer outside the resulting directory.");
            }
            foreach (var status in chain.ChainStatus)
            {
                if ((status.Status & X509ChainStatusFlags.PartialChain) != 0)
                    throw new UaException(UaStatusCodes.BadCertificateChainIncomplete, "A trust list certificate is missing an issuer.");
                if ((status.Status & ~(X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.NotTimeValid
                    | X509ChainStatusFlags.NotTimeNested | X509ChainStatusFlags.NotValidForUsage)) != 0)
                    throw new UaException(UaStatusCodes.BadCertificateInvalid, "A trust list certificate has an invalid signature, policy or constraint.");
            }
            for (var index = 0; index < chain.ChainElements.Count; index++)
            {
                token.ThrowIfCancellationRequested(); var current = chain.ChainElements[index].Certificate;
                if (index > 0 && !IsTrustAuthority(current))
                    throw new UaException(UaStatusCodes.BadCertificateInvalid, "A trust list chain contains an issuer without CA signing usage.");
                var issuer = index + 1 < chain.ChainElements.Count ? chain.ChainElements[index + 1].Certificate : current;
                if (!current.IssuerName.RawData.AsSpan().SequenceEqual(issuer.SubjectName.RawData) || !UaCertificateSignature.VerifyCertificate(current, issuer))
                    throw new UaException(UaStatusCodes.BadCertificateInvalid, "A trust list certificate signature is invalid or unsupported.");
                if (index + 1 < chain.ChainElements.Count)
                    foreach (var crl in _revocations)
                        if (crl.AuthenticatesIssuer(issuer) && crl.IsRevoked(current))
                            throw new UaException(UaStatusCodes.BadCertificateInvalid, "A resulting trust list certificate is explicitly revoked.");
            }
        }
    }

    /// <summary>目录中的签发者必须显式允许CA签发；应用或用户叶不能因同名成为签发者。</summary>
    private static bool IsTrustAuthority(X509Certificate2 certificate)
    {
        var basic = certificate.Extensions[UaCertificateOids.BasicConstraints]; var usage = certificate.Extensions[UaCertificateOids.KeyUsage];
        return basic != null && new X509BasicConstraintsExtension(basic, basic.Critical).CertificateAuthority
            && usage != null && (new X509KeyUsageExtension(usage, usage.Critical).KeyUsages & X509KeyUsageFlags.KeyCertSign) != 0;
    }

    /// <summary>信任目录证书必须严格消费完整DER，任何坏项均释放前面已加载的临时句柄。</summary>
    private static X509Certificate2[] LoadTrustCertificates(byte[]?[]? values)
    {
        if (values == null) return Array.Empty<X509Certificate2>();
        if (values.Length > MaximumConfiguredCertificates) throw new ArgumentException("The trust list exceeds its certificate limit.");
        var result = new X509Certificate2[values.Length];
        try
        {
            for (var index = 0; index < values.Length; index++)
            {
                var bytes = values[index];
                if (bytes is not { Length: > 0 } || bytes.Length > MaximumCertificateLength) throw new CryptographicException("A trust list certificate is invalid or oversized.");
                result[index] = X509CertificateLoader.LoadCertificate(bytes);
                if (!result[index].RawDataMemory.Span.SequenceEqual(bytes)) throw new CryptographicException("A trust list certificate contains trailing data.");
                for (var earlier = 0; earlier < index; earlier++)
                    if (bytes.AsSpan().SequenceEqual(values[earlier])) throw new CryptographicException("The trust list contains a duplicate certificate.");
            }
            return result;
        }
        catch { foreach (var certificate in result) certificate?.Dispose(); throw; }
    }

    /// <summary>
    /// 复制公开证书身份并在分配下一项前核对总预算，调用方可随后释放或替换原数组。
    /// </summary>
    private static byte[][] Snapshot(X509Certificate2[] certificates, ref long bytes)
    {
        var snapshot = new byte[certificates.Length][];
        for (var index = 0; index < certificates.Length; index++)
        {
            ArgumentNullException.ThrowIfNull(certificates[index]);
            var data = certificates[index].RawDataMemory;
            bytes += data.Length;
            if (data.Length > MaximumCertificateLength || bytes > MaximumConfigurationLength)
            {
                throw new ArgumentException("The certificate validation configuration exceeds its byte limit.", nameof(certificates));
            }
            snapshot[index] = data.ToArray();
        }
        return snapshot;
    }

    /// <summary>
    /// 校验对端应用及所选策略的密钥范围；省略策略仍使用Basic256Sha256，不改变共享实例默认值。
    /// </summary>
    public void Validate(X509Certificate2 certificate, string expectedApplicationUri, string? expectedHostName = null,
        string securityPolicyUri = UaSecurityPolicies.Basic256Sha256)
    {
        Validate(certificate, expectedApplicationUri, expectedHostName, default, UaSecurityPolicy.Resolve(securityPolicyUri));
    }

    /// <summary>
    /// 验证线上叶到根拼接 DER；附带证书只用于本次建链，不能变为新的受信根。
    /// </summary>
    public void ValidateChain(ReadOnlyMemory<byte> encodedChain, string expectedApplicationUri, string? expectedHostName = null,
        string securityPolicyUri = UaSecurityPolicies.Basic256Sha256)
    {
        ValidateArguments(expectedApplicationUri, expectedHostName);
        var policy = UaSecurityPolicy.Resolve(securityPolicyUri);
        using var chain = UaCertificateChain.Read(encodedChain);
        Validate(chain.Certificate, expectedApplicationUri, expectedHostName, chain.Issuers, policy);
    }

    /// <summary>新应用证书只用当前组目录建链，成功后返回准确叶到根原文，调用方附带签发者不能改变组信任。</summary>
    internal byte[] BuildApplicationChain(X509Certificate2 certificate, string applicationUri, string? host, string policyUri)
    {
        ValidateArguments(applicationUri, host); var policy = UaSecurityPolicy.Resolve(policyUri); var now = _timeProvider.GetUtcNow();
        ValidateIdentity(certificate, applicationUri, host, now, policy);
        var certificates = new List<byte[]>(); var length = 0;
        ValidateChain(certificate, now, host != null, default, item => { var bytes = item.RawData; length = checked(length + bytes.Length); certificates.Add(bytes); });
        if (certificates.Count > 1) { length -= certificates[^1].Length; certificates.RemoveAt(certificates.Count - 1); }
        var chain = new byte[length]; var offset = 0;
        foreach (var bytes in certificates) { bytes.CopyTo(chain, offset); offset += bytes.Length; }
        return chain;
    }

    /// <summary>验证真实TLS对端的角色用途及显式离线信任；主机非空表示服务器，不要求应用SAN URI。</summary>
    public void ValidateHttpsCertificate(X509Certificate2 certificate, string? expectedHostName = null)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        var now = _timeProvider.GetUtcNow();
        try
        {
            ValidateTlsIdentity(certificate, now, expectedHostName != null, expectedHostName);
            ValidateChain(certificate, now, expectedHostName != null, default);
        }
        catch (Exception error) when (error is AsnContentException or CryptographicException)
        { throw new UaException(UaStatusCodes.BadCertificateInvalid, "The TLS certificate could not be validated.", error); }
    }

    /// <summary>HTTPS服务器槽采用RSA SHA256类型，TLS客户端另可使用EC签名叶；两者不强制UA数据封装或URI。</summary>
    internal static void ValidateTlsIdentity(X509Certificate2 certificate, DateTimeOffset now, bool server, string? host)
    {
        if (certificate.Version != UserCertificateVersion || certificate.RawDataMemory.Length > MaximumCertificateLength)
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The TLS certificate version or encoding size is invalid.");
        ValidateTime(certificate, now, false);
        using var elliptic = server ? null : certificate.GetECDsaPublicKey();
        if (elliptic != null)
        {
            if (elliptic.KeySize < MinimumTlsEcKeyBits)
                throw new UaException(UaStatusCodes.BadCertificateUseNotAllowed, "The TLS client EC signing key is too small.");
        }
        else UaRsaSecurityPolicies.Basic256Sha256.ValidateCertificateKey(certificate);
        var basic = certificate.Extensions[UaCertificateOids.BasicConstraints];
        var usage = certificate.Extensions[UaCertificateOids.KeyUsage];
        if (basic != null && new X509BasicConstraintsExtension(basic, basic.Critical).CertificateAuthority
            || usage != null && (new X509KeyUsageExtension(usage, usage.Critical).KeyUsages & X509KeyUsageFlags.DigitalSignature) == 0)
            throw new UaException(UaStatusCodes.BadCertificateUseNotAllowed, "The TLS certificate cannot sign as a leaf identity.");
        if (certificate.Extensions[UaCertificateOids.ExtendedKeyUsage] is { } extended)
        {
            var allowed = false; var required = server ? UaCertificateOids.ServerAuthentication : UaCertificateOids.ClientAuthentication;
            foreach (Oid purpose in new X509EnhancedKeyUsageExtension(extended, extended.Critical).EnhancedKeyUsages) allowed |= purpose.Value == required;
            if (!allowed) throw new UaException(UaStatusCodes.BadCertificateUseNotAllowed, "The TLS certificate does not permit the required role.");
        }
        if (host != null && !certificate.MatchesHostname(host, allowWildcards: true, allowCommonName: true))
            throw new UaException(UaStatusCodes.BadCertificateHostNameInvalid, "The HTTPS host does not match the TLS certificate.");
    }

    /// <summary>管理员上送的HTTPS身份不依赖客户端信任目录；签发者仅用于完整离线签名链，不能改变其它组信任。</summary>
    internal static byte[] BuildHttpsChain(X509Certificate2 certificate, byte[][]? issuerCertificates, TimeProvider clock, string? host)
    {
        ValidateTlsIdentity(certificate, clock.GetUtcNow(), server: true, host);
        var supplied = LoadTrustCertificates(issuerCertificates);
        try
        {
            var selfSigned = certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData);
            if (selfSigned && supplied.Length != 0)
                throw new UaException(UaStatusCodes.BadCertificateInvalid, "A self-signed HTTPS certificate cannot have supplied issuers.");
            if (!selfSigned && supplied.Length == 0)
                throw new UaException(UaStatusCodes.BadCertificateChainIncomplete, "The HTTPS issuer chain is missing.");
            var root = selfSigned ? certificate : supplied[^1];
            var validator = new UaCertificateValidator(new()
            {
                TrustedCertificates = new[] { root },
                IssuerCertificates = supplied,
                CheckRevocation = false,
                TimeProvider = clock
            });
            var items = new List<byte[]>(); var length = 0;
            validator.ValidateChain(certificate, clock.GetUtcNow(), true, supplied, item => { var raw = item.RawData; items.Add(raw); length = checked(length + raw.Length); });
            if (items.Count != supplied.Length + 1)
                throw new UaException(UaStatusCodes.BadCertificateInvalid, "The HTTPS issuer list does not match the complete certificate chain.");
            var result = new byte[length]; var offset = 0;
            foreach (var raw in items) { raw.CopyTo(result, offset); offset += raw.Length; }
            return result;
        }
        finally { foreach (var issuer in supplied) issuer.Dispose(); }
    }

    /// <summary>
    /// 验证用户叶证书的签名用途、有效期及独立信任链，不要求应用 SAN URI、DNS 或封装用途。
    /// </summary>
    public void ValidateUserCertificate(X509Certificate2 certificate, string securityPolicyUri = UaSecurityPolicies.Basic256Sha256)
        => ValidateUserCertificate(certificate, securityPolicyUri, null);

    /// <summary>仅在完整验证成功后同步借用实际建成链的证书，为角色CA条件保留可信身份，回调不能保留句柄。</summary>
    internal void ValidateUserCertificate(X509Certificate2 certificate, string securityPolicyUri, Action<X509Certificate2>? validatedIdentity)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        var policy = UaSecurityPolicy.Resolve(securityPolicyUri);
        var now = _timeProvider.GetUtcNow();
        try
        {
            ValidateUserIdentity(certificate, now, policy);
            if (!ValidateSimpleSelfSignedUser(certificate))
                ValidateChain(certificate, now, false, default, validatedIdentity);
            else validatedIdentity?.Invoke(certificate);
        }
        catch (Exception exception) when (exception is AsnContentException or CryptographicException)
        {
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The user certificate could not be validated.", exception);
        }
    }

    /// <summary>
    /// 用户身份只要求所选策略的签名叶；可选EKU必须允许客户端身份，不把应用封装条件施加给用户。
    /// </summary>
    internal static void ValidateUserIdentity(X509Certificate2 certificate, DateTimeOffset now, UaSecurityPolicy? policy = null)
    {
        policy ??= UaRsaSecurityPolicies.Basic256Sha256;
        if (certificate.RawDataMemory.Length > MaximumCertificateLength)
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The user certificate exceeds the encoding limit.");
        ValidateTime(certificate, now, false);
        policy.ValidateCertificateKey(certificate);
        var basic = certificate.Extensions[UaCertificateOids.BasicConstraints];
        var usage = certificate.Extensions[UaCertificateOids.KeyUsage];
        if (basic != null && new X509BasicConstraintsExtension(basic, basic.Critical).CertificateAuthority
            || usage == null || (new X509KeyUsageExtension(usage, usage.Critical).KeyUsages & X509KeyUsageFlags.DigitalSignature) == 0)
            throw new UaException(UaStatusCodes.BadCertificateUseNotAllowed, "The user certificate does not permit the selected policy signature.");
        var extended = certificate.Extensions[UaCertificateOids.ExtendedKeyUsage];
        if (extended == null)
            return;
        foreach (Oid purpose in new X509EnhancedKeyUsageExtension(extended, extended.Critical).EnhancedKeyUsages)
        {
            if (purpose.Value is UaCertificateOids.ClientAuthentication or UaCertificateOids.AnyExtendedKeyUsage)
                return;
        }
        throw new UaException(UaStatusCodes.BadCertificateUseNotAllowed, "The user certificate does not permit client authentication.");
    }

    /// <summary>
    /// 直接信任的简单自签用户叶每次独立验证签名；只接受完整的签名用途扩展子集，其他形态继续完整建链。
    /// </summary>
    private bool ValidateSimpleSelfSignedUser(X509Certificate2 certificate)
    {
        if (certificate.Version != UserCertificateVersion
            || certificate.Extensions.Count is < MinimumUserExtensions or > MaximumUserExtensions
            || !certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData)
            || certificate.SubjectName.RawData.Length <= EmptyDerSequenceLength || !Contains(_trusted, certificate.RawDataMemory.Span))
            return false;
        var basic = false;
        var usage = false;
        var purpose = false;
        var identifier = false;
        foreach (var extension in certificate.Extensions)
        {
            var document = new AsnReader(extension.RawData, AsnEncodingRules.DER);
            switch (extension.Oid?.Value)
            {
                case UaCertificateOids.BasicConstraints:
                    if (basic)
                        return false;
                    basic = true;
                    if (document.ReadSequence().HasData)
                        return false;
                    break;
                case UaCertificateOids.KeyUsage:
                    if (usage)
                        return false;
                    usage = true;
                    var bits = document.ReadBitString(out var unused);
                    if (unused != SigningUsageUnusedBits || bits.Length != 1 || bits[0] != (byte)X509KeyUsageFlags.DigitalSignature)
                        return false;
                    break;
                case UaCertificateOids.ExtendedKeyUsage:
                    if (purpose)
                        return false;
                    purpose = true;
                    var purposes = document.ReadSequence();
                    if (!purposes.HasData || purposes.ReadObjectIdentifier() != UaCertificateOids.ClientAuthentication || purposes.HasData)
                        return false;
                    break;
                case UaCertificateOids.SubjectKeyIdentifier:
                    if (identifier || extension.Critical)
                        return false;
                    identifier = true;
                    if (document.ReadOctetString().Length != SHA1.HashSizeInBytes)
                        return false;
                    break;
                default:
                    return false;
            }
            document.ThrowIfNotEmpty();
        }
        if (!basic || !usage || !purpose)
            return false;
        var certificateReader = new AsnReader(certificate.RawDataMemory, AsnEncodingRules.DER);
        var outer = certificateReader.ReadSequence();
        var body = new AsnReader(outer.ReadEncodedValue(), AsnEncodingRules.DER).ReadSequence();
        var version = body.ReadSequence(CertificateVersionTag);
        if (version.ReadInteger() != EncodedUserCertificateVersion || version.HasData)
            return false;
        var serial = body.ReadIntegerBytes().Span;
        if (serial.Length is 0 or > MaximumSerialLength || (serial[0] & IntegerSignMask) != 0)
            return false;
        var nonzero = false;
        foreach (var item in serial)
            nonzero |= item != 0;
        if (!nonzero)
            return false;
        body.ReadEncodedValue();
        body.ReadEncodedValue();
        body.ReadEncodedValue();
        body.ReadEncodedValue();
        body.ReadEncodedValue();
        if (!body.HasData || !body.PeekTag().HasSameClassAndValue(CertificateExtensionsTag))
            return false;
        body.ReadSequence(CertificateExtensionsTag);
        if (body.HasData)
            return false;
        if (!UaCertificateSignature.VerifyCertificate(certificate, certificate))
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The explicitly trusted user certificate has an invalid self-signature.");
        return true;
    }

    /// <summary>
    /// 单次验证共享同一时刻和临时附带签发者，调用结束不改变实例信任快照。
    /// </summary>
    private void Validate(X509Certificate2 certificate, string expectedApplicationUri, string? expectedHostName,
        ReadOnlySpan<X509Certificate2> additionalIssuers, UaSecurityPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ValidateArguments(expectedApplicationUri, expectedHostName);
        var now = _timeProvider.GetUtcNow();
        try
        {
            ValidateIdentity(certificate, expectedApplicationUri, expectedHostName, now, policy);
            ValidateChain(certificate, now, expectedHostName != null, additionalIssuers);
        }
        catch (Exception exception) when (exception is AsnContentException or CryptographicException)
        {
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The application certificate could not be validated.", exception);
        }
    }

    /// <summary>
    /// 启动前检查本地身份及可用匹配私钥，不把本地身份当成已通过对端信任链验证。
    /// </summary>
    public static void ValidateLocalCertificate(X509Certificate2 certificate, string applicationUri, string? hostName = null,
        TimeProvider? timeProvider = null, string securityPolicyUri = UaSecurityPolicies.Basic256Sha256)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ValidateArguments(applicationUri, hostName);
        var policy = UaSecurityPolicy.Resolve(securityPolicyUri);
        try
        {
            ValidateLocalIdentity(certificate, applicationUri, hostName, timeProvider ?? TimeProvider.System, policy);
            using var publicCertificate = X509CertificateLoader.LoadCertificate(certificate.RawDataMemory.Span);
            using var identity = policy.CreateIdentity(certificate, publicCertificate);
        }
        catch (Exception exception) when (exception is AsnContentException or CryptographicException)
        {
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The local application certificate or private key is invalid.", exception);
        }
    }

    /// <summary>
    /// 身份拥有者复用本地叶、用途和SAN检查，再由策略一次性验证并取得自有私钥句柄。
    /// </summary>
    internal static void ValidateLocalIdentity(X509Certificate2 certificate, string applicationUri, string? hostName,
        TimeProvider timeProvider, UaSecurityPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ValidateArguments(applicationUri, hostName);
        try
        {
            ValidateIdentity(certificate, applicationUri, hostName, timeProvider.GetUtcNow(), policy);
        }
        catch (Exception exception) when (exception is AsnContentException or CryptographicException)
        {
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The local application certificate is invalid.", exception);
        }
    }

    /// <summary>
    /// URI 和主机是验证合同而非可跳过的空白配置；应用身份使用绝对 URI 的精确字符串。
    /// </summary>
    private static void ValidateArguments(string applicationUri, string? hostName)
    {
        if (!Uri.TryCreate(applicationUri, UriKind.Absolute, out _) || string.IsNullOrWhiteSpace(applicationUri))
        {
            throw new ArgumentException("An absolute application URI is required.", nameof(applicationUri));
        }
        if (hostName != null && (string.IsNullOrWhiteSpace(hostName) || Uri.CheckHostName(hostName) == UriHostNameType.Unknown))
        {
            throw new ArgumentException("A DNS name or IP address is required.", nameof(hostName));
        }
    }

    /// <summary>
    /// 应用叶必须具有当前策略的实际密钥、用途、角色EKU、精确SAN URI和有效时间。
    /// </summary>
    private static void ValidateIdentity(X509Certificate2 certificate, string applicationUri, string? hostName, DateTimeOffset now,
        UaSecurityPolicy policy)
    {
        if (certificate.RawDataMemory.Length > MaximumCertificateLength)
        {
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The application certificate exceeds the encoding limit.");
        }
        ValidateTime(certificate, now, false);
        policy.ValidateCertificateKey(certificate);
        var basic = certificate.Extensions[UaCertificateOids.BasicConstraints];
        var usage = certificate.Extensions[UaCertificateOids.KeyUsage];
        var extended = certificate.Extensions[UaCertificateOids.ExtendedKeyUsage];
        var required = policy.ApplicationKeyUsage;
        if (basic != null && new X509BasicConstraintsExtension(basic, basic.Critical).CertificateAuthority
            || usage == null || (new X509KeyUsageExtension(usage, usage.Critical).KeyUsages & required) != required
            || extended == null)
        {
            throw new UaException(UaStatusCodes.BadCertificateUseNotAllowed, "The application certificate key usage or CA constraint is invalid.");
        }
        var requiredPurpose = hostName == null ? UaCertificateOids.ClientAuthentication : UaCertificateOids.ServerAuthentication;
        var purposeFound = false;
        foreach (Oid purpose in new X509EnhancedKeyUsageExtension(extended, extended.Critical).EnhancedKeyUsages)
        {
            purposeFound |= purpose.Value == requiredPurpose;
        }
        if (!purposeFound)
        {
            throw new UaException(UaStatusCodes.BadCertificateUseNotAllowed, "The application certificate does not permit the required role.");
        }
        var san = certificate.Extensions[UaCertificateOids.SubjectAlternativeName];
        var uriFound = false;
        if (san != null)
        {
            var document = new AsnReader(san.RawData, AsnEncodingRules.DER);
            var names = document.ReadSequence();
            document.ThrowIfNotEmpty();
            while (names.HasData)
            {
                if (names.PeekTag().HasSameClassAndValue(UriTag))
                {
                    uriFound |= string.Equals(names.ReadCharacterString(UniversalTagNumber.IA5String, UriTag), applicationUri, StringComparison.Ordinal);
                }
                else
                {
                    names.ReadEncodedValue();
                }
            }
        }
        if (!uriFound)
        {
            throw new UaException(UaStatusCodes.BadCertificateUriInvalid, "The application URI does not match the certificate SAN.");
        }
        if (hostName != null && !certificate.MatchesHostname(hostName, allowWildcards: false, allowCommonName: false))
        {
            throw new UaException(UaStatusCodes.BadCertificateHostNameInvalid, "The endpoint host does not match the certificate SAN.");
        }
    }

    /// <summary>
    /// 构建仅由当前实例输入组成的完整链；接纳陌生链或直接信任叶只放宽根的信任归属，仍核对完整约束。
    /// </summary>
    /// <remarks>平台建链可能借用进程缓存；先逐项核对显式来源，再解释信任、用途和签名状态，缺失签发者始终准确报断链。</remarks>
    private void ValidateChain(X509Certificate2 certificate, DateTimeOffset now, bool server, ReadOnlySpan<X509Certificate2> additionalIssuers,
        Action<X509Certificate2>? validatedIdentity = null)
    {
        var owned = new List<X509Certificate2>(_trusted.Length + _issuers.Length);
        using var chain = new X509Chain();
        try
        {
            var directlyTrusted = Contains(_trusted, certificate.RawDataMemory.Span);
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationTime = now.UtcDateTime;
            chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.Zero;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid(server ? UaCertificateOids.ServerAuthentication : UaCertificateOids.ClientAuthentication));
            chain.ChainPolicy.VerificationFlags = directlyTrusted || _acceptUntrustedCertificates
                ? X509VerificationFlags.AllowUnknownCertificateAuthority : X509VerificationFlags.NoFlag;
            foreach (var encoded in _trusted)
            {
                var trusted = X509CertificateLoader.LoadCertificate(encoded);
                owned.Add(trusted);
                chain.ChainPolicy.CustomTrustStore.Add(trusted);
                chain.ChainPolicy.ExtraStore.Add(trusted);
            }
            foreach (var encoded in _issuers)
            {
                var issuer = X509CertificateLoader.LoadCertificate(encoded);
                owned.Add(issuer);
                chain.ChainPolicy.ExtraStore.Add(issuer);
            }
            foreach (var issuer in additionalIssuers)
            {
                chain.ChainPolicy.ExtraStore.Add(issuer);
            }
            var built = chain.Build(certificate);
            if (chain.ChainElements.Count == 0 || chain.ChainElements.Count > MaximumChainLength)
            {
                throw new UaException(UaStatusCodes.BadCertificateChainIncomplete, "The application certificate chain is incomplete or too deep.");
            }
            var terminal = chain.ChainElements[^1].Certificate;
            if (!terminal.IssuerName.RawData.AsSpan().SequenceEqual(terminal.SubjectName.RawData))
            {
                throw new UaException(UaStatusCodes.BadCertificateChainIncomplete, "The application certificate chain has no complete root.");
            }
            for (var index = 1; index < chain.ChainElements.Count; index++)
            {
                var current = chain.ChainElements[index].Certificate;
                if (!Contains(_trusted, current.RawDataMemory.Span) && !Contains(_issuers, current.RawDataMemory.Span)
                    && !Contains(additionalIssuers, current.RawDataMemory.Span))
                {
                    throw new UaException(UaStatusCodes.BadCertificateChainIncomplete, "The chain requires a certificate outside the explicit issuer snapshot.");
                }
            }
            if (!_acceptUntrustedCertificates && !directlyTrusted && !Contains(_trusted, terminal.RawDataMemory.Span))
            {
                throw new UaException(UaStatusCodes.BadCertificateUntrusted, "The application certificate chain is not explicitly trusted.");
            }
            for (var index = 1; index < chain.ChainElements.Count; index++)
            {
                ValidateTime(chain.ChainElements[index].Certificate, now, true);
                ValidateIssuer(chain.ChainElements[index].Certificate, server);
            }
            for (var index = 0; index < chain.ChainElements.Count; index++)
            {
                var element = chain.ChainElements[index];
                var current = element.Certificate;
                foreach (var status in element.ChainElementStatus)
                {
                    var flags = status.Status;
                    if ((flags & X509ChainStatusFlags.PartialChain) != 0)
                    {
                        throw new UaException(UaStatusCodes.BadCertificateChainIncomplete, "The application certificate chain has a missing issuer.");
                    }
                    if ((flags & X509ChainStatusFlags.UntrustedRoot) != 0 && !directlyTrusted && !_acceptUntrustedCertificates)
                    {
                        throw new UaException(UaStatusCodes.BadCertificateUntrusted, "The application certificate chain has no explicitly trusted root.");
                    }
                    if (index > 0 && (flags & X509ChainStatusFlags.NotValidForUsage) != 0)
                    {
                        throw new UaException(UaStatusCodes.BadCertificateIssuerUseNotAllowed, "An issuer does not permit the required application role.");
                    }
                    if ((flags & ~(X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.NotTimeValid)) != 0)
                    {
                        throw new UaException(UaStatusCodes.BadCertificateInvalid, "The application certificate chain failed signature, policy or constraint validation.");
                    }
                }
                var issuer = index + 1 < chain.ChainElements.Count ? chain.ChainElements[index + 1].Certificate : current;
                if (!current.IssuerName.RawData.AsSpan().SequenceEqual(issuer.SubjectName.RawData)
                    || !UaCertificateSignature.VerifyCertificate(current, issuer))
                {
                    throw new UaException(UaStatusCodes.BadCertificateInvalid, "An application certificate chain signature is invalid or unsupported.");
                }
                if (_checkRevocation && index + 1 < chain.ChainElements.Count)
                {
                    ValidateRevocation(current, issuer, now, index > 0);
                }
            }
            if (!built && !directlyTrusted)
            {
                throw new UaException(UaStatusCodes.BadCertificateInvalid, "The application certificate chain could not be built.");
            }
            if (validatedIdentity != null)
                foreach (var element in chain.ChainElements) validatedIdentity(element.Certificate);
        }
        finally
        {
            foreach (var item in owned)
            {
                item.Dispose();
            }
        }
    }

    /// <summary>
    /// 证书生效和失效边界都包含在有效区间，链每一项使用同一 UTC 时刻。
    /// </summary>
    private static void ValidateTime(X509Certificate2 certificate, DateTimeOffset now, bool issuer)
    {
        if (now.UtcDateTime < certificate.NotBefore.ToUniversalTime() || now.UtcDateTime > certificate.NotAfter.ToUniversalTime())
        {
            throw new UaException(issuer ? UaStatusCodes.BadCertificateIssuerTimeInvalid : UaStatusCodes.BadCertificateTimeInvalid,
                "A certificate is outside its validity interval.");
        }
    }

    /// <summary>
    /// 中间和根必须显式允许 CA 与证书签发，不能把普通应用证书作为链签发者。
    /// </summary>
    private static void ValidateIssuer(X509Certificate2 certificate, bool server)
    {
        var basic = certificate.Extensions[UaCertificateOids.BasicConstraints];
        var usage = certificate.Extensions[UaCertificateOids.KeyUsage];
        if (basic == null || !new X509BasicConstraintsExtension(basic, basic.Critical).CertificateAuthority
            || usage == null || (new X509KeyUsageExtension(usage, usage.Critical).KeyUsages & X509KeyUsageFlags.KeyCertSign) == 0)
        {
            throw new UaException(UaStatusCodes.BadCertificateIssuerUseNotAllowed, "An issuer does not permit certificate signing.");
        }
        var extended = certificate.Extensions[UaCertificateOids.ExtendedKeyUsage];
        if (extended != null)
        {
            var required = server ? UaCertificateOids.ServerAuthentication : UaCertificateOids.ClientAuthentication;
            var allowed = false;
            foreach (Oid purpose in new X509EnhancedKeyUsageExtension(extended, extended.Critical).EnhancedKeyUsages)
            {
                allowed |= purpose.Value == required || purpose.Value == UaCertificateOids.AnyExtendedKeyUsage;
            }
            if (!allowed)
            {
                throw new UaException(UaStatusCodes.BadCertificateIssuerUseNotAllowed, "An issuer does not permit the required application role.");
            }
        }
    }

    /// <summary>
    /// 先选择通过签发者认证的最新完整列表，再检查时效与冲突，旧空列表不能覆盖新撤销。
    /// </summary>
    private void ValidateRevocation(X509Certificate2 certificate, X509Certificate2 issuer, DateTimeOffset now, bool isIssuer)
    {
        UaCertificateRevocationList? latest = null;
        var ambiguous = false;
        foreach (var list in _revocations)
        {
            if (!list.AuthenticatesIssuer(issuer))
            {
                continue;
            }
            if (latest == null || list.Number > latest.Number
                || list.Number == latest.Number && list.ThisUpdate > latest.ThisUpdate)
            {
                latest = list;
                ambiguous = false;
            }
            else if (list.Number == latest.Number && list.ThisUpdate == latest.ThisUpdate && !list.HasSameContent(latest))
            {
                ambiguous = true;
            }
        }
        if (latest == null || ambiguous || !latest.IsCurrent(now))
        {
            throw new UaException(isIssuer ? UaStatusCodes.BadCertificateIssuerRevocationUnknown : UaStatusCodes.BadCertificateRevocationUnknown,
                "No authenticated and current complete CRL is available for the certificate.");
        }
        if (latest.IsRevoked(certificate))
        {
            throw new UaException(isIssuer ? UaStatusCodes.BadCertificateIssuerRevoked : UaStatusCodes.BadCertificateRevoked,
                "A certificate has been revoked by its issuer.");
        }
    }

    /// <summary>
    /// 按完整 DER 身份检查小型显式集合，不通过 Subject、短指纹或系统存储推断信任。
    /// </summary>
    private static bool Contains(byte[][] values, ReadOnlySpan<byte> value)
    {
        foreach (var current in values)
        {
            if (value.SequenceEqual(current))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 当前线上链只按完整 DER 提供临时签发者身份，不借用同名证书或授予信任。
    /// </summary>
    private static bool Contains(ReadOnlySpan<X509Certificate2> certificates, ReadOnlySpan<byte> value)
    {
        foreach (var certificate in certificates)
        {
            if (value.SequenceEqual(certificate.RawDataMemory.Span))
            {
                return true;
            }
        }
        return false;
    }
}
