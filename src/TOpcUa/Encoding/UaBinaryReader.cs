using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace TOpcUa;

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

    /// <summary>跨段短文本最多使用二百五十六字节栈空间，较长正文借用数组并在同步解码后归还。</summary>
    private const int SmallStringByteCapacity = 256;

    /// <summary>延后正文至少占当前响应的一半，防止单个小字段长期保留巨大响应数组。</summary>
    private const int MaximumDeferredBodyRetentionRatio = 2;

    /// <summary>小正文直接复制，避免延后载体及同步成本高于原始短数组。</summary>
    private const int MinimumDeferredBodyLength = 64;

    /// <summary>跨消息数值身份只保留六十四个装箱，远端编号数量不能扩大常驻容量。</summary>
    private const int NumericNodeIdCacheCapacity = 64;

    /// <summary>槽位仅保存不可变数值节点，不引用文本、输入正文或连接；并发替换不修改已返回对象。</summary>
    private static readonly object?[] NumericNodeIds = new object?[NumericNodeIdCacheCapacity];

    /// <summary>GUID 身份最多保留五百一十二个装箱，持续变化的节点不会增加表容量。</summary>
    private const int GuidNodeIdCacheCapacity = 512;

    /// <summary>首次读取 GUID 标量才创建固定槽位，槽内存放完整 GUID 或已物化的节点。</summary>
    private static object?[]? _guidNodeIdStorage;

    /// <summary>
    /// 调用方在当前同步解码期间保持有效的输入；分段模式只保存当前首段。
    /// </summary>
    private ReadOnlySpan<byte> _input;

    /// <summary>仅内部独占响应允许延后复制扩展正文，公开 Span 入口始终立即取得所有权。</summary>
    private readonly ReadOnlyMemory<byte> _ownedInput;

    /// <summary>分段消息只向前推进，字段读取不重复从序列起点查找。</summary>
    private ReadOnlySequence<byte> _sequence;

    /// <summary>当前首段内已消费的偏移，仅跨段时推进序列，避免每个标量重新构造序列位置。</summary>
    private int _segmentOffset;

    /// <summary>分段输入的剩余总字节数，逐次消费时更新，避免每个字段重新解析序列位置。</summary>
    private int _sequenceRemaining;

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

    /// <summary>普通字段在当前消息内保留四个近期文本，不持有可变输入切片。</summary>
    private UaRecentStringCache _strings;

    /// <summary>独立读取器在同步解码期间保有短文本表，退出后静态弱引用允许整表退场。</summary>
    private UaTransientTextCache? _transientTexts;

    /// <summary>短文本连续未命中时，当前消息的后续字段直接解码。</summary>
    private int _transientTextMisses;

    /// <summary>语言标签单独保留近期值，交替读取正文不会淘汰语言。</summary>
    private UaRecentStringCache _localizedLocales;

    /// <summary>本地化正文独立复用，固定容量容纳少量事件消息的轮转。</summary>
    private UaRecentStringCache _localizedTexts;

    /// <summary>相同本地化标量在当前消息内共享只读载体，不改变 Variant 的存储布局。</summary>
    private UaLocalizedVariantCache _localizedVariants;

    /// <summary>
    /// 当前读取器最近解码的不可变身份，保存节点装箱或完整 GUID 载体。
    /// </summary>
    private object? _lastNodeId;

    /// <summary>
    /// 前一个不同的只读节点身份，覆盖事件类型与来源交替出现，缓存大小始终固定。
    /// </summary>
    private object? _previousNodeId;

    /// <summary>近期槽保存完整 GUID 时随引用保留命名空间，其他节点的命名空间已经在装箱内。</summary>
    private ushort _lastGuidNamespace, _previousGuidNamespace;

    /// <summary>普通及扩展节点数组共用两个近期 GUID 身份，完整命名空间参与匹配。</summary>
    private UaGuidNodeIdCache _guidNodeIds;

    /// <summary>由连接提供有界身份缓存；客户端启用同步，公开读取器保持请求内所有权。</summary>
    private readonly UaDecodedTextCache? _nodeIdTextCache;

    /// <summary>仅客户端生成的端点元数据读取入口使用，普通值与认证文本不进入共享缓存。</summary>
    private readonly UaMetadataTextCache? _metadataTextCache;

    /// <summary>客户端会话响应按会话共享短文本；独立读取器使用可整体回收的临时表。</summary>
    private readonly UaDecodedTextCache? _responseTextCache;

    /// <summary>仅同步读取活跃会话的借用响应时可建立私有线字节快照。</summary>
    private readonly UaResponseBodyCache? _responseBodies;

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
    internal UaBinaryReader(ReadOnlySpan<byte> input, UaEncodingLimits? limits, UaDecodedTextCache cache)
        : this(input, limits)
    {
        _nodeIdTextCache = cache;
    }

    /// <summary>借用接收者独占的完整响应；只有扩展正文可保存切片，其他可变字段仍立即复制。</summary>
    internal UaBinaryReader(ReadOnlyMemory<byte> ownedInput, UaEncodingLimits? limits, bool deferExtensionBodies,
        UaMetadataTextCache? metadataTextCache = null, UaDecodedTextCache? nodeIdTextCache = null,
        UaDecodedTextCache? responseTextCache = null, UaResponseBodyCache? responseBodies = null)
        : this(ownedInput.Span, limits)
    {
        _metadataTextCache = metadataTextCache;
        _nodeIdTextCache = nodeIdTextCache;
        _responseTextCache = responseTextCache;
        _responseBodies = responseBodies;
        _ownedInput = deferExtensionBodies ? ownedInput : default;
        var retainedLength = MemoryMarshal.TryGetArray(_ownedInput, out var buffer) ? buffer.Array?.Length ?? 0 : _ownedInput.Length;
        _minimumDeferredBodyLength = Math.Max(MinimumDeferredBodyLength,
            retainedLength / MaximumDeferredBodyRetentionRatio + retainedLength % MaximumDeferredBodyRetentionRatio);
    }

    /// <summary>借用已经独占的有界消息段，缓存只复用节点文本，扩展正文按调用方所有权要求保存。</summary>
    internal UaBinaryReader(ReadOnlySequence<byte> ownedInput, UaEncodingLimits? limits = null,
        UaDecodedTextCache? cache = null, bool deferExtensionBodies = true, UaMetadataTextCache? metadataTextCache = null,
        UaDecodedTextCache? responseTextCache = null)
        : this(default(ReadOnlySpan<byte>), limits)
    {
        if (ownedInput.Length > _limits.MaxMessageLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "UA message exceeds the decoding limit.");
        _sequence = ownedInput;
        _input = ownedInput.FirstSpan;
        _sequenceRemaining = (int)ownedInput.Length;
        _segmentedInput = true;
        _deferSegmentedBodies = deferExtensionBodies;
        _nodeIdTextCache = cache;
        _metadataTextCache = metadataTextCache;
        _responseTextCache = responseTextCache;
        var retainedLength = UaSegmentedBody.SequenceRetainedBytes(ownedInput);
        _minimumDeferredBodyLength = (int)Math.Min(int.MaxValue, Math.Max(MinimumDeferredBodyLength,
            retainedLength / MaximumDeferredBodyRetentionRatio + retainedLength % MaximumDeferredBodyRetentionRatio));
    }

    /// <summary>子正文继承当前消息的缓存、结构深度和剩余配额，借用范围严格限制在声明长度内。</summary>
    private UaBinaryReader(UaBinaryReader parent, int length)
    {
        this = parent;
        _position = 0;
        _ownedInput = default;
        _deferSegmentedBodies = false;
        _segmentOffset = 0;
        if (_segmentedInput)
        {
            _sequence = parent._sequence.Slice(parent._segmentOffset, length);
            _input = _sequence.FirstSpan;
            _sequenceRemaining = length;
        }
        else
            _input = parent._input.Slice(parent._position, length);
    }

    /// <summary>
    /// 已经消费的字节数。
    /// </summary>
    public readonly int Position => _position;

    /// <summary>
    /// 还未消费的字节数。
    /// </summary>
    public readonly int Remaining => _segmentedInput ? _sequenceRemaining : _input.Length - _position;

    /// <summary>首段的剩余字节数供标量和字符串共用，空首段仍走原跨段读取路径。</summary>
    private readonly int SegmentRemaining => _input.Length - _segmentOffset;

    /// <summary>已校验长度在首段内只增加偏移，跨过段尾才将底层序列推进到新的位置。</summary>
    private void AdvanceSequence(int length)
    {
        if (length < SegmentRemaining)
            _segmentOffset += length;
        else
        {
            _sequence = _sequence.Slice((long)_segmentOffset + length);
            _input = _sequence.FirstSpan;
            _segmentOffset = 0;
        }
        _sequenceRemaining -= length;
        _position += length;
    }

    /// <summary>
    /// 借用一个已检查长度的输入切片。
    /// </summary>
    public ReadOnlySpan<byte> ReadRaw(int length)
    {
        if (length < 0 || length > Remaining)
            throw new UaException(UaStatusCodes.BadDecodingError, "Truncated UA binary payload.");
        if (_segmentedInput)
        {
            var bytes = SegmentRemaining >= length ? _input.Slice(_segmentOffset, length)
                : _sequence.Slice(_segmentOffset, length).ToArray();
            AdvanceSequence(length);
            return bytes;
        }
        var result = _input.Slice(_position, length);
        _position += length;
        return result;
    }

    /// <summary>直接填满调用方的最终存储，跨段字段不建立等长的中间数组。</summary>
    private void ReadRawTo(scoped Span<byte> destination)
    {
        if (!_segmentedInput)
        {
            ReadRaw(destination.Length).CopyTo(destination);
            return;
        }
        if (destination.Length > Remaining)
            throw new UaException(UaStatusCodes.BadDecodingError, "Truncated UA binary payload.");
        if (destination.Length <= SegmentRemaining)
            _input.Slice(_segmentOffset, destination.Length).CopyTo(destination);
        else
            _sequence.Slice(_segmentOffset, destination.Length).CopyTo(destination);
        AdvanceSequence(destination.Length);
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
        return _segmentedInput && SegmentRemaining < sizeof(short)
            ? ReadSegmentedInt16()
            : BinaryPrimitives.ReadInt16LittleEndian(ReadRaw(sizeof(short)));
    }

    /// <summary>跨段十六位整数直接复制到固定栈缓冲，截断时保留字段起始位置。</summary>
    private short ReadSegmentedInt16()
    {
        Span<byte> bytes = stackalloc byte[sizeof(short)];
        ReadRawTo(bytes);
        return BinaryPrimitives.ReadInt16LittleEndian(bytes);
    }

    /// <summary>
    /// 读取小端无符号十六位值。
    /// </summary>
    public ushort ReadUInt16()
    {
        return unchecked((ushort)ReadInt16());
    }

    /// <summary>
    /// 读取小端有符号三十二位值。
    /// </summary>
    public int ReadInt32()
    {
        return _segmentedInput && SegmentRemaining < sizeof(int)
            ? ReadSegmentedInt32()
            : BinaryPrimitives.ReadInt32LittleEndian(ReadRaw(sizeof(int)));
    }

    /// <summary>跨段整数直接填满固定栈缓冲，长度前缀不会为四个字节申请独立数组。</summary>
    private int ReadSegmentedInt32()
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        ReadRawTo(bytes);
        return BinaryPrimitives.ReadInt32LittleEndian(bytes);
    }

    /// <summary>
    /// 读取小端无符号三十二位值。
    /// </summary>
    public uint ReadUInt32()
    {
        return unchecked((uint)ReadInt32());
    }

    /// <summary>
    /// 读取小端有符号六十四位值。
    /// </summary>
    public long ReadInt64()
    {
        return _segmentedInput && SegmentRemaining < sizeof(long)
            ? ReadSegmentedInt64()
            : BinaryPrimitives.ReadInt64LittleEndian(ReadRaw(sizeof(long)));
    }

    /// <summary>六十四位整数、浮点和日期共用跨段读取，栈缓冲只活到当前同步调用结束。</summary>
    private long ReadSegmentedInt64()
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        ReadRawTo(bytes);
        return BinaryPrimitives.ReadInt64LittleEndian(bytes);
    }

    /// <summary>
    /// 读取小端无符号六十四位值。
    /// </summary>
    public ulong ReadUInt64()
    {
        return unchecked((ulong)ReadInt64());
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

    /// <summary>普通值和元数据共享严格UTF、消费位置及安全预算，由客户端会话决定业务文本的复用范围。</summary>
    private string? ReadStringCore(bool metadata)
        => ReadStringCore(metadata, ref _strings);

    /// <summary>同一语义字段复用固定数量的近期值，每次命中仍检查完整字节并扣除逻辑配额。</summary>
    private string? ReadStringCore(bool metadata, scoped ref UaRecentStringCache cache)
    {
        var length = ReadByteLength();
        if (length < 0)
            return null;
        ClaimAllocation(length * 2L);
        if (length == 0)
            return string.Empty;
        if (_segmentedInput && SegmentRemaining < length)
            return ReadSegmentedString(length, metadata, ref cache);
        return ReadStringValue(ReadRaw(length), metadata, ref cache);
    }

    /// <summary>分段正文只拼接一次，再共用严格解码和近期值比较，临时字节不会进入返回模型。</summary>
    private string ReadSegmentedString(int length, bool metadata, scoped ref UaRecentStringCache cache)
    {
        var rented = length <= SmallStringByteCapacity ? null : ArrayPool<byte>.Shared.Rent(length);
        Span<byte> bytes = rented == null ? stackalloc byte[length] : rented.AsSpan(0, length);
        try
        {
            ReadRawTo(bytes);
            return ReadStringValue(bytes, metadata, ref cache);
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    /// <summary>连续与跨段输入复用近期文本；本地化字段可共享当前消息中已解码的名称，逻辑配额仍逐字段扣除。</summary>
    private string ReadStringValue(scoped ReadOnlySpan<byte> bytes, bool metadata, scoped ref UaRecentStringCache cache)
    {
        if (cache.Find(bytes) is { } previous) return previous;
        if (!Unsafe.AreSame(ref cache, ref _strings) && _strings.Find(bytes) is { } ordinary)
        {
            cache.Remember(ordinary);
            return ordinary;
        }
        try
        {
            var value = metadata && _metadataTextCache != null ? _metadataTextCache.Read(bytes, Utf8)
                : _responseTextCache != null ? _responseTextCache.Read(bytes, Utf8)
                : _metadataTextCache == null && _nodeIdTextCache == null
                    && bytes.Length <= UaTransientTextCache.MaximumByteLength
                    && _transientTextMisses < UaTransientTextCache.MaximumConsecutiveMisses
                    ? (_transientTexts ??= UaTransientTextCache.GetCurrent()).Read(bytes, Utf8, ref _transientTextMisses)
                    : Utf8.GetString(bytes);
            cache.Remember(value);
            return value;
        }
        catch (DecoderFallbackException exception)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid UTF-8 in UA string.", exception);
        }
    }

    /// <summary>
    /// 按长度和末字符排除不同值，ASCII 与 Unicode 的潜在命中仍须通过完整内容比较。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MatchesText(ReadOnlySpan<byte> bytes, string text)
    {
        if (bytes.Length == text.Length)
            return bytes.IsEmpty || bytes[^1] == text[^1] && Ascii.Equals(bytes, text);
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
            if (!_segmentedInput || SegmentRemaining >= length)
                text = _nodeIdTextCache.Read(ReadRaw(length), Utf8);
            else
            {
                var sequence = _sequence.Slice(_segmentOffset, length);
                AdvanceSequence(length);
                text = _nodeIdTextCache.Read(sequence, Utf8);
            }
            _strings.Remember(text);
            return text;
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
    public DateTime ReadDateTime() => DecodeDateTime(ReadInt64());

    /// <summary>由线上一百纳秒刻度恢复 UTC 时间，两端的饱和值与标量及规则历史列共用。</summary>
    internal static DateTime DecodeDateTime(long ticks)
    {
        if (ticks <= 0)
            return DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        if (ticks >= DateTime.MaxValue.Ticks - UaBinaryWriter.DateTimeEpochTicks)
            return DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        return new DateTime(ticks + UaBinaryWriter.DateTimeEpochTicks, DateTimeKind.Utc);
    }

    /// <summary>
    /// 读取 UA GUID 的混合字节序布局。
    /// </summary>
    public Guid ReadGuid()
    {
        return _segmentedInput && SegmentRemaining < Unsafe.SizeOf<Guid>()
            ? ReadSegmentedGuid()
            : new Guid(ReadRaw(Unsafe.SizeOf<Guid>()));
    }

    /// <summary>跨段GUID按UA混合字节序构造完整值，避免分配仅用于拼接十六字节的数组。</summary>
    private Guid ReadSegmentedGuid()
    {
        Span<byte> bytes = stackalloc byte[Unsafe.SizeOf<Guid>()];
        ReadRawTo(bytes);
        return new Guid(bytes);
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
            if (MatchesGuidNodeId(_lastNodeId, _lastGuidNamespace, identifier, namespaceIndex))
                return ReuseLastGuid(namespaceIndex);
            if (MatchesGuidNodeId(_previousNodeId, _previousGuidNamespace, identifier, namespaceIndex))
            {
                (_previousNodeId, _lastNodeId) = (_lastNodeId, _previousNodeId);
                (_previousGuidNamespace, _lastGuidNamespace) = (_lastGuidNamespace, _previousGuidNamespace);
                return ReuseLastGuid(namespaceIndex);
            }
            _previousNodeId = _lastNodeId;
            _previousGuidNamespace = _lastGuidNamespace;
            _lastNodeId = GetGuidNodeIdStorage(identifier, namespaceIndex);
            _lastGuidNamespace = namespaceIndex;
            return _lastNodeId is Guid ? UaVariant.FromGuidStorage(_lastNodeId, namespaceIndex)
                : new UaVariant(UaBuiltInType.NodeId, _lastNodeId);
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
        _previousGuidNamespace = _lastGuidNamespace;
        _lastNodeId = node.Kind == UaNodeId.NumericKind ? GetNumericNodeIdStorage(node) : node;
        return new UaVariant(UaBuiltInType.NodeId, _lastNodeId);
    }

    /// <summary>完整标识和命名空间都相同时才使用近期槽位，装箱节点可共享不可变后缀。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatchesGuidNodeId(object? storage, ushort storedNamespace, Guid identifier, ushort namespaceIndex)
        => storage is Guid complete ? storedNamespace == namespaceIndex && complete == identifier
            : storage is UaNodeId node && node.NamespaceIndex == namespaceIndex && node.HasGuidIdentifier(identifier);

    /// <summary>同一身份在一条消息中再次出现时才物化节点对象，此后两种公开读取均复用它。</summary>
    private UaVariant ReuseLastGuid(ushort namespaceIndex)
    {
        if (_lastNodeId is Guid)
            _lastNodeId = new UaNodeId(_lastNodeId, namespaceIndex);
        return new UaVariant(UaBuiltInType.NodeId, _lastNodeId);
    }

    /// <summary>按完整编号与命名空间确认命中；冲突只替换一个固定槽位，当前读取者仍持有自己的装箱。</summary>
    private static object GetNumericNodeIdStorage(UaNodeId node)
    {
        var slot = (int)((node.NumericIdentifier ^ node.NamespaceIndex) & (NumericNodeIdCacheCapacity - 1));
        if (Volatile.Read(ref NumericNodeIds[slot]) is { } stored && stored is UaNodeId cached && cached == node)
            return stored;
        object created = node;
        Volatile.Write(ref NumericNodeIds[slot], created);
        return created;
    }

    /// <summary>完整身份命中有限槽位；未命中时从最近节点或被替换槽位复用后缀，已交付的装箱始终不可变。</summary>
    private object GetGuidNodeIdStorage(Guid identifier, ushort namespaceIndex)
    {
        var storage = Volatile.Read(ref _guidNodeIdStorage);
        if (storage == null)
        {
            var created = new object?[GuidNodeIdCacheCapacity];
            storage = Interlocked.CompareExchange(ref _guidNodeIdStorage, created, null) ?? created;
        }
        var slot = (identifier.GetHashCode() ^ namespaceIndex) & (GuidNodeIdCacheCapacity - 1);
        var stored = Volatile.Read(ref storage[slot]);
        if (stored is UaNodeId cached
            && cached.NamespaceIndex == namespaceIndex && cached.HasGuidIdentifier(identifier))
            return stored;
        if (stored is Guid complete && complete == identifier)
        {
            object repeated = new UaNodeId(stored, namespaceIndex);
            Volatile.Write(ref storage[slot], repeated);
            return repeated;
        }
        var priorStorage = _lastNodeId is Guid || _lastNodeId is UaNodeId { Kind: UaNodeId.GuidKind }
            ? _lastNodeId : stored;
        var suffix = priorStorage is UaNodeId prior ? prior.GuidStorage : priorStorage;
        object result = suffix is Guid && UaNodeId.HasGuidSuffix(suffix, identifier)
            ? (object)new UaNodeId(suffix, Unsafe.As<Guid, uint>(ref identifier), namespaceIndex) : identifier;
        Volatile.Write(ref storage[slot], result);
        return result;
    }

    /// <summary>
    /// 命中前一个身份后交换两个引用，普通节点与 GUID 节点保持相同的近期顺序。
    /// </summary>
    private UaVariant PromotePreviousNodeId()
    {
        var storage = _previousNodeId;
        (_previousGuidNamespace, _lastGuidNamespace) = (_lastGuidNamespace, _previousGuidNamespace);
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
                return ReadGuidNodeId();
            case OpaqueNodeIdEncoding:
                {
                    var ns = ReadUInt16();
                    return UaNodeId.FromOwnedOpaque(ReadByteString() ?? Array.Empty<byte>(), ns);
                }
            default:
                throw new UaException(UaStatusCodes.BadDecodingError, "Invalid NodeId encoding byte.");
        }
    }

    /// <summary>连续正文合并读取命名空间和 GUID；分段或截断仍按原字段推进，完整读取后才复用身份。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private UaNodeId ReadGuidNodeId()
    {
        ushort namespaceIndex;
        Guid identifier;
        if (!_segmentedInput && Remaining >= sizeof(ushort) + Unsafe.SizeOf<Guid>())
        {
            var body = ReadRaw(sizeof(ushort) + Unsafe.SizeOf<Guid>());
            namespaceIndex = BinaryPrimitives.ReadUInt16LittleEndian(body);
            identifier = new Guid(body[sizeof(ushort)..]);
        }
        else
        {
            namespaceIndex = ReadUInt16();
            identifier = ReadGuid();
        }
        return _guidNodeIds.GetOrCreate(identifier, namespaceIndex);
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

    /// <summary>完整解码及配额校验后复用相同的本地化标量载体，生成的 Variant 入口直接消费结果。</summary>
    internal UaVariant ReadLocalizedTextVariant()
    {
        var mask = ReadLocalizedTextMask();
        var token = 0;
        var locale = (mask & 1) != 0 ? ReadVariantLocale(out token) : null;
        var text = (mask & 2) != 0 ? ReadStringCore(false, ref _localizedTexts) : null;
        return _localizedVariants.GetOrCreate(new UaLocalizedText(text, locale), token);
    }

    /// <summary>语言字节和紧凑编号在一次查找中取得；配额仍按原始字段长度扣除。</summary>
    private string? ReadVariantLocale(out int token)
    {
        token = 0;
        var length = ReadByteLength();
        if (length < 0) return null;
        ClaimAllocation(length * 2L);
        if (!_segmentedInput || SegmentRemaining >= length)
            return ReadVariantLocaleValue(ReadRaw(length), out token);
        var rented = length <= SmallStringByteCapacity ? null : ArrayPool<byte>.Shared.Rent(length);
        Span<byte> bytes = rented == null ? stackalloc byte[length] : rented.AsSpan(0, length);
        try
        {
            ReadRawTo(bytes);
            return ReadVariantLocaleValue(bytes, out token);
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    /// <summary>仅语言标签参与稳定编号，未命中时沿用严格 UTF 解码与消息内缓存。</summary>
    private string ReadVariantLocaleValue(scoped ReadOnlySpan<byte> bytes, out int token)
    {
        if (UaLocalizedTextLocales.Shared.Find(bytes, out token) is { } locale) return locale;
        var value = ReadStringValue(bytes, false, ref _localizedLocales);
        if (!UaLocalizedTextLocales.Shared.TryGetToken(value, out token)) token = -1;
        return value;
    }

    /// <summary>端点应用名称的语言和正文复用有界文本缓存，存在位和逻辑配额仍逐字段校验。</summary>
    internal UaLocalizedText ReadMetadataLocalizedText()
        => ReadLocalizedTextCore(true);

    /// <summary>普通值与元数据共用本地化文本格式校验，只由生成字段决定是否复用不可变字符串。</summary>
    private UaLocalizedText ReadLocalizedTextCore(bool metadata)
    {
        var mask = ReadLocalizedTextMask();
        var locale = (mask & 1) != 0 ? ReadStringCore(metadata, ref _localizedLocales) : null;
        var text = (mask & 2) != 0 ? ReadStringCore(metadata, ref _localizedTexts) : null;
        return new UaLocalizedText(text, locale);
    }

    /// <summary>普通结构与 Variant 入口共同拒绝未知存在位，不在失败后继续读取字段。</summary>
    private byte ReadLocalizedTextMask()
    {
        var mask = ReadByte();
        if ((mask & ~3) != 0)
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid LocalizedText mask.");
        return mask;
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
        var textCache = encoding == UaExtensionObjectEncodings.Binary ? _responseTextCache?.Reference : null;
        if (_responseBodies == null && _ownedInput.IsEmpty && !_segmentedInput)
        {
            var body = ReadByteString();
            return textCache != null && body != null ? UaExtensionObject.FromOwnedBody(id, encoding, body, textCache)
                : new UaExtensionObject(id, encoding, body);
        }
        var length = ReadByteLength();
        if (length < 0)
            return new UaExtensionObject(id, encoding);
        var offset = _position;
        ClaimAllocation(length);
        if (_segmentedInput)
        {
            var body = _sequence.Slice(_segmentOffset, length);
            AdvanceSequence(length);
            if (_deferSegmentedBodies && length >= _minimumDeferredBodyLength)
                return UaExtensionObject.FromOwnedBody(id, encoding, body, textCache);
            var owned = body.ToArray();
            return textCache != null ? UaExtensionObject.FromOwnedBody(id, encoding, owned, textCache)
                : new UaExtensionObject(id, encoding, owned);
        }
        var bytes = ReadRaw(length);
        if (!_ownedInput.IsEmpty && length >= _minimumDeferredBodyLength)
            return UaExtensionObject.FromOwnedBody(id, encoding, _ownedInput.Slice(offset, length), textCache);
        if (_responseBodies != null && encoding == UaExtensionObjectEncodings.Binary
            && length is >= UaResponseBodyCache.MinimumLength and <= UaResponseBodyCache.MaximumLength
            && id is
            {
                Kind: 0, NamespaceIndex: 0, NumericIdentifier: Protocol.UaBinaryEncodingIds.HistoryModifiedData
                or Protocol.UaBinaryEncodingIds.EventNotificationList or Protocol.UaBinaryEncodingIds.HistoryEvent
            })
            return _responseBodies.Capture(id, bytes, textCache);
        var copy = GC.AllocateUninitializedArray<byte>(length);
        bytes.CopyTo(copy);
        if (_responseBodies != null && encoding == UaExtensionObjectEncodings.Binary
            && id is { Kind: 0, NamespaceIndex: 0, NumericIdentifier: Protocol.UaBinaryEncodingIds.HistoryData }
            && UaIndexedHistoryValues.CanIndex(copy))
            return UaExtensionObject.FromOwnedBody(id, encoding, copy.AsMemory(), textCache);
        return textCache != null ? UaExtensionObject.FromOwnedBody(id, encoding, copy, textCache)
            : new UaExtensionObject(id, encoding, copy);
    }

    /// <summary>
    /// 按明确的 Binary 编码身份直接读取独立模型，避免为随后立即解码的扩展正文建立原始数组。
    /// 源生成读取器仍受整条消息的深度及分配配额约束，正文必须完整消费；需要原始字节时使用无参数入口。
    /// </summary>
    public T ReadExtensionObject<T>(UaNodeId expectedEncodingId, UaExtensionDecoder<T> decoder) where T : IUaEncodable
    {
        ArgumentNullException.ThrowIfNull(decoder);
        var id = ReadNodeId();
        var encoding = ReadByte();
        if (id != expectedEncodingId || encoding != UaExtensionObjectEncodings.Binary)
            throw new UaException(UaStatusCodes.BadDecodingError, "The extension encoding does not match the requested model.");
        var length = ReadByteLength();
        if (length < 0)
            throw new UaException(UaStatusCodes.BadDecodingError, "The binary extension body is missing.");
        ClaimAllocation(length);
        var body = new UaBinaryReader(this, length);
        if (_segmentedInput)
            AdvanceSequence(length);
        else
            _position += length;
        try
        {
            var result = decoder(ref body);
            body.EnsureEnd();
            return result;
        }
        finally
        {
            _allocationRemaining = body._allocationRemaining;
        }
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
