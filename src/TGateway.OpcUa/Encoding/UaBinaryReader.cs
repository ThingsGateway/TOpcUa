using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace TGateway.OpcUa;

/// <summary>
/// 在借用输入内按顺序解码，截断、配额和非法长度统一报告协议错误。
/// </summary>
public ref struct UaBinaryReader
{
    /// <summary>
    /// 拒绝无效 UTF-8 序列，避免不同端对同一名称产生不同解释。
    /// </summary>
    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>
    /// GUID 在 NodeId Binary 头中的形式编号，与节点值中的种类编号分开维护。
    /// </summary>
    private const byte GuidNodeIdEncoding = 4;

    /// <summary>
    /// 不透明节点的 Binary 编号，正文沿用 ByteString 的长度、配额和独占存储规则。
    /// </summary>
    private const byte OpaqueNodeIdEncoding = 5;

    /// <summary>
    /// 重复文本按固定字符片段比较，栈占用不随协议字段长度增长。
    /// </summary>
    private const int TextComparisonCharacterCapacity = 128;

    /// <summary>延后正文至少占当前响应的一半，防止单个小字段长期保留巨大响应数组。</summary>
    private const int MaximumDeferredBodyRetentionRatio = 2;

    /// <summary>小正文直接复制，避免延后载体及同步成本高于原始短数组。</summary>
    private const int MinimumDeferredBodyLength = 64;

    /// <summary>
    /// 调用方在当前同步解码期间保持有效的输入。
    /// </summary>
    private readonly ReadOnlySpan<byte> _input;

    /// <summary>仅内部独占响应允许延后复制扩展正文，公开 Span 入口始终立即取得所有权。</summary>
    private readonly ReadOnlyMemory<byte> _ownedInput;

    /// <summary>分段消息只向前推进，字段读取不重复从序列起点查找。</summary>
    private ReadOnlySequence<byte> _sequence;

    /// <summary>普通公开 Span 入口使用连续路径，内部稳定消息可以选择分段读取。</summary>
    private readonly bool _segmentedInput;

    /// <summary>客户端可以延后物化扩展正文，服务器请求保持立即复制到业务模型的所有权。</summary>
    private readonly bool _deferSegmentedBodies;

    /// <summary>按真实底层数组容量决定延后门槛，安全头或外层切片也属于实际保留内存。</summary>
    private readonly int _minimumDeferredBodyLength;

    /// <summary>
    /// 当前消息共享配额。
    /// </summary>
    private readonly UaEncodingLimits _limits;

    /// <summary>
    /// 输入消费位置。
    /// </summary>
    private int _position;

    /// <summary>
    /// 结构递归深度。
    /// </summary>
    private int _depth;

    /// <summary>
    /// 整个解码过程仍可申请的近似分配预算，嵌套数组共用。
    /// </summary>
    private int _allocationRemaining;

    /// <summary>
    /// 当前读取器最近解码的非空文本，重复名称直接复用，不保留可被调用方改写的输入切片。
    /// </summary>
    private string? _lastString;

    /// <summary>
    /// 前一个不同的非空文本，覆盖名称与语言标签交替出现的情况，存储始终限制为两个字符串引用。
    /// </summary>
    private string? _previousString;

    /// <summary>当前消息最近出现的语言标签，正文交替读取时不会淘汰该标签。</summary>
    private string? _lastLocalizedLocale;

    /// <summary>保留前一个不同的语言标签，常见双语言切换只借用不可变字符串。</summary>
    private string? _previousLocalizedLocale;

    /// <summary>当前消息最近出现的本地化正文，与普通字段和语言标签分别复用。</summary>
    private string? _lastLocalizedText;

    /// <summary>保留前一个不同的本地化正文，容量固定且不持有接收字节。</summary>
    private string? _previousLocalizedText;

    /// <summary>
    /// 当前读取器最近装箱的只读节点身份，重复事件字段复用同一数值或文本载体。
    /// </summary>
    private object? _lastNodeId;

    /// <summary>
    /// 前一个不同的只读节点身份，覆盖事件类型与来源交替出现，缓存大小始终固定。
    /// </summary>
    private object? _previousNodeId;

    /// <summary>由连接提供有界身份缓存；客户端启用同步，公开读取器保持请求内所有权。</summary>
    private readonly UaNodeIdTextCache? _nodeIdTextCache;

    /// <summary>仅客户端生成的端点元数据读取入口使用，普通值与认证文本不进入共享缓存。</summary>
    private readonly UaMetadataTextCache? _metadataTextCache;

    /// <summary>
    /// 在读取字段前限制输入整体大小。
    /// </summary>
    public UaBinaryReader(ReadOnlySpan<byte> input, UaEncodingLimits? limits = null)
    {
        _limits = limits ?? UaEncodingLimits.Default;
        if (input.Length > _limits.MaxMessageLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "UA message exceeds the decoding limit.");
        _input = input;
        _allocationRemaining = _limits.MaxMessageLength;
    }

    /// <summary>连接读取器复用短节点身份，但每次命中仍扣除完整逻辑分配配额。</summary>
    internal UaBinaryReader(ReadOnlySpan<byte> input, UaEncodingLimits? limits, UaNodeIdTextCache cache)
        : this(input, limits)
    {
        _nodeIdTextCache = cache;
    }

    /// <summary>借用接收者独占的完整响应；只有扩展正文可保存切片，其他可变字段仍立即复制。</summary>
    internal UaBinaryReader(ReadOnlyMemory<byte> ownedInput, UaEncodingLimits? limits, bool deferExtensionBodies,
        UaMetadataTextCache? metadataTextCache = null, UaNodeIdTextCache? nodeIdTextCache = null)
        : this(ownedInput.Span, limits)
    {
        _metadataTextCache = metadataTextCache;
        _nodeIdTextCache = nodeIdTextCache;
        _ownedInput = deferExtensionBodies ? ownedInput : default;
        var retainedLength = MemoryMarshal.TryGetArray(_ownedInput, out var buffer) ? buffer.Array?.Length ?? 0 : _ownedInput.Length;
        _minimumDeferredBodyLength = Math.Max(MinimumDeferredBodyLength,
            retainedLength / MaximumDeferredBodyRetentionRatio + retainedLength % MaximumDeferredBodyRetentionRatio);
    }

    /// <summary>借用已经独占的有界消息段，缓存只复用节点文本，扩展正文按调用方所有权要求保存。</summary>
    internal UaBinaryReader(ReadOnlySequence<byte> ownedInput, UaEncodingLimits? limits = null,
        UaNodeIdTextCache? cache = null, bool deferExtensionBodies = true, UaMetadataTextCache? metadataTextCache = null)
        : this(default(ReadOnlySpan<byte>), limits)
    {
        if (ownedInput.Length > _limits.MaxMessageLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "UA message exceeds the decoding limit.");
        _sequence = ownedInput;
        _segmentedInput = true;
        _deferSegmentedBodies = deferExtensionBodies;
        _nodeIdTextCache = cache;
        _metadataTextCache = metadataTextCache;
        var retainedLength = UaSegmentedBody.SequenceRetainedBytes(ownedInput);
        _minimumDeferredBodyLength = (int)Math.Min(int.MaxValue, Math.Max(MinimumDeferredBodyLength,
            retainedLength / MaximumDeferredBodyRetentionRatio + retainedLength % MaximumDeferredBodyRetentionRatio));
    }

    /// <summary>
    /// 已经消费的字节数。
    /// </summary>
    public readonly int Position => _position;

    /// <summary>
    /// 还未消费的字节数。
    /// </summary>
    public readonly int Remaining => _segmentedInput ? (int)_sequence.Length : _input.Length - _position;

    /// <summary>
    /// 借用一个已检查长度的输入切片。
    /// </summary>
    public ReadOnlySpan<byte> ReadRaw(int length)
    {
        if (length < 0 || length > Remaining)
            throw new UaException(UaStatusCodes.BadDecodingError, "Truncated UA binary payload.");
        if (_segmentedInput)
        {
            var portion = _sequence.Slice(0, length);
            var bytes = portion.IsSingleSegment ? portion.FirstSpan : portion.ToArray();
            _sequence = _sequence.Slice(length);
            _position += length;
            return bytes;
        }
        var result = _input.Slice(_position, length);
        _position += length;
        return result;
    }

    /// <summary>直接填满调用方的最终存储，跨段字段不建立等长的中间数组。</summary>
    private void ReadRawTo(Span<byte> destination)
    {
        if (!_segmentedInput)
        {
            ReadRaw(destination.Length).CopyTo(destination);
            return;
        }
        if (destination.Length > Remaining)
            throw new UaException(UaStatusCodes.BadDecodingError, "Truncated UA binary payload.");
        _sequence.Slice(0, destination.Length).CopyTo(destination);
        _sequence = _sequence.Slice(destination.Length);
        _position += destination.Length;
    }

    /// <summary>
    /// 当前独占扩展正文的剩余字节是整数全部内容；拒绝空值并在 BigInteger 分配前核对字节与总预算。
    /// </summary>
    internal BigInteger ReadSignedInteger()
    {
        var length = Remaining;
        if (length == 0)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "The Decimal body has no unscaled integer.");
        }
        if (length > _limits.MaxByteStringLength)
        {
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The signed integer exceeds its byte limit.");
        }
        ClaimAllocation(length + 48L);
        return new BigInteger(ReadRaw(length));
    }

    /// <summary>
    /// 限制递归结构深度。
    /// </summary>
    public void EnterStructure()
    {
        if (_depth >= _limits.MaxDepth)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "UA structure nesting limit exceeded.");
        _depth++;
    }

    /// <summary>
    /// 离开已进入的结构，调用方在 finally 中配对。
    /// </summary>
    public void ExitStructure()
    {
        _depth--;
    }

    /// <summary>
    /// 拒绝服务正文解码后残留的未知字节。
    /// </summary>
    public readonly void EnsureEnd()
    {
        if (Remaining != 0)
            throw new UaException(UaStatusCodes.BadDecodingError, "Trailing bytes after UA binary payload.");
    }

    /// <summary>
    /// 按协议将任意非零布尔字节解释为 true。
    /// </summary>
    public bool ReadBoolean()
    {
        return ReadByte() != 0;
    }

    /// <summary>
    /// 读取有符号八位值。
    /// </summary>
    public sbyte ReadSByte()
    {
        return unchecked((sbyte)ReadByte());
    }

    /// <summary>
    /// 读取无符号八位值。
    /// </summary>
    public byte ReadByte()
    {
        return ReadRaw(1)[0];
    }

    /// <summary>
    /// 读取小端有符号十六位值。
    /// </summary>
    public short ReadInt16()
    {
        return BinaryPrimitives.ReadInt16LittleEndian(ReadRaw(2));
    }

    /// <summary>
    /// 读取小端无符号十六位值。
    /// </summary>
    public ushort ReadUInt16()
    {
        return BinaryPrimitives.ReadUInt16LittleEndian(ReadRaw(2));
    }

    /// <summary>
    /// 读取小端有符号三十二位值。
    /// </summary>
    public int ReadInt32()
    {
        return BinaryPrimitives.ReadInt32LittleEndian(ReadRaw(4));
    }

    /// <summary>
    /// 读取小端无符号三十二位值。
    /// </summary>
    public uint ReadUInt32()
    {
        return BinaryPrimitives.ReadUInt32LittleEndian(ReadRaw(4));
    }

    /// <summary>
    /// 读取小端有符号六十四位值。
    /// </summary>
    public long ReadInt64()
    {
        return BinaryPrimitives.ReadInt64LittleEndian(ReadRaw(8));
    }

    /// <summary>
    /// 读取小端无符号六十四位值。
    /// </summary>
    public ulong ReadUInt64()
    {
        return BinaryPrimitives.ReadUInt64LittleEndian(ReadRaw(8));
    }

    /// <summary>
    /// 保留单精度浮点的完整位模式。
    /// </summary>
    public float ReadFloat()
    {
        return BitConverter.Int32BitsToSingle(ReadInt32());
    }

    /// <summary>
    /// 保留双精度浮点的完整位模式。
    /// </summary>
    public double ReadDouble()
    {
        return BitConverter.Int64BitsToDouble(ReadInt64());
    }

    /// <summary>
    /// 保留空引用与空文本，重复名称仍按 UTF-16 最坏成本扣除逻辑预算。
    /// </summary>
    public string? ReadString()
        => ReadStringCore(false);

    /// <summary>生成的端点描述可以复用有界短文本，每个字段仍独立验证长度并扣除逻辑配额。</summary>
    internal string? ReadMetadataString()
        => ReadStringCore(true);

    /// <summary>普通值和元数据共享严格UTF、消费位置及安全预算，仅元数据允许跨响应复用文本。</summary>
    private string? ReadStringCore(bool metadata)
        => ReadStringCore(metadata, ref _lastString, ref _previousString);

    /// <summary>调用方指定同一语义字段的两个近期值，每次命中仍检查完整字节并扣除逻辑配额。</summary>
    private string? ReadStringCore(bool metadata, scoped ref string? lastString, scoped ref string? previousString)
    {
        var length = ReadByteLength();
        if (length < 0)
            return null;
        ClaimAllocation(length * 2L);
        if (length == 0)
            return string.Empty;
        if (_segmentedInput && _sequence.FirstSpan.Length < length)
        {
            var sequence = _sequence.Slice(0, length);
            _sequence = _sequence.Slice(length);
            _position += length;
            try
            {
                var text = metadata && _metadataTextCache != null ? _metadataTextCache.Read(sequence, Utf8) : Utf8.GetString(sequence);
                if (text == lastString) return lastString;
                if (text == previousString)
                {
                    previousString = lastString;
                    return lastString = text;
                }
                previousString = lastString;
                return lastString = text;
            }
            catch (DecoderFallbackException exception)
            {
                throw new UaException(UaStatusCodes.BadDecodingError, "Invalid UTF-8 in UA string.", exception);
            }
        }
        var bytes = ReadRaw(length);
        if (lastString is { } previous && MatchesText(bytes, previous))
            return previous;
        if (previousString is { } earlier && MatchesText(bytes, earlier))
        {
            previousString = lastString;
            return lastString = earlier;
        }
        try
        {
            var value = metadata && _metadataTextCache != null ? _metadataTextCache.Read(bytes, Utf8) : Utf8.GetString(bytes);
            previousString = lastString;
            return lastString = value;
        }
        catch (DecoderFallbackException exception)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid UTF-8 in UA string.", exception);
        }
    }

    /// <summary>
    /// ASCII 直接比较；Unicode 名称先按长度和末字符排除不同值，只有可能相等时进入完整比较。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MatchesText(ReadOnlySpan<byte> bytes, string text)
    {
        if (bytes.Length == text.Length)
            return Ascii.Equals(bytes, text);
        if (bytes.Length < text.Length || bytes.Length > (long)text.Length * 3)
            return false;
        if (char.IsAscii(text[^1]))
        {
            if (bytes[^1] != text[^1])
                return false;
        }
        else if (Rune.DecodeLastFromUtf8(bytes, out var last, out _) != OperationStatus.Done
            || Rune.DecodeLastFromUtf16(text.AsSpan(), out var expected, out _) != OperationStatus.Done || last != expected)
            return false;
        return !Ascii.IsValid(text) && MatchesUnicodeText(bytes, text);
    }

    /// <summary>
    /// 固定栈缓冲仅用于 Unicode 命中候选，分段严格解码并完整比较所有字符。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool MatchesUnicodeText(ReadOnlySpan<byte> bytes, string text)
    {
        Span<char> characters = stackalloc char[TextComparisonCharacterCapacity];
        var remaining = text.AsSpan();
        while (!bytes.IsEmpty)
        {
            var status = System.Text.Unicode.Utf8.ToUtf16(bytes, characters, out var consumed, out var written,
                replaceInvalidSequences: false);
            if (status is not (OperationStatus.Done or OperationStatus.DestinationTooSmall)
                || written > remaining.Length || !characters[..written].SequenceEqual(remaining[..written]))
                return false;
            bytes = bytes[consumed..];
            remaining = remaining[written..];
        }
        return remaining.IsEmpty;
    }

    /// <summary>缓存只接受节点标识文本，严格UTF错误、长度和逻辑配额与普通字符串一致。</summary>
    private string? ReadNodeIdText()
    {
        if (_nodeIdTextCache == null) return ReadString();
        var length = ReadByteLength();
        if (length < 0) return null;
        ClaimAllocation(length * 2L);
        try
        {
            string text;
            if (!_segmentedInput || _sequence.FirstSpan.Length >= length)
                text = _nodeIdTextCache.Read(ReadRaw(length), Utf8);
            else
            {
                var sequence = _sequence.Slice(0, length);
                _sequence = _sequence.Slice(length);
                _position += length;
                text = _nodeIdTextCache.Read(sequence, Utf8);
            }
            _previousString = _lastString;
            return _lastString = text;
        }
        catch (DecoderFallbackException exception)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid UTF-8 in UA string.", exception);
        }
    }

    /// <summary>
    /// 将变长正文复制为独立所有权，避免异步消费者借用网络缓冲。
    /// </summary>
    public byte[]? ReadByteString()
    {
        var length = ReadByteLength();
        if (length < 0)
            return null;
        ClaimAllocation(length);
        var bytes = GC.AllocateUninitializedArray<byte>(length);
        ReadRawTo(bytes);
        return bytes;
    }

    /// <summary>
    /// 将不在 CLR 日期范围内的协议边界饱和至 UTC 最小值或最大值。
    /// </summary>
    public DateTime ReadDateTime()
    {
        var ticks = ReadInt64();
        if (ticks <= 0)
            return DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        if (ticks >= DateTime.MaxValue.Ticks - 504911232000000000L)
            return DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        return new DateTime(ticks + 504911232000000000L, DateTimeKind.Utc);
    }

    /// <summary>
    /// 读取 UA GUID 的混合字节序布局。
    /// </summary>
    public Guid ReadGuid()
    {
        return new Guid(ReadRaw(16));
    }

    /// <summary>
    /// 普通 NodeId 不允许使用 ExpandedNodeId 标志位。
    /// </summary>
    public UaNodeId ReadNodeId()
    {
        return ReadNodeIdCore(ReadNodeIdEncoding());
    }

    /// <summary>
    /// 普通节点和 Variant 节点共用头字节校验，扩展标志只由 ExpandedNodeId 入口处理。
    /// </summary>
    private byte ReadNodeIdEncoding()
    {
        var encoding = ReadByte();
        if ((encoding & 0xc0) != 0)
            throw new UaException(UaStatusCodes.BadDecodingError, "Expanded flags are not allowed in NodeId.");
        return encoding;
    }

    /// <summary>
    /// 完整解码节点后仅复用不可变身份的装箱结果，不透明标识仍各自持有独占字节数组。
    /// </summary>
    internal UaVariant ReadNodeIdVariant()
    {
        var encoding = ReadNodeIdEncoding();
        UaNodeId node;
        if (encoding == GuidNodeIdEncoding)
        {
            var namespaceIndex = ReadUInt16();
            var identifier = ReadGuid();
            if (_lastNodeId is UaNodeId last && last.Kind == UaNodeId.GuidKind
                && last.NamespaceIndex == namespaceIndex && last.GuidIdentifier == identifier)
                return new UaVariant(UaBuiltInType.NodeId, _lastNodeId);
            if (_previousNodeId is UaNodeId previous && previous.Kind == UaNodeId.GuidKind
                && previous.NamespaceIndex == namespaceIndex && previous.GuidIdentifier == identifier)
                return PromotePreviousNodeId();
            node = new UaNodeId(identifier, namespaceIndex);
        }
        else
        {
            node = ReadNodeIdCore(encoding);
            if (node.Kind == UaNodeId.OpaqueKind)
                return new UaVariant(UaBuiltInType.NodeId, node);
            if (_lastNodeId is UaNodeId last && last == node)
                return new UaVariant(UaBuiltInType.NodeId, _lastNodeId);
            if (_previousNodeId is UaNodeId previous && previous == node)
                return PromotePreviousNodeId();
        }
        _previousNodeId = _lastNodeId;
        _lastNodeId = node;
        return new UaVariant(UaBuiltInType.NodeId, _lastNodeId);
    }

    /// <summary>
    /// 命中前一个身份后交换两个引用，普通节点与 GUID 节点保持相同的近期顺序。
    /// </summary>
    private UaVariant PromotePreviousNodeId()
    {
        var storage = _previousNodeId;
        _previousNodeId = _lastNodeId;
        _lastNodeId = storage;
        return new UaVariant(UaBuiltInType.NodeId, storage);
    }

    /// <summary>
    /// 按已解码的头字节读取四种标识形式。
    /// </summary>
    private UaNodeId ReadNodeIdCore(byte encoding)
    {
        switch (encoding)
        {
            case 0:
                return new UaNodeId(ReadByte());
            case 1:
            {
                var ns = ReadByte();
                return new UaNodeId(ReadUInt16(), ns);
            }
            case 2:
            {
                var ns = ReadUInt16();
                return new UaNodeId(ReadUInt32(), ns);
            }
            case 3:
            {
                var ns = ReadUInt16();
                return new UaNodeId(ReadNodeIdText() ?? string.Empty, ns);
            }
            case GuidNodeIdEncoding:
            {
                var ns = ReadUInt16();
                return new UaNodeId(ReadGuid(), ns);
            }
            case OpaqueNodeIdEncoding:
            {
                var ns = ReadUInt16();
                return UaNodeId.FromOwnedOpaque(ReadByteString() ?? Array.Empty<byte>(), ns);
            }
            default:
                throw new UaException(UaStatusCodes.BadDecodingError, "Invalid NodeId encoding byte.");
        }
    }

    /// <summary>
    /// 保留扩展节点的 URI 与远端服务器索引。
    /// </summary>
    public UaExpandedNodeId ReadExpandedNodeId()
    {
        var encoding = ReadByte();
        var node = ReadNodeIdCore((byte)(encoding & 0x3f));
        var uri = (encoding & 0x80) != 0 ? ReadString() : null;
        var server = (encoding & 0x40) != 0 ? ReadUInt32() : 0;
        return new UaExpandedNodeId(node, uri, server);
    }

    /// <summary>
    /// 读取命名空间限定名称。
    /// </summary>
    public UaQualifiedName ReadQualifiedName()
    {
        return new UaQualifiedName(ReadUInt16(), ReadString());
    }

    /// <summary>
    /// 校验存在位后读取本地化文本。
    /// </summary>
    public UaLocalizedText ReadLocalizedText()
        => ReadLocalizedTextCore(false);

    /// <summary>端点应用名称的语言和正文复用有界文本缓存，存在位和逻辑配额仍逐字段校验。</summary>
    internal UaLocalizedText ReadMetadataLocalizedText()
        => ReadLocalizedTextCore(true);

    /// <summary>普通值与元数据共用本地化文本格式校验，只由生成字段决定是否复用不可变字符串。</summary>
    private UaLocalizedText ReadLocalizedTextCore(bool metadata)
    {
        var mask = ReadByte();
        if ((mask & ~3) != 0)
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid LocalizedText mask.");
        var locale = (mask & 1) != 0 ? ReadStringCore(metadata, ref _lastLocalizedLocale, ref _previousLocalizedLocale) : null;
        var text = (mask & 2) != 0 ? ReadStringCore(metadata, ref _lastLocalizedText, ref _previousLocalizedText) : null;
        return new UaLocalizedText(text, locale);
    }

    /// <summary>
    /// 未知编码标识仍可保留与转发正文，非法编码种类明确拒绝。
    /// </summary>
    public UaExtensionObject ReadExtensionObject()
    {
        var id = ReadNodeId();
        var encoding = ReadByte();
        if (encoding > 2)
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid ExtensionObject encoding.");
        if (encoding == 0)
            return new UaExtensionObject(id, encoding);
        if (_ownedInput.IsEmpty && !_segmentedInput)
            return new UaExtensionObject(id, encoding, ReadByteString());
        var length = ReadByteLength();
        if (length < 0)
            return new UaExtensionObject(id, encoding);
        var offset = _position;
        ClaimAllocation(length);
        if (_segmentedInput)
        {
            var body = _sequence.Slice(0, length);
            _sequence = _sequence.Slice(length);
            _position += length;
            return _deferSegmentedBodies && length >= _minimumDeferredBodyLength
                ? UaExtensionObject.FromOwnedBody(id, encoding, body)
                : new UaExtensionObject(id, encoding, body.ToArray());
        }
        var bytes = ReadRaw(length);
        return length >= _minimumDeferredBodyLength
            ? UaExtensionObject.FromOwnedBody(id, encoding, _ownedInput.Slice(offset, length))
            : new UaExtensionObject(id, encoding, bytes.ToArray());
    }

    /// <summary>
    /// 读取数组长度，并在分配前同时校验元素数和最短线长度。
    /// </summary>
    public int ReadArrayLength(int minimumElementSize = 1)
    {
        var length = ReadInt32();
        if (length < -1 || length > _limits.MaxArrayLength || minimumElementSize > 0 && length > Remaining / minimumElementSize)
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid or truncated UA array length.");
        if (length > 0)
            ClaimAllocation((long)length * Math.Max(minimumElementSize, IntPtr.Size));
        return length;
    }

    /// <summary>
    /// 无长度前缀的结构矩阵先校验元素总数，供外部源生成编码器复用同一消息配额。
    /// </summary>
    public readonly void CheckArrayCount(int count)
    {
        if (count < 0 || count > _limits.MaxArrayLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "UA array length exceeds the decoding limit.");
    }

    /// <summary>
    /// 对固定宽度数值数组一次复制，分配前核对完整输入长度；输出每个字节均被覆盖后才交付。
    /// </summary>
    public T[]? ReadUnmanagedArray<T>() where T : unmanaged
    {
        if (!BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("Bulk UA decoding requires a little-endian host.");
        var length = ReadArrayLength(Unsafe.SizeOf<T>());
        if (length < 0)
            return null;
        if (length == 0)
            return Array.Empty<T>();
        var result = GC.AllocateUninitializedArray<T>(length);
        ReadRawTo(MemoryMarshal.AsBytes(result.AsSpan()));
        return result;
    }

    /// <summary>
    /// 解码 Variant 标量、数组和矩阵；非法类型位在分配前拒绝。
    /// </summary>
    public UaVariant ReadVariant()
    {
        EnterStructure();
        try
        {
            var mask = ReadByte();
            var type = (UaBuiltInType)(mask & 0x3f);
            var isArray = (mask & 0x80) != 0;
            var hasDimensions = (mask & 0x40) != 0;
            if ((byte)type > 25 || hasDimensions && !isArray || type == UaBuiltInType.Null && mask != 0)
                throw new UaException(UaStatusCodes.BadDecodingError, "Invalid Variant type or shape mask.");
            if (type == UaBuiltInType.Null)
                return default;
            var result = UaVariantCodec.ReadBody(ref this, type, isArray);
            if (hasDimensions)
            {
                result = result with { Dimensions = ReadUnmanagedArray<int>() };
                UaBinaryWriter.ValidateDimensions(result);
            }
            return result;
        }
        finally
        {
            ExitStructure();
        }
    }

    /// <summary>
    /// 按存在位读取数据值；超出标准范围的皮秒按规范饱和到 9999。
    /// </summary>
    public UaDataValue ReadDataValue()
    {
        var mask = ReadByte();
        if ((mask & 0xc0) != 0 || (mask & 16) != 0 && (mask & 4) == 0 || (mask & 32) != 0 && (mask & 8) == 0)
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid DataValue encoding mask.");
        UaVariant? value = (mask & 1) != 0 ? ReadVariant() : null;
        var status = (mask & 2) != 0 ? ReadUInt32() : UaStatusCodes.Good;
        DateTime? source = (mask & 4) != 0 ? ReadDateTime() : null;
        var sourcePico = (mask & 16) != 0 ? Math.Min(ReadUInt16(), UaDataValue.MaximumPicoseconds) : (ushort)0;
        DateTime? server = (mask & 8) != 0 ? ReadDateTime() : null;
        var serverPico = (mask & 32) != 0 ? Math.Min(ReadUInt16(), UaDataValue.MaximumPicoseconds) : (ushort)0;
        return new UaDataValue(value, status, source, server, sourcePico, serverPico);
    }

    /// <summary>
    /// 读取服务诊断，保留索引、补充说明和有界嵌套错误。
    /// </summary>
    public UaDiagnosticInfo? ReadDiagnosticInfo()
    {
        var mask = ReadByte();
        if (mask == 0)
            return null;
        if ((mask & 0x80) != 0)
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid DiagnosticInfo encoding mask.");
        EnterStructure();
        try
        {
            int? symbolic = (mask & 1) != 0 ? ReadInt32() : null;
            int? ns = (mask & 2) != 0 ? ReadInt32() : null;
            int? locale = (mask & 8) != 0 ? ReadInt32() : null;
            int? text = (mask & 4) != 0 ? ReadInt32() : null;
            var additional = (mask & 16) != 0 ? ReadString() : null;
            uint? status = (mask & 32) != 0 ? ReadUInt32() : null;
            var inner = (mask & 64) != 0 ? ReadDiagnosticInfo() : null;
            ClaimAllocation(64);
            return new UaDiagnosticInfo
            {
                SymbolicId = symbolic,
                NamespaceUri = ns,
                Locale = locale,
                LocalizedText = text,
                AdditionalInfo = additional,
                InnerStatusCode = status,
                InnerDiagnosticInfo = inner
            };
        }
        finally
        {
            ExitStructure();
        }
    }

    /// <summary>
    /// 读取可空字段字节长度，拒绝负二等非法哨兵。
    /// </summary>
    private int ReadByteLength()
    {
        var length = ReadInt32();
        if (length < -1 || length > _limits.MaxByteStringLength || length > Remaining)
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid or truncated UA string length.");
        return length;
    }

    /// <summary>
    /// 内置、运行时与外部源生成类型共用消息分配预算，调用方在创建容器前声明估算成本。
    /// </summary>
    public void ClaimAllocation(long bytes)
    {
        if (bytes < 0 || bytes > _allocationRemaining)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "UA decoding allocation budget exceeded.");
        _allocationRemaining -= (int)bytes;
    }
}
