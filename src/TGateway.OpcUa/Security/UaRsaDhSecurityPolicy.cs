using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 源生成的RSA-DH增强策略，应用证书只签名，原生FFDHE3072独立协商对称密钥。
/// </summary>
internal sealed class UaRsaDhSecurityPolicy : UaEphemeralSecurityPolicy
{
    /// <summary>
    /// 原生FFDHE平台能力只探测一次，不在每个策略或每代OPN重复建立探测私钥。
    /// </summary>
    private static readonly Lazy<bool> AgreementSupported = new(UaFfdheKeyExchange.ProbeSupport);

    /// <summary>
    /// 固定目录允许的最小RSA签名密钥位数，与临时DH域尺寸独立。
    /// </summary>
    internal int MinimumKeyLength { get; }

    /// <summary>
    /// 固定目录允许的最大RSA签名密钥位数，线上签名按实际证书宽度编码。
    /// </summary>
    internal int MaximumKeyLength { get; }

    /// <summary>
    /// 当前策略要求的PKCS1签名填充，不使用RSA-OAEP或PSS替代标准合同。
    /// </summary>
    private readonly RSASignaturePadding _signaturePadding;

    /// <summary>
    /// 所需AEAD及原生DH都可用才允许在本平台建立连接或会话交换。
    /// </summary>
    internal override bool IsSupported => (UsesChaCha ? ChaCha20Poly1305.IsSupported : AesGcm.IsSupported)
        && AgreementSupported.Value;

    /// <summary>
    /// 完整有限域原始秘密为384字节，增强续期必须保留全部字节而不是SHA256摘要尺寸。
    /// </summary>
    internal override int SharedSecretLength => NonceLength;

    /// <summary>
    /// RSA应用叶仅用于签名；OPN及密码不会使用它进行RSA非对称加密。
    /// </summary>
    internal override X509KeyUsageFlags ApplicationKeyUsage => X509KeyUsageFlags.DigitalSignature;

    /// <summary>
    /// 标准会话参数沿用ECDHPolicyUri和ECDHKey名称，RSA-DH同样请求独立签名的临时公钥。
    /// </summary>
    internal override UaExtensionObject UserNameKeyRequest => UaEphemeralSessionKey.Request(Uri);

    /// <summary>
    /// 只接受完整生成声明，HMAC密钥长度固定为零，增强合同在构造后不能切换。
    /// </summary>
    internal UaRsaDhSecurityPolicy(string uri, int encryptionKeyLength, int initializationVectorLength,
        int signatureLength, int nonceLength, int sessionNonceLength, int blockLength, int thumbprintLength,
        int minimumKeyLength, int maximumKeyLength, HashAlgorithmName hash, RSASignaturePadding padding,
        string signatureUri, bool usesChaCha)
        : base(uri, 0, encryptionKeyLength, initializationVectorLength, signatureLength, nonceLength,
            sessionNonceLength, blockLength, thumbprintLength, hash, signatureUri, true, usesChaCha)
    {
        MinimumKeyLength = minimumKeyLength;
        MaximumKeyLength = maximumKeyLength;
        _signaturePadding = padding;
    }

    /// <summary>
    /// 每代握手和每次密码封装各自拥有原生临时DH私钥，不复用应用RSA私钥。
    /// </summary>
    internal override UaEphemeralKeyExchange CreateExchange() => new UaFfdheKeyExchange(this);

    /// <summary>
    /// OPN复用临时协商保护合同，完整RSA签名占用按证书尺寸预留，无RSA加密及填充。
    /// </summary>
    internal override UaMessageProtection CreateProtection(MessageSecurityMode mode, X509Certificate2 local, X509Certificate2 peer,
        ReadOnlyMemory<byte> localChain, ReadOnlyMemory<byte> peerChain)
        => new UaEphemeralMessageProtection(mode, local, peer, localChain, peerChain, this);

    /// <summary>
    /// 取得独占RSA签验句柄并立即核对策略允许尺寸，失败释放未交付句柄。
    /// </summary>
    internal override AsymmetricAlgorithm OpenSignatureKey(X509Certificate2 certificate, bool privateKey)
    {
        var key = (privateKey ? certificate.GetRSAPrivateKey() : certificate.GetRSAPublicKey())
            ?? throw new UaException(UaStatusCodes.BadCertificateUseNotAllowed, "The selected certificate has no RSA signing key.");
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
    /// RSA签名宽度等于模数字节数，不按DH公钥、摘要或对称tag的宽度推断。
    /// </summary>
    internal override int SignatureSize(AsymmetricAlgorithm key) => key.KeySize / 8;

    /// <summary>
    /// 直接将固定PKCS1-SHA256签名写入最终输出，无运行时算法名称工厂。
    /// </summary>
    internal override bool TrySignHash(AsymmetricAlgorithm key, ReadOnlySpan<byte> hash, Span<byte> signature, out int written)
        => ((RSA)key).TrySignHash(hash, signature, SignatureHash, _signaturePadding, out written);

    /// <summary>
    /// 完整模数宽度及固定填充缺一不可，截短或PSS签名不能作为当前策略证明。
    /// </summary>
    internal override bool VerifyHash(AsymmetricAlgorithm key, ReadOnlySpan<byte> hash, ReadOnlySpan<byte> signature)
        => signature.Length == SignatureSize(key) && ((RSA)key).VerifyHash(hash, signature, SignatureHash, _signaturePadding);

    /// <summary>
    /// 核对叶公钥实际算法与尺寸，不以签发者签名算法推断叶证书类型。
    /// </summary>
    internal override void ValidateCertificateKey(X509Certificate2 certificate)
    {
        using var key = OpenSignatureKey(certificate, false);
    }

    /// <summary>
    /// 真实签验匹配本地私钥及公开叶，不执行RSA加密探测，不导出私有参数。
    /// </summary>
    internal override X509Certificate2 CreateIdentity(X509Certificate2 certificate, X509Certificate2 publicCertificate)
    {
        if (!IsSupported)
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The selected RSA-DH policy is not supported by this platform.");
        using var key = OpenSignatureKey(certificate, true);
        using var publicKey = OpenSignatureKey(publicCertificate, false);
        Span<byte> signature = stackalloc byte[SignatureSize(key)];
        ReadOnlySpan<byte> probe = "UA security policy startup validation"u8;
        try
        {
            if (!TrySignData(key, probe, signature, out var written) || written != signature.Length
                || !VerifyData(publicKey, probe, signature))
                throw new CryptographicException("The configured RSA key did not produce a valid policy signature.");
            return publicCertificate.CopyWithPrivateKey((RSA)key);
        }
        catch (CryptographicException exception)
        {
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The configured RSA provider does not support the security policy.", exception);
        }
    }

    /// <summary>
    /// 会话分段摘要使用32字节SHA256，不能采用16字节tag或384字节DH秘密尺寸。
    /// </summary>
    internal override SignatureData SignApplication(X509Certificate2 certificate, ReadOnlySpan<byte> peerCertificate, ReadOnlySpan<byte> nonce)
    {
        using var key = OpenSignatureKey(certificate, true);
        Span<byte> digest = stackalloc byte[DigestLength];
        HashApplication(peerCertificate, nonce, digest);
        return new SignatureData { Algorithm = SignatureUri, Signature = ((RSA)key).SignHash(digest, SignatureHash, _signaturePadding) };
    }

    /// <summary>
    /// 精确认证应用或用户证书证明，算法身份、完整签名和挑战任一不匹配都拒绝激活。
    /// </summary>
    internal override void VerifyApplication(X509Certificate2 certificate, SignatureData? signature,
        ReadOnlySpan<byte> peerCertificate, ReadOnlySpan<byte> nonce)
    {
        using var key = OpenSignatureKey(certificate, false);
        Span<byte> digest = stackalloc byte[DigestLength];
        HashApplication(peerCertificate, nonce, digest);
        try
        {
            if (signature?.Algorithm != SignatureUri || signature.Signature == null || !VerifyHash(key, digest, signature.Signature))
                throw new UaException(UaStatusCodes.BadApplicationSignatureInvalid, "The RSA-DH application signature does not match its certificate and nonce.");
        }
        catch (CryptographicException exception)
        {
            throw new UaException(UaStatusCodes.BadApplicationSignatureInvalid, "The RSA-DH application signature could not be verified.", exception);
        }
    }

    /// <summary>
    /// 临时会话DH公钥必须由已受信服务器RSA叶签署，不能借用通道公钥代替响应。
    /// </summary>
    internal override byte[] ReadUserNameKey(UaExtensionObject header, X509Certificate2 serverCertificate)
        => UaEphemeralSessionKey.ReadResponse(header, this, serverCertificate);

    /// <summary>
    /// RSA-DH按标准EccEncryptedSecret封装密码，显式None用户策略仍沿用加密通道约束。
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
    /// 只接受会话为相同策略保留的临时私钥，完整认证解密通过前不调用账户验证。
    /// </summary>
    internal override void ValidateUserName(UserNameIdentityToken token, X509Certificate2 receiver, X509Certificate2 sender,
        ReadOnlySpan<byte> nonce, UaEphemeralSessionKey? sessionKey, UaUserNameValidator validator, TimeProvider timeProvider)
    {
        if (sessionKey?.Policy.Uri != Uri)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The username token does not match an available RSA-DH session key.");
        UaEccEncryptedSecret.Validate(token, sessionKey, sender, nonce, timeProvider, validator);
    }

    /// <summary>
    /// 固定生成计划限制签名尺寸，避免绕过证书身份层使用弱RSA或无界栈空间。
    /// </summary>
    private void ValidateSignatureKey(RSA key)
    {
        if (key.KeySize < MinimumKeyLength || key.KeySize > MaximumKeyLength)
            throw new UaException(UaStatusCodes.BadCertificateUseNotAllowed, "The RSA signing key does not match the selected RSA-DH policy.");
    }

    /// <summary>
    /// 精确证书字节和非零有界会话挑战流式进入摘要，不物化完整证书与nonce拼接。
    /// </summary>
    private void HashApplication(ReadOnlySpan<byte> certificate, ReadOnlySpan<byte> nonce, Span<byte> digest)
    {
        if (certificate.IsEmpty || certificate.Length > UaCertificateChain.MaximumEncodedLength)
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The RSA-DH application signature requires a bounded certificate identity.");
        ValidateSessionNonce(nonce);
        using var hash = IncrementalHash.CreateHash(SignatureHash);
        hash.AppendData(certificate);
        hash.AppendData(nonce);
        hash.GetHashAndReset(digest);
    }
}
