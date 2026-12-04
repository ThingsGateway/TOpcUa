using System;
using System.Security.Cryptography;

namespace TGateway.OpcUa;

/// <summary>
/// 传统RSA/CBC策略的共享无连接密码原语；摘要和尺寸来自源生成计划，借用缓冲及RSA而不持有密钥。
/// </summary>
internal static class UaRsaSha256
{
    /// <summary>
    /// 默认 Basic256Sha256 每方向的材料长度；显式策略按其生成计划分配。
    /// </summary>
    internal const int KeyMaterialLength = UaBasic256Sha256Parameters.DerivedSignatureKeyLength
        + UaBasic256Sha256Parameters.SymmetricEncryptionKeyLength + UaBasic256Sha256Parameters.InitializationVectorLength;

    /// <summary>
    /// 在写入前检查双方尺寸和别名，分别按服务端 nonce 为客户端 secret、客户端 nonce 为服务端 secret 派生。
    /// </summary>
    internal static void DeriveKeys(ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce, Span<byte> clientKeys, Span<byte> serverKeys,
        UaRsaSecurityPolicy? policy = null)
    {
        policy ??= UaRsaSecurityPolicies.Basic256Sha256;
        if (clientNonce.Length < policy.NonceLength || serverNonce.Length < policy.NonceLength
            || clientKeys.Length != policy.KeyMaterialLength || serverKeys.Length != policy.KeyMaterialLength)
            throw new ArgumentException("Invalid RSA CBC nonce or key material length.");
        if (clientKeys.Overlaps(serverKeys) || clientNonce.Overlaps(clientKeys) || clientNonce.Overlaps(serverKeys)
            || serverNonce.Overlaps(clientKeys) || serverNonce.Overlaps(serverKeys))
            throw new ArgumentException("Nonce and derived key output buffers must not overlap.");
        try
        {
            Derive(serverNonce, clientNonce, clientKeys, policy);
            Derive(clientNonce, serverNonce, serverKeys, policy);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(clientKeys);
            CryptographicOperations.ZeroMemory(serverKeys);
            throw;
        }
    }

    /// <summary>
    /// 每个方向按计划复用P_SHA1或P_SHA256的HMAC状态，分段输入避免拼接nonce，最后清除栈中秘密。
    /// </summary>
    private static void Derive(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> seed, Span<byte> destination, UaRsaSecurityPolicy policy)
    {
        Span<byte> a = stackalloc byte[policy.SignatureLength];
        Span<byte> block = stackalloc byte[policy.SignatureLength];
        using var hmac = IncrementalHash.CreateHMAC(policy.SignatureHash, secret);
        try
        {
            hmac.AppendData(seed);
            hmac.GetHashAndReset(a);
            var offset = 0;
            while (offset < destination.Length)
            {
                hmac.AppendData(a);
                hmac.AppendData(seed);
                hmac.GetHashAndReset(block);
                var count = Math.Min(block.Length, destination.Length - offset);
                block[..count].CopyTo(destination[offset..]);
                offset += count;
                if (offset < destination.Length)
                {
                    hmac.AppendData(a);
                    hmac.GetHashAndReset(a);
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(a);
            CryptographicOperations.ZeroMemory(block);
        }
    }

    /// <summary>
    /// 写出完整 HMAC，不允许输出覆盖借用的输入或密钥，也不改写输出尾部。
    /// </summary>
    internal static void Sign(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data, Span<byte> signature, UaRsaSecurityPolicy? policy = null)
    {
        UaCbcCryptography.Sign(key, data, signature, policy ?? UaRsaSecurityPolicies.Basic256Sha256);
    }

    /// <summary>
    /// 只接受完整签名并使用定时比较；计算出的临时 MAC 不跨调用保存。
    /// </summary>
    internal static bool Verify(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, UaRsaSecurityPolicy? policy = null)
    {
        return UaCbcCryptography.Verify(key, data, signature, policy ?? UaRsaSecurityPolicies.Basic256Sha256);
    }

    /// <summary>
    /// 以无自动填充 CBC 加密完整明文块，允许原位处理；UA 填充与消息签名由上层显式组织。
    /// </summary>
    internal static int Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext,
        UaRsaSecurityPolicy? policy = null)
    {
        return UaCbcCryptography.Encrypt(key, iv, plaintext, ciphertext, policy ?? UaRsaSecurityPolicies.Basic256Sha256);
    }

    /// <summary>
    /// 解密完整 CBC 块但不声称认证成功；调用方必须在使用正文前验证消息签名和 UA 填充。
    /// </summary>
    internal static int Decrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> ciphertext, Span<byte> plaintext,
        UaRsaSecurityPolicy? policy = null)
    {
        return UaCbcCryptography.Decrypt(key, iv, ciphertext, plaintext, policy ?? UaRsaSecurityPolicies.Basic256Sha256);
    }

    /// <summary>
    /// 计算不含签名的 UA 填充后长度，保证追加完整签名后正好对齐 CBC 块；至少有一个 PaddingSize 字节。
    /// </summary>
    internal static int GetPaddedLength(int dataLength, UaRsaSecurityPolicy? policy = null)
    {
        return UaCbcCryptography.GetPaddedLength(dataLength, policy ?? UaRsaSecurityPolicies.Basic256Sha256);
    }

    /// <summary>
    /// UA 的全部填充字节都等于 PaddingSize，区别于 PKCS7；前缀正文和输出尾部不变。
    /// </summary>
    internal static int WritePadding(Span<byte> plaintext, int dataLength, UaRsaSecurityPolicy? policy = null)
    {
        return UaCbcCryptography.WritePadding(plaintext, dataLength, policy ?? UaRsaSecurityPolicies.Basic256Sha256);
    }

    /// <summary>
    /// 检查去除签名后的对称明文全部填充字节，仅返回正文长度；应在签名验证后调用。
    /// </summary>
    internal static int RemovePadding(ReadOnlySpan<byte> plaintext, UaRsaSecurityPolicy? policy = null)
    {
        return UaCbcCryptography.RemovePadding(plaintext, policy ?? UaRsaSecurityPolicies.Basic256Sha256);
    }

    /// <summary>
    /// 核对 RSA 密钥的策略位数并取得线上密文和签名块的字节数，不接管 RSA 的释放责任。
    /// </summary>
    private static int RsaBlockLength(RSA key, UaRsaSecurityPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.KeySize < policy.MinimumKeyLength || key.KeySize > policy.MaximumKeyLength || key.KeySize % 8 != 0)
            throw new ArgumentException("RSA key size is outside the security policy bounds.");
        return key.KeySize / 8;
    }

    /// <summary>
    /// 先按所选RSA填充的实际明文块预算计算密文容量，算术溢出不得触发部分写入。
    /// </summary>
    internal static int GetEncryptedLength(RSA key, int plaintextLength, UaRsaSecurityPolicy? policy = null)
    {
        policy ??= UaRsaSecurityPolicies.Basic256Sha256;
        ArgumentOutOfRangeException.ThrowIfNegative(plaintextLength);
        var blockLength = RsaBlockLength(key, policy);
        var inputLength = blockLength - policy.EncryptionOverhead;
        return checked((int)(((long)plaintextLength + inputLength - 1) / inputLength * blockLength));
    }

    /// <summary>
    /// 按RSA明文容量逐块加密，最后一块可短，实际PKCS1或OAEP由计划固定；密码失败清除本次输出区域。
    /// </summary>
    internal static int EncryptAsymmetric(RSA key, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, UaRsaSecurityPolicy? policy = null)
    {
        policy ??= UaRsaSecurityPolicies.Basic256Sha256;
        var length = GetEncryptedLength(key, plaintext.Length, policy);
        if (ciphertext.Length < length || plaintext.Overlaps(ciphertext[..length]))
            throw new ArgumentException("Invalid RSA encryption destination length or overlap.");
        var blockLength = RsaBlockLength(key, policy);
        var inputLength = blockLength - policy.EncryptionOverhead;
        var written = 0;
        try
        {
            while (!plaintext.IsEmpty)
            {
                var count = Math.Min(inputLength, plaintext.Length);
                written += key.Encrypt(plaintext[..count], ciphertext.Slice(written, blockLength), policy.EncryptionPadding);
                plaintext = plaintext[count..];
            }
            return written;
        }
        catch (CryptographicException exception)
        {
            CryptographicOperations.ZeroMemory(ciphertext[..length]);
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "RSA encryption failed.", exception);
        }
    }

    /// <summary>
    /// 先检查全部密文块和最大明文预算，拒绝中间短块；任何解密失败清除整个输出工作区。
    /// </summary>
    internal static int DecryptAsymmetric(RSA key, ReadOnlySpan<byte> ciphertext, Span<byte> plaintext, UaRsaSecurityPolicy? policy = null)
    {
        policy ??= UaRsaSecurityPolicies.Basic256Sha256;
        var blockLength = RsaBlockLength(key, policy);
        var inputLength = blockLength - policy.EncryptionOverhead;
        if (ciphertext.Length % blockLength != 0)
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "Invalid RSA ciphertext block length.");
        var maximum = checked(ciphertext.Length / blockLength * inputLength);
        if (plaintext.Length < maximum || ciphertext.Overlaps(plaintext[..maximum]))
            throw new ArgumentException("Invalid RSA decryption destination length or overlap.");
        var written = 0;
        try
        {
            while (!ciphertext.IsEmpty)
            {
                var count = key.Decrypt(ciphertext[..blockLength], plaintext.Slice(written, inputLength), policy.EncryptionPadding);
                ciphertext = ciphertext[blockLength..];
                if (!ciphertext.IsEmpty && count != inputLength)
                    throw new CryptographicException("A non-final RSA plaintext block is short.");
                written += count;
            }
            return written;
        }
        catch (CryptographicException exception)
        {
            CryptographicOperations.ZeroMemory(plaintext[..maximum]);
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "RSA decryption failed.", exception);
        }
    }

    /// <summary>
    /// 使用生成的摘要和PKCS1/PSS选择写出固定RSA签名，容量和别名在签名前统一检查。
    /// </summary>
    internal static int SignAsymmetric(RSA key, ReadOnlySpan<byte> data, Span<byte> signature, UaRsaSecurityPolicy? policy = null)
    {
        policy ??= UaRsaSecurityPolicies.Basic256Sha256;
        var length = RsaBlockLength(key, policy);
        if (signature.Length < length || data.Overlaps(signature[..length]))
            throw new ArgumentException("Invalid RSA signature destination length or overlap.");
        return key.SignData(data, signature, policy.SignatureHash, policy.SignaturePadding);
    }

    /// <summary>
    /// 只接受完整 RSA 签名并拒绝密码验证失败，不将坏签名作为可用正文交给上层。
    /// </summary>
    internal static bool VerifyAsymmetric(RSA key, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, UaRsaSecurityPolicy? policy = null)
    {
        policy ??= UaRsaSecurityPolicies.Basic256Sha256;
        if (signature.Length != RsaBlockLength(key, policy))
            return false;
        try
        {
            return key.VerifyData(data, signature, policy.SignatureHash, policy.SignaturePadding);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
