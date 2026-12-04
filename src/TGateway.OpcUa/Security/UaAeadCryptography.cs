using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TGateway.OpcUa;

/// <summary>
/// GCM和ChaCha20-Poly1305的定宽认证原语；通道与用户秘密分别提供AAD、nonce和自有输出。
/// </summary>
internal static class UaAeadCryptography
{
    /// <summary>
    /// 定宽nonce按小端Token和上一条已提交序号掩码，原派生IV始终保持不变。
    /// </summary>
    internal static void MaskNonce(ReadOnlySpan<byte> iv, uint tokenId, uint previousSequence, Span<byte> destination)
    {
        if (iv.Length != UaECC_nistP256_AesGcmParameters.InitializationVectorLength || destination.Length != iv.Length)
            throw new ArgumentException("The AEAD nonce must have its exact protocol length.");
        iv.CopyTo(destination);
        BinaryPrimitives.WriteUInt32LittleEndian(destination,
            BinaryPrimitives.ReadUInt32LittleEndian(destination) ^ tokenId);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[sizeof(uint)..],
            BinaryPrimitives.ReadUInt32LittleEndian(destination[sizeof(uint)..]) ^ previousSequence);
    }

    /// <summary>
    /// 一次性认证最终缓冲，Sign以空明文和完整消息AAD调用；BCL支持正文与密文原位重叠。
    /// </summary>
    internal static void Encrypt(UaEphemeralSecurityPolicy policy, ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> tag, ReadOnlySpan<byte> associatedData)
    {
        if (policy.UsesChaCha)
        {
            using var cipher = new ChaCha20Poly1305(key);
            cipher.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
        }
        else
        {
            using var cipher = new AesGcm(key, policy.SignatureLength);
            cipher.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
        }
    }

    /// <summary>
    /// 仅认证成功才返回自有明文，失败清空全部目标；不修改调用方密文或AAD。
    /// </summary>
    internal static void Decrypt(UaEphemeralSecurityPolicy policy, ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, Span<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        try
        {
            if (policy.UsesChaCha)
            {
                using var cipher = new ChaCha20Poly1305(key);
                cipher.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
            }
            else
            {
                using var cipher = new AesGcm(key, policy.SignatureLength);
                cipher.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
            }
        }
        catch (CryptographicException exception)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The AEAD authentication tag is invalid.", exception);
        }
    }
}
