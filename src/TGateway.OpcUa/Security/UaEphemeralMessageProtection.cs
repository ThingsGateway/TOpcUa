using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using TGateway.OpcUa.Protocol;

using TouchSocket.Core;

namespace TGateway.OpcUa;

/// <summary>
/// 临时协商通道独占应用签名身份和逐代交换，ECC与RSA-DH共用OPN及完整对称消息合同。
/// </summary>
internal sealed class UaEphemeralMessageProtection : UaMessageProtection
{
    /// <summary>
    /// 本地独占签名私钥句柄，不与临时协商私钥混用。
    /// </summary>
    private readonly AsymmetricAlgorithm _localKey;

    /// <summary>
    /// 从已选择对端身份取得的独占验签句柄，不接受消息临时替换它。
    /// </summary>
    private readonly AsymmetricAlgorithm _peerKey;

    /// <summary>
    /// 对端完整证书链必须与后续每一块OPN逐字节一致。
    /// </summary>
    private readonly byte[] _peerCertificate;

    /// <summary>
    /// UASC非对称安全头使用叶证书SHA1指纹，与用户EncryptedSecret使用的策略摘要分别处理。
    /// </summary>
    private readonly byte[] _localThumbprint;

    /// <summary>
    /// 当前连接固定的出站非对称头，只在创建连接时编码一次。
    /// </summary>
    private readonly byte[] _asymmetricHeader;

    /// <summary>
    /// 本地线签名字节数由实际证书和固定签名计划决定，不按协商公钥长度推算。
    /// </summary>
    private readonly int _localSignatureLength;

    /// <summary>
    /// 对端线签名字节数与本地证书及临时公钥长度独立。
    /// </summary>
    private readonly int _peerSignatureLength;

    /// <summary>
    /// 仅当前OPN持有协商私钥，成功派生后立即释放；CBC不链接前代秘密。
    /// </summary>
    private UaEphemeralKeyExchange? _exchange;

    /// <summary>
    /// 增强续期保留上一代完整IKM，只在新派生成功后替换，关闭时清零。
    /// </summary>
    private byte[]? _secret;

    /// <summary>
    /// 首次OPN请求的签名绑定首次回应，后续续期不再附加这个证明。
    /// </summary>
    private byte[]? _openingSignature;

    /// <summary>
    /// 首次回应签名在整个物理连接中保持不变，Session证明必须绑定此值。
    /// </summary>
    private byte[]? _channelThumbprint;

    /// <summary>
    /// 只读借出首次回应签名，调用方不得用当前Token或续期签名替换。
    /// </summary>
    internal override ReadOnlyMemory<byte> ChannelThumbprint => _channelThumbprint;

    /// <summary>
    /// 当前连接固定的完整生成计划，不能随nonce切换曲线或摘要。
    /// </summary>
    internal UaEphemeralSecurityPolicy Policy { get; }

    /// <summary>
    /// 对称构包直接借用只读参数，避免重新查询策略目录。
    /// </summary>
    internal override UaSecurityPolicy SecurityPolicy => Policy;

    /// <summary>
    /// 临时协商策略采用首号零及精确UInt32回绕，不使用传统RSA的提前回绕窗口。
    /// </summary>
    internal override bool LegacySequenceNumbers => false;

    /// <summary>
    /// CBC只签名时仅派生HMAC，AEAD两模式均派生密钥和IV，HKDF的L与实际输出完全一致。
    /// </summary>
    internal override int KeyMaterialLength => Policy.KeyMaterialLength(Mode);

    /// <summary>
    /// 创建独占签验句柄和安全头，调用前必须已完成证书信任验证。
    /// </summary>
    internal UaEphemeralMessageProtection(MessageSecurityMode mode, X509Certificate2 localCertificate, X509Certificate2 peerCertificate,
        ReadOnlyMemory<byte> localChain, ReadOnlyMemory<byte> peerChain, UaEphemeralSecurityPolicy policy) : base(mode)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(localCertificate);
        ArgumentNullException.ThrowIfNull(peerCertificate);
        Policy = policy;
        if (!policy.IsSupported)
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The selected ephemeral security policy is not supported by this platform.");
        _localKey = Policy.OpenSignatureKey(localCertificate, true);
        try
        {
            _peerKey = Policy.OpenSignatureKey(peerCertificate, false);
            _localSignatureLength = Policy.SignatureSize(_localKey);
            _peerSignatureLength = Policy.SignatureSize(_peerKey);
            _peerCertificate = peerChain.IsEmpty ? peerCertificate.RawData : peerChain.ToArray();
            _localThumbprint = SHA1.HashData(localCertificate.RawDataMemory.Span);
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new UaBinaryWriter(buffer);
            writer.WriteString(Policy.Uri);
            writer.WriteByteString(localChain.IsEmpty ? localCertificate.RawData : localChain.ToArray());
            writer.WriteByteString(SHA1.HashData(peerCertificate.RawDataMemory.Span));
            _asymmetricHeader = buffer.WrittenSpan.ToArray();
        }
        catch
        {
            _localKey.Dispose();
            _peerKey?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 每代创建独立协商私钥并交付定宽公钥副本，替换或关闭都会释放尚未使用的前代句柄。
    /// </summary>
    internal override byte[] CreateNonce()
    {
        lock (AsymmetricGate)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            var exchange = Policy.CreateExchange();
            _exchange?.Dispose();
            _exchange = exchange;
            return exchange.PublicKey.ToArray();
        }
    }

    /// <summary>
    /// 本地nonce必须属于当前临时私钥，双方向派生成功后立刻释放私钥；错误不能消费一个合法握手。
    /// </summary>
    internal override void DeriveKeys(ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce,
        Span<byte> clientKeys, Span<byte> serverKeys, bool isClient)
    {
        lock (AsymmetricGate)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            var exchange = _exchange ?? throw new UaException(UaStatusCodes.BadNonceInvalid, "The opening key exchange has not been created or has already been consumed.");
            var localNonce = isClient ? clientNonce : serverNonce;
            if (!localNonce.SequenceEqual(exchange.PublicKey.Span))
                throw new UaException(UaStatusCodes.BadNonceInvalid, "The local public nonce does not belong to the current opening exchange.");
            var secret = exchange.DeriveKeys(isClient ? serverNonce : clientNonce, clientKeys, serverKeys, isClient, Mode, _secret);
            if (_secret != null)
                CryptographicOperations.ZeroMemory(_secret);
            _secret = secret;
            _exchange = null;
            exchange.Dispose();
        }
    }

    /// <summary>
    /// 临时协商OPN没有非对称加密与填充，只预留固定头、序列和当前证书的完整签名。
    /// </summary>
    protected override int OpenPayloadCapacity(int chunkLength)
        => chunkLength - UaSecureConversation.BaseHeaderLength - _asymmetricHeader.Length
            - UaSecureConversation.SequenceHeaderLength - _localSignatureLength;

    /// <summary>
    /// 在最终帧原位签署全部头、序列与正文，不产生RSA填充或额外明文数组。
    /// </summary>
    protected override byte[] EncodeOpen(uint channelId, uint sequence, uint requestId, ReadOnlySpan<byte> body)
    {
        var headerLength = UaSecureConversation.BaseHeaderLength + _asymmetricHeader.Length;
        var signedLength = checked(headerLength + UaSecureConversation.SequenceHeaderLength + body.Length);
        var bytes = new byte[checked(signedLength + _localSignatureLength)];
        new UaTcpHeader(UaTcpMessageType.Open, (byte)'F', bytes.Length).Write(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(UaSecureConversation.TcpHeaderLength), channelId);
        _asymmetricHeader.CopyTo(bytes.AsSpan(UaSecureConversation.BaseHeaderLength));
        WriteSequence(bytes.AsSpan(headerLength), sequence, requestId, body);
        using var hash = IncrementalHash.CreateHash(Policy.SignatureHash);
        hash.AppendData(bytes.AsSpan(0, signedLength));
        if (Policy.AuthenticatedEncryption && _channelThumbprint == null && channelId != 0)
            hash.AppendData(_openingSignature ?? throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The initial opening response has no authenticated request signature."));
        Span<byte> digest = stackalloc byte[Policy.DigestLength];
        hash.GetHashAndReset(digest);
        if (!Policy.TrySignHash(_localKey, digest, bytes.AsSpan(signedLength), out var written) || written != _localSignatureLength)
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The signing provider did not produce a complete opening signature.");
        if (Policy.AuthenticatedEncryption && _channelThumbprint == null)
        {
            if (channelId == 0)
                _openingSignature = bytes.AsSpan(signedLength).ToArray();
            else
            {
                _channelThumbprint = bytes.AsSpan(signedLength).ToArray();
                _openingSignature = null;
            }
        }
        return bytes;
    }

    /// <summary>
    /// 固定头身份与策略完整签名都通过后借用原帧正文，OPN没有需要解密或去除的填充。
    /// </summary>
    protected override UaProtectedChunk DecodeOpen(ReadOnlyMemory<byte> wire)
    {
        var header = wire.Span[UaSecureConversation.BaseHeaderLength..];
        var expectedHeaderLength = 3 * sizeof(int) + Policy.EncodedUri.Length + _peerCertificate.Length + _localThumbprint.Length;
        var reader = new UaBinaryReader(header[..Math.Min(header.Length, expectedHeaderLength)]);
        if (!reader.ReadRaw(reader.ReadInt32()).SequenceEqual(Policy.EncodedUri))
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "Unexpected UA asymmetric security policy.");
        if (!reader.ReadRaw(reader.ReadInt32()).SequenceEqual(_peerCertificate))
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The opening certificate does not match the selected peer.");
        var thumbprintLength = reader.ReadInt32();
        if (thumbprintLength != Policy.ThumbprintLength
            || !CryptographicOperations.FixedTimeEquals(reader.ReadRaw(thumbprintLength), _localThumbprint))
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The receiver thumbprint does not match this application.");
        var headerLength = UaSecureConversation.BaseHeaderLength + reader.Position;
        var signedLength = wire.Length - _peerSignatureLength;
        if (signedLength < headerLength + UaSecureConversation.SequenceHeaderLength)
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The opening message is truncated.");
        using var hash = IncrementalHash.CreateHash(Policy.SignatureHash);
        hash.AppendData(wire.Span[..signedLength]);
        var initialResponse = Policy.AuthenticatedEncryption && _channelThumbprint == null && _openingSignature != null;
        if (initialResponse)
            hash.AppendData(_openingSignature!);
        Span<byte> digest = stackalloc byte[Policy.DigestLength];
        hash.GetHashAndReset(digest);
        if (!Policy.VerifyHash(_peerKey, digest, wire.Span[signedLength..]))
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The opening message signature is invalid.");
        return new UaProtectedChunk(wire.Slice(headerLength, signedLength - headerLength), null, wire[signedLength..]);
    }

    /// <summary>
    /// 只有外层已接受完整OPN才固定请求或回应证明，认证过但错误序列的帧仍不消费绑定状态。
    /// </summary>
    internal override void AcceptOpeningSignature(ReadOnlyMemory<byte> signature)
    {
        if (!Policy.AuthenticatedEncryption || _channelThumbprint != null)
            return;
        if (_openingSignature == null)
            _openingSignature = signature.ToArray();
        else
        {
            _channelThumbprint = signature.ToArray();
            _openingSignature = null;
        }
    }

    /// <summary>
    /// 所属通道排空后释放签验句柄及尚未完成的临时协商身份，不保留任何前代共享秘密。
    /// </summary>
    protected override void ReleaseIdentity()
    {
        if (_secret != null)
            CryptographicOperations.ZeroMemory(_secret);
        _secret = null;
        _openingSignature = null;
        _channelThumbprint = null;
        _exchange?.Dispose();
        _exchange = null;
        _localKey.Dispose();
        _peerKey.Dispose();
    }

    /// <summary>
    /// AEAD没有UA通道填充，Sign认证全部明文，加密模式只将固定对称头作为AAD。
    /// </summary>
    protected override ReadOnlyMemory<byte> EncodeAuthenticated(UaTcpMessageType type, byte chunk, uint channelId, uint tokenId,
        uint sequence, uint requestId, ReadOnlySpan<byte> body, byte[] keys, uint previousSequence, ByteBlock? buffer)
    {
        var memory = AllocateFrame(SymmetricFrameLength(body.Length), buffer);
        var bytes = memory.Span;
        var signedLength = bytes.Length - Policy.SignatureLength;
        try
        {
            var payload = bytes.Slice(UaSecureConversation.SymmetricHeaderLength, signedLength - UaSecureConversation.SymmetricHeaderLength);
            WriteSequence(payload, sequence, requestId, body);
            new UaTcpHeader(type, chunk, bytes.Length).Write(bytes);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes[UaSecureConversation.TcpHeaderLength..], channelId);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes[UaSecureConversation.BaseHeaderLength..], tokenId);
            Span<byte> nonce = stackalloc byte[Policy.InitializationVectorLength];
            UaAeadCryptography.MaskNonce(keys.AsSpan(Policy.EncryptionKeyLength), tokenId, previousSequence, nonce);
            var signOnly = Mode == MessageSecurityMode.Sign;
            UaAeadCryptography.Encrypt(Policy, keys.AsSpan(0, Policy.EncryptionKeyLength), nonce,
                signOnly ? default : payload, signOnly ? default : payload, bytes[signedLength..],
                bytes[..(signOnly ? signedLength : UaSecureConversation.SymmetricHeaderLength)]);
            buffer?.Advance(bytes.Length);
            return memory;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
    }

    /// <summary>
    /// 认证成功前不交付序列和正文；Sign借用原帧，加密模式只保留一份自有明文。
    /// </summary>
    protected override UaProtectedChunk DecodeAuthenticated(UaTcpMessage frame, byte[] keys, uint previousSequence, ByteBlock? buffer)
    {
        var wire = frame.Content;
        var signedLength = wire.Length - Policy.SignatureLength;
        if (signedLength < UaSecureConversation.SymmetricHeaderLength + UaSecureConversation.SequenceHeaderLength)
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The AEAD message is shorter than its headers and authentication tag.");
        Span<byte> nonce = stackalloc byte[Policy.InitializationVectorLength];
        UaAeadCryptography.MaskNonce(keys.AsSpan(Policy.EncryptionKeyLength),
            BinaryPrimitives.ReadUInt32LittleEndian(wire.Span[UaSecureConversation.BaseHeaderLength..]), previousSequence, nonce);
        var signOnly = Mode == MessageSecurityMode.Sign;
        var payload = wire.Slice(UaSecureConversation.SymmetricHeaderLength, signedLength - UaSecureConversation.SymmetricHeaderLength);
        var plaintext = signOnly || buffer != null ? null : new byte[payload.Length];
        Memory<byte> decrypted = signOnly ? default : plaintext != null ? plaintext : AllocateFrame(payload.Length, buffer);
        UaAeadCryptography.Decrypt(Policy, keys.AsSpan(0, Policy.EncryptionKeyLength), nonce,
            signOnly ? default : payload.Span, wire.Span[signedLength..], decrypted.Span,
            wire.Span[..(signOnly ? signedLength : UaSecureConversation.SymmetricHeaderLength)]);
        if (!signOnly) buffer?.Advance(decrypted.Length);
        return new UaProtectedChunk(signOnly ? payload : decrypted, plaintext);
    }
}
