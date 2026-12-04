using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 由源生成目录建立的ECC CBC只读计划，曲线和算法元数据不与连接私钥或派生材料共享生命周期。
/// </summary>
internal sealed class UaEccSecurityPolicy : UaEphemeralSecurityPolicy
{
    /// <summary>
    /// 平台探测只在首次实际使用此策略时进行，不在每次分块或查询目录时生成密钥。
    /// </summary>
    private readonly Lazy<bool> _supported;

    /// <summary>
    /// 每次OPN及续期生成新临时私钥所使用的命名曲线。
    /// </summary>
    internal ECCurve Curve { get; }

    /// <summary>
    /// 允许的主签名曲线OID，同位数但不同曲线族的身份不能互换。
    /// </summary>
    private readonly string _signatureCurveOid;

    /// <summary>
    /// 同曲线族的额外签名曲线OID，P256通道允许P384证书，P384通道仍只接受P384。
    /// </summary>
    private readonly string _compatibleSignatureCurveOid;

    /// <summary>
    /// 当前平台真实创建ECDH及ECDSA身份的能力，元数据存在本身不代表平台支持。
    /// </summary>
    internal override bool IsSupported => _supported.Value;

    /// <summary>
    /// ECDH原始秘密只包含固定宽度X坐标，不包含线上公钥的Y坐标。
    /// </summary>
    internal override int SharedSecretLength => NonceLength / 2;

    /// <summary>
    /// ECC应用叶只承担签名，OPN临时密钥使用独立ECDH身份，不要求KeyEncipherment。
    /// </summary>
    internal override X509KeyUsageFlags ApplicationKeyUsage => X509KeyUsageFlags.DigitalSignature;

    /// <summary>
    /// 用户密码使用会话独立的ECDH临时密钥，CreateSession必须请求当前用户策略的签名公钥。
    /// </summary>
    internal override UaExtensionObject UserNameKeyRequest => UaEphemeralSessionKey.Request(Uri);

    /// <summary>
    /// 只由完整生成契约建立计划，避免调用方将不同策略的曲线、摘要及长度拼接使用。
    /// </summary>
    internal UaEccSecurityPolicy(string uri, int signatureKeyLength, int encryptionKeyLength, int initializationVectorLength,
        int signatureLength, int nonceLength, int sessionNonceLength, int blockLength, int thumbprintLength,
        HashAlgorithmName signatureHash, ECCurve curve, ECCurve compatibleSignatureCurve, string signatureUri,
        bool enhanced = false, bool usesChaCha = false)
        : base(uri, signatureKeyLength, encryptionKeyLength, initializationVectorLength, signatureLength, nonceLength,
            sessionNonceLength, blockLength, thumbprintLength, signatureHash, signatureUri, enhanced, usesChaCha)
    {
        Curve = curve;
        _signatureCurveOid = curve.Oid.Value!;
        _compatibleSignatureCurveOid = compatibleSignatureCurve.Oid.Value!;
        _supported = new Lazy<bool>(ProbeSupport);
    }

    /// <summary>
    /// 从已完整生成的曲线计划建立AEAD变体，保留应用身份限制和独立会话挑战尺寸。
    /// </summary>
    internal UaEccSecurityPolicy(string uri, UaEccSecurityPolicy basis, int encryptionKeyLength,
        int initializationVectorLength, int signatureLength, bool usesChaCha)
        : this(uri, 0, encryptionKeyLength, initializationVectorLength, signatureLength, basis.NonceLength,
            basis.SessionNonceLength, basis.BlockLength, basis.ThumbprintLength, basis.SignatureHash,
            basis.Curve, ECCurve.CreateFromValue(basis._compatibleSignatureCurveOid), basis.SignatureUri, true, usesChaCha)
    {
    }

    /// <summary>
    /// 曲线计划只建立ECDH交换，不能因可用的RSA身份切换到有限域协议。
    /// </summary>
    internal override UaEphemeralKeyExchange CreateExchange() => new UaEccKeyExchange(this);

    /// <summary>
    /// 签名句柄必须先通过曲线族约束，核对失败时释放尚未交付的句柄。
    /// </summary>
    internal override AsymmetricAlgorithm OpenSignatureKey(X509Certificate2 certificate, bool privateKey)
    {
        var key = (privateKey ? certificate.GetECDsaPrivateKey() : certificate.GetECDsaPublicKey())
            ?? throw new UaException(UaStatusCodes.BadCertificateUseNotAllowed, "The selected certificate has no ECDSA signing key.");
        try
        {
            ValidateSignatureKey(key);
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>
    /// P1363包含等宽r和s，较强签名证书的尺寸不由通道协商曲线推测。
    /// </summary>
    internal override int SignatureSize(AsymmetricAlgorithm key) => key.KeySize / 8 * 2;

    /// <summary>
    /// 直接调用静态已知ECDSA类型及P1363格式，输出由构包者拥有。
    /// </summary>
    internal override bool TrySignHash(AsymmetricAlgorithm key, ReadOnlySpan<byte> hash, Span<byte> signature, out int written)
        => ((ECDsa)key).TrySignHash(hash, signature, DSASignatureFormat.IeeeP1363FixedFieldConcatenation, out written);

    /// <summary>
    /// 验证当前曲线的固定格式摘要签名，不接受DER形式替代。
    /// </summary>
    internal override bool VerifyHash(AsymmetricAlgorithm key, ReadOnlySpan<byte> hash, ReadOnlySpan<byte> signature)
        => signature.Length == SignatureSize(key)
            && ((ECDsa)key).VerifyHash(hash, signature, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    /// <summary>
    /// 为每条连接建立独占ECDSA签名上下文，临时ECDH身份在每代OPN重新生成。
    /// </summary>
    internal override UaMessageProtection CreateProtection(MessageSecurityMode mode, X509Certificate2 local, X509Certificate2 peer,
        ReadOnlyMemory<byte> localChain, ReadOnlyMemory<byte> peerChain)
        => new UaEphemeralMessageProtection(mode, local, peer, localChain, peerChain, this);

    /// <summary>
    /// 叶证书实际公钥必须为同族允许曲线，不能把RSA签名的ECC叶误认为RSA叶或相反。
    /// </summary>
    internal override void ValidateCertificateKey(X509Certificate2 certificate)
    {
        using var key = certificate.GetECDsaPublicKey()
            ?? throw new UaException(UaStatusCodes.BadCertificateUseNotAllowed, "The certificate requires an ECDSA public key.");
        ValidateSignatureKey(key);
    }

    /// <summary>
    /// 验证本地ECDSA私钥与公共叶匹配及算法可用，再建立自有证书句柄；不会导出任何私钥字节。
    /// </summary>
    internal override X509Certificate2 CreateIdentity(X509Certificate2 certificate, X509Certificate2 publicCertificate)
    {
        if (!IsSupported)
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The selected ECC curve is not supported by this platform.");
        using var key = certificate.GetECDsaPrivateKey()
            ?? throw new UaException(UaStatusCodes.BadCertificateInvalid, "The local certificate requires an ECDSA private key.");
        using var publicKey = publicCertificate.GetECDsaPublicKey()
            ?? throw new UaException(UaStatusCodes.BadCertificateInvalid, "The local certificate requires an ECDSA public key.");
        try
        {
            ReadOnlySpan<byte> probe = "UA security policy startup validation"u8;
            var signature = UaEccSignature.Sign(key, probe, this);
            if (!UaEccSignature.Verify(publicKey, probe, signature, this))
                throw new CryptographicException("The configured private key did not produce a valid policy signature.");
            return publicCertificate.CopyWithPrivateKey(key);
        }
        catch (CryptographicException exception)
        {
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The configured private key provider does not support the security policy.", exception);
        }
    }

    /// <summary>
    /// 会话证明使用独占ECDSA句柄，nonce仍是随机挑战而不是ECDH点。
    /// </summary>
    internal override SignatureData SignApplication(X509Certificate2 certificate, ReadOnlySpan<byte> peerCertificate, ReadOnlySpan<byte> nonce)
    {
        using var key = certificate.GetECDsaPrivateKey()
            ?? throw new UaException(UaStatusCodes.BadCertificateInvalid, "The local certificate requires an ECDSA private key.");
        return UaEccSignature.SignApplication(key, peerCertificate, nonce, this);
    }

    /// <summary>
    /// 验证应用或用户证书的固定格式ECDSA证明，曲线限制与通道策略一致。
    /// </summary>
    internal override void VerifyApplication(X509Certificate2 certificate, SignatureData? signature,
        ReadOnlySpan<byte> peerCertificate, ReadOnlySpan<byte> nonce)
    {
        using var key = certificate.GetECDsaPublicKey()
            ?? throw new UaException(UaStatusCodes.BadCertificateUseNotAllowed, "The peer certificate requires an ECDSA public key.");
        UaEccSignature.VerifyApplication(key, signature, peerCertificate, nonce, this);
    }

    /// <summary>
    /// 临时公钥使用已受信服务器叶验签，缺失或畸形响应不能自动使用通道ECDH公钥代替。
    /// </summary>
    internal override byte[] ReadUserNameKey(UaExtensionObject header, X509Certificate2 serverCertificate)
        => UaEphemeralSessionKey.ReadResponse(header, this, serverCertificate);

    /// <summary>
    /// ECC密码使用新发送方ECDH身份及签名密文封装；显式None用户策略仍要求加密通道。
    /// </summary>
    internal override UserNameIdentityToken EncryptUserName(UaUserNameIdentity identity, UserTokenPolicy tokenPolicy,
        X509Certificate2 sender, ReadOnlyMemory<byte> senderChain, X509Certificate2 receiver, ReadOnlySpan<byte> nonce,
        MessageSecurityMode mode, ReadOnlySpan<byte> ephemeralKey, TimeProvider timeProvider)
    {
        if (tokenPolicy.SecurityPolicyUri == UaSecurityPolicies.None)
            return UaUserNameToken.Plaintext(identity, tokenPolicy.PolicyId, mode);
        return UaEccEncryptedSecret.Encrypt(identity, tokenPolicy.PolicyId, this, sender, senderChain, ephemeralKey, nonce, timeProvider);
    }

    /// <summary>
    /// 会话私钥必须与用户策略完全一致，错误或缺失不能改用通道密钥或明文密码。
    /// </summary>
    internal override void ValidateUserName(UserNameIdentityToken token, X509Certificate2 receiver, X509Certificate2 sender,
        ReadOnlySpan<byte> nonce, UaEphemeralSessionKey? sessionKey, UaUserNameValidator validator, TimeProvider timeProvider)
    {
        if (sessionKey?.Policy.Uri != Uri)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The username token does not match an available ECC session key.");
        UaEccEncryptedSecret.Validate(token, sessionKey, sender, nonce, timeProvider, validator);
    }

    /// <summary>
    /// 真实检查证书曲线身份；允许同族较强签名密钥，不允许把跨族或较弱密钥用于所选策略。
    /// </summary>
    internal void ValidateSignatureKey(ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var oid = key.ExportParameters(false).Curve.Oid.Value;
        if (oid == null || oid != _signatureCurveOid && oid != _compatibleSignatureCurveOid)
            throw new UaException(UaStatusCodes.BadCertificateUseNotAllowed, "The ECDSA certificate curve does not match the selected security policy.");
    }

    /// <summary>
    /// 探测仅创建当前曲线族的真实BCL句柄，无法使用时不公布一个只能在编码时失败的策略能力。
    /// </summary>
    private bool ProbeSupport()
    {
        try
        {
            using var agreement = ECDiffieHellman.Create(Curve);
            using var signature = ECDsa.Create(Curve);
            return agreement.KeySize * 2 / 8 == NonceLength && signature.KeySize == agreement.KeySize
                && (!AuthenticatedEncryption || (UsesChaCha ? ChaCha20Poly1305.IsSupported : AesGcm.IsSupported));
        }
        catch (Exception exception) when (exception is CryptographicException or PlatformNotSupportedException or NotSupportedException)
        {
            return false;
        }
    }
}
