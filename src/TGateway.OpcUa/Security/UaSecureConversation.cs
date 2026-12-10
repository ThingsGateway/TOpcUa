using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;

using TouchSocket.Core;

namespace TGateway.OpcUa;

/// <summary>
/// 管理当前连接的 UASC 编号、序列、分块和显式配置的消息保护。
/// </summary>
internal sealed class UaSecureConversation
{
    /// <summary>
    /// TCP 固定头长度，不包含安全通道编号。
    /// </summary>
    internal const int TcpHeaderLength = 8;

    /// <summary>
    /// TCP 固定头加安全通道编号后的非对称安全头起点。
    /// </summary>
    internal const int BaseHeaderLength = TcpHeaderLength + sizeof(uint);

    /// <summary>
    /// 对称消息再包含 Token 编号，其后才是受保护的序列头。
    /// </summary>
    internal const int SymmetricHeaderLength = BaseHeaderLength + sizeof(uint);

    /// <summary>
    /// 序列号与请求号在加密区共占两个无符号整数。
    /// </summary>
    internal const int SequenceHeaderLength = 2 * sizeof(uint);

    /// <summary>
    /// 传统 RSA 策略允许的序号回绕窗口；接收方同时接受窗口中的连续递增。
    /// </summary>
    private const uint SequenceRolloverWindow = 1024;

    /// <summary>
    /// 标准 None 策略 URI，仅用于显式选择的无签名模式。
    /// </summary>
    internal const string NonePolicy = UaSecurityPolicies.None;

    /// <summary>
    /// None 的非对称安全头只需构建一次。
    /// </summary>
    private static readonly byte[] NoneHeader = CreateNoneHeader();

    /// <summary>
    /// 独立串行发送构造与密钥退场，不阻塞接收方向的对称认证。
    /// </summary>
    private readonly object _sendGate = new();

    /// <summary>
    /// 序列和重组只有一条接收提交链；清理和安装密钥按发送后接收的顺序持锁。
    /// </summary>
    private readonly object _receiveGate = new();

    /// <summary>
    /// 当前连接独占的安全身份和密钥；空值明确选择 None，不从失败自动降级。
    /// </summary>
    private UaMessageProtection? _protection;

    /// <summary>
    /// 已协商的新一代 Token，与上一代分别拥有独立秘密和期限。
    /// </summary>
    private UaChannelToken? _currentToken;

    /// <summary>
    /// 交叠接收窗口只保存上一代，不允许续期造成无界密钥积累。
    /// </summary>
    private UaChannelToken? _previousToken;

    /// <summary>
    /// 服务器在收到新代认证消息前继续发送旧代，客户端安装后立即使用新代。
    /// </summary>
    private UaChannelToken? _sendingToken;

    /// <summary>
    /// 连接退场后禁止迟到握手重新安装密钥，生命周期与物理连接一致。
    /// </summary>
    private bool _cleared;

    /// <summary>
    /// 只有显式选择保护上下文的连接才处理签名和加密。
    /// </summary>
    internal bool IsProtected => _protection != null;

    /// <summary>对称消息需要独立解密存储；仅签名及None直接借用原始独占帧。</summary>
    internal bool UsesEncryptedMessages => _protection?.Mode == Protocol.MessageSecurityMode.SignAndEncrypt;

    /// <summary>
    /// 会话绑定只借用本物理连接首次认证的OPN回应签名，续期不改变该身份。
    /// </summary>
    internal ReadOnlyMemory<byte> ChannelThumbprint => _protection?.ChannelThumbprint ?? default;

    /// <summary>
    /// 客户端按业务需要检查续期时机，未建立 Token 时不触发续期。
    /// </summary>
    internal bool RenewalRequired => Volatile.Read(ref _currentToken)?.RenewalRequired == true;

    /// <summary>
    /// 当前连接收到的最后序号。
    /// </summary>
    private uint _receivedSequence;

    /// <summary>
    /// 当前连接发出的最后序号。
    /// </summary>
    private uint _sentSequence;

    /// <summary>
    /// ECC合法首号为零，必须显式区分尚未收到和已经收到零号消息。
    /// </summary>
    private bool _hasReceivedSequence;

    /// <summary>
    /// ECC首次发送零号，之后才递增；不能以最后序号零推断未发送。
    /// </summary>
    private bool _hasSentSequence;

    /// <summary>
    /// 当前通道的明文重组器。
    /// </summary>
    private readonly UaChunkReassembler _reassembly;

    /// <summary>接收头和中止诊断使用本地字段限额，不受对端发送预算收紧影响。</summary>
    private readonly UaEncodingLimits _receiveLimits = UaEncodingLimits.Default;

    /// <summary>
    /// 成功建立后的安全通道编号。
    /// </summary>
    internal uint ChannelId { get; set; }

    /// <summary>
    /// 当前有效对称安全 Token 编号。
    /// </summary>
    internal uint TokenId { get; set; }

    /// <summary>
    /// 按双方缓冲协商后的发送块大小。
    /// </summary>
    internal int SendChunkLength { get; set; } = UaTcpDevice.DefaultMaximumChunkLength;

    /// <summary>
    /// 按对端配额收紧后的最大消息正文。
    /// </summary>
    internal int MaximumMessageLength { get; set; }

    /// <summary>
    /// 建立连接独占状态，不跨物理连接复用序号。
    /// </summary>
    internal UaSecureConversation(int maximumMessageLength, int maximumChunks = UaChunkReassembler.DefaultMaximumChunks)
    {
        MaximumMessageLength = maximumMessageLength;
        _reassembly = new UaChunkReassembler(maximumMessageLength, maximumChunks);
    }

    /// <summary>实际设备将同一不可变限额传入接收校验，消息字节预算与字段预算一起固定。</summary>
    internal UaSecureConversation(UaEncodingLimits limits, int maximumChunks = UaChunkReassembler.DefaultMaximumChunks)
        : this((limits ?? throw new ArgumentNullException(nameof(limits))).MaxMessageLength, maximumChunks)
    {
        _receiveLimits = limits;
    }

    /// <summary>
    /// 接管一个尚未使用的保护上下文，之后的密钥安装、分块和释放均由当前连接独占。
    /// </summary>
    internal UaSecureConversation(int maximumMessageLength, UaMessageProtection protection) : this(maximumMessageLength)
    {
        ArgumentNullException.ThrowIfNull(protection);
        _protection = protection;
    }

    /// <summary>
    /// 首次 OPN 前固定保护身份，保留 HEL 协商预算；已使用的连接不能切换策略或对端。
    /// </summary>
    internal void ConfigureProtection(UaMessageProtection protection)
    {
        ArgumentNullException.ThrowIfNull(protection);
        lock (_sendGate)
        {
            lock (_receiveGate)
            {
                if (_protection != null || ChannelId != 0 || _hasReceivedSequence || _hasSentSequence)
                {
                    throw new InvalidOperationException("The secure conversation identity is already fixed.");
                }
                ObjectDisposedException.ThrowIf(_cleared, this);
                _protection = protection;
            }
        }
    }

    /// <summary>
    /// 在OPN串行许可下建立本代随机挑战或ECDH身份，返回线上nonce的独立数组。
    /// </summary>
    internal byte[]? CreateNonce()
    {
        lock (_sendGate)
        {
            ObjectDisposedException.ThrowIf(_cleared, this);
            return _protection?.CreateNonce();
        }
    }

    /// <summary>
    /// OPN 完整认证后原子发布新代，服务器尚未激活的中间代不会挤掉仍在发送的旧代。
    /// </summary>
    internal void InstallToken(uint tokenId, uint lifetime, ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce,
        bool isClient, TimeProvider timeProvider, long created)
    {
        lock (_sendGate)
        {
            lock (_receiveGate)
            {
                ObjectDisposedException.ThrowIf(_cleared, this);
                if (_currentToken?.Id == tokenId || _previousToken?.Id == tokenId)
                {
                    throw new UaException(UaStatusCodes.BadSecureChannelTokenUnknown, "The peer reused a secure channel token identifier.");
                }
                var candidate = new UaChannelToken(tokenId, lifetime, clientNonce, serverNonce,
                    isClient, timeProvider, created, _protection);
                var previous = isClient ? _currentToken : _sendingToken;
                if (_previousToken != previous)
                    _previousToken?.Dispose();
                if (_currentToken != previous)
                    _currentToken?.Dispose();
                _previousToken = previous;
                _currentToken = candidate;
                _sendingToken = isClient || previous == null ? _currentToken : previous;
                TokenId = tokenId;
            }
        }
    }

    /// <summary>
    /// 在完整握手校验后安装双方向材料，不能与正在构造、认证或清理的分块交叉使用秘密。
    /// </summary>
    internal void InstallKeys(ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce, bool isClient)
    {
        lock (_sendGate)
        {
            lock (_receiveGate)
            {
                if (_protection == null)
                {
                    throw new InvalidOperationException("A None channel does not use derived keys.");
                }
                _protection.InstallKeys(clientNonce, serverNonce, isClient);
            }
        }
    }

    /// <summary>
    /// 构造共享 None 头，显式省略证书与接收方指纹。
    /// </summary>
    private static byte[] CreateNoneHeader()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteString(NonePolicy);
        writer.WriteByteString(null);
        writer.WriteByteString(null);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// 获取当前消息种类可容纳的明文正文长度。
    /// </summary>
    internal int PayloadCapacity(UaTcpMessageType type)
    {
        if (_protection != null)
        {
            return _protection.PayloadCapacity(type, SendChunkLength);
        }
        if (SendChunkLength < 0)
        {
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "UA chunk buffer length is invalid.");
        }
        var capacity = SendChunkLength - SequenceHeaderLength
            - (type == UaTcpMessageType.Open ? BaseHeaderLength + NoneHeader.Length : SymmetricHeaderLength);
        if (capacity < 0)
        {
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "UA security headers exceed the negotiated chunk buffer.");
        }
        return capacity;
    }

    /// <summary>
    /// 返回调用方独占的完整分块，后续编码不会覆盖已交付的数组。
    /// </summary>
    internal byte[] EncodeChunk(UaTcpMessageType type, byte chunk, uint requestId, ReadOnlySpan<byte> body)
    {
        var memory = EncodeChunk(type, chunk, requestId, body, null);
        return MemoryMarshal.TryGetArray(memory, out var frame) && frame.Offset == 0 && frame.Count == frame.Array!.Length
            ? frame.Array : memory.ToArray();
    }

    /// <summary>
    /// 单块消息复用独占正文缓冲；扩容先保留正文，原位封装前预留完整安全头、填充和认证码。
    /// </summary>
    internal ReadOnlyMemory<byte> EncodeSingleChunk(UaTcpMessageType type, uint requestId, ByteBlock buffer)
    {
        var capacity = PayloadCapacity(type);
        if (buffer.Length > capacity)
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "UA chunk exceeds the negotiated send buffer.");
        if (_protection != null && type == UaTcpMessageType.Open)
            return EncodeChunk(type, (byte)'F', requestId, buffer.Span, null);
        var frameLength = _protection?.SymmetricFrameLength(buffer.Length) ?? buffer.Length + SendChunkLength - capacity;
        buffer.SeekToEnd();
        buffer.GetMemory(frameLength - buffer.Length);
        return EncodeChunkCore(type, (byte)'F', requestId, buffer.Span, buffer, true);
    }

    /// <summary>
    /// 在发送许可内构造连续分块；None 可借用发送者独占的缓冲，发送完成前不得重用或释放。
    /// </summary>
    internal ReadOnlyMemory<byte> EncodeChunk(UaTcpMessageType type, byte chunk, uint requestId, ReadOnlySpan<byte> body, ByteBlock? buffer)
        => EncodeChunkCore(type, chunk, requestId, body, buffer, false);

    /// <summary>
    /// 服务发送显式借用独立输出缓冲，各块须在发送完成后再复用；没有缓冲时保持独占输出。
    /// </summary>
    internal ReadOnlyMemory<byte> EncodeBorrowedChunk(UaTcpMessageType type, byte chunk, uint requestId,
        ReadOnlySpan<byte> body, ByteBlock? buffer)
        => EncodeChunkCore(type, chunk, requestId, body, buffer, true);

    /// <summary>
    /// 独占和借用输出共用序号、Token及配额校验，只有完整构包成功后才提交发送状态。
    /// </summary>
    private ReadOnlyMemory<byte> EncodeChunkCore(UaTcpMessageType type, byte chunk, uint requestId,
        ReadOnlySpan<byte> body, ByteBlock? buffer, bool borrowProtected)
    {
        lock (_sendGate)
        {
            ValidateMessageKind(type, chunk);
            if (body.Length > PayloadCapacity(type))
            {
                throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "UA chunk exceeds the negotiated send buffer.");
            }
            var legacy = _protection?.LegacySequenceNumbers ?? true;
            var sequence = legacy ? NextSequence(_sentSequence) : _hasSentSequence ? unchecked(_sentSequence + 1) : 0;
            var token = Volatile.Read(ref _sendingToken);
            if (type != UaTcpMessageType.Open && token != null && !token.CanSend)
            {
                var current = Volatile.Read(ref _currentToken);
                if (current == token || current == null || !current.CanSend)
                    throw new UaException(UaStatusCodes.BadSecureChannelTokenUnknown, "The sending secure channel token has expired.");
                token = current;
                Volatile.Write(ref _sendingToken, current);
            }
            var tokenId = token?.Id ?? TokenId;
            ReadOnlyMemory<byte> frame;
            if (_protection != null)
            {
                frame = borrowProtected && buffer != null
                    ? _protection.EncodeToBuffer(type, chunk, ChannelId, tokenId, sequence, requestId, body, SendChunkLength,
                        buffer, token?.SendKeys, _hasSentSequence ? _sentSequence : 0)
                    : _protection.Encode(type, chunk, ChannelId, tokenId, sequence, requestId, body, SendChunkLength,
                        token?.SendKeys, _hasSentSequence ? _sentSequence : 0);
            }
            else
            {
                var headerLength = type == UaTcpMessageType.Open ? BaseHeaderLength + NoneHeader.Length : SymmetricHeaderLength;
                var length = headerLength + SequenceHeaderLength + body.Length;
                Memory<byte> memory;
                if (buffer == null)
                {
                    memory = new byte[length];
                }
                else
                {
                    buffer.Reset();
                    memory = buffer.GetMemory(length)[..length];
                }
                var bytes = memory.Span;
                body.CopyTo(bytes[(headerLength + SequenceHeaderLength)..]);
                new UaTcpHeader(type, chunk, bytes.Length).Write(bytes);
                BinaryPrimitives.WriteUInt32LittleEndian(bytes[TcpHeaderLength..], ChannelId);
                if (type == UaTcpMessageType.Open)
                {
                    NoneHeader.CopyTo(bytes[BaseHeaderLength..]);
                }
                else
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes[BaseHeaderLength..], tokenId);
                }
                BinaryPrimitives.WriteUInt32LittleEndian(bytes[headerLength..], sequence);
                BinaryPrimitives.WriteUInt32LittleEndian(bytes[(headerLength + sizeof(uint))..], requestId);
                buffer?.Advance(length);
                frame = memory;
            }
            _sentSequence = sequence;
            _hasSentSequence = true;
            return frame;
        }
    }

    /// <summary>
    /// 校验安全头、通道与序号后重组正文，完整单块路径不增加正文复制。
    /// </summary>
    internal UaSecureMessage DecodeChunk(UaTcpMessage frame, bool retainSegments = false)
        => DecodeChunkCore(frame, retainSegments, null, false);

    /// <summary>
    /// 对称明文只借用调用方缓冲到同步解码结束；多块正文在当前调用内复制，原始帧始终保持完整。
    /// </summary>
    internal UaSecureMessage DecodeChunkToBuffer(UaTcpMessage frame, ByteBlock buffer)
        => DecodeChunkCore(frame, true, buffer, false);

    /// <summary>接收回调内借用原帧或解密缓冲，多块正文接管池化数组并在同步消费结束时释放。</summary>
    internal UaSecureMessage DecodeBorrowedChunk(UaTcpMessage frame, ByteBlock? buffer = null)
        => DecodeChunkCore(frame, false, buffer, true);

    /// <summary>两种明文所有权共用认证、序号和重组提交，借用存储由外层接收者管理租期。</summary>
    private UaSecureMessage DecodeChunkCore(UaTcpMessage frame, bool retainSegments, ByteBlock? buffer, bool borrowCompletion)
    {
        lock (_receiveGate)
        {
            UaProtectedChunk decoded = default;
            try
            {
                if (UaTcpHeader.Read(frame.Content.Span, int.MaxValue) != frame.Header || frame.Header.Length != frame.Content.Length)
                {
                    throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "UA frame metadata does not match its wire header.");
                }
                ValidateMessageKind(frame.Header.Type, frame.Header.Chunk);
                var header = frame.Content.Span[TcpHeaderLength..];
                var channelId = BinaryPrimitives.ReadUInt32LittleEndian(header);
                if (ChannelId != 0 && channelId != ChannelId || frame.Header.Type != UaTcpMessageType.Open && ChannelId == 0)
                {
                    throw new UaException(UaStatusCodes.BadSecureChannelIdInvalid, "Unexpected UA secure channel identifier.");
                }
                UaChannelToken? token = null;
                if (frame.Header.Type != UaTcpMessageType.Open)
                {
                    var tokenId = BinaryPrimitives.ReadUInt32LittleEndian(header[sizeof(uint)..]);
                    token = _currentToken?.Id == tokenId ? _currentToken : _previousToken?.Id == tokenId ? _previousToken : null;
                    if (_currentToken == null ? tokenId != TokenId : token == null || !token.CanReceive)
                    {
                        throw new UaException(UaStatusCodes.BadSecureChannelTokenUnknown, "The receiving secure channel token is unknown or expired.");
                    }
                }
                if (_protection != null)
                {
                    decoded = buffer == null
                        ? _protection.Decode(frame, token?.ReceiveKeys, _hasReceivedSequence ? _receivedSequence : 0)
                        : _protection.DecodeToBuffer(frame, buffer, token?.ReceiveKeys, _hasReceivedSequence ? _receivedSequence : 0);
                }
                else
                {
                    var offset = frame.Header.Type == UaTcpMessageType.Open ? ReadNoneOpeningHeader(header) : SymmetricHeaderLength;
                    decoded = new UaProtectedChunk(frame.Content[offset..], null);
                }
                var content = decoded.Content.Span;
                if (content.Length < SequenceHeaderLength)
                    throw new UaException(UaStatusCodes.BadDecodingError, "Truncated UA binary payload.");
                var sequence = BinaryPrimitives.ReadUInt32LittleEndian(content);
                var requestId = BinaryPrimitives.ReadUInt32LittleEndian(content[sizeof(uint)..]);
                var legacy = _protection?.LegacySequenceNumbers ?? true;
                var validSequence = legacy
                    ? sequence != 0 && (!_hasReceivedSequence
                        || _receivedSequence != uint.MaxValue && sequence == _receivedSequence + 1
                        || _receivedSequence >= uint.MaxValue - SequenceRolloverWindow && sequence < SequenceRolloverWindow)
                    : _hasReceivedSequence ? sequence == unchecked(_receivedSequence + 1) : sequence == 0;
                if (!validSequence)
                {
                    throw new UaException(UaStatusCodes.BadSequenceNumberInvalid, "Invalid UA secure message sequence number.");
                }
                var payload = decoded.Content[SequenceHeaderLength..];
                if (frame.Header.Chunk == 'A')
                {
                    var abort = new UaBinaryReader(payload.Span, _receiveLimits);
                    var status = abort.ReadUInt32();
                    var reason = abort.ReadString();
                    abort.EnsureEnd();
                    _reassembly.Discard(requestId);
                    _receivedSequence = sequence;
                    _hasReceivedSequence = true;
                    if (token == _currentToken && token is { IsClient: false })
                    {
                        Volatile.Write(ref _sendingToken, token);
                        _previousToken?.RetireReceive();
                    }
                    return new UaSecureMessage(channelId, requestId, null, new UaException(status, reason ?? "UA message aborted."));
                }
                var completed = _reassembly.Append(frame.Header.Type, frame.Header.Chunk, requestId, payload,
                    retainSegments && _protection == null && frame.Header.Type == UaTcpMessageType.Message,
                    borrowCompletion, out var segments, out var rentedBody);
                if (frame.Header.Type == UaTcpMessageType.Open)
                    _protection?.AcceptOpeningSignature(decoded.OpeningSignature);
                _receivedSequence = sequence;
                _hasReceivedSequence = true;
                if (token == _currentToken && token is { IsClient: false })
                {
                    Volatile.Write(ref _sendingToken, token);
                    _previousToken?.RetireReceive();
                }
                if (completed.HasValue && completed.Value.Equals(payload))
                {
                    decoded = default;
                }
                return new UaSecureMessage(channelId, requestId, completed, null, segments, rentedBody);
            }
            catch (UaException exception) when (_protection != null && exception.StatusCode == UaStatusCodes.BadDecodingError)
            {
                throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "Malformed UA protected message.", exception);
            }
            finally
            {
                if (decoded.Plaintext != null)
                {
                    CryptographicOperations.ZeroMemory(decoded.Plaintext);
                }
            }
        }
    }

    /// <summary>在开通头的原字节预算内验证 None 策略及空证书字段，返回完整帧中序列头的位置。</summary>
    private int ReadNoneOpeningHeader(ReadOnlySpan<byte> header)
    {
        var length = Math.Min(header.Length, _receiveLimits.MaxMessageLength);
        var reader = new UaBinaryReader(header[sizeof(uint)..length], _receiveLimits);
        var policy = reader.ReadString();
        var certificate = reader.ReadByteString();
        var thumbprint = reader.ReadByteString();
        if (policy != NonePolicy || certificate is { Length: > 0 } || thumbprint is { Length: > 0 })
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "Requested UA security policy is not available on this channel.");
        return BaseHeaderLength + reader.Position;
    }

    /// <summary>
    /// UASC 只接收三类消息；OPN 必须完整单块，不能把握手片段或中止当作普通服务重组。
    /// </summary>
    private static void ValidateMessageKind(UaTcpMessageType type, byte chunk)
    {
        if (type is not (UaTcpMessageType.Open or UaTcpMessageType.Message or UaTcpMessageType.Close)
            || chunk is not ((byte)'F' or (byte)'C' or (byte)'A') || type == UaTcpMessageType.Open && chunk != 'F')
        {
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "Invalid UA secure message or OpenSecureChannel chunk type.");
        }
    }

    /// <summary>
    /// 发送使用完整无符号范围后切换到一，零值从不在线使用。
    /// </summary>
    private static uint NextSequence(uint value)
    {
        return value == uint.MaxValue ? 1 : value + 1;
    }

    /// <summary>
    /// 连接关闭时释放重组存储，不把旧 Token 或序号带入下一次连接。
    /// </summary>
    internal void Clear()
    {
        lock (_sendGate)
        {
            lock (_receiveGate)
            {
                _reassembly.Clear();
                _cleared = true;
                _protection?.Dispose();
                _currentToken?.Dispose();
                _previousToken?.Dispose();
                _currentToken = null;
                _previousToken = null;
                _sendingToken = null;
                _receivedSequence = 0;
                _sentSequence = 0;
                _hasReceivedSequence = false;
                _hasSentSequence = false;
                ChannelId = 0;
                TokenId = 0;
            }
        }
    }
}

/// <summary>
/// 安全分块处理结果，正文为空引用表示等待后续块；同步租赁正文由取得结果的调用方释放一次。
/// </summary>
internal readonly record struct UaSecureMessage(uint ChannelId, uint RequestId, ReadOnlyMemory<byte>? Body, UaException? Abort,
    ReadOnlySequence<byte>? Segments = null, byte[]? RentedBody = null) : IDisposable
{
    /// <summary>同步解码完成或失败后清除整个租赁数组，独占正文和原始帧不受影响。</summary>
    public void Dispose()
    {
        if (RentedBody != null) UaChunkReassembler.ReturnBody(RentedBody);
    }
}
