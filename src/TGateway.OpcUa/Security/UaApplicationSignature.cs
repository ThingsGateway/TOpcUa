using System;
using System.Security.Cryptography;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// RSA会话应用签名，按生成的摘要及PKCS1/PSS算法认证精确的对端证书字节和新鲜随机数。
/// </summary>
internal static class UaApplicationSignature
{
    /// <summary>
    /// 接受更长随机数但保持有界输入，避免握手把未受限内容保留为会话状态。
    /// </summary>
    internal const int MaximumNonceLength = 1024;

    /// <summary>
    /// 检查策略最少长度、全零输入和上一轮重用，调用方在验签成功后才保存新随机数。
    /// </summary>
    internal static void ValidateNonce(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> previous = default, UaRsaSecurityPolicy? policy = null)
    {
        policy ??= UaRsaSecurityPolicies.Basic256Sha256;
        if (nonce.Length < policy.NonceLength || nonce.Length > MaximumNonceLength)
        {
            throw new UaException(UaStatusCodes.BadNonceInvalid, "The application nonce length does not match the security policy.");
        }
        var combined = 0;
        foreach (var value in nonce)
        {
            combined |= value;
        }
        if (combined == 0 || !previous.IsEmpty && CryptographicOperations.FixedTimeEquals(nonce, previous))
        {
            throw new UaException(UaStatusCodes.BadNonceInvalid, "The application nonce is invalid or has been reused.");
        }
    }

    /// <summary>
    /// 会话挑战另有32字节下界，不能因显式传统通道允许16字节而缩短会话或用户身份挑战。
    /// </summary>
    internal static void ValidateSessionNonce(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> previous = default, UaRsaSecurityPolicy? policy = null)
    {
        policy ??= UaRsaSecurityPolicies.Basic256Sha256;
        if (nonce.Length < policy.SessionNonceLength)
            throw new UaException(UaStatusCodes.BadNonceInvalid, "The session nonce is shorter than the required application challenge.");
        ValidateNonce(nonce, previous, policy);
    }

    /// <summary>
    /// 本地私钥直接签署证书 DER 与 nonce 的串联摘要，不以重编码证书替换线上原文。
    /// </summary>
    internal static SignatureData Sign(RSA key, ReadOnlySpan<byte> certificate, ReadOnlySpan<byte> nonce, UaRsaSecurityPolicy? policy = null)
    {
        policy ??= UaRsaSecurityPolicies.Basic256Sha256;
        ArgumentNullException.ThrowIfNull(key);
        ValidateSessionNonce(nonce, policy: policy);
        ValidateKey(key, policy);
        Span<byte> digest = stackalloc byte[policy.SignatureLength];
        Hash(certificate, nonce, digest, policy);
        return new SignatureData
        {
            Algorithm = policy.SignatureUri,
            Signature = key.SignHash(digest, policy.SignatureHash, policy.SignaturePadding)
        };
    }

    /// <summary>
    /// 对端公钥验证实际会话签名，算法、证书和 nonce 任一变化都不能激活会话。
    /// </summary>
    internal static void Verify(RSA key, SignatureData? signature, ReadOnlySpan<byte> certificate, ReadOnlySpan<byte> nonce,
        UaRsaSecurityPolicy? policy = null)
    {
        policy ??= UaRsaSecurityPolicies.Basic256Sha256;
        ArgumentNullException.ThrowIfNull(key);
        ValidateSessionNonce(nonce, policy: policy);
        ValidateKey(key, policy);
        try
        {
            Span<byte> digest = stackalloc byte[policy.SignatureLength];
            Hash(certificate, nonce, digest, policy);
            if (signature == null || signature.Algorithm != policy.SignatureUri || signature.Signature == null
                || !key.VerifyHash(digest, signature.Signature, policy.SignatureHash, policy.SignaturePadding))
            {
                throw new UaException(UaStatusCodes.BadApplicationSignatureInvalid, "The application signature does not match its certificate and nonce.");
            }
        }
        catch (CryptographicException exception)
        {
            throw new UaException(UaStatusCodes.BadApplicationSignatureInvalid, "The application signature could not be verified.", exception);
        }
    }

    /// <summary>
    /// 分段写入策略选定的摘要状态，避免为签名额外拼接完整证书链和nonce。
    /// </summary>
    private static void Hash(ReadOnlySpan<byte> certificate, ReadOnlySpan<byte> nonce, Span<byte> destination, UaRsaSecurityPolicy policy)
    {
        if (certificate.IsEmpty || certificate.Length > UaCertificateChain.MaximumEncodedLength)
        {
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The application signature requires a bounded certificate identity.");
        }
        using var hash = IncrementalHash.CreateHash(policy.SignatureHash);
        hash.AppendData(certificate);
        hash.AppendData(nonce);
        hash.GetHashAndReset(destination);
    }

    /// <summary>
    /// 会话应用签名使用策略限定的 RSA 尺寸，不能绕过身份层接受弱密钥。
    /// </summary>
    private static void ValidateKey(RSA key, UaRsaSecurityPolicy policy)
    {
        if (key.KeySize < policy.MinimumKeyLength || key.KeySize > policy.MaximumKeyLength)
        {
            throw new UaException(UaStatusCodes.BadCertificateUseNotAllowed, "The application signature key does not match the security policy.");
        }
    }
}
