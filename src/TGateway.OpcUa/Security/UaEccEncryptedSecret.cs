using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 标准EccEncryptedSecret覆盖ECC和RSA-DH用户名，独立协商opcua-secret材料，完整应用签名后才解密。
/// </summary>
internal static class UaEccEncryptedSecret
{
    /// <summary>
    /// AEAD用户秘密仍以16字节分组隐藏密码长度，此规则独立于通道无填充和96位nonce。
    /// </summary>
    private const int AeadSecretPaddingLength = 16;

    /// <summary>
    /// 整个封装包含有界证书链、密码、最大会话挑战及固定头，私钥操作前先核对总量。
    /// </summary>
    private const int MaximumEncodedLength = UaCertificateChain.MaximumEncodedLength + UaUserNameToken.MaximumPasswordLength
        + UaApplicationSignature.MaximumNonceLength + 4096;

    /// <summary>
    /// 封装只接受一小时内签署的材料，会话nonce另行保证不能跨激活重放。
    /// </summary>
    private static readonly TimeSpan MaximumAge = TimeSpan.FromHours(1);

    /// <summary>
    /// 与RSA封装一致的有限未来时钟偏差，不以对端时间延长会话寿命。
    /// </summary>
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);

    /// <summary>
    /// 使用新的发送者临时私钥，最终帧直接承载密文；本地nonce和明文密码不与通道派生混用。
    /// </summary>
    internal static UserNameIdentityToken Encrypt(UaUserNameIdentity identity, string? policyId, UaEphemeralSecurityPolicy policy,
        X509Certificate2 senderCertificate, ReadOnlyMemory<byte> senderChain, ReadOnlySpan<byte> receiverPublicKey,
        ReadOnlySpan<byte> nonce, TimeProvider timeProvider)
    {
        ArgumentException.ThrowIfNullOrEmpty(identity.UserName);
        if (identity.PasswordUtf8.Length > UaUserNameToken.MaximumPasswordLength)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The user password exceeds the identity token byte limit.");
        policy.ValidateSessionNonce(nonce);
        using var signingKey = policy.OpenSignatureKey(senderCertificate, true);
        using var exchange = policy.CreateExchange();
        Span<byte> keys = stackalloc byte[policy.EncryptionKeyLength + policy.InitializationVectorLength];
        byte[]? result = null;
        try
        {
            exchange.DeriveSecretKey(receiverPublicKey, keys, false);
            var contentLength = checked(sizeof(int) * 2 + nonce.Length + identity.PasswordUtf8.Length);
            var blockLength = policy.AuthenticatedEncryption ? AeadSecretPaddingLength : policy.BlockLength;
            var padding = Padding(blockLength, identity.PasswordUtf8.Length, contentLength);
            var payloadLength = checked(contentLength + padding + sizeof(ushort));
            var tagLength = policy.AuthenticatedEncryption ? policy.SignatureLength : 0;
            var signatureLength = policy.SignatureSize(signingKey);
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new UaBinaryWriter(buffer);
            writer.WriteNodeId(new UaNodeId(UaDataTypeIds.EccEncryptedSecret));
            writer.WriteByte((byte)UaExtensionObjectEncodings.Binary);
            var lengthOffset = writer.WrittenCount;
            writer.WriteInt32(0);
            writer.WriteString(policy.Uri);
            writer.WriteByteString(senderChain.IsEmpty ? senderCertificate.RawData : senderChain.ToArray());
            writer.WriteDateTime(timeProvider.GetUtcNow().UtcDateTime);
            writer.WriteUInt16(checked((ushort)(exchange.PublicKey.Length + receiverPublicKey.Length + sizeof(int) * 2)));
            writer.WriteInt32(exchange.PublicKey.Length);
            writer.WriteRaw(exchange.PublicKey.Span);
            writer.WriteInt32(receiverPublicKey.Length);
            writer.WriteRaw(receiverPublicKey);
            var payloadOffset = writer.WrittenCount;
            result = new byte[checked(payloadOffset + payloadLength + tagLength + signatureLength)];
            buffer.WrittenSpan.CopyTo(result);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(lengthOffset), result.Length - lengthOffset - sizeof(int));
            var plaintext = result.AsSpan(payloadOffset, payloadLength);
            BinaryPrimitives.WriteInt32LittleEndian(plaintext, nonce.Length);
            nonce.CopyTo(plaintext[sizeof(int)..]);
            var passwordOffset = sizeof(int) + nonce.Length;
            BinaryPrimitives.WriteInt32LittleEndian(plaintext[passwordOffset..], identity.PasswordUtf8.Length);
            identity.PasswordUtf8.Span.CopyTo(plaintext[(passwordOffset + sizeof(int))..]);
            plaintext.Slice(contentLength, padding).Fill((byte)padding);
            BinaryPrimitives.WriteUInt16LittleEndian(plaintext[^sizeof(ushort)..], checked((ushort)padding));
            if (policy.AuthenticatedEncryption)
                UaAeadCryptography.Encrypt(policy, keys[..policy.EncryptionKeyLength], keys[policy.EncryptionKeyLength..],
                    plaintext, plaintext, result.AsSpan(payloadOffset + payloadLength, tagLength), result.AsSpan(0, payloadOffset));
            else
                UaCbcCryptography.Encrypt(keys[..policy.EncryptionKeyLength], keys[policy.EncryptionKeyLength..], plaintext, plaintext, policy);
            var signedLength = result.Length - signatureLength;
            if (!policy.TrySignData(signingKey, result.AsSpan(0, signedLength), result.AsSpan(signedLength), out var written)
                || written != signatureLength)
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The signing provider did not produce a complete encrypted secret signature.");
            return new UserNameIdentityToken { PolicyId = policyId, UserName = identity.UserName, Password = result };
        }
        catch
        {
            if (result != null)
                CryptographicOperations.ZeroMemory(result);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keys);
        }
    }

    /// <summary>
    /// 核对头长度、策略、固定发送身份、签署时间、公钥和完整签名，再对自有缓冲解密并借出密码。
    /// </summary>
    internal static void Validate(UserNameIdentityToken token, UaEphemeralSessionKey sessionKey, X509Certificate2 senderCertificate,
        ReadOnlySpan<byte> nonce, TimeProvider timeProvider, UaUserNameValidator validator)
    {
        if (string.IsNullOrEmpty(token.UserName) || token.Password is not { Length: > 0 } encoded
            || encoded.Length > MaximumEncodedLength || !string.IsNullOrEmpty(token.EncryptionAlgorithm))
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The ephemeral username token is missing, oversized, or has an unexpected encryption algorithm.");
        var policy = sessionKey.Policy;
        policy.ValidateSessionNonce(nonce);
        try
        {
            var reader = new UaBinaryReader(encoded);
            if (reader.ReadNodeId() != new UaNodeId(UaDataTypeIds.EccEncryptedSecret) || reader.ReadByte() != UaExtensionObjectEncodings.Binary
                || reader.ReadInt32() != reader.Remaining || reader.ReadString() != policy.Uri)
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret header is invalid.");
            var senderLength = reader.ReadInt32();
            if (senderLength > UaCertificateChain.MaximumEncodedLength || senderLength < -1)
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret sender certificate exceeds its limit.");
            if (senderLength > 0)
            {
                using var presented = UaCertificateChain.Read(reader.ReadRaw(senderLength).ToArray());
                if (!presented.Certificate.RawDataMemory.Span.SequenceEqual(senderCertificate.RawDataMemory.Span))
                    throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret does not identify the authenticated sender.");
            }
            var signingTime = new DateTimeOffset(reader.ReadDateTime());
            var now = timeProvider.GetUtcNow();
            if (signingTime < now - MaximumAge || signingTime > now + FutureTolerance)
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret signing time is outside its validity window.");
            var keyDataLength = reader.ReadUInt16();
            var senderNonce = reader.ReadRaw(reader.ReadInt32());
            var receiverNonce = reader.ReadRaw(reader.ReadInt32());
            if (keyDataLength != policy.NonceLength * 2 + sizeof(int) * 2 || senderNonce.Length != policy.NonceLength
                || !receiverNonce.SequenceEqual(sessionKey.Exchange.PublicKey.Span))
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret public keys do not match the session exchange.");
            using var key = policy.OpenSignatureKey(senderCertificate, false);
            var signatureLength = policy.SignatureSize(key);
            var signedLength = encoded.Length - signatureLength;
            var tagLength = policy.AuthenticatedEncryption ? policy.SignatureLength : 0;
            var payloadLength = signedLength - reader.Position - tagLength;
            var blockLength = policy.AuthenticatedEncryption ? AeadSecretPaddingLength : policy.BlockLength;
            var maximumPayload = sizeof(int) * 2 + nonce.Length + UaUserNameToken.MaximumPasswordLength + blockLength * 2 + sizeof(ushort);
            if (payloadLength <= 0 || payloadLength % blockLength != 0 || payloadLength > maximumPayload
                || !policy.VerifyData(key, encoded.AsSpan(0, signedLength), encoded.AsSpan(signedLength)))
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret signature or payload length is invalid.");
            Decrypt(token.UserName, encoded.AsSpan(reader.Position, payloadLength + tagLength), senderNonce,
                sessionKey, nonce, validator, encoded.AsSpan(0, reader.Position));
        }
        catch (UaException exception) when (exception.StatusCode is UaStatusCodes.BadDecodingError or UaStatusCodes.BadNonceInvalid
            or UaStatusCodes.BadSecurityChecksFailed or UaStatusCodes.BadCertificateInvalid or UaStatusCodes.BadCertificateUseNotAllowed)
        {
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret could not be authenticated or decoded.", exception);
        }
        catch (CryptographicException exception)
        {
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret could not be decrypted.", exception);
        }
    }

    /// <summary>
    /// 已认证密文只解到自有数组，完整挑战、密码预算和隐藏长度填充全部通过后才调用账户验证。
    /// </summary>
    private static void Decrypt(string userName, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> senderNonce,
        UaEphemeralSessionKey sessionKey, ReadOnlySpan<byte> nonce, UaUserNameValidator validator, ReadOnlySpan<byte> associatedData)
    {
        var policy = sessionKey.Policy;
        Span<byte> keys = stackalloc byte[policy.EncryptionKeyLength + policy.InitializationVectorLength];
        var payload = new byte[ciphertext.Length - (policy.AuthenticatedEncryption ? policy.SignatureLength : 0)];
        try
        {
            sessionKey.Exchange.DeriveSecretKey(senderNonce, keys, true);
            if (policy.AuthenticatedEncryption)
                UaAeadCryptography.Decrypt(policy, keys[..policy.EncryptionKeyLength], keys[policy.EncryptionKeyLength..],
                    ciphertext[..payload.Length], ciphertext[payload.Length..], payload, associatedData);
            else
                UaCbcCryptography.Decrypt(keys[..policy.EncryptionKeyLength], keys[policy.EncryptionKeyLength..], ciphertext, payload, policy);
            var reader = new UaBinaryReader(payload);
            var challenge = reader.ReadRaw(reader.ReadInt32());
            var password = reader.ReadRaw(reader.ReadInt32());
            if (password.Length > UaUserNameToken.MaximumPasswordLength || !CryptographicOperations.FixedTimeEquals(challenge, nonce))
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret password or session challenge is invalid.");
            var padding = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(payload.Length - sizeof(ushort)));
            var blockLength = policy.AuthenticatedEncryption ? AeadSecretPaddingLength : policy.BlockLength;
            if (padding >= blockLength * 2 || reader.Remaining != padding + sizeof(ushort)
                || reader.ReadRaw(padding).IndexOfAnyExcept((byte)padding) >= 0
                || password.Length + padding < blockLength)
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret padding is invalid.");
            if (!validator(userName, password))
                throw new UaException(UaStatusCodes.BadUserAccessDenied, "The username or password was rejected.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keys);
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    /// <summary>
    /// ushort填充字段之外至少隐藏一个密码块，短秘密允许增加第二块，不能沿用通道的单字节填充。
    /// </summary>
    private static int Padding(int blockLength, int secretLength, int contentLength)
    {
        var count = (blockLength - (contentLength + sizeof(ushort)) % blockLength) % blockLength;
        return count + secretLength < blockLength ? count + blockLength : count;
    }
}
