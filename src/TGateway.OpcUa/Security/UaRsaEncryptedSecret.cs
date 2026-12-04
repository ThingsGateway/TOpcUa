using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TGateway.OpcUa;

/// <summary>
/// 验证 RSAEncryptedSecret 密码封装；RSA 只保护固定长度材料，HMAC 认证整个封装后才解密密码。
/// </summary>
internal static class UaRsaEncryptedSecret
{
    /// <summary>
    /// 扩展正文使用 UA Binary 编码，不接受 XML 或无正文标记。
    /// </summary>
    private const byte BinaryEncoding = 1;

    /// <summary>
    /// 封装最多接受一小时以前的创建时间，另由一次性会话 nonce 防止重放。
    /// </summary>
    private static readonly TimeSpan MaximumAge = TimeSpan.FromHours(1);

    /// <summary>
    /// 两个宿主时钟允许的未来偏差，不使用远端时间延长会话期限。
    /// </summary>
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);

    /// <summary>
    /// 对完整封装设定独立字节预算，在解析或私钥操作前拒绝过量输入。
    /// </summary>
    private const int MaximumEncodedLength = 4096;

    /// <summary>
    /// 最大受支持 RSA4096 密文块的字节数，用于栈上解密固定密钥材料。
    /// </summary>
    private const int MaximumKeyBlockLength = 512;

    /// <summary>
    /// 用独立随机材料封装密码；明文直接写入最终拥有的数组并原位加密，失败时清除整个输出。
    /// </summary>
    internal static byte[] Encrypt(ReadOnlySpan<byte> password, UaRsaSecurityPolicy policy, RSA receiverKey,
        ReadOnlySpan<byte> receiverCertificate, ReadOnlySpan<byte> nonce, TimeProvider timeProvider)
    {
        if (password.Length > UaUserNameToken.MaximumPasswordLength)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The user password exceeds the identity token byte limit.");
        if (receiverCertificate.IsEmpty)
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The encrypted secret requires the receiving certificate.");
        UaApplicationSignature.ValidateSessionNonce(nonce, policy: policy);
        ArgumentNullException.ThrowIfNull(timeProvider);
        var keyDataLength = sizeof(int) * 3 + policy.KeyMaterialLength;
        var encryptedKeyLength = UaRsaSha256.GetEncryptedLength(receiverKey, keyDataLength, policy);
        var contentLength = checked(sizeof(int) * 2 + nonce.Length + password.Length);
        var padding = (policy.BlockLength - (contentLength + sizeof(ushort)) % policy.BlockLength) % policy.BlockLength;
        var payloadLength = checked(contentLength + padding + sizeof(ushort));
        var header = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(header);
        writer.WriteNodeId(UaNodeIds.RsaEncryptedSecret);
        writer.WriteByte(BinaryEncoding);
        var lengthOffset = writer.WrittenCount;
        writer.WriteInt32(0);
        writer.WriteInt32(policy.EncodedUri.Length);
        writer.WriteRaw(policy.EncodedUri);
        Span<byte> hash = stackalloc byte[SHA1.HashSizeInBytes];
        SHA1.HashData(receiverCertificate, hash);
        writer.WriteInt32(hash.Length);
        writer.WriteRaw(hash);
        writer.WriteDateTime(timeProvider.GetUtcNow().UtcDateTime);
        writer.WriteUInt16(checked((ushort)encryptedKeyLength));
        var encoded = new byte[checked(header.WrittenCount + encryptedKeyLength + payloadLength + policy.SignatureLength)];
        Span<byte> keys = stackalloc byte[policy.KeyMaterialLength];
        Span<byte> keyData = stackalloc byte[keyDataLength];
        try
        {
            RandomNumberGenerator.Fill(keys);
            var signing = keys[..policy.SignatureKeyLength];
            var encryption = keys.Slice(policy.SignatureKeyLength, policy.EncryptionKeyLength);
            var iv = keys[(policy.SignatureKeyLength + policy.EncryptionKeyLength)..];
            BinaryPrimitives.WriteInt32LittleEndian(keyData, signing.Length);
            signing.CopyTo(keyData[sizeof(int)..]);
            var keyOffset = sizeof(int) + signing.Length;
            BinaryPrimitives.WriteInt32LittleEndian(keyData[keyOffset..], encryption.Length);
            encryption.CopyTo(keyData[(keyOffset + sizeof(int))..]);
            keyOffset += sizeof(int) + encryption.Length;
            BinaryPrimitives.WriteInt32LittleEndian(keyData[keyOffset..], iv.Length);
            iv.CopyTo(keyData[(keyOffset + sizeof(int))..]);
            header.WrittenSpan.CopyTo(encoded);
            BinaryPrimitives.WriteInt32LittleEndian(encoded.AsSpan(lengthOffset), encoded.Length - lengthOffset - sizeof(int));
            UaRsaSha256.EncryptAsymmetric(receiverKey, keyData, encoded.AsSpan(header.WrittenCount, encryptedKeyLength), policy);
            var payload = encoded.AsSpan(header.WrittenCount + encryptedKeyLength, payloadLength);
            BinaryPrimitives.WriteInt32LittleEndian(payload, nonce.Length);
            nonce.CopyTo(payload[sizeof(int)..]);
            var secretOffset = sizeof(int) + nonce.Length;
            BinaryPrimitives.WriteInt32LittleEndian(payload[secretOffset..], password.Length);
            password.CopyTo(payload[(secretOffset + sizeof(int))..]);
            payload.Slice(contentLength, padding).Fill((byte)padding);
            BinaryPrimitives.WriteUInt16LittleEndian(payload[^sizeof(ushort)..], (ushort)padding);
            UaRsaSha256.Encrypt(encryption, iv, payload, payload, policy);
            UaRsaSha256.Sign(signing, encoded.AsSpan(0, encoded.Length - policy.SignatureLength), encoded.AsSpan(encoded.Length - policy.SignatureLength), policy);
            return encoded;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(encoded);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keys);
            CryptographicOperations.ZeroMemory(keyData);
        }
    }

    /// <summary>
    /// 解析公开头并认证整个封装后直接解密到受封装预算约束的栈缓冲；所有明文与材料退出即清零。
    /// </summary>
    internal static void Validate(ReadOnlySpan<byte> encoded, string userName, UaRsaSecurityPolicy policy, RSA receiverKey,
        ReadOnlySpan<byte> receiverCertificate, ReadOnlySpan<byte> nonce, TimeProvider timeProvider, UaUserNameValidator validator)
    {
        if (encoded.Length > MaximumEncodedLength)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret exceeds the identity token byte limit.");
        var reader = new UaBinaryReader(encoded);
        if (reader.ReadNodeId() != UaNodeIds.RsaEncryptedSecret || reader.ReadByte() != BinaryEncoding)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "Invalid RSA encrypted secret type or encoding.");
        var length = reader.ReadInt32();
        if (length != reader.Remaining)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "Invalid RSA encrypted secret body length.");
        if (!reader.ReadRaw(reader.ReadInt32()).SequenceEqual(policy.EncodedUri))
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret policy does not match the user token policy.");
        Span<byte> certificateHash = stackalloc byte[SHA1.HashSizeInBytes];
        SHA1.HashData(receiverCertificate, certificateHash);
        var hashLength = reader.ReadInt32();
        var hash = hashLength == -1 ? ReadOnlySpan<byte>.Empty : reader.ReadRaw(hashLength);
        if (!hash.IsEmpty && !CryptographicOperations.FixedTimeEquals(hash, certificateHash))
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret does not identify the receiving certificate.");
        var created = reader.ReadDateTime();
        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (created < now - MaximumAge || created > now + FutureTolerance)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret creation time is outside the accepted window.");
        var keyLength = reader.ReadUInt16();
        var keyDataLength = sizeof(int) * 3 + policy.KeyMaterialLength;
        if (keyLength != UaRsaSha256.GetEncryptedLength(receiverKey, keyDataLength, policy))
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret has an invalid key data length.");
        var encryptedKeys = reader.ReadRaw(keyLength);
        var payloadLength = reader.Remaining - policy.SignatureLength;
        if (payloadLength <= 0 || payloadLength % policy.BlockLength != 0)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret has an invalid protected payload length.");
        var ciphertext = reader.ReadRaw(payloadLength);
        var signature = reader.ReadRaw(policy.SignatureLength);
        Span<byte> decodedKeys = stackalloc byte[MaximumKeyBlockLength];
        Span<byte> keys = stackalloc byte[policy.KeyMaterialLength];
        Span<byte> payload = stackalloc byte[payloadLength];
        try
        {
            var valid = false;
            try
            {
                var written = UaRsaSha256.DecryptAsymmetric(receiverKey, encryptedKeys, decodedKeys, policy);
                if (written == keyDataLength)
                {
                    var keyReader = new UaBinaryReader(decodedKeys[..written]);
                    var signing = keyReader.ReadRaw(keyReader.ReadInt32());
                    var encryption = keyReader.ReadRaw(keyReader.ReadInt32());
                    var iv = keyReader.ReadRaw(keyReader.ReadInt32());
                    valid = signing.Length == policy.SignatureKeyLength && encryption.Length == policy.EncryptionKeyLength
                        && iv.Length == policy.InitializationVectorLength && keyReader.Remaining == 0;
                    if (valid)
                    {
                        signing.CopyTo(keys);
                        encryption.CopyTo(keys[policy.SignatureKeyLength..]);
                        iv.CopyTo(keys[(policy.SignatureKeyLength + policy.EncryptionKeyLength)..]);
                    }
                }
            }
            catch (UaException exception) when (exception.StatusCode is UaStatusCodes.BadSecurityChecksFailed or UaStatusCodes.BadDecodingError)
            {
                valid = false;
            }
            if (!valid)
                RandomNumberGenerator.Fill(keys);
            var authenticated = UaRsaSha256.Verify(keys[..policy.SignatureKeyLength], encoded[..^policy.SignatureLength], signature, policy);
            if (!authenticated || !valid)
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret authentication failed.");
            UaRsaSha256.Decrypt(keys.Slice(policy.SignatureKeyLength, policy.EncryptionKeyLength),
                keys[(policy.SignatureKeyLength + policy.EncryptionKeyLength)..], ciphertext, payload, policy);
            var payloadReader = new UaBinaryReader(payload);
            var challenge = payloadReader.ReadRaw(payloadReader.ReadInt32());
            var password = payloadReader.ReadRaw(payloadReader.ReadInt32());
            if (password.Length > UaUserNameToken.MaximumPasswordLength || !CryptographicOperations.FixedTimeEquals(challenge, nonce))
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret password or session challenge is invalid.");
            var padding = BinaryPrimitives.ReadUInt16LittleEndian(payload[^sizeof(ushort)..]);
            if (padding >= policy.BlockLength || payloadReader.Remaining != padding + sizeof(ushort)
                || payloadReader.ReadRaw(padding).IndexOfAnyExcept((byte)padding) >= 0)
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret padding is invalid.");
            if (!validator(userName, password))
                throw new UaException(UaStatusCodes.BadUserAccessDenied, "The username or password was rejected.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decodedKeys);
            CryptographicOperations.ZeroMemory(keys);
            CryptographicOperations.ZeroMemory(payload);
        }
    }
}
