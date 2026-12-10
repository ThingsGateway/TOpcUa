using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 使用有界独占 UTF-8 输出写入 Part 6 XML，字段分派由源生成提供，不调用 XmlSerializer 或运行时反射。
/// </summary>
public sealed class UaXmlWriter : IDisposable
{
    /// <summary>完整 Base64 编码组使用三字节输入，固定块避免逐值创建词法缓冲。</summary>
    private const int Base64BytesPerChunk = 768;

    /// <summary>一个完整输入块对应的字符数，末块最多附加两个填充字符。</summary>
    private const int Base64CharactersPerChunk = Base64BytesPerChunk / 3 * 4;

    /// <summary>所有正文使用相同的只读词法配置，创建写入器时仅借用且不修改该实例。</summary>
    private static readonly XmlWriterSettings WriterSettings = new()
    {
        Encoding = UaXmlSyntaxValidator.Utf8,
        OmitXmlDeclaration = true,
        NewLineHandling = NewLineHandling.Entitize,
        CloseOutput = false
    };

    /// <summary>
    /// 无业务命名空间时共用只读目录，避免逐消息建立相同 URI 索引。
    /// </summary>
    private static readonly UaTextEncodingContext StandardContext = new(new[] { UaBinarySchema.UaNamespaceUri });

    /// <summary>
    /// 输出在每次实际写入前检查字节预算，调用方只能取得完整正文的独占副本。
    /// </summary>
    private readonly UaModelExportStream _output;

    /// <summary>
    /// BCL 写入器仅处理 XML 词法与命名空间，不参与业务类型发现。
    /// </summary>
    private readonly XmlWriter _writer;

    /// <summary>
    /// 元素深度包括包装、数组及内联正文，不能只计 CLR 结构递归。
    /// </summary>
    private int _depth;

    /// <summary>
    /// 绑定当前 URI 快照与配额，输出无 BOM、XML 声明和格式化空白。
    /// </summary>
    public UaXmlWriter(UaTextEncodingContext? context = null, UaEncodingLimits? limits = null)
    {
        Context = context ?? StandardContext;
        Limits = limits ?? UaEncodingLimits.Default;
        _output = new UaModelExportStream(Limits.MaxMessageLength);
        _writer = XmlWriter.Create(_output, WriterSettings);
    }

    /// <summary>
    /// 所有嵌套身份使用同一会话目录，XML 默认保存索引形式的 NodeId。
    /// </summary>
    public UaTextEncodingContext Context { get; }

    /// <summary>
    /// 消息、字段、数组和元素深度使用同一个不可变预算。
    /// </summary>
    public UaEncodingLimits Limits { get; }

    /// <summary>
    /// 在写入元素前检查真实外层深度，命名空间由生成字段显式指定。
    /// </summary>
    public void StartElement(string name, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        if (_depth >= Limits.MaxDepth)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML nesting limit is exceeded.");
        _writer.WriteStartElement(name, namespaceUri);
        _depth++;
    }

    /// <summary>
    /// 结束当前已进入元素，不自动闭合未完成的业务消息。
    /// </summary>
    public void EndElement()
    {
        if (_depth == 0)
            throw new InvalidOperationException("There is no open XML element.");
        _writer.WriteEndElement();
        _depth--;
    }

    /// <summary>
    /// 显式 null 使用 xsi:nil，空字符串和空数组仍保持非空元素语义。
    /// </summary>
    public void WriteNull() => _writer.WriteAttributeString("xsi", "nil", UaXmlNames.SchemaInstanceNamespace, "true");

    /// <summary>
    /// 写入单个字符内容字段；转义前验证 UTF-8 长度和 XML 合法字符。
    /// </summary>
    private void WriteText(string name, string? value, string namespaceUri)
    {
        StartElement(name, namespaceUri);
        if (value == null)
            WriteNull();
        else
        {
            try
            {
                if (UaXmlSyntaxValidator.Utf8.GetByteCount(value) > Limits.MaxByteStringLength)
                    throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML string exceeds its byte limit.");
                XmlConvert.VerifyXmlChars(value);
                _writer.WriteString(value);
            }
            catch (Exception exception) when (exception is XmlException or EncoderFallbackException)
            {
                throw new UaException(UaStatusCodes.BadEncodingError, "The XML string contains invalid characters.", exception);
            }
        }
        EndElement();
    }

    /// <summary>
    /// 布尔值仅写入 XML Schema 规范词法 true/false。
    /// </summary>
    public void WriteBoolean(string name, bool value, string namespaceUri = UaXmlNames.TypesNamespace) => WriteText(name, XmlConvert.ToString(value), namespaceUri);

    /// <summary>
    /// 有符号八位值使用不受区域设置影响的十进制词法。
    /// </summary>
    public void WriteSByte(string name, sbyte value, string namespaceUri = UaXmlNames.TypesNamespace) => WriteText(name, XmlConvert.ToString(value), namespaceUri);

    /// <summary>
    /// 无符号八位值不经有符号窄化。
    /// </summary>
    public void WriteByte(string name, byte value, string namespaceUri = UaXmlNames.TypesNamespace) => WriteText(name, XmlConvert.ToString(value), namespaceUri);

    /// <summary>
    /// 有符号十六位值使用完整声明宽度。
    /// </summary>
    public void WriteInt16(string name, short value, string namespaceUri = UaXmlNames.TypesNamespace) => WriteText(name, XmlConvert.ToString(value), namespaceUri);

    /// <summary>
    /// 无符号十六位值不经浮点表示。
    /// </summary>
    public void WriteUInt16(string name, ushort value, string namespaceUri = UaXmlNames.TypesNamespace) => WriteText(name, XmlConvert.ToString(value), namespaceUri);

    /// <summary>
    /// 有符号三十二位值使用 XML Schema int 词法。
    /// </summary>
    public void WriteInt32(string name, int value, string namespaceUri = UaXmlNames.TypesNamespace) => WriteText(name, XmlConvert.ToString(value), namespaceUri);

    /// <summary>
    /// 无符号三十二位值保留所有协议位。
    /// </summary>
    public void WriteUInt32(string name, uint value, string namespaceUri = UaXmlNames.TypesNamespace) => WriteText(name, XmlConvert.ToString(value), namespaceUri);

    /// <summary>
    /// 有符号六十四位边界直接格式化，不经过 double。
    /// </summary>
    public void WriteInt64(string name, long value, string namespaceUri = UaXmlNames.TypesNamespace) => WriteText(name, XmlConvert.ToString(value), namespaceUri);

    /// <summary>
    /// 无符号六十四位最高位与最大值完整保留。
    /// </summary>
    public void WriteUInt64(string name, ulong value, string namespaceUri = UaXmlNames.TypesNamespace) => WriteText(name, XmlConvert.ToString(value), namespaceUri);

    /// <summary>
    /// 单精度值按 XML Schema 处理 INF、-INF、NaN 和负零。
    /// </summary>
    public void WriteFloat(string name, float value, string namespaceUri = UaXmlNames.TypesNamespace) => WriteText(name, XmlConvert.ToString(value), namespaceUri);

    /// <summary>
    /// 双精度值使用可往返词法，特殊值不输出 JSON 名称。
    /// </summary>
    public void WriteDouble(string name, double value, string namespaceUri = UaXmlNames.TypesNamespace) => WriteText(name, XmlConvert.ToString(value), namespaceUri);

    /// <summary>
    /// 字符串内部空白、空字符串和 null 分别保留。
    /// </summary>
    public void WriteString(string name, string? value, string namespaceUri = UaXmlNames.TypesNamespace) => WriteText(name, value, namespaceUri);

    /// <summary>
    /// 日期统一写入 UTC，保留百纳秒精度且不依赖本地格式设置。
    /// </summary>
    public void WriteDateTime(string name, DateTime value, string namespaceUri = UaXmlNames.TypesNamespace) =>
        WriteText(name, XmlConvert.ToString(value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc), XmlDateTimeSerializationMode.Utc), namespaceUri);

    /// <summary>
    /// Guid 使用标准 String 子元素，不能直接写在 Guid 包装内。
    /// </summary>
    public void WriteGuid(string name, Guid value, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        StartElement(name, namespaceUri);
        WriteString("String", value.ToString("D", CultureInfo.InvariantCulture));
        EndElement();
    }

    /// <summary>
    /// 字节串先按原始长度验证，base64 扩张由整个输出的真实字节预算限制。
    /// </summary>
    public void WriteByteString(string name, byte[]? value, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        if (value != null && value.Length > Limits.MaxByteStringLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML byte string exceeds its limit.");
        StartElement(name, namespaceUri);
        if (value == null)
            WriteNull();
        else if (value.Length == 0)
            _writer.WriteString(string.Empty);
        else
        {
            var characters = ArrayPool<char>.Shared.Rent(Base64CharactersPerChunk);
            try
            {
                for (var offset = 0; offset < value.Length;)
                {
                    var count = Math.Min(Base64BytesPerChunk, value.Length - offset);
                    var written = Convert.ToBase64CharArray(value, offset, count, characters, 0);
                    _writer.WriteChars(characters, 0, written);
                    offset += count;
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(characters, clearArray: true);
            }
        }
        EndElement();
    }

    /// <summary>
    /// XML 元素作为真正的子元素嵌入，不能将其作为已转义普通字符串发送。
    /// </summary>
    public void WriteXmlElement(string name, string? value, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        StartElement(name, namespaceUri);
        if (value == null)
            WriteNull();
        else
        {
            if (UaXmlSyntaxValidator.Utf8.GetByteCount(value) > Limits.MaxByteStringLength)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML element exceeds its byte limit.");
            WriteRawElement(value);
        }
        EndElement();
    }

    /// <summary>
    /// 内联未知正文也使用同一深度和总消息预算；写入节点会保留其原命名空间，防止继承外层默认命名空间。
    /// </summary>
    internal void WriteRawElement(string value)
    {
        UaXmlSyntaxValidator.Validate(value, Limits, _depth);
        using var source = new StringReader(value);
        using var reader = XmlReader.Create(source, UaXmlSyntaxValidator.Settings(Limits));
        reader.MoveToContent();
        _writer.WriteNode(reader, true);
    }

    /// <summary>
    /// NodeId 的 Identifier 保留索引身份，null 节点使用标准 nil 表示。
    /// </summary>
    public void WriteNodeId(string name, UaNodeId value, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        StartElement(name, namespaceUri);
        if (value.IsNull)
            WriteNull();
        else
            WriteString("Identifier", Context.FormatNodeId(value, false));
        EndElement();
    }

    /// <summary>
    /// ExpandedNodeId 在 Identifier 中同时保留绝对 URI 与服务器身份。
    /// </summary>
    public void WriteExpandedNodeId(string name, UaExpandedNodeId value, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        StartElement(name, namespaceUri);
        if (value == default)
            WriteNull();
        else
            WriteString("Identifier", Context.FormatExpandedNodeId(value, false));
        EndElement();
    }

    /// <summary>
    /// 品质码使用 Code 子元素，完整状态和信息位不被符号提示替代。
    /// </summary>
    public void WriteStatusCode(string name, uint value, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        StartElement(name, namespaceUri);
        WriteUInt32("Code", value);
        EndElement();
    }

    /// <summary>
    /// 限定名的命名空间索引与名称分别写入，不把名称中的数字误作索引。
    /// </summary>
    public void WriteQualifiedName(string name, UaQualifiedName value, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        StartElement(name, namespaceUri);
        if (value == default)
            WriteNull();
        else
        {
            WriteUInt16("NamespaceIndex", value.NamespaceIndex);
            WriteString("Name", value.Name);
        }
        EndElement();
    }

    /// <summary>
    /// 文本与语言标签保持各自的存在状态，字段顺序符合标准 XML 结构。
    /// </summary>
    public void WriteLocalizedText(string name, UaLocalizedText value, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        StartElement(name, namespaceUri);
        if (value == default)
            WriteNull();
        else
        {
            if (value.Locale != null) WriteString("Locale", value.Locale);
            if (value.Text != null) WriteString("Text", value.Text);
        }
        EndElement();
    }

    /// <summary>
    /// 普通枚举由生成代码提供符号，全宽数值未知时仍可单独写入。
    /// </summary>
    public void WriteEnumeration(string name, string number, string? symbol = null, string namespaceUri = UaXmlNames.TypesNamespace) =>
        WriteText(name, symbol == null ? number : symbol + "_" + number, namespaceUri);

    /// <summary>
    /// 数组长度在开始枚举前验证，null 与显式空数组各有自己的线表示。
    /// </summary>
    public void WriteArray<T>(string name, T[]? values, Action<UaXmlWriter, T> writeElement, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        ArgumentNullException.ThrowIfNull(writeElement);
        StartArray(name, namespaceUri, values?.Length);
        if (values != null)
            foreach (var value in values) writeElement(this, value);
        EndElement();
    }

    /// <summary>完整页按索引逐项编码，仍校验元素数、空字段和 XML 命名空间。</summary>
    internal void WriteList<T>(string name, IReadOnlyList<T>? values, Action<UaXmlWriter, T> writeElement)
    {
        StartArray(name, UaXmlNames.TypesNamespace, values?.Count);
        if (values != null)
            for (var i = 0; i < values.Count; i++) writeElement(this, values[i]);
        EndElement();
    }

    /// <summary>在写元素前检查数组限额，并为缺失数组写入 XML 空标记。</summary>
    private void StartArray(string name, string namespaceUri, int? count)
    {
        if (count > Limits.MaxArrayLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML array exceeds its element limit.");
        StartElement(name, namespaceUri);
        if (count == null) WriteNull();
    }

    /// <summary>
    /// 业务矩阵按命名字段的 Dimensions 和 Elements 编码，秩、元素存储及总长度在输出前一致校验。
    /// </summary>
    public void WriteMatrix<T>(string name, UaMatrix? value, int rank, Action<UaXmlWriter, T> writeElement,
        string namespaceUri = UaXmlNames.TypesNamespace)
    {
        StartElement(name, namespaceUri);
        if (value == null) WriteNull();
        else
        {
            if (value.Values is not T[] items || value.Dimensions.Length != rank)
                throw new UaException(UaStatusCodes.BadTypeMismatch, "The XML matrix does not match its declared storage or rank.");
            if (value.ShapeLength > Limits.MaxArrayLength || value.Dimensions.Length > Limits.MaxArrayLength)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML matrix dimensions exceed their element limit.");
            StartElement("Dimensions");
            foreach (var dimension in value.Dimensions) WriteInt32("Int32", dimension);
            EndElement();
            WriteArray("Elements", items, writeElement);
        }
        EndElement();
    }

    /// <summary>
    /// Variant 包装包含 Value 及具体内置类型，矩阵和数组分派由源生成静态完成。
    /// </summary>
    public void WriteVariant(string name, UaVariant value, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        if (!UaVariantCodec.HasValidStorage(value))
            throw new UaException(UaStatusCodes.BadEncodingError, "The XML Variant storage does not match its type.");
        StartElement(name, namespaceUri);
        StartElement("Value");
        if (value.Type == UaBuiltInType.Null) WriteNull();
        else UaXmlVariantCodec.Write(this, value);
        EndElement();
        EndElement();
    }

    /// <summary>
    /// 数据值保留缺失载荷、品质、双时标与皮秒，非法皮秒不能隐式截断后发送。
    /// </summary>
    public void WriteDataValue(string name, UaDataValue value, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        if (value.SourcePicoseconds > UaDataValue.MaximumPicoseconds || value.ServerPicoseconds > UaDataValue.MaximumPicoseconds
            || value.SourceTimestamp == null && value.SourcePicoseconds != 0 || value.ServerTimestamp == null && value.ServerPicoseconds != 0)
            throw new UaException(UaStatusCodes.BadEncodingError, "The XML data value has invalid picoseconds.");
        StartElement(name, namespaceUri);
        if (value.Value is { } variant) WriteVariant("Value", variant);
        WriteStatusCode("StatusCode", value.StatusCode);
        if (value.SourceTimestamp is { } source) WriteDateTime("SourceTimestamp", source);
        WriteUInt16("SourcePicoseconds", value.SourcePicoseconds);
        if (value.ServerTimestamp is { } server) WriteDateTime("ServerTimestamp", server);
        WriteUInt16("ServerPicoseconds", value.ServerPicoseconds);
        EndElement();
    }

    /// <summary>
    /// 诊断索引缺失与零不同，递归及附加文本继续受真实 XML 深度和字符串预算限制。
    /// </summary>
    public void WriteDiagnosticInfo(string name, UaDiagnosticInfo? value, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        StartElement(name, namespaceUri);
        if (value == null) WriteNull();
        else
        {
            if (value.SymbolicId is { } symbolic) WriteInt32("SymbolicId", symbolic);
            if (value.NamespaceUri is { } uri) WriteInt32("NamespaceUri", uri);
            if (value.Locale is { } locale) WriteInt32("Locale", locale);
            if (value.LocalizedText is { } text) WriteInt32("LocalizedText", text);
            if (value.AdditionalInfo != null) WriteString("AdditionalInfo", value.AdditionalInfo);
            if (value.InnerStatusCode is { } code) WriteStatusCode("InnerStatusCode", code);
            if (value.InnerDiagnosticInfo != null) WriteDiagnosticInfo("InnerDiagnosticInfo", value.InnerDiagnosticInfo);
        }
        EndElement();
    }

    /// <summary>
    /// 未知 Binary 或 XML 扩展正文保留真实编码身份，文本专有 JSON 不伪装成 XML 成功。
    /// </summary>
    public void WriteExtensionObject(string name, UaExtensionObject value, string namespaceUri = UaXmlNames.TypesNamespace)
    {
        if (value.Encoding > UaExtensionObjectEncodings.Xml || value.Encoding == UaExtensionObjectEncodings.None && value.Body != null)
            throw new UaException(UaStatusCodes.BadEncodingError, "The extension object encoding cannot be represented in XML.");
        IUaEncodable? model = null;
        UaXmlModelRegistration? business = null;
        var typeId = value.EncodingId;
        uint xmlId = 0;
        if (value.Encoding == UaExtensionObjectEncodings.Binary && value.EncodingId.NamespaceIndex == 0 && value.EncodingId.Kind == 0)
        {
            xmlId = UaXmlProtocolCodec.XmlEncodingForBinary(value.EncodingId.NumericIdentifier);
            if (xmlId != 0)
                model = UaMessageEncoding.DecodeExtension(value, Limits)
                    ?? throw new UaException(UaStatusCodes.BadEncodingError, "The registered XML extension has no Binary body.");
        }
        if (value.Encoding == UaExtensionObjectEncodings.Binary && Context.TryGetXmlEncoding(value.EncodingId, out var registered))
        {
            if (value.EncodingId != registered.Descriptor.BinaryEncodingId)
                throw new UaException(UaStatusCodes.BadTypeMismatch, "The Binary extension uses an XML encoding identity.");
            business = registered;
            typeId = registered.Descriptor.XmlEncodingId;
        }
        StartElement(name, namespaceUri);
        WriteNodeId("TypeId", xmlId == 0 ? typeId : new UaNodeId(xmlId));
        if (value.Encoding != UaExtensionObjectEncodings.None)
        {
            StartElement("Body");
            if (model != null) UaXmlProtocolCodec.WriteMessage(this, model);
            else if (business is { } registration) registration.Codec.WriteExtensionObject(this, registration.Descriptor, value);
            else if (value.Encoding == UaExtensionObjectEncodings.Binary) WriteByteString("ByteString", value.Body);
            else if (value.Body != null)
            {
                try { WriteRawElement(UaXmlSyntaxValidator.Utf8.GetString(value.Body)); }
                catch (DecoderFallbackException exception)
                { throw new UaException(UaStatusCodes.BadEncodingError, "The XML extension body is not valid UTF-8.", exception); }
            }
            else throw new UaException(UaStatusCodes.BadEncodingError, "An XML extension body must contain one element.");
            EndElement();
        }
        EndElement();
    }

    /// <summary>
    /// 只有完整单根输出可以交付，实际字节预算包含 XML 转义、base64 和命名空间声明。
    /// </summary>
    public byte[] GetEncodedBytes()
    {
        if (_depth != 0 || _writer.WriteState != WriteState.Content)
            throw new UaException(UaStatusCodes.BadEncodingError, "The XML value is incomplete.");
        _writer.Flush();
        return _output.ToArray();
    }

    /// <summary>
    /// 失败时仅释放编码器自有资源，调用方先前取得的正文保持独占有效。
    /// </summary>
    public void Dispose()
    {
        try
        {
            _writer.Dispose();
        }
        finally
        {
            _output.Dispose();
        }
    }
}
