using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;

using TGateway.OpcUa.Protocol;
using TouchSocket.Core;

namespace TGateway.OpcUa;

/// <summary>
/// 固定文本编码所用的 URI 目录，按 Part 6 文本语法处理身份，不改变调用方或其它会话的映射。
/// </summary>
public sealed class UaTextEncodingContext
{
    /// <summary>
    /// 严格处理URI中的Unicode及percent字节，不能把错误输入替换成另一有效身份。
    /// </summary>
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    /// URI按Ordinal查找，不执行大小写、路径或Unicode归一化。
    /// </summary>
    private readonly Dictionary<string, ushort> _namespaceIndexes = new(StringComparer.Ordinal);

    /// <summary>
    /// 服务器索引零保留本地语义；远程URI必须显式存在于此目录。
    /// </summary>
    private readonly Dictionary<string, uint> _serverIndexes = new(StringComparer.Ordinal);

    /// <summary>
    /// 字符串与目录预算不随某次解析或格式化增长。
    /// </summary>
    private readonly UaEncodingLimits _limits;

    /// <summary>进程只为最后一次大正文写入所用的活动上下文保存一个已清零缓冲。弱引用使最后一个使用方退出后上下文和缓冲可一起回收。</summary>
    private static readonly WeakReference<UaTextEncodingContext> IdleBufferOwner = new(null!);

    /// <summary>空闲 JSON 正文容量最多一 MiB。大小不同的操作交错时按上次实际长度决定是否继续保留租约。</summary>
    private const int MaxIdleJsonCapacity = 1024 * 1024;

    /// <summary>只有当前弱引用指向此实例时才可持有空闲缓冲；活跃编码器各自独占取走的租约。</summary>
    private ByteBlock? _idleJsonBuffer;

    /// <summary>取走本上下文唯一的空闲缓冲，并发编码或冷上下文从普通编码池取得独立租约。</summary>
    internal ByteBlock RentJsonBuffer() =>
        Interlocked.Exchange(ref _idleJsonBuffer, null) ?? UaMessageEncoding.RentEncodingBuffer();

    /// <summary>同一上下文连续交付两次足够大的正文才保留缓冲。更换上下文时摘除旧租约，单次使用直接归还池中。</summary>
    internal void ReturnJsonBuffer(ByteBlock buffer)
    {
        if (buffer.Capacity <= 1024 || buffer.Capacity > MaxIdleJsonCapacity || buffer.Length < buffer.Capacity / 4)
        {
            UaMessageEncoding.ReturnEncodingBuffer(buffer);
            return;
        }
        ByteBlock? retired = null;
        bool repeated;
        lock (IdleBufferOwner)
        {
            repeated = IdleBufferOwner.TryGetTarget(out var prior) && ReferenceEquals(prior, this);
            if (!repeated)
            {
                if (prior != null)
                    retired = Interlocked.Exchange(ref prior._idleJsonBuffer, null);
                IdleBufferOwner.SetTarget(this);
            }
        }
        retired?.Dispose();
        if (repeated)
        {
            buffer.Clear();
            buffer.Reset();
            lock (IdleBufferOwner)
            {
                if (IdleBufferOwner.TryGetTarget(out var owner) && ReferenceEquals(owner, this)
                    && Interlocked.CompareExchange(ref _idleJsonBuffer, buffer, null) == null)
                    return;
            }
        }
        buffer.Dispose();
    }

    /// <summary>
    /// 仅在显式注册模型时建立数据类型索引，未注册上下文不为业务分派分配字典。
    /// </summary>
    private readonly Dictionary<UaNodeId, UaJsonModelRegistration>? _jsonDataTypes;

    /// <summary>
    /// Binary 编码与数据类型使用独立索引，发布后保持描述器代次和编码身份不变。
    /// </summary>
    private readonly Dictionary<UaNodeId, UaJsonModelRegistration>? _jsonEncodings;

    /// <summary>
    /// XML 与 Binary 身份分别映射到同一业务描述器，不以数据类型节点猜测编码。
    /// </summary>
    private readonly Dictionary<UaNodeId, UaXmlModelRegistration>? _xmlEncodings;

    /// <summary>
    /// 复制当前会话目录，标准命名空间必须处于零索引，未知URI不自动追加。
    /// </summary>
    public UaTextEncodingContext(IReadOnlyList<string> namespaceUris, IReadOnlyList<string>? serverUris = null,
        UaEncodingLimits? limits = null, IReadOnlyList<IUaJsonModelCodec>? modelCodecs = null,
        IReadOnlyList<IUaXmlModelCodec>? xmlModelCodecs = null)
    {
        ArgumentNullException.ThrowIfNull(namespaceUris);
        _limits = limits ?? UaEncodingLimits.Default;
        if (namespaceUris.Count == 0 || namespaceUris.Count > ushort.MaxValue + 1 || namespaceUris.Count > _limits.MaxArrayLength
            || namespaceUris[0] != UaBinarySchema.UaNamespaceUri || serverUris != null && serverUris.Count > _limits.MaxArrayLength)
        {
            throw new ArgumentException("Invalid text encoding URI table size or standard namespace.");
        }
        var namespaces = new string[namespaceUris.Count];
        for (var index = 0; index < namespaces.Length; index++)
        {
            var uri = namespaceUris[index];
            ArgumentException.ThrowIfNullOrWhiteSpace(uri);
            ValidateText(uri);
            if (!_namespaceIndexes.TryAdd(uri, (ushort)index))
            {
                throw new ArgumentException("Duplicate namespace URI.", nameof(namespaceUris));
            }
            namespaces[index] = uri;
        }
        var servers = new string[serverUris?.Count ?? 0];
        for (var index = 0; index < servers.Length; index++)
        {
            var uri = serverUris![index];
            ArgumentException.ThrowIfNullOrWhiteSpace(uri);
            ValidateText(uri);
            if (!_serverIndexes.TryAdd(uri, (uint)index))
            {
                throw new ArgumentException("Duplicate server URI.", nameof(serverUris));
            }
            servers[index] = uri;
        }
        NamespaceUris = Array.AsReadOnly(namespaces);
        ServerUris = Array.AsReadOnly(servers);
        var modelIdentities = xmlModelCodecs is { Count: > 0 } ? new Dictionary<UaNodeId, UaTypeDescriptor>() : null;
        if (modelCodecs is { Count: > 0 })
        {
            if (modelCodecs.Count > _limits.MaxArrayLength)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON model registration count exceeds its limit.");
            _jsonDataTypes = new();
            _jsonEncodings = new();
            var identities = new HashSet<UaNodeId>();
            var count = 0;
            foreach (var codec in modelCodecs)
            {
                ArgumentNullException.ThrowIfNull(codec);
                codec.ValidateContext(this);
                var descriptors = codec.Descriptors;
                ArgumentNullException.ThrowIfNull(descriptors);
                foreach (var descriptor in descriptors)
                {
                    ArgumentNullException.ThrowIfNull(descriptor);
                    if (++count > _limits.MaxArrayLength)
                        throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON model type count exceeds its limit.");
                    RequireModelIdentity(descriptor.DataTypeId, identities);
                    if (!descriptor.BinaryEncodingId.IsNull)
                        RequireModelIdentity(descriptor.BinaryEncodingId, identities);
                    if (!descriptor.XmlEncodingId.IsNull)
                        RequireModelIdentity(descriptor.XmlEncodingId, identities);
                    if (modelIdentities != null)
                        RegisterModelIdentities(modelIdentities, descriptor);
                    if (descriptor.NamespaceUri.Length != 0
                        && !string.Equals(descriptor.NamespaceUri, NamespaceUris[descriptor.DataTypeId.NamespaceIndex], StringComparison.Ordinal))
                        throw new ArgumentException("The JSON model namespace URI does not match its registered identity.", nameof(modelCodecs));
                    if (descriptor.IsAbstract || descriptor.Kind is UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet)
                        continue;
                    if (descriptor.BinaryEncodingId.IsNull)
                        throw new ArgumentException("A JSON structure requires a Binary encoding identity.", nameof(modelCodecs));
                    var registration = new UaJsonModelRegistration(codec, descriptor);
                    _jsonDataTypes.Add(descriptor.DataTypeId, registration);
                    _jsonEncodings.Add(descriptor.BinaryEncodingId, registration);
                }
            }
        }
        if (xmlModelCodecs is { Count: > 0 })
        {
            if (xmlModelCodecs.Count > _limits.MaxArrayLength)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML model registration count exceeds its limit.");
            _xmlEncodings = new();
            var identities = new HashSet<UaNodeId>();
            var count = 0;
            foreach (var codec in xmlModelCodecs)
            {
                ArgumentNullException.ThrowIfNull(codec);
                codec.ValidateContext(this);
                foreach (var descriptor in codec.Descriptors)
                {
                    ArgumentNullException.ThrowIfNull(descriptor);
                    if (++count > _limits.MaxArrayLength)
                        throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML model type count exceeds its limit.");
                    RequireModelIdentity(descriptor.DataTypeId, identities);
                    if (!descriptor.BinaryEncodingId.IsNull)
                        RequireModelIdentity(descriptor.BinaryEncodingId, identities);
                    if (!descriptor.XmlEncodingId.IsNull)
                        RequireModelIdentity(descriptor.XmlEncodingId, identities);
                    RegisterModelIdentities(modelIdentities!, descriptor);
                    if (descriptor.IsAbstract || descriptor.Kind is UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet)
                        continue;
                    if (descriptor.XmlEncodingId.IsNull)
                        continue;
                    if (descriptor.BinaryEncodingId.IsNull)
                        throw new ArgumentException("A registered XML structure requires a Binary encoding identity.", nameof(xmlModelCodecs));
                    var registration = new UaXmlModelRegistration(codec, descriptor);
                    _xmlEncodings.Add(descriptor.XmlEncodingId, registration);
                    _xmlEncodings.Add(descriptor.BinaryEncodingId, registration);
                }
            }
        }
    }

    /// <summary>
    /// 此上下文独占的只读命名空间快照。
    /// </summary>
    public IReadOnlyList<string> NamespaceUris { get; }

    /// <summary>
    /// 此上下文独占的服务器快照，未提供目录时仍可保留svr数值形式。
    /// </summary>
    public IReadOnlyList<string> ServerUris { get; }

    /// <summary>
    /// 查找固定代次的数据类型计划，未知业务身份继续走原样正文保留路径。
    /// </summary>
    internal bool TryGetJsonDataType(UaNodeId dataTypeId, out UaJsonModelRegistration registration)
    {
        registration = default;
        return _jsonDataTypes != null && _jsonDataTypes.TryGetValue(dataTypeId, out registration);
    }

    /// <summary>
    /// 仅按 Binary 编码身份定位业务 codec，不能把同值的数据类型标识当作编码标识。
    /// </summary>
    internal bool TryGetJsonEncoding(UaNodeId encodingId, out UaJsonModelRegistration registration)
    {
        registration = default;
        return _jsonEncodings != null && _jsonEncodings.TryGetValue(encodingId, out registration);
    }

    /// <summary>
    /// 只有显式注册的准确 XML 或 Binary 编码身份参与业务扩展对象转换。
    /// </summary>
    internal bool TryGetXmlEncoding(UaNodeId encodingId, out UaXmlModelRegistration registration)
    {
        registration = default;
        return _xmlEncodings != null && _xmlEncodings.TryGetValue(encodingId, out registration);
    }

    /// <summary>
    /// JSON 与 XML 可共用同一描述器，跨格式相同节点却采用不同布局时在发布上下文前拒绝。
    /// </summary>
    private static void RegisterModelIdentities(Dictionary<UaNodeId, UaTypeDescriptor> identities, UaTypeDescriptor descriptor)
    {
        RegisterModelIdentity(identities, descriptor, descriptor.DataTypeId);
        if (!descriptor.BinaryEncodingId.IsNull) RegisterModelIdentity(identities, descriptor, descriptor.BinaryEncodingId);
        if (!descriptor.XmlEncodingId.IsNull) RegisterModelIdentity(identities, descriptor, descriptor.XmlEncodingId);
    }

    /// <summary>
    /// 同实例允许在两种文本格式各注册一次，不合并来自不同代次的模型。
    /// </summary>
    private static void RegisterModelIdentity(Dictionary<UaNodeId, UaTypeDescriptor> identities, UaTypeDescriptor descriptor, UaNodeId identity)
    {
        if (identities.TryGetValue(identity, out var owner) && !ReferenceEquals(owner, descriptor))
            throw new ArgumentException("Text model registrations contain conflicting identities or generations.");
        identities[identity] = descriptor;
    }

    /// <summary>
    /// 冷路径统一拒绝缺失 URI、重复、跨种类及标准身份冲突，避免同一正文被不同计划解释。
    /// </summary>
    private void RequireModelIdentity(UaNodeId identity, HashSet<UaNodeId> identities)
    {
        if (identity.IsNull || identity.NamespaceIndex >= NamespaceUris.Count || !identities.Add(identity)
            || identity.NamespaceIndex == 0 && identity.Kind == 0
                && (identity.NumericIdentifier <= (uint)UaBuiltInType.DiagnosticInfo
                    || UaJsonProtocolCodec.BinaryEncodingForDataType(identity.NumericIdentifier) != 0
                    || UaProtocolCodec.DataTypeForEncoding(identity.NumericIdentifier) != 0
                    || UaXmlProtocolCodec.DataTypeForXmlEncoding(identity.NumericIdentifier) != 0))
            throw new ArgumentException("A text model identity is missing, duplicated, or conflicts with a standard identity.");
    }

    /// <summary>
    /// 将本地节点格式化为稳定URI或索引文本；非零namespace中的空标识仍明确输出。
    /// </summary>
    public string FormatNodeId(UaNodeId value, bool useNamespaceUris = true)
    {
        if (value.NamespaceIndex >= NamespaceUris.Count)
        {
            throw new ArgumentException("Node namespace index is not present in the text encoding context.", nameof(value));
        }
        var text = !useNamespaceUris || value.NamespaceIndex == 0 ? value.ToString()
            : "nsu=" + EscapeUri(NamespaceUris[value.NamespaceIndex]) + ";" + value.FormatIdentifier();
        ValidateText(text);
        return text;
    }

    /// <summary>
    /// 解析本地nsu或ns身份，未知URI、错误索引或重复前缀不被当成另一节点。
    /// </summary>
    public UaNodeId ParseNodeId(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        UaGuidNodeIdCache guidNodeIds = default;
        return ParseNodeIdText(text.AsSpan(), ref guidNodeIds);
    }

    /// <summary>
    /// 直接消费已解转义的字符缓冲，最终字符串或字节标识仍独占自身存储。
    /// </summary>
    internal UaNodeId ParseNodeIdText(ReadOnlySpan<char> text, ref UaGuidNodeIdCache guidNodeIds)
    {
        ValidateText(text);
        var remaining = text;
        UaNodeId value;
        if (remaining.StartsWith("nsu=", StringComparison.Ordinal))
        {
            var uri = ReadUriPrefix(ref remaining);
            if (!_namespaceIndexes.TryGetValue(uri, out var index))
            {
                throw new FormatException("The namespace URI is not present in the text encoding context.");
            }
            value = UaNodeId.ParseIdentifier(remaining, index, ref guidNodeIds);
        }
        else
        {
            value = UaNodeId.ParseText(text, ref guidNodeIds);
        }
        if (value.NamespaceIndex >= NamespaceUris.Count)
        {
            throw new FormatException("The namespace index is not present in the text encoding context.");
        }
        return value;
    }

    /// <summary>
    /// 格式化远程身份；显式namespace URI优先，未映射的远程服务器保留完整uint索引。
    /// </summary>
    public string FormatExpandedNodeId(UaExpandedNodeId value, bool useNamespaceUris = true)
    {
        var server = value.ServerIndex == 0 ? string.Empty
            : useNamespaceUris && value.ServerIndex < ServerUris.Count
                ? "svu=" + EscapeUri(ServerUris[(int)value.ServerIndex]) + ";"
                : "svr=" + value.ServerIndex.ToString(CultureInfo.InvariantCulture) + ";";
        string node;
        if (value.NamespaceUri != null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value.NamespaceUri);
            ValidateText(value.NamespaceUri);
            node = "nsu=" + EscapeUri(value.NamespaceUri) + ";" + value.NodeId.FormatIdentifier();
        }
        else if (value.NodeId.NamespaceIndex < NamespaceUris.Count)
        {
            node = FormatNodeId(value.NodeId, useNamespaceUris);
        }
        else if (value.ServerIndex != 0)
        {
            node = value.NodeId.ToString();
        }
        else
        {
            throw new ArgumentException("Local namespace index is not present in the text encoding context.", nameof(value));
        }
        var text = server + node;
        ValidateText(text);
        return text;
    }

    /// <summary>
    /// 解析svu或svr前缀；已知namespace URI绑定为本地索引，未知URI以绝对身份保留。
    /// </summary>
    public UaExpandedNodeId ParseExpandedNodeId(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        UaGuidNodeIdCache guidNodeIds = default;
        return ParseExpandedNodeIdText(text.AsSpan(), ref guidNodeIds);
    }

    /// <summary>
    /// 在调用方缓冲有效期间解析服务器与命名空间前缀，保留独立上下文配额与最终载荷所有权。
    /// </summary>
    internal UaExpandedNodeId ParseExpandedNodeIdText(ReadOnlySpan<char> text, ref UaGuidNodeIdCache guidNodeIds)
    {
        ValidateText(text);
        var remaining = text;
        uint server = 0;
        if (remaining.StartsWith("svu=", StringComparison.Ordinal))
        {
            var uri = ReadUriPrefix(ref remaining);
            if (!_serverIndexes.TryGetValue(uri, out server))
            {
                throw new FormatException("The server URI is not present in the text encoding context.");
            }
        }
        else if (remaining.StartsWith("svr=", StringComparison.Ordinal))
        {
            var separator = remaining.IndexOf(';');
            if (separator < 0 || !uint.TryParse(remaining[4..separator], NumberStyles.None, CultureInfo.InvariantCulture, out server))
            {
                throw new FormatException("Invalid ExpandedNodeId server index.");
            }
            remaining = remaining[(separator + 1)..];
        }
        if (remaining.StartsWith("nsu=", StringComparison.Ordinal))
        {
            var uri = ReadUriPrefix(ref remaining);
            return _namespaceIndexes.TryGetValue(uri, out var index)
                ? new UaExpandedNodeId(UaNodeId.ParseIdentifier(remaining, index, ref guidNodeIds), ServerIndex: server)
                : new UaExpandedNodeId(UaNodeId.ParseIdentifier(remaining, 0, ref guidNodeIds), uri, server);
        }
        var node = UaNodeId.ParseText(remaining, ref guidNodeIds);
        if (server == 0 && node.NamespaceIndex >= NamespaceUris.Count)
        {
            throw new FormatException("Local namespace index is not present in the text encoding context.");
        }
        return new UaExpandedNodeId(node, ServerIndex: server);
    }

    /// <summary>
    /// 将可解析的本地绝对身份绑定当前目录，远程身份不能因丢弃服务器归属而变成本地节点。
    /// </summary>
    public UaNodeId ResolveNodeId(UaExpandedNodeId value)
    {
        if (value.ServerIndex != 0)
        {
            throw new ArgumentException("A remote ExpandedNodeId cannot be resolved as a local NodeId.", nameof(value));
        }
        return ParseNodeId(FormatExpandedNodeId(value));
    }

    /// <summary>
    /// 命名空间零的歧义名称添加0:前缀，null与空名称分别保留。
    /// </summary>
    public string? FormatQualifiedName(UaQualifiedName value, bool useNamespaceUris = true)
    {
        if (value.NamespaceIndex >= NamespaceUris.Count || value.NamespaceIndex != 0 && value.Name == null)
        {
            throw new ArgumentException("QualifiedName has an unknown namespace index or a missing qualified name.", nameof(value));
        }
        if (value.Name == null)
        {
            return null;
        }
        string text;
        if (value.NamespaceIndex == 0)
        {
            text = HasNumericPrefix(value.Name) || value.Name.StartsWith("nsu=", StringComparison.Ordinal) && value.Name.Contains(';')
                ? "0:" + value.Name : value.Name;
        }
        else
        {
            text = useNamespaceUris ? "nsu=" + EscapeUri(NamespaceUris[value.NamespaceIndex]) + ";" + value.Name
                : value.NamespaceIndex.ToString(CultureInfo.InvariantCulture) + ":" + value.Name;
        }
        ValidateText(text);
        return text;
    }

    /// <summary>
    /// 解析限定名称；只有ASCII数字冒号前缀表示索引，普通名称中的冒号和分号原样保留。
    /// </summary>
    public UaQualifiedName ParseQualifiedName(string? text)
    {
        if (text == null)
        {
            return default;
        }
        ValidateText(text);
        var remaining = text.AsSpan();
        ushort index = 0;
        if (remaining.StartsWith("nsu=", StringComparison.Ordinal) && remaining.IndexOf(';') >= 0)
        {
            var uri = ReadUriPrefix(ref remaining);
            if (!_namespaceIndexes.TryGetValue(uri, out index))
            {
                throw new FormatException("QualifiedName namespace URI is not present in the text encoding context.");
            }
        }
        else if (HasNumericPrefix(remaining))
        {
            var separator = remaining.IndexOf(':');
            if (!ushort.TryParse(remaining[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out index))
            {
                throw new FormatException("Invalid QualifiedName namespace index.");
            }
            remaining = remaining[(separator + 1)..];
        }
        if (index >= NamespaceUris.Count)
        {
            throw new FormatException("QualifiedName namespace index is not present in the text encoding context.");
        }
        return new UaQualifiedName(index, remaining.Length == text.Length ? text : remaining.ToString());
    }

    /// <summary>
    /// 判断名称是否会被解析为数值namespace前缀，Unicode数字与其它冒号名称不改变含义。
    /// </summary>
    private static bool HasNumericPrefix(ReadOnlySpan<char> text)
    {
        var index = 0;
        while (index < text.Length && text[index] is >= '0' and <= '9')
        {
            index++;
        }
        return index > 0 && index < text.Length && text[index] == ':';
    }

    /// <summary>
    /// 前缀长度由nsu/svu语法固定，分号必须存在，URI解码仅执行一次。
    /// </summary>
    private static string ReadUriPrefix(ref ReadOnlySpan<char> text)
    {
        var separator = text.IndexOf(';');
        if (separator < 4)
        {
            throw new FormatException("Invalid URI prefix in a UA text identity.");
        }
        var uri = UnescapeUri(text[4..separator]);
        if (string.IsNullOrWhiteSpace(uri))
        {
            throw new FormatException("A UA text identity URI cannot be empty.");
        }
        text = text[(separator + 1)..];
        return uri;
    }

    /// <summary>
    /// 输出只转义协议分隔符及百分号，不通过System.Uri规范化命名空间身份。
    /// </summary>
    private static string EscapeUri(string uri)
    {
        var count = 0;
        foreach (var character in uri)
        {
            if (character is '%' or ';')
            {
                count++;
            }
        }
        if (count == 0)
        {
            return uri;
        }
        return string.Create(checked(uri.Length + count * 2), uri, static (target, source) =>
        {
            var index = 0;
            foreach (var character in source)
            {
                if (character is '%' or ';')
                {
                    target[index++] = '%';
                    target[index++] = character == '%' ? '2' : '3';
                    target[index++] = character == '%' ? '5' : 'B';
                }
                else
                {
                    target[index++] = character;
                }
            }
        });
    }

    /// <summary>
    /// 连续percent字节按严格UTF-8解码，错误字节、截断及重复解码都不能改变URI身份。
    /// </summary>
    private static string UnescapeUri(ReadOnlySpan<char> text)
    {
        var marker = text.IndexOf('%');
        if (marker < 0)
        {
            return text.ToString();
        }
        var result = new StringBuilder(text.Length);
        Span<byte> scratch = stackalloc byte[256];
        var position = 0;
        while (position < text.Length)
        {
            marker = text[position..].IndexOf('%');
            if (marker < 0)
            {
                result.Append(text[position..]);
                break;
            }
            result.Append(text.Slice(position, marker));
            position += marker;
            var end = position;
            while (end < text.Length && text[end] == '%')
            {
                if (text.Length - end < 3)
                {
                    throw new FormatException("Truncated URI percent escape.");
                }
                end += 3;
            }
            var count = (end - position) / 3;
            Span<byte> bytes = count <= scratch.Length ? scratch[..count] : new byte[count];
            for (var index = 0; index < count; index++)
            {
                if (!byte.TryParse(text.Slice(position + index * 3 + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out bytes[index]))
                {
                    throw new FormatException("Invalid URI percent escape.");
                }
            }
            try
            {
                result.Append(StrictUtf8.GetString(bytes));
            }
            catch (DecoderFallbackException exception)
            {
                throw new FormatException("URI percent escapes are not valid UTF-8.", exception);
            }
            position = end;
        }
        return result.ToString();
    }

    /// <summary>
    /// 对输入和输出统一限制UTF-8字节数，孤立代理项不能作为一个有效文本身份继续传播。
    /// </summary>
    private void ValidateText(ReadOnlySpan<char> text)
    {
        int bytes;
        try
        {
            bytes = StrictUtf8.GetByteCount(text);
        }
        catch (EncoderFallbackException exception)
        {
            throw new FormatException("A UA text identity contains invalid Unicode.", exception);
        }
        if (bytes > _limits.MaxByteStringLength)
        {
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "UA text identity exceeds the UTF-8 byte quota.");
        }
    }
}

/// <summary>
/// 上下文独占的业务分派项，同时固定 codec 与描述器身份，目录替换不能静默改变正文布局。
/// </summary>
internal readonly record struct UaJsonModelRegistration(IUaJsonModelCodec Codec, UaTypeDescriptor Descriptor);
