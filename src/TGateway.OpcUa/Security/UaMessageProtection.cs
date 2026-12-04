using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 连接独占的CBC消息保护，RSA与ECC共享对称构包及认证；OPN和派生由各自协议实现。
/// </summary>
internal abstract class UaMessageProtection : IDisposable
{
    /// <summary>
    /// 非对称句柄与握手私钥的共同串行门，低频OPN不限制双方向对称业务。
    /// </summary>
    protected readonly object AsymmetricGate = new();

    /// <summary>
    /// 未使用Token安装的显式密钥上下文拥有发送材料，正式Token有自己的独立所有权。
    /// </summary>
    private byte[]? _sendKeys;

    /// <summary>
    /// 显式安装的接收材料不与发送方向共享可变数组。
    /// </summary>
    private byte[]? _receiveKeys;

    /// <summary>
    /// 清理后不能再次派生、编码或认证消息。
    /// </summary>
    protected bool Disposed { get; private set; }

    /// <summary>
    /// 建立时固定的对称保护模式，不从未认证帧推测或降级。
    /// </summary>
    internal MessageSecurityMode Mode { get; }

    /// <summary>
    /// 分块固定使用的源生成计划，不能在续期时切换算法或身份。
    /// </summary>
    internal abstract UaSecurityPolicy SecurityPolicy { get; }

    /// <summary>
    /// 是否采用传统非零首号及提前回绕窗口；ECC使用首号零和精确UInt32回绕。
    /// </summary>
    internal abstract bool LegacySequenceNumbers { get; }

    /// <summary>
    /// 本模式每方向需要的材料长度，ECC Sign不派生AES密钥及IV。
    /// </summary>
    internal abstract int KeyMaterialLength { get; }

    /// <summary>
    /// 增强通道首次OPN回应的完整签名，经典策略没有会话通道绑定材料。
    /// </summary>
    internal virtual ReadOnlyMemory<byte> ChannelThumbprint => default;

    /// <summary>
    /// OPN的签名先经认证、序列和重组全部校验才提交，错误帧不能污染增强通道绑定。
    /// </summary>
    internal virtual void AcceptOpeningSignature(ReadOnlyMemory<byte> signature)
    {
    }

    /// <summary>
    /// 只允许显式签名或签名加密，不将失败的保护上下文当成None。
    /// </summary>
    protected UaMessageProtection(MessageSecurityMode mode)
    {
        if (mode is not (MessageSecurityMode.Sign or MessageSecurityMode.SignAndEncrypt))
            throw new ArgumentOutOfRangeException(nameof(mode), "The security policy requires Sign or SignAndEncrypt.");
        Mode = mode;
    }

    /// <summary>
    /// 为本代OPN建立随机挑战或独占临时私钥，返回的线上nonce由握手调用方拥有。
    /// </summary>
    internal abstract byte[] CreateNonce();

    /// <summary>
    /// 依据本代协议派生两个方向，调用方拥有输出且在Token退场时清除。
    /// </summary>
    internal abstract void DeriveKeys(ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce,
        Span<byte> clientKeys, Span<byte> serverKeys, bool isClient);

    /// <summary>
    /// 非对称OPN有不同的签名、填充和加密规则，由具体策略反算其正文预算。
    /// </summary>
    protected abstract int OpenPayloadCapacity(int chunkLength);

    /// <summary>
    /// 在非对称串行门内构造完整OPN，只有成功返回后才能提交序号。
    /// </summary>
    protected abstract byte[] EncodeOpen(uint channelId, uint sequence, uint requestId, ReadOnlySpan<byte> body);

    /// <summary>
    /// 固定策略、发送证书及接收指纹通过完整认证后才返回序列头与正文。
    /// </summary>
    protected abstract UaProtectedChunk DecodeOpen(ReadOnlyMemory<byte> wire);

    /// <summary>
    /// 所属通道排空后释放本地、对端句柄及尚未完成的握手私钥。
    /// </summary>
    protected abstract void ReleaseIdentity();

    /// <summary>
    /// 完整派生成功才替换显式密钥，错误不能清除仍有效的原材料。
    /// </summary>
    internal void InstallKeys(ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce, bool isClient)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        var client = new byte[KeyMaterialLength];
        var server = new byte[KeyMaterialLength];
        try
        {
            DeriveKeys(clientNonce, serverNonce, client, server, isClient);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(client);
            CryptographicOperations.ZeroMemory(server);
            throw;
        }
        ClearKeys();
        _sendKeys = isClient ? client : server;
        _receiveKeys = isClient ? server : client;
    }

    /// <summary>
    /// 按最终块长精确预留序列、签名及最少填充，消息热路径不做试编码。
    /// </summary>
    internal int PayloadCapacity(UaTcpMessageType type, int chunkLength)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        if (chunkLength < 0)
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "UA chunk buffer length is invalid.");
        var policy = SecurityPolicy;
        var capacity = type == UaTcpMessageType.Open ? OpenPayloadCapacity(chunkLength)
            : Mode == MessageSecurityMode.Sign || policy.AuthenticatedEncryption
                ? chunkLength - UaSecureConversation.SymmetricHeaderLength - UaSecureConversation.SequenceHeaderLength - policy.SignatureLength
                : (chunkLength - UaSecureConversation.SymmetricHeaderLength) / policy.BlockLength * policy.BlockLength
                    - UaSecureConversation.SequenceHeaderLength - policy.SignatureLength - 1;
        if (capacity < 0)
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "UA security headers exceed the negotiated chunk buffer.");
        return capacity;
    }

    /// <summary>
    /// 直接在最终线上数组中写序列、正文、UA填充和MAC，再按所选模式原位加密。
    /// </summary>
    internal byte[] Encode(UaTcpMessageType type, byte chunk, uint channelId, uint tokenId, uint sequence, uint requestId,
        ReadOnlySpan<byte> body, int chunkLength, byte[]? sendKeys = null, uint previousSequence = 0)
    {
        if (body.Length > PayloadCapacity(type, chunkLength))
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "UA protected chunk exceeds the negotiated send buffer.");
        if (type == UaTcpMessageType.Open)
        {
            lock (AsymmetricGate)
                return EncodeOpen(channelId, sequence, requestId, body);
        }
        var policy = SecurityPolicy;
        var keys = sendKeys ?? _sendKeys ?? throw new UaException(UaStatusCodes.BadSecureChannelTokenUnknown, "UA sending keys are not installed.");
        if (policy.AuthenticatedEncryption)
            return EncodeAuthenticated(type, chunk, channelId, tokenId, sequence, requestId, body, keys, previousSequence);
        var dataLength = checked(UaSecureConversation.SequenceHeaderLength + body.Length);
        var paddedLength = Mode == MessageSecurityMode.Sign ? dataLength : UaCbcCryptography.GetPaddedLength(dataLength, policy);
        var bytes = new byte[checked(UaSecureConversation.SymmetricHeaderLength + paddedLength + policy.SignatureLength)];
        try
        {
            new UaTcpHeader(type, chunk, bytes.Length).Write(bytes);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(UaSecureConversation.TcpHeaderLength), channelId);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(UaSecureConversation.BaseHeaderLength), tokenId);
            var plaintext = bytes.AsSpan(UaSecureConversation.SymmetricHeaderLength);
            WriteSequence(plaintext, sequence, requestId, body);
            if (Mode == MessageSecurityMode.SignAndEncrypt)
                UaCbcCryptography.WritePadding(plaintext, dataLength, policy);
            var signatureOffset = UaSecureConversation.SymmetricHeaderLength + paddedLength;
            UaCbcCryptography.Sign(keys.AsSpan(0, policy.SignatureKeyLength), bytes.AsSpan(0, signatureOffset), bytes.AsSpan(signatureOffset), policy);
            if (Mode == MessageSecurityMode.SignAndEncrypt)
                UaCbcCryptography.Encrypt(EncryptionKey(keys), InitializationVector(keys), plaintext, plaintext, policy);
            return bytes;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
    }

    /// <summary>
    /// Sign借用原帧，加密模式只分配一份自有明文；验签与全部填充通过后才交付正文。
    /// </summary>
    internal UaProtectedChunk Decode(UaTcpMessage frame, byte[]? receiveKeys = null, uint previousSequence = 0)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        if (frame.Header.Type == UaTcpMessageType.Open)
        {
            lock (AsymmetricGate)
                return DecodeOpen(frame.Content);
        }
        var policy = SecurityPolicy;
        var keys = receiveKeys ?? _receiveKeys ?? throw new UaException(UaStatusCodes.BadSecureChannelTokenUnknown, "UA receiving keys are not installed.");
        if (policy.AuthenticatedEncryption)
            return DecodeAuthenticated(frame, keys, previousSequence);
        var wire = frame.Content;
        var protectedLength = wire.Length - UaSecureConversation.SymmetricHeaderLength;
        if (protectedLength < UaSecureConversation.SequenceHeaderLength + policy.SignatureLength
            || Mode == MessageSecurityMode.SignAndEncrypt && protectedLength % policy.BlockLength != 0)
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "Invalid UA protected chunk length.");
        byte[]? plaintext = null;
        var accepted = false;
        try
        {
            if (Mode == MessageSecurityMode.SignAndEncrypt)
            {
                plaintext = wire.ToArray();
                var encrypted = plaintext.AsSpan(UaSecureConversation.SymmetricHeaderLength);
                UaCbcCryptography.Decrypt(EncryptionKey(keys), InitializationVector(keys), encrypted, encrypted, policy);
                wire = plaintext;
            }
            var signedLength = wire.Length - policy.SignatureLength;
            if (!UaCbcCryptography.Verify(keys.AsSpan(0, policy.SignatureKeyLength), wire.Span[..signedLength], wire.Span[signedLength..], policy))
                throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "UA symmetric message authentication failed.");
            var bodyLength = protectedLength - policy.SignatureLength;
            if (Mode == MessageSecurityMode.SignAndEncrypt)
                bodyLength = UaCbcCryptography.RemovePadding(wire.Span.Slice(UaSecureConversation.SymmetricHeaderLength, bodyLength), policy);
            if (bodyLength < UaSecureConversation.SequenceHeaderLength)
                throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "UA symmetric padding overlaps the sequence header.");
            accepted = true;
            return new UaProtectedChunk(wire.Slice(UaSecureConversation.SymmetricHeaderLength, bodyLength), plaintext);
        }
        finally
        {
            if (!accepted && plaintext != null)
                CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// AEAD实现负责完整AAD和tag布局，经典CBC不能被调用方当作认证加密使用。
    /// </summary>
    protected virtual byte[] EncodeAuthenticated(UaTcpMessageType type, byte chunk, uint channelId, uint tokenId,
        uint sequence, uint requestId, ReadOnlySpan<byte> body, byte[] keys, uint previousSequence)
        => throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The selected protection has no authenticated encryption implementation.");

    /// <summary>
    /// 认证失败不得向通道提交任何序列或业务状态，具体实现拥有解密后的缓冲。
    /// </summary>
    protected virtual UaProtectedChunk DecodeAuthenticated(UaTcpMessage frame, byte[] keys, uint previousSequence)
        => throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The selected protection has no authenticated encryption implementation.");

    /// <summary>
    /// 在最终明文前缀直接写两个线编号及正文，非对称构包也复用同一序列布局。
    /// </summary>
    protected static void WriteSequence(Span<byte> destination, uint sequence, uint requestId, ReadOnlySpan<byte> body)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination, sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[sizeof(uint)..], requestId);
        body.CopyTo(destination[UaSecureConversation.SequenceHeaderLength..]);
    }

    /// <summary>
    /// 借用每方向HMAC之后的AES密钥区间，不分配切片数组。
    /// </summary>
    private ReadOnlySpan<byte> EncryptionKey(byte[] keys)
        => keys.AsSpan(SecurityPolicy.SignatureKeyLength, SecurityPolicy.EncryptionKeyLength);

    /// <summary>
    /// 派生材料末尾是每块重新初始化的IV，不能延续上一帧的CBC状态。
    /// </summary>
    private ReadOnlySpan<byte> InitializationVector(byte[] keys)
        => keys.AsSpan(SecurityPolicy.SignatureKeyLength + SecurityPolicy.EncryptionKeyLength, SecurityPolicy.InitializationVectorLength);

    /// <summary>
    /// 显式安装材料替换或关闭时清除双方向秘密，正式Token由通道独立清除。
    /// </summary>
    private void ClearKeys()
    {
        if (_sendKeys != null)
            CryptographicOperations.ZeroMemory(_sendKeys);
        if (_receiveKeys != null)
            CryptographicOperations.ZeroMemory(_receiveKeys);
    }

    /// <summary>
    /// 所属通道排空后幂等清理材料和身份句柄，迟到调用不能使上下文重新有效。
    /// </summary>
    public void Dispose()
    {
        if (Disposed)
            return;
        Disposed = true;
        ClearKeys();
        _sendKeys = null;
        _receiveKeys = null;
        ReleaseIdentity();
    }
}
