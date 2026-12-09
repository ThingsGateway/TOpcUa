using System;
using System.Buffers.Text;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace TGateway.OpcUa;

/// <summary>
/// 保存节点的命名空间索引与四种标识形式；不保留可变输入字节数组。
/// </summary>
public readonly struct UaNodeId : IEquatable<UaNodeId>
{
    /// <summary>数值身份仅含命名空间与 UInt32，可作为不可变装箱跨读取器复用。</summary>
    internal const byte NumericKind = 0;

    /// <summary>
    /// GUID 标识在节点值中的形式编号，供解码器识别可安全共享的不可变身份。
    /// </summary>
    internal const byte GuidKind = 2;

    /// <summary>
    /// 不透明标识在节点值中的形式编号，区别于 Binary 头字节中的编码编号。
    /// </summary>
    internal const byte OpaqueKind = 3;

    /// <summary>
    /// 非数值形式的稳定标识，GUID 的后十二字节可由相邻身份共享不可变装箱。
    /// </summary>
    private readonly object? _identifier;

    /// <summary>
    /// 数值身份或 GUID 的前四字节，公开数值属性只对数值身份暴露此字段。
    /// </summary>
    private readonly uint _numericIdentifier;

    /// <summary>
    /// 数值标识，其他身份形式返回零，默认值对应 ns=0;i=0。
    /// </summary>
    public uint NumericIdentifier => Kind == NumericKind ? _numericIdentifier : 0;

    /// <summary>
    /// 当前会话内的命名空间索引。
    /// </summary>
    public ushort NamespaceIndex { get; }

    /// <summary>
    /// 标识形式：0 数值、1 字符串、2 GUID、3 字节串。
    /// </summary>
    public byte Kind { get; }

    /// <summary>
    /// 字符串标识；其他标识形式返回空引用。
    /// </summary>
    public string? StringIdentifier => _identifier as string;

    /// <summary>
    /// GUID 标识；其他标识形式返回空 GUID。
    /// </summary>
    public Guid GuidIdentifier
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if (_identifier is not Guid value) return default;
            Unsafe.As<Guid, uint>(ref value) = _numericIdentifier;
            return value;
        }
    }

    /// <summary>
    /// 只读字节标识，底层存储归节点值所有。
    /// </summary>
    public ReadOnlyMemory<byte> OpaqueIdentifier => _identifier is byte[] bytes ? bytes : ReadOnlyMemory<byte>.Empty;

    /// <summary>
    /// 判断 UA 空节点标识，包括零命名空间中的空字符串、空 GUID 和空字节串。
    /// </summary>
    public bool IsNull => NamespaceIndex == 0 && (Kind switch
    {
        0 => NumericIdentifier == 0,
        1 => string.IsNullOrEmpty(StringIdentifier),
        2 => GuidIdentifier == Guid.Empty,
        _ => OpaqueIdentifier.IsEmpty
    });

    /// <summary>
    /// 构造无装箱的数值节点标识。
    /// </summary>
    public UaNodeId(uint identifier, ushort namespaceIndex = 0)
    {
        _numericIdentifier = identifier;
        NamespaceIndex = namespaceIndex;
        Kind = 0;
        _identifier = null;
    }

    /// <summary>
    /// 构造区分大小写的字符串节点标识。
    /// </summary>
    public UaNodeId(string identifier, ushort namespaceIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(identifier);
        _identifier = identifier;
        NamespaceIndex = namespaceIndex;
        Kind = 1;
    }

    /// <summary>
    /// 构造 GUID 节点标识。
    /// </summary>
    public UaNodeId(Guid identifier, ushort namespaceIndex = 0) : this(identifier, namespaceIndex, default)
    {
    }

    /// <summary>
    /// GUID 首字段内联保存；相邻节点仅在其余十二字节完全相同时共享旧装箱，命名空间保持独立。
    /// </summary>
    internal UaNodeId(Guid identifier, ushort namespaceIndex, UaNodeId previous)
    {
        NamespaceIndex = namespaceIndex;
        Kind = GuidKind;
        _numericIdentifier = Unsafe.As<Guid, uint>(ref identifier);
        if (previous.Kind == GuidKind && HasGuidSuffix(previous._identifier!, identifier))
        {
            _identifier = previous._identifier;
            return;
        }
        _identifier = identifier;
    }

    /// <summary>接管保存完整 GUID 的不可变装箱，首字段与普通 GUID 节点使用同一布局。</summary>
    internal UaNodeId(object guidStorage, ushort namespaceIndex)
        : this(guidStorage, Unsafe.As<Guid, uint>(ref Unsafe.Unbox<Guid>(guidStorage)), namespaceIndex)
    {
    }

    /// <summary>独立首字段可复用旧标识的十二字节后缀，旧节点保持只读。</summary>
    internal UaNodeId(object guidStorage, uint prefix, ushort namespaceIndex)
    {
        _identifier = guidStorage;
        _numericIdentifier = prefix;
        NamespaceIndex = namespaceIndex;
        Kind = GuidKind;
    }

    /// <summary>解码器复用当前节点的不可变 GUID 载体，默认节点的存储为空。</summary>
    internal object? GuidStorage => _identifier;

    /// <summary>完整 GUID 比较先核对内联首字段，再直接读取不可变后缀，避免在缓存探测中重建临时 GUID。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool HasGuidIdentifier(Guid identifier)
        => Kind == GuidKind && _numericIdentifier == Unsafe.As<Guid, uint>(ref identifier)
            && HasGuidSuffix(_identifier!, identifier);

    /// <summary>仅供已确认 GUID 形式的内部路径使用，以两个原始字段比较全部十二字节后缀。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasGuidSuffix(object storage, Guid identifier)
    {
        ref var stored = ref Unsafe.Unbox<Guid>(storage);
        return Unsafe.Add(ref Unsafe.As<Guid, uint>(ref stored), 1)
                == Unsafe.Add(ref Unsafe.As<Guid, uint>(ref identifier), 1)
            && Unsafe.Add(ref Unsafe.As<Guid, ulong>(ref stored), 1)
                == Unsafe.Add(ref Unsafe.As<Guid, ulong>(ref identifier), 1);
    }

    /// <summary>
    /// 复制外部字节串，避免标识作为字典键后被外部修改。
    /// </summary>
    public UaNodeId(ReadOnlySpan<byte> identifier, ushort namespaceIndex = 0)
        : this(identifier.ToArray(), namespaceIndex)
    {
    }

    /// <summary>
    /// 接管内部新建的非空独占字节串，空值共享存储；外部输入仍通过公开构造函数复制。
    /// </summary>
    private UaNodeId(byte[] identifier, ushort namespaceIndex)
    {
        _identifier = identifier.Length == 0 ? Array.Empty<byte>() : identifier;
        NamespaceIndex = namespaceIndex;
        Kind = OpaqueKind;
    }

    /// <summary>
    /// 接管解码器或文本解析器新建的独占数组；调用方不得再修改或归还该存储。
    /// </summary>
    internal static UaNodeId FromOwnedOpaque(byte[] identifier, ushort namespaceIndex)
        => new(identifier, namespaceIndex);

    /// <summary>
    /// 解析标准 ns=N;i/s/g/b= 格式；字符串正文中的分号原样保留。
    /// </summary>
    public static UaNodeId Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        UaGuidNodeIdCache guidNodeIds = default;
        return ParseText(text.AsSpan(), ref guidNodeIds);
    }

    /// <summary>
    /// 同步解析借用文本中的命名空间和标识，让外层前缀解析复用同一规则而无需复制切片。
    /// </summary>
    internal static UaNodeId ParseText(ReadOnlySpan<char> value, ref UaGuidNodeIdCache guidNodeIds)
    {
        ushort ns = 0;
        if (value.StartsWith("ns=", StringComparison.Ordinal))
        {
            var separator = value.IndexOf(';');
            if (separator < 0 || !ushort.TryParse(value[3..separator], NumberStyles.None, CultureInfo.InvariantCulture, out ns))
                throw new UaNodeIdParseException(UaNodeIdParseError.InvalidNamespaceIndex, "Invalid NodeId namespace index.");
            value = value[(separator + 1)..];
        }
        return ParseIdentifier(value, ns, ref guidNodeIds);
    }

    /// <summary>
    /// 在已解析的命名空间中构造四种身份，不因标识正文为零或空而丢弃非标准命名空间。
    /// </summary>
    internal static UaNodeId ParseIdentifier(ReadOnlySpan<char> value, ushort namespaceIndex, ref UaGuidNodeIdCache guidNodeIds)
    {
        if (value.Length < 2 || value[1] != '=')
        {
            if (value.StartsWith("nsu=", StringComparison.Ordinal))
                throw new UaNodeIdParseException(UaNodeIdParseError.NamespaceUriNotSupported, "A namespace URI requires a text encoding context.");
            throw new UaNodeIdParseException(UaNodeIdParseError.IdentifierMissing, "Invalid NodeId identifier.");
        }
        return value[0] switch
        {
            'i' => uint.TryParse(value[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var numeric)
                ? new UaNodeId(numeric, namespaceIndex)
                : throw new UaNodeIdParseException(UaNodeIdParseError.InvalidNumericIdentifier, "Invalid numeric NodeId identifier."),
            's' => new UaNodeId(value[2..].ToString(), namespaceIndex),
            'g' => Guid.TryParseExact(value[2..], "D", out var guid)
                ? guidNodeIds.GetOrCreate(guid, namespaceIndex)
                : throw new UaNodeIdParseException(UaNodeIdParseError.InvalidGuidIdentifier, "Invalid GUID NodeId identifier."),
            'b' => FromOwnedOpaque(ParseOpaqueIdentifier(value[2..]), namespaceIndex),
            _ => throw new UaNodeIdParseException(UaNodeIdParseError.InvalidIdentifierType, "Unsupported NodeId identifier kind.")
        };
    }

    /// <summary>
    /// 规范文本按实际长度一次分配，非零未用尾位沿用 Convert 合同，最终字节数组由节点独占。
    /// </summary>
    private static byte[] ParseOpaqueIdentifier(ReadOnlySpan<char> text)
    {
        if (!Base64.IsValid(text, out var length))
        {
            try { return Convert.FromBase64String(text.ToString()); }
            catch (FormatException exception)
            {
                throw new UaNodeIdParseException(UaNodeIdParseError.InvalidOpaqueIdentifier,
                    "Invalid NodeId Base64 identifier.", exception);
            }
        }
        if (length == 0)
            return Array.Empty<byte>();
        var bytes = new byte[length];
        if (!Convert.TryFromBase64Chars(text, bytes, out var written) || written != length)
            throw new UaNodeIdParseException(UaNodeIdParseError.InvalidOpaqueIdentifier, "Invalid NodeId Base64 identifier.");
        return bytes;
    }

    /// <summary>
    /// 按命名空间、形式及内容比较，不依赖字节数组引用身份。
    /// </summary>
    public bool Equals(UaNodeId other)
    {
        return NamespaceIndex == other.NamespaceIndex && Kind == other.Kind && (Kind switch
        {
            0 => NumericIdentifier == other.NumericIdentifier,
            1 => string.Equals(StringIdentifier, other.StringIdentifier, StringComparison.Ordinal),
            2 => GuidIdentifier == other.GuidIdentifier,
            _ => OpaqueIdentifier.Span.SequenceEqual(other.OpaqueIdentifier.Span)
        });
    }

    /// <summary>
    /// 与强类型相等性保持一致。
    /// </summary>
    public override bool Equals(object? obj)
    {
        return obj is UaNodeId other && Equals(other);
    }

    /// <summary>
    /// 为内容相同的字节标识生成相同散列。
    /// </summary>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(NamespaceIndex);
        hash.Add(Kind);
        if (Kind == OpaqueKind)
            hash.AddBytes(OpaqueIdentifier.Span);
        else if (Kind == 0)
            hash.Add(NumericIdentifier);
        else if (Kind == GuidKind)
            hash.Add(GuidIdentifier);
        else
            hash.Add(_identifier);
        return hash.ToHashCode();
    }

    /// <summary>
    /// 输出可由 Parse 重新读取的稳定文本。
    /// </summary>
    public override string ToString()
    {
        if (NamespaceIndex == 0)
            return FormatIdentifier();
        return Kind switch
        {
            0 => FormatNumericIdentifier(true),
            1 => FormatTextIdentifier("s=", StringIdentifier, true),
            2 => FormatGuidIdentifier(true),
            _ => FormatOpaqueIdentifier(true)
        };
    }

    /// <summary>
    /// 只格式化标识正文，URI文本外层不需要先复制或重绑Opaque标识。
    /// </summary>
    internal string FormatIdentifier()
    {
        return Kind switch
        {
            0 => FormatNumericIdentifier(false),
            1 => "s=" + StringIdentifier,
            2 => FormatGuidIdentifier(false),
            _ => FormatOpaqueIdentifier(false)
        };
    }

    /// <summary>
    /// UInt32 使用最大十位的固定栈缓冲，数值直接进入最终文本的拼接。
    /// </summary>
    private string FormatNumericIdentifier(bool includeNamespace)
    {
        const int numericCharacterCapacity = 10;
        Span<char> identifier = stackalloc char[numericCharacterCapacity];
        NumericIdentifier.TryFormat(identifier, out var identifierLength, provider: CultureInfo.InvariantCulture);
        return FormatTextIdentifier("i=", identifier[..identifierLength], includeNamespace);
    }

    /// <summary>
    /// GUID 的 D 格式固定为三十六个字符，直接写入最终拼接前的有界字符区。
    /// </summary>
    private string FormatGuidIdentifier(bool includeNamespace)
    {
        const int guidCharacterLength = 36;
        Span<char> identifier = stackalloc char[guidCharacterLength];
        GuidIdentifier.TryFormat(identifier, out _, "D");
        return FormatTextIdentifier("g=", identifier, includeNamespace);
    }

    /// <summary>
    /// 命名空间前缀和标识正文只拼接一次，UInt16 最多五位，不经过插值处理器的对象分支。
    /// </summary>
    private string FormatTextIdentifier(ReadOnlySpan<char> kind, ReadOnlySpan<char> identifier, bool includeNamespace)
    {
        if (!includeNamespace || NamespaceIndex == 0)
            return string.Concat(kind, identifier);
        const string namespacePrefix = "ns=";
        const int namespaceCharacterCapacity = 5;
        Span<char> prefix = stackalloc char[namespacePrefix.Length + namespaceCharacterCapacity + 1];
        namespacePrefix.AsSpan().CopyTo(prefix);
        NamespaceIndex.TryFormat(prefix[namespacePrefix.Length..], out var written, provider: CultureInfo.InvariantCulture);
        var length = namespacePrefix.Length + written;
        prefix[length++] = ';';
        return string.Concat(prefix[..length], kind, identifier);
    }

    /// <summary>
    /// 命名空间前缀与 Base64 直接写入同一结果，长度规划只使用固定宽度的数字缓冲。
    /// </summary>
    private string FormatOpaqueIdentifier(bool includeNamespace)
    {
        var bytes = OpaqueIdentifier;
        var namespaceIndex = includeNamespace ? NamespaceIndex : (ushort)0;
        if (bytes.IsEmpty)
            return namespaceIndex == 0 ? "b=" : FormatTextIdentifier("b=", ReadOnlySpan<char>.Empty, true);
        const string namespacePrefix = "ns=";
        const int namespaceCharacterCapacity = 5;
        var prefixLength = 2;
        if (namespaceIndex != 0)
        {
            Span<char> characters = stackalloc char[namespaceCharacterCapacity];
            namespaceIndex.TryFormat(characters, out var written, provider: CultureInfo.InvariantCulture);
            prefixLength += namespacePrefix.Length + written + 1;
        }
        return string.Create(checked(prefixLength + Base64.GetMaxEncodedToUtf8Length(bytes.Length)),
            (NamespaceIndex: namespaceIndex, PrefixLength: prefixLength, Bytes: bytes), static (destination, state) =>
            {
                if (state.NamespaceIndex != 0)
                {
                    namespacePrefix.AsSpan().CopyTo(destination);
                    state.NamespaceIndex.TryFormat(destination[namespacePrefix.Length..], out var written,
                        provider: CultureInfo.InvariantCulture);
                    destination[namespacePrefix.Length + written] = ';';
                }
                "b=".AsSpan().CopyTo(destination[(state.PrefixLength - 2)..]);
                Convert.TryToBase64Chars(state.Bytes.Span, destination[state.PrefixLength..], out _);
            });
    }

    /// <summary>
    /// 比较节点标识内容。
    /// </summary>
    public static bool operator ==(UaNodeId left, UaNodeId right)
    {
        return left.Equals(right);
    }

    /// <summary>
    /// 比较节点标识内容是否不同。
    /// </summary>
    public static bool operator !=(UaNodeId left, UaNodeId right)
    {
        return !left.Equals(right);
    }
}
