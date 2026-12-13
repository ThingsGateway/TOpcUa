using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;

using TOpcUa.Protocol;

using TouchSocket.Core;

namespace TOpcUa;

/// <summary>
/// 流式读取 Part 6 XML，所有返回值独立于借用输入；元素、数组和正文转换共用累计分配预算。
/// </summary>
public sealed class UaXmlReader : IDisposable
{
    /// <summary>
    /// 常见数值及其符号、边界空白可在同一小型字符租约内解析。
    /// </summary>
    private const int ScalarCharacterCapacity = 64;

    /// <summary>
    /// 无符号整数沿 XML 转换器的规则只接受首尾空白，不接受正负号前缀。
    /// </summary>
    private const NumberStyles UnsignedIntegerStyle = NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;

    /// <summary>
    /// 小数组复用暂存空间，大数组使用独占存储，避免池长期保留大对象数组。
    /// </summary>
    private const int MaximumPooledArrayBytes = 64 * 1024;

    /// <summary>
    /// 共享数组池的最小桶为十六项，较宽元素也必须在申请前满足字节上限。
    /// </summary>
    private const int MinimumPooledArrayLength = 16;

    /// <summary>
    /// 标准目录可跨无业务模型的同步读取共用。
    /// </summary>
    private static readonly UaTextEncodingContext StandardContext = new(new[] { UaBinarySchema.UaNamespaceUri });

    /// <summary>
    /// 只负责 XML 词法的读取器，不使用 XmlSerializer 或动态类型构造。
    /// </summary>
    private readonly XmlReader _reader;

    /// <summary>首次读取内联正文时建立有界视图，复用原词法器和消息绝对深度。</summary>
    private UaXmlBodyReader? _bodyReader;

    /// <summary>
    /// 自闭合元素已被词法器越过，仍保留作用域防止把外层兄弟误读成其子元素。
    /// </summary>
    private readonly List<UaXmlScope> _scopes = new();

    /// <summary>
    /// 模型、字符串、数组增长和最终副本共同扣减，不随嵌套重置。
    /// </summary>
    private long _remaining;

    /// <summary>
    /// 同一消息的数值复用字符租约，解析结果不持有该缓冲，读取器退场时清空归还。
    /// </summary>
    private char[]? _scalarCharacters;

    /// <summary>
    /// 只在当前读取器生命周期借用输入数组，非数组 Memory 在预算内取得本地副本。
    /// </summary>
    public UaXmlReader(ReadOnlyMemory<byte> input, UaTextEncodingContext? context = null, UaEncodingLimits? limits = null)
    {
        Context = context ?? StandardContext;
        Limits = limits ?? UaEncodingLimits.Default;
        _remaining = Limits.MaxMessageLength;
        if (input.Length == 0 || input.Length > Limits.MaxMessageLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML input is empty or exceeds its byte limit.");
        if (!MemoryMarshal.TryGetArray(input, out var segment))
        {
            ClaimAllocation(input.Length + 24L);
            segment = new ArraySegment<byte>(input.ToArray());
        }
        var stream = new MemoryStream(segment.Array!, segment.Offset, segment.Count, false);
        _reader = XmlReader.Create(stream, UaXmlSyntaxValidator.Settings(Limits));
    }

    /// <summary>
    /// 当前消息所有身份固定使用同一 URI 目录。
    /// </summary>
    public UaTextEncodingContext Context { get; }

    /// <summary>
    /// 不可变的消息、文本、数组和真实元素深度限制。
    /// </summary>
    public UaEncodingLimits Limits { get; }

    /// <summary>
    /// 当前作用域尚有子元素时才允许字段读取，空包装不能消费外层兄弟。
    /// </summary>
    public bool HasElement
    {
        get
        {
            if (_scopes.Count != 0 && _scopes[^1].Empty) return false;
            MoveToContent();
            if (_reader.NodeType == XmlNodeType.Element) return true;
            if (_scopes.Count == 0 && _reader.EOF || _scopes.Count != 0 && _reader.NodeType == XmlNodeType.EndElement
                && _reader.Depth == _scopes[^1].Depth) return false;
            throw Error("Unexpected XML content in a structured value.");
        }
    }

    /// <summary>
    /// 当前元素本地名称仅用于静态分派，不去掉命名空间后推测业务身份。
    /// </summary>
    public string ElementName { get { MoveToContent(); return _reader.LocalName; } }

    /// <summary>
    /// 根与字段身份同时比较 XML 命名空间及本地名称。
    /// </summary>
    public string NamespaceUri { get { MoveToContent(); return _reader.NamespaceURI; } }

    /// <summary>
    /// 比较当前字段的完整 XML 名称，前缀变化不改变身份。
    /// </summary>
    public bool HasName(string name, string namespaceUri = UaXmlNames.TypesNamespace) =>
        HasElement && _reader.LocalName == name && _reader.NamespaceURI == namespaceUri;

    /// <summary>
    /// 进入一个准确元素，返回非 nil 状态；无论是否为空，调用方都必须对应结束作用域。
    /// </summary>
    public bool StartElement(string name, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        if (!HasName(name, namespaceUri)) throw Error("The XML element does not match its expected qualified name.");
        var nil = _reader.AttributeCount == 0 ? null : _reader.GetAttribute("nil", UaXmlNames.SchemaInstanceNamespace);
        bool isNull;
        try { isNull = nil != null && XmlConvert.ToBoolean(nil); }
        catch (FormatException exception) { throw Error("The XML nil attribute is invalid.", exception); }
        if (_scopes.Count == _scopes.Capacity)
        {
            var capacity = _scopes.Capacity == 0 ? 4 : checked(_scopes.Capacity * 2);
            ClaimAllocation(24L + capacity * Unsafe.SizeOf<UaXmlScope>());
            _scopes.Capacity = capacity;
        }
        _scopes.Add(new UaXmlScope(_reader.IsEmptyElement, _reader.Depth));
        MoveNext();
        if (isNull && !_scopes[^1].Empty)
        {
            MoveToContent();
            if (_reader.NodeType != XmlNodeType.EndElement || _reader.Depth != _scopes[^1].Depth)
                throw Error("A nil XML element cannot contain a value.");
        }
        return !isNull;
    }

    /// <summary>
    /// 结束准确外层，不以 Skip 吞掉遗漏字段或额外正文。
    /// </summary>
    public void EndElement()
    {
        if (_scopes.Count == 0) throw new InvalidOperationException("There is no open XML element.");
        var scope = _scopes[^1];
        if (!scope.Empty)
        {
            MoveToContent();
            if (_reader.NodeType != XmlNodeType.EndElement || _reader.Depth != scope.Depth)
                throw Error("The XML element has unconsumed or missing content.");
            MoveNext();
        }
        _scopes.RemoveAt(_scopes.Count - 1);
    }

    /// <summary>
    /// 未知字段按真实词法深度逐节点跳过，不能绕过 DTD 和深度限制。
    /// </summary>
    public void SkipElement()
    {
        if (!HasElement) throw Error("There is no XML element to skip.");
        var depth = _reader.Depth;
        if (_reader.IsEmptyElement) { MoveNext(); return; }
        do { MoveNext(); } while (!_reader.EOF && !(_reader.NodeType == XmlNodeType.EndElement && _reader.Depth == depth));
        if (_reader.EOF) throw Error("The skipped XML element is incomplete.");
        MoveNext();
    }

    /// <summary>
    /// 仅允许一个完整根元素，尾随第二文档、文本或未闭合作用域均拒绝。
    /// </summary>
    public void EnsureEnd()
    {
        MoveToContent();
        if (_scopes.Count != 0 || !_reader.EOF) throw Error("The XML input contains trailing or incomplete content.");
    }

    /// <summary>
    /// 生成模型在实际分配前登记成本，数组增长和最终独占副本不能重复取得新预算。
    /// </summary>
    public void ClaimAllocation(long bytes)
    {
        if (bytes < 0 || bytes > _remaining)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML decoding allocation budget is exhausted.");
        _remaining -= bytes;
    }

    /// <summary>
    /// 已知字段不能重复覆盖早先值，生成器按字段编号选择位掩码。
    /// </summary>
    public static void MarkField(ref ulong seen, int index)
    {
        var mask = 1UL << index;
        if ((seen & mask) != 0) throw Error("A known XML field is duplicated.");
        seen |= mask;
    }

    /// <summary>
    /// 词法移动的所有元素都检查物理深度，XML 解析失败统一转换为协议状态。
    /// </summary>
    private void MoveNext()
    {
        try { _reader.Read(); CheckDepth(); }
        catch (XmlException exception) { throw Error("The XML input is not well formed.", exception); }
    }

    /// <summary>
    /// 仅跳过 XML 结构空白和注释，字符串内部空白由专用读取路径保留。
    /// </summary>
    private void MoveToContent()
    {
        try { _reader.MoveToContent(); CheckDepth(); }
        catch (XmlException exception) { throw Error("The XML input is not well formed.", exception); }
    }

    /// <summary>
    /// 文本节点处于其所属元素内部，不额外多算一层。
    /// </summary>
    private void CheckDepth()
    {
        if ((long)_reader.Depth + (_reader.NodeType == XmlNodeType.Element ? 1 : 0) > Limits.MaxDepth)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML nesting limit is exceeded.");
    }

    /// <summary>
    /// 读取字符内容并区分 nil 与空，CDATA 分片和实体还原后的文本共用 UTF-8 与累计预算。
    /// </summary>
    private string? ReadText(string name, string namespaceUri)
    {
        var nonNull = StartElement(name, namespaceUri);
        if (!nonNull) { EndElement(); return null; }
        string? first = null;
        StringBuilder? joined = null;
        long bytes = 0;
        while (!_scopes[^1].Empty && _reader.NodeType != XmlNodeType.EndElement)
        {
            if (_reader.NodeType is not (XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace))
                throw Error("The XML scalar contains nested or invalid content.");
            var part = _reader.Value;
            bytes += UaXmlSyntaxValidator.Utf8.GetByteCount(part);
            if (bytes > Limits.MaxByteStringLength)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML string exceeds its byte limit.");
            ClaimAllocation(24L + part.Length * 2L);
            if (first == null) first = part;
            else
            {
                if (joined == null)
                {
                    ClaimAllocation(48L + first.Length * 2L);
                    joined = new StringBuilder(first);
                }
                ClaimAllocation(24L + (joined.Length + part.Length) * 2L);
                joined.Append(part);
            }
            MoveNext();
        }
        EndElement();
        if (joined == null) return first ?? string.Empty;
        ClaimAllocation(24L + joined.Length * 2L);
        return joined.ToString();
    }

    /// <summary>
    /// 数值字段借用读取器的字符缓冲，片段与合并长度按原文本语义共同扣减配额。
    /// </summary>
    private ReadOnlySpan<char> ReadScalarCharacters(string name, string namespaceUri)
    {
        var present = StartElement(name, namespaceUri);
        if (!present) { EndElement(); return ReadOnlySpan<char>.Empty; }
        var length = 0;
        var parts = 0;
        var firstLength = 0;
        long bytes = 0;
        try
        {
            while (!_scopes[^1].Empty && _reader.NodeType != XmlNodeType.EndElement)
            {
                if (_reader.NodeType is not (XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace))
                    throw Error("The XML scalar contains nested or invalid content.");
                ClaimAllocation(24);
                var partStart = length;
                var characters = _scalarCharacters ??= ArrayPool<char>.Shared.Rent(ScalarCharacterCapacity);
                while (true)
                {
                    if (characters.Length - length < 2)
                    {
                        var capacity = (int)Math.Min((long)characters.Length * 2, Array.MaxLength);
                        if (capacity == characters.Length)
                            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML scalar exceeds its character capacity.");
                        var expanded = ArrayPool<char>.Shared.Rent(capacity);
                        characters.AsSpan(0, length).CopyTo(expanded);
                        _scalarCharacters = expanded;
                        ArrayPool<char>.Shared.Return(characters, clearArray: true);
                        characters = expanded;
                    }
                    var read = _reader.ReadValueChunk(characters, length, characters.Length - length);
                    if (read == 0) break;
                    bytes += UaXmlSyntaxValidator.Utf8.GetByteCount(characters.AsSpan(length, read));
                    if (bytes > Limits.MaxByteStringLength)
                        throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML string exceeds its byte limit.");
                    ClaimAllocation(2L * read);
                    length += read;
                }
                if (parts == 0) firstLength = length - partStart;
                else
                {
                    if (parts == 1) ClaimAllocation(48L + firstLength * 2L);
                    ClaimAllocation(24L + length * 2L);
                }
                parts++;
                MoveNext();
            }
            EndElement();
            if (parts > 1) ClaimAllocation(24L + length * 2L);
            return _scalarCharacters.AsSpan(0, length);
        }
        catch (XmlException exception) { throw Error("The XML input is not well formed.", exception); }
    }

    /// <summary>
    /// 整数直接解析连续字符视图，准确宽度、符号和空白规则由标准解析器校验。
    /// </summary>
    private T ReadInteger<T>(string name, string namespaceUri, NumberStyles style = NumberStyles.Integer) where T : IBinaryInteger<T>
    {
        var value = ReadScalarCharacters(name, namespaceUri);
        if (value.IsEmpty) return T.Zero;
        try { return T.Parse(value, style, CultureInfo.InvariantCulture); }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException)
        { throw Error("The XML scalar has invalid lexical content or exceeds its declared width.", exception); }
    }

    /// <summary>
    /// 浮点解析保留 XML 无穷标记、负零及各精度原有空白规则，结果不持有字符租约。
    /// </summary>
    private T ReadFloatingPoint<T>(string name, string namespaceUri, NumberStyles style) where T : IFloatingPointIeee754<T>
    {
        var value = ReadScalarCharacters(name, namespaceUri);
        if (value.IsEmpty) return T.Zero;
        value = value.Trim(" \t\r\n");
        if (value.SequenceEqual("INF")) return T.PositiveInfinity;
        if (value.SequenceEqual("-INF")) return T.NegativeInfinity;
        try
        {
            var result = T.Parse(value, style, CultureInfo.InvariantCulture);
            return result == T.Zero && value[0] == '-' ? T.NegativeZero : result;
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException)
        { throw Error("The XML scalar has invalid lexical content or exceeds its declared width.", exception); }
    }

    /// <summary>
    /// 布尔仅接受 XML Schema 的 true/false/1/0。
    /// </summary>
    public bool ReadBoolean(string name, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        var value = ReadScalarCharacters(name, namespaceUri);
        if (value.IsEmpty) return false;
        return value.Trim(" \t\r\n") switch
        {
            "true" or "1" => true,
            "false" or "0" => false,
            _ => throw Error("The XML scalar has invalid lexical content or exceeds its declared width.",
                new FormatException("The XML Boolean value is invalid."))
        };
    }

    /// <summary>
    /// 有符号八位值按声明范围解析。
    /// </summary>
    public sbyte ReadSByte(string name, string namespaceUri = UaXmlNames.TypesNamespace) => ReadInteger<sbyte>(name, namespaceUri);

    /// <summary>
    /// 无符号八位值拒绝负数与超界输入。
    /// </summary>
    public byte ReadByte(string name, string namespaceUri = UaXmlNames.TypesNamespace) => ReadInteger<byte>(name, namespaceUri, UnsignedIntegerStyle);

    /// <summary>
    /// 有符号十六位值不经过更宽浮点中间表示。
    /// </summary>
    public short ReadInt16(string name, string namespaceUri = UaXmlNames.TypesNamespace) => ReadInteger<short>(name, namespaceUri);

    /// <summary>
    /// 无符号十六位值保留最大边界。
    /// </summary>
    public ushort ReadUInt16(string name, string namespaceUri = UaXmlNames.TypesNamespace) => ReadInteger<ushort>(name, namespaceUri, UnsignedIntegerStyle);

    /// <summary>
    /// 有符号三十二位值使用准确整数词法。
    /// </summary>
    public int ReadInt32(string name, string namespaceUri = UaXmlNames.TypesNamespace) => ReadInteger<int>(name, namespaceUri);

    /// <summary>
    /// 无符号三十二位值不发生带符号窄化。
    /// </summary>
    public uint ReadUInt32(string name, string namespaceUri = UaXmlNames.TypesNamespace) => ReadInteger<uint>(name, namespaceUri, UnsignedIntegerStyle);

    /// <summary>
    /// 有符号六十四位边界直接恢复为 long。
    /// </summary>
    public long ReadInt64(string name, string namespaceUri = UaXmlNames.TypesNamespace) => ReadInteger<long>(name, namespaceUri);

    /// <summary>
    /// 无符号六十四位最高位与最大值均不经过 double。
    /// </summary>
    public ulong ReadUInt64(string name, string namespaceUri = UaXmlNames.TypesNamespace) => ReadInteger<ulong>(name, namespaceUri, UnsignedIntegerStyle);

    /// <summary>
    /// 单精度使用 XML Schema 特殊值和可往返词法。
    /// </summary>
    public float ReadFloat(string name, string namespaceUri = UaXmlNames.TypesNamespace) =>
        ReadFloatingPoint<float>(name, namespaceUri, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent);

    /// <summary>
    /// 双精度保留 INF、-INF、NaN 与负零。
    /// </summary>
    public double ReadDouble(string name, string namespaceUri = UaXmlNames.TypesNamespace) =>
        ReadFloatingPoint<double>(name, namespaceUri, NumberStyles.Float);

    /// <summary>
    /// 字符串 null、空及内部空白按 XML 字符内容分别恢复。
    /// </summary>
    public string? ReadString(string name, string namespaceUri = UaXmlNames.TypesNamespace) => ReadText(name, namespaceUri);

    /// <summary>
    /// 日期恢复 UTC，百纳秒精度不依赖当前文化和本地时区。
    /// </summary>
    public DateTime ReadDateTime(string name, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        var text = ReadText(name, namespaceUri);
        if (string.IsNullOrEmpty(text)) return DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        try { return XmlConvert.ToDateTime(text, XmlDateTimeSerializationMode.Utc); }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException)
        { throw Error("The XML scalar has invalid lexical content or exceeds its declared width.", exception); }
    }

    /// <summary>
    /// Guid 只消费标准 String 子字段，重复或多余内容不会被吞掉。
    /// </summary>
    public Guid ReadGuid(string name, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        var present = StartElement(name, namespaceUri);
        Guid result = default;
        if (present && HasName("String"))
        {
            var text = ReadString("String");
            if (!string.IsNullOrEmpty(text) && !Guid.TryParseExact(text, "D", out result)) throw Error("The XML Guid is invalid.");
        }
        EndElement();
        return result;
    }

    /// <summary>
    /// Base64 分块读取并直接解码到独占临时缓冲，最终结果不保留词法字符串或池化数组。
    /// </summary>
    public byte[]? ReadByteString(string name, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        var present = StartElement(name, namespaceUri);
        if (!present) { EndElement(); return null; }
        char[]? characters = null;
        ByteBlock? output = null;
        var pending = 0;
        var padding = 0;
        try
        {
            while (!_scopes[^1].Empty && _reader.NodeType != XmlNodeType.EndElement)
            {
                if (_reader.NodeType is not (XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace))
                    throw Error("The XML scalar contains nested or invalid content.");
                characters ??= ArrayPool<char>.Shared.Rent(1024);
                ClaimAllocation(24);
                int read;
                while ((read = _reader.ReadValueChunk(characters, pending, characters.Length - pending)) != 0)
                {
                    ClaimAllocation(2L * read);
                    var length = pending;
                    for (var index = pending; index < pending + read; index++)
                    {
                        var character = characters[index];
                        if (character is ' ' or '\t' or '\r' or '\n') continue;
                        if (character == '=')
                        {
                            if (++padding > 2) throw Error("The XML base64 padding is invalid.");
                        }
                        else if (padding != 0) throw Error("The XML base64 padding is invalid.");
                        characters[length++] = character;
                    }
                    var complete = length & ~3;
                    if (complete != 0)
                    {
                        var decodedLength = complete / 4 * 3 - (complete == length ? padding : 0);
                        if (decodedLength > Limits.MaxByteStringLength - (output?.Length ?? 0))
                            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML byte string exceeds its limit.");
                        output ??= UaMessageEncoding.RentEncodingBuffer();
                        if (!Convert.TryFromBase64Chars(characters.AsSpan(0, complete), output.GetSpan(decodedLength), out var written))
                            throw Error("The XML byte string is not valid base64.");
                        output.Advance(written);
                    }
                    pending = length - complete;
                    characters.AsSpan(complete, pending).CopyTo(characters);
                }
                MoveNext();
            }
            EndElement();
            if (pending != 0) throw Error("The XML base64 length is invalid.");
            ClaimAllocation(24L + (output?.Length ?? 0));
            return output == null ? Array.Empty<byte>() : output.Span.ToArray();
        }
        catch (XmlException exception) { throw Error("The XML input is not well formed.", exception); }
        finally
        {
            if (characters != null) ArrayPool<char>.Shared.Return(characters, clearArray: true);
            UaMessageEncoding.ReturnEncodingBuffer(output);
        }
    }

    /// <summary>
    /// 返回一个完整子元素，单字段内第二根或文本明确拒绝。
    /// </summary>
    public string? ReadXmlElement(string name, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        var present = StartElement(name, namespaceUri);
        string? value = null;
        if (present && HasElement)
        {
            value = ReadRawElement();
            if (UaXmlSyntaxValidator.Utf8.GetByteCount(value) > Limits.MaxByteStringLength)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML element exceeds its byte limit.");
        }
        EndElement();
        return value;
    }

    /// <summary>
    /// 未知正文不做类型猜测，在原词法器复制过程中检查全部真实深度并登记独占字符串成本。
    /// </summary>
    private string ReadRawElement()
    {
        if (!HasElement) throw Error("An XML body must contain an element.");
        string value;
        try { value = (_bodyReader ??= new UaXmlBodyReader(_reader, Limits.MaxDepth)).ReadOuterXml(); }
        catch (XmlException exception) { throw Error("The XML body is not well formed.", exception); }
        ClaimAllocation(24L + value.Length * 2L);
        if (UaXmlSyntaxValidator.Utf8.GetByteCount(value) > Limits.MaxMessageLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML body exceeds its byte limit.");
        CheckDepth();
        return value;
    }

    /// <summary>
    /// 标识只接受一个 Identifier 子字段，缺失或 nil 保留 null NodeId。
    /// </summary>
    public UaNodeId ReadNodeId(string name, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        var present = StartElement(name, namespaceUri);
        var value = present && HasName("Identifier") ? ReadString("Identifier") : null;
        EndElement();
        try
        {
            return string.IsNullOrEmpty(value) ? default : Context.ParseNodeId(value);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or OverflowException)
        {
            throw Error("The XML node identity is invalid.", exception);
        }
    }

    /// <summary>
    /// 绝对 URI、服务器及本地索引沿当前身份目录解析，不改写未知身份。
    /// </summary>
    public UaExpandedNodeId ReadExpandedNodeId(string name, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        var present = StartElement(name, namespaceUri);
        var value = present && HasName("Identifier") ? ReadString("Identifier") : null;
        EndElement();
        try
        {
            return string.IsNullOrEmpty(value) ? default : Context.ParseExpandedNodeId(value);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or OverflowException)
        {
            throw Error("The XML expanded identity is invalid.", exception);
        }
    }

    /// <summary>
    /// 状态完整位来自 Code 子字段，空包装恢复 Good。
    /// </summary>
    public uint ReadStatusCode(string name, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        var present = StartElement(name, namespaceUri);
        var value = present && HasName("Code") ? ReadUInt32("Code") : UaStatusCodes.Good;
        EndElement();
        return value;
    }

    /// <summary>
    /// 限定名两个字段独立恢复，已知字段重复拒绝，未知字段保持可扩展性。
    /// </summary>
    public UaQualifiedName ReadQualifiedName(string name, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        var present = StartElement(name, namespaceUri);
        ushort index = 0;
        string? value = null;
        ulong seen = 0;
        while (present && HasElement)
        {
            if (HasName("NamespaceIndex")) { MarkField(ref seen, 0); index = ReadUInt16("NamespaceIndex"); }
            else if (HasName("Name")) { MarkField(ref seen, 1); value = ReadString("Name"); }
            else SkipElement();
        }
        EndElement();
        return new UaQualifiedName(index, value);
    }

    /// <summary>
    /// 本地化文本分别保存语言和文本的 null/空状态，不做区域化转换。
    /// </summary>
    public UaLocalizedText ReadLocalizedText(string name, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        var present = StartElement(name, namespaceUri);
        string? locale = null, text = null;
        ulong seen = 0;
        while (present && HasElement)
        {
            if (HasName("Locale")) { MarkField(ref seen, 0); locale = ReadString("Locale"); }
            else if (HasName("Text")) { MarkField(ref seen, 1); text = ReadString("Text"); }
            else SkipElement();
        }
        EndElement();
        return new UaLocalizedText(text, locale);
    }

    /// <summary>
    /// 枚举符号仅为提示，最后一个下划线后的完整数值由生成的准确存储宽度验证。
    /// </summary>
    public string ReadEnumeration(string name, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        var text = ReadText(name, namespaceUri);
        if (string.IsNullOrEmpty(text)) return "0";
        var separator = text.LastIndexOf('_');
        return separator < 0 ? text : text[(separator + 1)..];
    }

    /// <summary>
    /// 数组采用静态元素读取委托，目标数组的增长、最终副本及最大元素数均在物化前受限。
    /// </summary>
    public T[]? ReadArray<T>(string name, Func<UaXmlReader, T> readElement, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        var present = StartElement(name, namespaceUri);
        var value = present ? ReadArrayContents(readElement) : null;
        EndElement();
        return value;
    }

    /// <summary>
    /// 命名矩阵按明确元素类型读取，维度、实际元素数及固定秩共用外层读取器的配额和独占存储。
    /// </summary>
    public UaMatrix? ReadMatrix<T>(string name, int rank, Func<UaXmlReader, T> readElement,
        string namespaceUri = UaXmlNames.TypesNamespace)
    {
        var present = StartElement(name, namespaceUri);
        if (!present) { EndElement(); return null; }
        var dimensions = ReadArray("Dimensions", static reader => reader.ReadInt32("Int32"));
        var items = ReadArray("Elements", readElement);
        EndElement();
        if (dimensions == null || items == null || dimensions.Length != rank)
            throw Error("The XML matrix dimensions or elements are missing or have an incorrect rank.");
        ClaimAllocation(56L + dimensions.Length * 4L);
        UaMatrix matrix;
        try { matrix = new UaMatrix(items, dimensions); }
        catch (ArgumentException exception) { throw Error("The XML matrix dimensions do not match its elements.", exception); }
        if (matrix.ShapeLength > Limits.MaxArrayLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML matrix dimensions exceed their element limit.");
        return matrix;
    }

    /// <summary>
    /// 数组和矩阵共用有界暂存空间；配额沿用逻辑扩容曲线，交付的数组始终独占。
    /// </summary>
    internal T[] ReadArrayContents<T>(Func<UaXmlReader, T> readElement)
    {
        ArgumentNullException.ThrowIfNull(readElement);
        if (!HasElement) return Array.Empty<T>();
        ClaimAllocation(32);
        T[]? values = null;
        var pooled = false;
        var count = 0;
        var capacity = 0;
        var itemSize = Unsafe.SizeOf<T>();
        var maximumPooledLength = MaximumPooledArrayBytes / itemSize;
        maximumPooledLength = maximumPooledLength < MinimumPooledArrayLength ? 0
            : 1 << BitOperations.Log2((uint)maximumPooledLength);
        try
        {
            while (HasElement)
            {
                if (count >= Limits.MaxArrayLength)
                    throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML array exceeds its element limit.");
                if (count == capacity)
                {
                    capacity = Math.Min(Limits.MaxArrayLength, capacity == 0 ? 4 : (int)Math.Min((long)capacity * 2, int.MaxValue));
                    ClaimAllocation(24L + (long)capacity * itemSize);
                    if (values == null || capacity > values.Length)
                    {
                        var rent = capacity <= maximumPooledLength;
                        var expanded = rent ? ArrayPool<T>.Shared.Rent(capacity) : new T[capacity];
                        if (values != null)
                        {
                            values.AsSpan(0, count).CopyTo(expanded);
                            if (pooled) ArrayPool<T>.Shared.Return(values, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
                        }
                        values = expanded;
                        pooled = rent;
                    }
                }
                values![count++] = readElement(this);
            }
            ClaimAllocation(24L + (long)count * itemSize);
            return !pooled && count == values!.Length ? values : values.AsSpan(0, count).ToArray();
        }
        finally
        {
            if (pooled) ArrayPool<T>.Shared.Return(values!, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
        }
    }

    /// <summary>
    /// Variant 的 Value 子元素必须携带准确内置类型，空 Value 与 nil 均恢复空 Variant。
    /// </summary>
    public UaVariant ReadVariant(string name, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        var present = StartElement(name, namespaceUri);
        UaVariant value = default;
        if (present && HasName("Value"))
        {
            var nonNull = StartElement("Value");
            if (nonNull && HasElement) value = HasName("Matrix") ? ReadMatrix() : UaXmlVariantCodec.Read(this);
            EndElement();
        }
        EndElement();
        return value;
    }

    /// <summary>
    /// 矩阵维度必须为正且乘积精确等于展平元素数，混合类型元素不能被宽松读取吞掉。
    /// </summary>
    private UaVariant ReadMatrix()
    {
        if (!StartElement("Matrix")) throw Error("An XML matrix cannot be nil inside a Variant.");
        var dimensions = ReadArray("Dimensions", static reader => reader.ReadInt32("Int32"));
        if (!StartElement("Elements") || !HasElement) throw Error("An XML matrix requires nonempty elements.");
        var value = UaXmlVariantCodec.ReadArrayContents(this, ElementName);
        EndElement();
        EndElement();
        value = value with { Dimensions = dimensions };
        UaBinaryWriter.ValidateDimensions(value);
        return value;
    }

    /// <summary>
    /// 数据值按存在字段恢复，皮秒按标准饱和并要求依附各自时标。
    /// </summary>
    public UaDataValue ReadDataValue(string name, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        var present = StartElement(name, namespaceUri);
        UaVariant? value = null;
        uint code = UaStatusCodes.Good;
        DateTime? source = null, server = null;
        ushort sourcePico = 0, serverPico = 0;
        ulong seen = 0;
        while (present && HasElement)
        {
            if (HasName("Value")) { MarkField(ref seen, 0); value = ReadVariant("Value"); }
            else if (HasName("StatusCode")) { MarkField(ref seen, 1); code = ReadStatusCode("StatusCode"); }
            else if (HasName("SourceTimestamp")) { MarkField(ref seen, 2); source = ReadDateTime("SourceTimestamp"); }
            else if (HasName("SourcePicoseconds")) { MarkField(ref seen, 3); sourcePico = Math.Min(ReadUInt16("SourcePicoseconds"), UaDataValue.MaximumPicoseconds); }
            else if (HasName("ServerTimestamp")) { MarkField(ref seen, 4); server = ReadDateTime("ServerTimestamp"); }
            else if (HasName("ServerPicoseconds")) { MarkField(ref seen, 5); serverPico = Math.Min(ReadUInt16("ServerPicoseconds"), UaDataValue.MaximumPicoseconds); }
            else SkipElement();
        }
        EndElement();
        if (source == null && sourcePico != 0 || server == null && serverPico != 0) throw Error("XML picoseconds require their timestamp.");
        return new UaDataValue(value, code, source, server, sourcePico, serverPico);
    }

    /// <summary>
    /// 缺失诊断索引保持 null，显式零单独保存，内层诊断使用相同深度和累计预算。
    /// </summary>
    public UaDiagnosticInfo? ReadDiagnosticInfo(string name, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        var present = StartElement(name, namespaceUri);
        if (!present) { EndElement(); return null; }
        int? symbolic = null, uri = null, locale = null, text = null;
        string? additional = null;
        uint? code = null;
        UaDiagnosticInfo? inner = null;
        ulong seen = 0;
        while (HasElement)
        {
            if (HasName("SymbolicId")) { MarkField(ref seen, 0); symbolic = ReadInt32("SymbolicId"); }
            else if (HasName("NamespaceUri")) { MarkField(ref seen, 1); uri = ReadInt32("NamespaceUri"); }
            else if (HasName("Locale")) { MarkField(ref seen, 2); locale = ReadInt32("Locale"); }
            else if (HasName("LocalizedText")) { MarkField(ref seen, 3); text = ReadInt32("LocalizedText"); }
            else if (HasName("AdditionalInfo")) { MarkField(ref seen, 4); additional = ReadString("AdditionalInfo"); }
            else if (HasName("InnerStatusCode")) { MarkField(ref seen, 5); code = ReadStatusCode("InnerStatusCode"); }
            else if (HasName("InnerDiagnosticInfo")) { MarkField(ref seen, 6); inner = ReadDiagnosticInfo("InnerDiagnosticInfo"); }
            else SkipElement();
        }
        EndElement();
        ClaimAllocation(80);
        return new UaDiagnosticInfo
        {
            SymbolicId = symbolic,
            NamespaceUri = uri,
            Locale = locale,
            LocalizedText = text,
            AdditionalInfo = additional,
            InnerStatusCode = code,
            InnerDiagnosticInfo = inner
        };
    }

    /// <summary>
    /// 扩展对象 TypeId 与正文真实编码分别恢复，未知 XML 不反射构造或伪造解码成功。
    /// </summary>
    public UaExtensionObject ReadExtensionObject(string name, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        var present = StartElement(name, namespaceUri);
        UaNodeId id = default;
        byte encoding = (byte)UaExtensionObjectEncodings.None;
        byte[]? body = null;
        ulong seen = 0;
        while (present && HasElement)
        {
            if (HasName("TypeId")) { MarkField(ref seen, 0); id = ReadNodeId("TypeId"); }
            else if (HasName("Body"))
            {
                MarkField(ref seen, 1);
                var bodyPresent = StartElement("Body");
                if (bodyPresent && HasElement)
                {
                    if (HasName("ByteString"))
                    {
                        encoding = (byte)UaExtensionObjectEncodings.Binary;
                        body = ReadByteString("ByteString");
                    }
                    else
                    {
                        var model = id.NamespaceIndex == 0 && id.Kind == 0
                            ? UaXmlProtocolCodec.ReadExtensionBody(this, id.NumericIdentifier) : null;
                        var registered = Context.TryGetXmlEncoding(id, out var registration);
                        if (registered && id != registration.Descriptor.XmlEncodingId)
                            throw new UaException(UaStatusCodes.BadTypeMismatch, "The XML extension uses a Binary encoding identity.");
                        if (model != null || registered)
                        {
                            var buffer = new UaXmlBinaryBuffer(this);
                            var writer = new UaBinaryWriter(buffer, Limits);
                            if (model != null) model.Encode(ref writer);
                            else registration.Codec.ReadExtensionObject(this, registration.Descriptor, ref writer);
                            body = buffer.GetEncodedBytes();
                            id = model == null ? registration.Descriptor.BinaryEncodingId : new UaNodeId(model.BinaryEncodingId);
                            encoding = (byte)UaExtensionObjectEncodings.Binary;
                        }
                        else
                        {
                            encoding = (byte)UaExtensionObjectEncodings.Xml;
                            var xml = ReadRawElement();
                            var bytes = UaXmlSyntaxValidator.Utf8.GetByteCount(xml);
                            ClaimAllocation(24L + bytes);
                            body = UaXmlSyntaxValidator.Utf8.GetBytes(xml);
                        }
                    }
                }
                EndElement();
            }
            else SkipElement();
        }
        EndElement();
        return new UaExtensionObject(id, encoding, body);
    }

    /// <summary>
    /// 错误统一使用明确解码状态，不能把 BCL XML 异常泄漏为无协议含义的服务失败。
    /// </summary>
    private static UaException Error(string message, Exception? inner = null) => new(UaStatusCodes.BadDecodingError, message, inner);

    /// <summary>
    /// 释放词法器及其输入流并清空归还数值缓冲，已经返回的字符串与数组拥有独立存储。
    /// </summary>
    public void Dispose()
    {
        try { _reader.Dispose(); }
        finally
        {
            var characters = _scalarCharacters;
            _scalarCharacters = null;
            if (characters != null) ArrayPool<char>.Shared.Return(characters, clearArray: true);
        }
    }
}

/// <summary>
/// 一个已进入 XML 元素的词法位置，自闭合标记防止读取跨越父子边界。
/// </summary>
internal readonly record struct UaXmlScope(bool Empty, int Depth);
