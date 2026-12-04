using System;
using System.Buffers.Text;
using System.Globalization;

namespace TGateway.OpcUa;

/// <summary>
/// 保存节点的命名空间索引与四种标识形式；不保留可变输入字节数组。
/// </summary>
public readonly struct UaNodeId : IEquatable<UaNodeId>
{
    /// <summary>
    /// 非数值形式的稳定标识，GUID 仅在构造时装箱一次。
    /// </summary>
    private readonly object? _identifier;

    /// <summary>
    /// 数值标识，默认值对应 ns=0;i=0。
    /// </summary>
    public uint NumericIdentifier { get; }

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
    public Guid GuidIdentifier => _identifier is Guid value ? value : default;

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
        NumericIdentifier = identifier;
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
    public UaNodeId(Guid identifier, ushort namespaceIndex = 0)
    {
        _identifier = identifier;
        NamespaceIndex = namespaceIndex;
        Kind = 2;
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
        Kind = 3;
    }

    /// <summary>
    /// 解析标准 ns=N;i/s/g/b= 格式；字符串正文中的分号原样保留。
    /// </summary>
    public static UaNodeId Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return ParseText(text.AsSpan());
    }

    /// <summary>
    /// 同步解析借用文本中的命名空间和标识，让外层前缀解析复用同一规则而无需复制切片。
    /// </summary>
    internal static UaNodeId ParseText(ReadOnlySpan<char> value)
    {
        ushort ns = 0;
        if (value.StartsWith("ns=", StringComparison.Ordinal))
        {
            var separator = value.IndexOf(';');
            if (separator < 0 || !ushort.TryParse(value[3..separator], NumberStyles.None, CultureInfo.InvariantCulture, out ns))
                throw new FormatException("Invalid NodeId namespace index.");
            value = value[(separator + 1)..];
        }
        return ParseIdentifier(value, ns);
    }

    /// <summary>
    /// 在已解析的命名空间中构造四种身份，不因标识正文为零或空而丢弃非标准命名空间。
    /// </summary>
    internal static UaNodeId ParseIdentifier(ReadOnlySpan<char> value, ushort namespaceIndex)
    {
        if (value.Length < 2 || value[1] != '=')
        {
            throw new FormatException("Invalid NodeId identifier.");
        }
        return value[0] switch
        {
            'i' => new UaNodeId(uint.Parse(value[2..], NumberStyles.None, CultureInfo.InvariantCulture), namespaceIndex),
            's' => new UaNodeId(value[2..].ToString(), namespaceIndex),
            'g' => new UaNodeId(Guid.ParseExact(value[2..], "D"), namespaceIndex),
            'b' => new UaNodeId(ParseOpaqueIdentifier(value[2..]), namespaceIndex),
            _ => throw new FormatException("Unsupported NodeId identifier kind.")
        };
    }

    /// <summary>
    /// 规范文本按实际长度一次分配，非零未用尾位沿用 Convert 合同，最终字节数组由节点独占。
    /// </summary>
    private static byte[] ParseOpaqueIdentifier(ReadOnlySpan<char> text)
    {
        if (!Base64.IsValid(text, out var length))
            return Convert.FromBase64String(text.ToString());
        if (length == 0)
            return Array.Empty<byte>();
        var bytes = new byte[length];
        if (!Convert.TryFromBase64Chars(text, bytes, out var written) || written != length)
            throw new FormatException("Invalid NodeId Base64 identifier.");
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
        if (Kind == 3)
            hash.AddBytes(OpaqueIdentifier.Span);
        else if (Kind == 0)
            hash.Add(NumericIdentifier);
        else
            hash.Add(_identifier);
        return hash.ToHashCode();
    }

    /// <summary>
    /// 输出可由 Parse 重新读取的稳定文本。
    /// </summary>
    public override string ToString()
    {
        var prefix = NamespaceIndex == 0 ? string.Empty : $"ns={NamespaceIndex.ToString(CultureInfo.InvariantCulture)};";
        return prefix + FormatIdentifier();
    }

    /// <summary>
    /// 只格式化标识正文，URI文本外层不需要先复制或重绑Opaque标识。
    /// </summary>
    internal string FormatIdentifier()
    {
        return Kind switch
        {
            0 => "i=" + NumericIdentifier.ToString(CultureInfo.InvariantCulture),
            1 => "s=" + StringIdentifier,
            2 => "g=" + GuidIdentifier.ToString("D"),
            _ => "b=" + Convert.ToBase64String(OpaqueIdentifier.Span)
        };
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
