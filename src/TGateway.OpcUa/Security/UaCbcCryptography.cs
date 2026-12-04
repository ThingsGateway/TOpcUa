using System;
using System.Security.Cryptography;

namespace TGateway.OpcUa;

/// <summary>
/// RSA与ECC CBC消息共享的有界缓冲原语；不派生密钥、不保存连接状态，也不承担非对称保护。
/// </summary>
internal static class UaCbcCryptography
{
    /// <summary>
    /// 写出完整策略HMAC，先验证密钥、容量和所有权，失败不能覆盖借用的输入。
    /// </summary>
    internal static void Sign(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data, Span<byte> signature, UaSecurityPolicy policy)
    {
        if (key.Length != policy.SignatureKeyLength || signature.Length < policy.SignatureLength)
            throw new ArgumentException("Invalid CBC signing key or signature buffer length.");
        var output = signature[..policy.SignatureLength];
        if (key.Overlaps(output) || data.Overlaps(output))
            throw new ArgumentException("Signature output must not overlap input data or its key.");
        if (policy.SignatureHash == HashAlgorithmName.SHA1) HMACSHA1.HashData(key, data, output);
        else if (policy.SignatureHash == HashAlgorithmName.SHA256) HMACSHA256.HashData(key, data, output);
        else if (policy.SignatureHash == HashAlgorithmName.SHA384) HMACSHA384.HashData(key, data, output);
        else throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The CBC signature hash is not implemented.");
    }

    /// <summary>
    /// 完整签名才参与定时比较，临时认证码在全部退出路径清零。
    /// </summary>
    internal static bool Verify(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, UaSecurityPolicy policy)
    {
        if (key.Length != policy.SignatureKeyLength)
            throw new ArgumentException("Invalid CBC signing key length.");
        if (signature.Length != policy.SignatureLength)
            return false;
        Span<byte> expected = stackalloc byte[policy.SignatureLength];
        try
        {
            Sign(key, data, expected, policy);
            return CryptographicOperations.FixedTimeEquals(expected, signature);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expected);
        }
    }

    /// <summary>
    /// 无自动填充的完整CBC加密；允许原位处理，正文认证和UA填充由消息层先行组织。
    /// </summary>
    internal static int Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> plaintext,
        Span<byte> ciphertext, UaSecurityPolicy policy) => Transform(key, iv, plaintext, ciphertext, policy, false);

    /// <summary>
    /// CBC解密不会声明正文可信，调用方必须先验签再去填充和交付业务。
    /// </summary>
    internal static int Decrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> ciphertext,
        Span<byte> plaintext, UaSecurityPolicy policy) => Transform(key, iv, ciphertext, plaintext, policy, true);

    /// <summary>
    /// 共用输入和别名检查，禁止密钥、IV或错位正文被输出覆盖；提供程序失败时清除本次目标区。
    /// </summary>
    private static int Transform(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> input,
        Span<byte> output, UaSecurityPolicy policy, bool decrypt)
    {
        if (key.Length != policy.EncryptionKeyLength || iv.Length != policy.InitializationVectorLength
            || input.Length % policy.BlockLength != 0 || output.Length < input.Length)
            throw new ArgumentException("Invalid CBC buffer length.");
        var destination = output[..input.Length];
        if (key.Overlaps(destination) || iv.Overlaps(destination)
            || input.Overlaps(destination, out var offset) && offset != 0)
            throw new ArgumentException("CBC buffers overlap input key, IV, or a different input offset.");
        using var aes = Aes.Create();
        try
        {
            aes.SetKey(key);
            return decrypt ? aes.DecryptCbc(input, iv, destination, PaddingMode.None)
                : aes.EncryptCbc(input, iv, destination, PaddingMode.None);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(destination);
            throw;
        }
    }

    /// <summary>
    /// 包含至少一个PaddingSize字节，追加完整HMAC后正好对齐CBC块，不按试构包计算容量。
    /// </summary>
    internal static int GetPaddedLength(int dataLength, UaSecurityPolicy policy)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(dataLength);
        var total = checked(dataLength + 1 + policy.SignatureLength);
        return checked((total + policy.BlockLength - 1) / policy.BlockLength * policy.BlockLength) - policy.SignatureLength;
    }

    /// <summary>
    /// UA填充字节等于PaddingSize，前缀正文和目标尾部保持调用方所有权。
    /// </summary>
    internal static int WritePadding(Span<byte> plaintext, int dataLength, UaSecurityPolicy policy)
    {
        var paddedLength = GetPaddedLength(dataLength, policy);
        if (plaintext.Length < paddedLength)
            throw new ArgumentException("UA symmetric padding exceeds the destination buffer.");
        plaintext[dataLength..paddedLength].Fill((byte)(paddedLength - dataLength - 1));
        return paddedLength;
    }

    /// <summary>
    /// 仅在完整消息验签后验证全部填充，长度和每个填充字节都必须符合UA定义。
    /// </summary>
    internal static int RemovePadding(ReadOnlySpan<byte> plaintext, UaSecurityPolicy policy)
    {
        if (plaintext.IsEmpty || (plaintext.Length + (long)policy.SignatureLength) % policy.BlockLength != 0)
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "Invalid UA symmetric padding.");
        var count = plaintext[^1] + 1;
        if (count > policy.BlockLength || count > plaintext.Length)
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "Invalid UA symmetric padding.");
        var difference = 0;
        foreach (var value in plaintext[^count..])
            difference |= value ^ (count - 1);
        if (difference != 0)
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "Invalid UA symmetric padding.");
        return plaintext.Length - count;
    }
}
