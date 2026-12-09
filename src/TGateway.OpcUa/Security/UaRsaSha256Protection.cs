using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 保护已选定双方身份和RSA/CBC策略的分块；独占密钥，证书信任由通道建立层负责。
/// </summary>
internal sealed class UaRsaSha256Protection : UaMessageProtection
{
    /// <summary>
    /// 连接固定的源生成计划；Token 派生与分块必须使用同一策略。
    /// </summary>
    internal UaRsaSecurityPolicy Policy { get; }

    /// <summary>
    /// 共用对称层直接借用连接固定计划，不逐块解析URI。
    /// </summary>
    internal override UaSecurityPolicy SecurityPolicy => Policy;

    /// <summary>
    /// 传统RSA通道保留非零首号和标准提前回绕窗口。
    /// </summary>
    internal override bool LegacySequenceNumbers => true;

    /// <summary>
    /// RSA的Sign模式仍按传统规范派生完整签名、加密和IV材料。
    /// </summary>
    internal override int KeyMaterialLength => Policy.KeyMaterialLength;

    /// <summary>
    /// 每个字节的位数用于把 RSA 策略位数换算为线上块长。
    /// </summary>
    private const int BitsPerByte = 8;

    /// <summary>
    /// 本地证书取得的独占私钥句柄，在保护上下文结束时释放。
    /// </summary>
    private readonly RSA _localKey;

    /// <summary>
    /// 预先选定对端证书取得的独占公钥句柄，不从未认证消息临时接受身份。
    /// </summary>
    private readonly RSA _peerKey;

    /// <summary>
    /// 对端的完整叶证书身份；当前分块层只接受这份明确配置的 DER，不自行建立信任。
    /// </summary>
    private readonly byte[] _peerCertificate;

    /// <summary>
    /// 本地叶证书的接收方指纹，验证 OPN 是否确实发给当前身份。
    /// </summary>
    private readonly byte[] _localThumbprint;

    /// <summary>
    /// 当前实例固定的出站非对称头，包含策略、发送证书及对端指纹。
    /// </summary>
    private readonly byte[] _asymmetricHeader;

    /// <summary>
    /// 发送方向签名长度由本地密钥决定，不能使用接收方加密块长代替。
    /// </summary>
    private readonly int _localBlockLength;

    /// <summary>
    /// 发送方向加密和接收方向签名验证所用的对端 RSA 块长。
    /// </summary>
    private readonly int _peerBlockLength;

    /// <summary>
    /// 从调用方已选择的证书取得自有句柄及身份快照，不接管证书对象，也不验证链或自动信任对端。
    /// </summary>
    internal UaRsaSha256Protection(MessageSecurityMode mode, X509Certificate2 localCertificate, X509Certificate2 peerCertificate,
        ReadOnlyMemory<byte> localChain = default, ReadOnlyMemory<byte> peerChain = default, UaRsaSecurityPolicy? policy = null) : base(mode)
    {
        ArgumentNullException.ThrowIfNull(localCertificate);
        ArgumentNullException.ThrowIfNull(peerCertificate);
        Policy = policy ?? UaRsaSecurityPolicies.Basic256Sha256;
        _localKey = localCertificate.GetRSAPrivateKey()
            ?? throw new ArgumentException("The local application certificate must contain an RSA private key.", nameof(localCertificate));
        try
        {
            _peerKey = peerCertificate.GetRSAPublicKey()
                ?? throw new ArgumentException("The peer application certificate must contain an RSA public key.", nameof(peerCertificate));
            UaRsaSha256.GetEncryptedLength(_localKey, 1, Policy);
            UaRsaSha256.GetEncryptedLength(_peerKey, 1, Policy);
            _localBlockLength = _localKey.KeySize / BitsPerByte;
            _peerBlockLength = _peerKey.KeySize / BitsPerByte;
            _peerCertificate = peerChain.IsEmpty ? peerCertificate.RawData : peerChain.ToArray();
            var local = localChain.IsEmpty ? localCertificate.RawData : localChain.ToArray();
            _localThumbprint = SHA1.HashData(localCertificate.RawDataMemory.Span);
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new UaBinaryWriter(buffer);
            writer.WriteString(Policy.Uri);
            writer.WriteByteString(local);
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
    /// 每次OPN使用独立随机挑战，不保存临时非对称密钥或重用上一代nonce。
    /// </summary>
    internal override byte[] CreateNonce()
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        return RandomNumberGenerator.GetBytes(Policy.NonceLength);
    }

    /// <summary>
    /// 传统RSA按双方随机挑战执行P_HASH，输出所有权属于调用方Token。
    /// </summary>
    internal override void DeriveKeys(ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce,
        Span<byte> clientKeys, Span<byte> serverKeys, bool isClient)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        UaRsaSha256.DeriveKeys(clientNonce, serverNonce, clientKeys, serverKeys, Policy);
    }

    /// <summary>
    /// 按最终密文块数反算正文预算，OPN 预留接收方填充字段和本地签名，不以试构包计算容量。
    /// </summary>
    protected override int OpenPayloadCapacity(int chunkLength)
    {
        var headerLength = UaSecureConversation.BaseHeaderLength + _asymmetricHeader.Length;
        var plainBlock = _peerBlockLength - Policy.EncryptionOverhead;
        return (int)Math.Max(-1, (long)(chunkLength - headerLength) / _peerBlockLength * plainBlock
            - _localBlockLength - PaddingFields(_peerBlockLength) - UaSecureConversation.SequenceHeaderLength);
    }

    /// <summary>
    /// OPN 始终签名后加密，签名覆盖含最终密文长度的明文头；租借区在全部退出路径清零归还。
    /// </summary>
    protected override byte[] EncodeOpen(uint channelId, uint sequence, uint requestId, ReadOnlySpan<byte> body)
    {
        var headerLength = UaSecureConversation.BaseHeaderLength + _asymmetricHeader.Length;
        var plainBlock = _peerBlockLength - Policy.EncryptionOverhead;
        var fields = PaddingFields(_peerBlockLength);
        var dataLength = checked(UaSecureConversation.SequenceHeaderLength + body.Length);
        var minimum = checked(dataLength + fields + _localBlockLength);
        var blocks = checked((minimum + plainBlock - 1) / plainBlock);
        var protectedLength = checked(blocks * plainBlock);
        var bytes = new byte[checked(headerLength + blocks * _peerBlockLength)];
        var workspaceLength = checked(headerLength + protectedLength);
        var rental = ArrayPool<byte>.Shared.Rent(workspaceLength);
        var workspace = rental.AsSpan(0, workspaceLength);
        try
        {
            new UaTcpHeader(UaTcpMessageType.Open, (byte)'F', bytes.Length).Write(workspace);
            BinaryPrimitives.WriteUInt32LittleEndian(workspace[UaSecureConversation.TcpHeaderLength..], channelId);
            _asymmetricHeader.CopyTo(workspace[UaSecureConversation.BaseHeaderLength..]);
            var plaintext = workspace[headerLength..];
            WriteSequence(plaintext, sequence, requestId, body);
            var padding = protectedLength - minimum;
            var signatureOffset = protectedLength - _localBlockLength;
            plaintext[dataLength..signatureOffset].Fill((byte)padding);
            if (fields > 1)
            {
                plaintext[signatureOffset - 1] = (byte)(padding >> BitsPerByte);
            }
            UaRsaSha256.SignAsymmetric(_localKey, workspace[..(headerLength + signatureOffset)], plaintext[signatureOffset..], Policy);
            workspace[..headerLength].CopyTo(bytes);
            UaRsaSha256.EncryptAsymmetric(_peerKey, plaintext, bytes.AsSpan(headerLength), Policy);
            return bytes;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(workspace);
            ArrayPool<byte>.Shared.Return(rental);
        }
    }

    /// <summary>
    /// 只接受固定策略、对端证书和本地指纹；解密、完整签名和全部填充通过后才交付序列及正文。
    /// </summary>
    protected override UaProtectedChunk DecodeOpen(ReadOnlyMemory<byte> wire)
    {
        var header = wire.Span[UaSecureConversation.BaseHeaderLength..];
        var expectedHeaderLength = 3 * sizeof(int) + Policy.EncodedUri.Length + _peerCertificate.Length + _localThumbprint.Length;
        var reader = new UaBinaryReader(header[..Math.Min(header.Length, expectedHeaderLength)]);
        if (!reader.ReadRaw(reader.ReadInt32()).SequenceEqual(Policy.EncodedUri))
        {
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "Unexpected UA asymmetric security policy.");
        }
        if (!reader.ReadRaw(reader.ReadInt32()).SequenceEqual(_peerCertificate))
        {
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "UA asymmetric sender certificate does not match the selected peer.");
        }
        var thumbprintLength = reader.ReadInt32();
        if (thumbprintLength != Policy.ThumbprintLength
            || !CryptographicOperations.FixedTimeEquals(reader.ReadRaw(thumbprintLength), _localThumbprint))
        {
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "UA asymmetric receiver thumbprint does not match this application.");
        }
        var headerLength = UaSecureConversation.BaseHeaderLength + reader.Position;
        var ciphertext = wire.Span[headerLength..];
        if (ciphertext.IsEmpty || ciphertext.Length % _localBlockLength != 0)
        {
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "Invalid UA asymmetric ciphertext length.");
        }
        var plainBlock = _localBlockLength - Policy.EncryptionOverhead;
        var protectedLength = checked(ciphertext.Length / _localBlockLength * plainBlock);
        var fields = PaddingFields(_localBlockLength);
        if (protectedLength < UaSecureConversation.SequenceHeaderLength + fields + _peerBlockLength)
        {
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "UA asymmetric message is too short.");
        }
        var plaintext = new byte[checked(headerLength + protectedLength)];
        var accepted = false;
        try
        {
            wire.Span[..headerLength].CopyTo(plaintext);
            if (UaRsaSha256.DecryptAsymmetric(_localKey, ciphertext, plaintext.AsSpan(headerLength), Policy) != protectedLength)
            {
                throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "UA asymmetric plaintext block is short.");
            }
            var signedLength = plaintext.Length - _peerBlockLength;
            if (!UaRsaSha256.VerifyAsymmetric(_peerKey, plaintext.AsSpan(0, signedLength), plaintext.AsSpan(signedLength), Policy))
            {
                throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "UA asymmetric message authentication failed.");
            }
            var paddingValue = plaintext[signedLength - fields];
            var padding = paddingValue + (fields > 1 ? plaintext[signedLength - 1] << BitsPerByte : 0);
            var bodyLength = protectedLength - _peerBlockLength - fields - padding;
            if (padding >= plainBlock || bodyLength < UaSecureConversation.SequenceHeaderLength)
            {
                throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "Invalid UA asymmetric padding length.");
            }
            var difference = 0;
            foreach (var value in plaintext.AsSpan(headerLength + bodyLength, padding + 1))
            {
                difference |= value ^ paddingValue;
            }
            if (difference != 0)
            {
                throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "Invalid UA asymmetric padding bytes.");
            }
            accepted = true;
            return new UaProtectedChunk(plaintext.AsMemory(headerLength, bodyLength), plaintext);
        }
        finally
        {
            if (!accepted)
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    /// <summary>
    /// RSA 扩展填充由接收方位数决定，即使双方证书位数不同也保持正确。
    /// </summary>
    private int PaddingFields(int blockLength)
    {
        return blockLength * BitsPerByte > Policy.ExtraPaddingKeyLength ? 2 : 1;
    }

    /// <summary>
    /// 所属通道已排空双方向操作后释放身份句柄和派生材料，重复释放没有副作用。
    /// </summary>
    protected override void ReleaseIdentity()
    {
        _localKey.Dispose();
        _peerKey.Dispose();
    }
}

/// <summary>
/// 已认证序列头与正文，以及失败或复制完成后需要清除的自有解密存储；空所有者表示借用原帧。
/// </summary>
internal readonly record struct UaProtectedChunk(ReadOnlyMemory<byte> Content, byte[]? Plaintext, ReadOnlyMemory<byte> OpeningSignature = default);
