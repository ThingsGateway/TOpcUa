using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 源生成目录创建的不可变RSA摘要与CBC策略计划，连接只持有引用，不逐块解析URI或构造算法。
/// </summary>
internal sealed class UaRsaSecurityPolicy : UaSecurityPolicy
{
    /// <summary>
    /// 当前策略允许的最小 RSA 位数。
    /// </summary>
    internal int MinimumKeyLength { get; }

    /// <summary>
    /// 当前策略允许的最大 RSA 位数。
    /// </summary>
    internal int MaximumKeyLength { get; }

    /// <summary>
    /// RSA加密填充决定的每块明文开销，不能从签名摘要推断。
    /// </summary>
    internal int EncryptionOverhead { get; }

    /// <summary>
    /// 超过此 RSA 位数时，UA 非对称填充增加高位计数字节。
    /// </summary>
    internal int ExtraPaddingKeyLength { get; }

    /// <summary>
    /// 每方向完整派生存储的长度，在创建策略时固定。
    /// </summary>
    internal int KeyMaterialLength { get; }

    /// <summary>
    /// OPN 及会话应用签名的 PKCS1 或 PSS 填充选择。
    /// </summary>
    internal RSASignaturePadding SignaturePadding { get; }

    /// <summary>
    /// OPN加密的PKCS1或OAEP选择，不依赖反射算法工厂。
    /// </summary>
    internal RSAEncryptionPadding EncryptionPadding { get; }

    /// <summary>
    /// 用户名密码令牌必须呈现的 RSA 加密算法身份，由同一源生成策略固定。
    /// </summary>
    internal string EncryptionUri { get; }

    /// <summary>
    /// RSA应用叶既要签名也要封装OPN密钥材料，用户叶仍由验证器单独要求签名用途。
    /// </summary>
    internal override X509KeyUsageFlags ApplicationKeyUsage => X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment;

    /// <summary>
    /// 只由生成目录以受审查参数建立计划，实例没有连接、私钥或可变派生材料。
    /// </summary>
    internal UaRsaSecurityPolicy(string uri, int signatureKeyLength, int encryptionKeyLength, int initializationVectorLength,
        int signatureLength, int nonceLength, int minimumKeyLength, int maximumKeyLength, int encryptionOverhead,
        int blockLength, int thumbprintLength, int extraPaddingKeyLength, HashAlgorithmName signatureHash,
        RSASignaturePadding signaturePadding, RSAEncryptionPadding encryptionPadding, string signatureUri, string encryptionUri, int sessionNonceLength)
        : base(uri, signatureKeyLength, encryptionKeyLength, initializationVectorLength, signatureLength, nonceLength,
            sessionNonceLength, blockLength, thumbprintLength, signatureHash, signatureUri)
    {
        MinimumKeyLength = minimumKeyLength;
        MaximumKeyLength = maximumKeyLength;
        EncryptionOverhead = encryptionOverhead;
        ExtraPaddingKeyLength = extraPaddingKeyLength;
        SignaturePadding = signaturePadding;
        EncryptionPadding = encryptionPadding;
        EncryptionUri = encryptionUri;
        KeyMaterialLength = checked(signatureKeyLength + encryptionKeyLength + initializationVectorLength);
    }

    /// <summary>
    /// 每条连接拥有独立RSA句柄及OPN头，对称材料由通道Token分别拥有。
    /// </summary>
    internal override UaMessageProtection CreateProtection(MessageSecurityMode mode, X509Certificate2 local, X509Certificate2 peer,
        ReadOnlyMemory<byte> localChain, ReadOnlyMemory<byte> peerChain)
        => new UaRsaSha256Protection(mode, local, peer, localChain, peerChain, this);

    /// <summary>
    /// 证书叶必须包含所选策略允许的实际RSA公钥，不能只按证书签名算法判断叶密钥类型。
    /// </summary>
    internal override void ValidateCertificateKey(X509Certificate2 certificate)
    {
        using var key = certificate.GetRSAPublicKey();
        if (key == null || key.KeySize < MinimumKeyLength || key.KeySize > MaximumKeyLength)
            throw new UaException(UaStatusCodes.BadCertificateUseNotAllowed, "The certificate RSA key does not match the selected security policy.");
    }

    /// <summary>
    /// 真实签验和加解密探测所选策略，匹配后返回不接管调用方证书的自有私钥身份。
    /// </summary>
    internal override X509Certificate2 CreateIdentity(X509Certificate2 certificate, X509Certificate2 publicCertificate)
    {
        using var key = certificate.GetRSAPrivateKey()
            ?? throw new UaException(UaStatusCodes.BadCertificateInvalid, "The local certificate requires an RSA private key.");
        using var publicKey = publicCertificate.GetRSAPublicKey()
            ?? throw new UaException(UaStatusCodes.BadCertificateInvalid, "The local certificate requires an RSA public key.");
        ReadOnlySpan<byte> probe = "UA security policy startup validation"u8;
        var length = UaRsaSha256.GetEncryptedLength(publicKey, probe.Length, this);
        Span<byte> signature = stackalloc byte[length];
        Span<byte> encrypted = stackalloc byte[length];
        Span<byte> plaintext = stackalloc byte[length];
        try
        {
            var written = UaRsaSha256.SignAsymmetric(key, probe, signature, this);
            if (!UaRsaSha256.VerifyAsymmetric(publicKey, probe, signature[..written], this))
                throw new CryptographicException("The configured private key did not produce a valid policy signature.");
            written = UaRsaSha256.EncryptAsymmetric(publicKey, probe, encrypted, this);
            var count = UaRsaSha256.DecryptAsymmetric(key, encrypted[..written], plaintext, this);
            if (!plaintext[..count].SequenceEqual(probe))
                throw new CryptographicException("The configured private key did not decrypt the policy challenge.");
            return publicCertificate.CopyWithPrivateKey(key);
        }
        catch (CryptographicException exception)
        {
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The configured private key provider does not support the security policy.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(signature);
            CryptographicOperations.ZeroMemory(encrypted);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// 取得本次调用独占私钥句柄，精确签署会话身份及挑战后立即释放。
    /// </summary>
    internal override SignatureData SignApplication(X509Certificate2 certificate, ReadOnlySpan<byte> peerCertificate, ReadOnlySpan<byte> nonce)
    {
        using var key = certificate.GetRSAPrivateKey()
            ?? throw new UaException(UaStatusCodes.BadCertificateInvalid, "The local certificate requires an RSA private key.");
        return UaApplicationSignature.Sign(key, peerCertificate, nonce, this);
    }

    /// <summary>
    /// 只用已选择证书的RSA公钥验证应用证明，证书信任仍在进入会话之前完成。
    /// </summary>
    internal override void VerifyApplication(X509Certificate2 certificate, SignatureData? signature,
        ReadOnlySpan<byte> peerCertificate, ReadOnlySpan<byte> nonce)
    {
        using var key = certificate.GetRSAPublicKey()
            ?? throw new UaException(UaStatusCodes.BadCertificateUseNotAllowed, "The peer certificate requires an RSA public key.");
        UaApplicationSignature.Verify(key, signature, peerCertificate, nonce, this);
    }

    /// <summary>
    /// RSA用户名使用所选RSA加密计划，长密码自动采用认证混合封装，不借用应用签名私钥。
    /// </summary>
    internal override UserNameIdentityToken EncryptUserName(UaUserNameIdentity identity, UserTokenPolicy tokenPolicy,
        X509Certificate2 sender, ReadOnlyMemory<byte> senderChain, X509Certificate2 receiver, ReadOnlySpan<byte> nonce,
        MessageSecurityMode mode, ReadOnlySpan<byte> ephemeralKey, TimeProvider timeProvider)
    {
        using var key = receiver.GetRSAPublicKey()
            ?? throw new UaException(UaStatusCodes.BadCertificateUseNotAllowed, "The receiving certificate has no RSA encryption key.");
        return UaUserNameToken.Encrypt(identity, tokenPolicy, this, key, nonce, mode, receiver.RawDataMemory.Span, timeProvider);
    }

    /// <summary>
    /// RSA用户名只借用当前接收证书的私钥句柄，通道及会话临时密钥不参与解封装。
    /// </summary>
    internal override void ValidateUserName(UserNameIdentityToken token, X509Certificate2 receiver, X509Certificate2 sender,
        ReadOnlySpan<byte> nonce, UaEphemeralSessionKey? sessionKey, UaUserNameValidator validator, TimeProvider timeProvider)
    {
        using var key = receiver.GetRSAPrivateKey()
            ?? throw new UaException(UaStatusCodes.BadCertificateInvalid, "The receiving certificate has no RSA private key.");
        UaUserNameToken.Validate(token, this, key, nonce, validator, receiver.RawDataMemory.Span, timeProvider);
    }

    /// <summary>
    /// 只接受编译进生产链路的完整策略，未知、空值和 None 不会回退为已有密码配置。
    /// </summary>
    internal new static UaRsaSecurityPolicy Resolve(string? uri)
    {
        return UaRsaSecurityPolicies.Get(uri)
            ?? throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The requested RSA security policy is not implemented.");
    }
}
