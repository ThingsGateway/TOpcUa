using System;
using System.Security.Cryptography;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// ECC的OPN及应用签名共用定长P1363格式；证书本身的X.509 DER签名由证书验证器处理。
/// </summary>
internal static class UaEccSignature
{
    /// <summary>
    /// 对完整线上OPN认证字节签名，密钥仍由调用方拥有，返回数组的所有权交给构包者。
    /// </summary>
    internal static byte[] Sign(ECDsa key, ReadOnlySpan<byte> data, UaEccSecurityPolicy policy)
    {
        policy.ValidateSignatureKey(key);
        return key.SignData(data, policy.SignatureHash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    /// <summary>
    /// 只接受同策略曲线及完整P1363签名，DER格式和截短签名不能被宽松解释为合法证明。
    /// </summary>
    internal static bool Verify(ECDsa key, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, UaEccSecurityPolicy policy)
    {
        policy.ValidateSignatureKey(key);
        if (signature.Length != key.KeySize / 8 * 2)
            return false;
        try
        {
            return key.VerifyData(data, signature, policy.SignatureHash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>
    /// 分段摘要精确证书字节和会话挑战，避免额外拼接完整链及nonce的大数组。
    /// </summary>
    internal static SignatureData SignApplication(ECDsa key, ReadOnlySpan<byte> certificate, ReadOnlySpan<byte> nonce, UaEccSecurityPolicy policy)
    {
        policy.ValidateSignatureKey(key);
        Span<byte> digest = stackalloc byte[policy.DigestLength];
        HashApplication(certificate, nonce, digest, policy);
        return new SignatureData { Algorithm = policy.SignatureUri,
            Signature = key.SignHash(digest, DSASignatureFormat.IeeeP1363FixedFieldConcatenation) };
    }

    /// <summary>
    /// 标准算法身份和完整挑战必须一致；失败不能由调用方当作认证成功或续命依据。
    /// </summary>
    internal static void VerifyApplication(ECDsa key, SignatureData? signature, ReadOnlySpan<byte> certificate,
        ReadOnlySpan<byte> nonce, UaEccSecurityPolicy policy)
    {
        policy.ValidateSignatureKey(key);
        Span<byte> digest = stackalloc byte[policy.DigestLength];
        HashApplication(certificate, nonce, digest, policy);
        try
        {
            if (signature?.Algorithm != policy.SignatureUri || signature.Signature?.Length != key.KeySize / 8 * 2
                || !key.VerifyHash(digest, signature.Signature, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw new UaException(UaStatusCodes.BadApplicationSignatureInvalid, "The ECDSA application signature does not match its certificate and nonce.");
        }
        catch (CryptographicException exception)
        {
            throw new UaException(UaStatusCodes.BadApplicationSignatureInvalid, "The ECDSA application signature could not be verified.", exception);
        }
    }

    /// <summary>
    /// 应用挑战必须有界、非零且达到会话下界；证书字节必须完整且符合既有链总预算。
    /// </summary>
    private static void HashApplication(ReadOnlySpan<byte> certificate, ReadOnlySpan<byte> nonce, Span<byte> digest, UaEccSecurityPolicy policy)
    {
        if (certificate.IsEmpty || certificate.Length > UaCertificateChain.MaximumEncodedLength)
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The ECDSA application signature requires a bounded certificate identity.");
        if (nonce.Length < policy.SessionNonceLength || nonce.Length > UaApplicationSignature.MaximumNonceLength)
            throw new UaException(UaStatusCodes.BadNonceInvalid, "The ECDSA session nonce has an invalid length.");
        var combined = 0;
        foreach (var value in nonce)
            combined |= value;
        if (combined == 0)
            throw new UaException(UaStatusCodes.BadNonceInvalid, "The ECDSA session nonce cannot be all zero.");
        using var hash = IncrementalHash.CreateHash(policy.SignatureHash);
        hash.AppendData(certificate);
        hash.AppendData(nonce);
        hash.GetHashAndReset(digest);
    }
}
