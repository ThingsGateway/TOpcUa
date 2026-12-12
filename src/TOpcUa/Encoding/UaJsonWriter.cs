using System;
using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Threading;

using TouchSocket.Core;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 在独占UTF8输出中写入Part 6现代JSON值，调用方负责结构字段，所有嵌套共用字节与深度预算。
/// </summary>
public readonly struct UaJsonWriter : IDisposable
{
    /// <summary>
    /// 十进制六十四位整数最多占二十字节，包含有符号最小值的负号。
    /// </summary>
    private const int IntegerTextCapacity = 20;

    /// <summary>
    /// UTC时间包含七位小数和末尾Z时最多占二十八个ASCII字节。
    /// </summary>
    private const int TimestampTextCapacity = 28;

    /// <summary>
    /// D格式GUID的三十二个十六进制字符和四个连字符共占三十六字节。
    /// </summary>
    private const int GuidTextCapacity = 36;

    /// <summary>
    /// 标准命名空间上下文不包含会话业务URI，可安全供无自定义身份的消息共用。
    /// </summary>
    private static readonly UaTextEncodingContext StandardContext = new(new[] { UaBinarySchema.UaNamespaceUri });

    /// <summary>
    /// 缓存的词法器仅引用这个空目标，归还时断开正文租约且不创建流式中间缓冲。
    /// </summary>
    private static readonly ArrayBufferWriter<byte> DetachedOutput = new();

    /// <summary>
    /// 仅保留一个默认格式和默认深度的写入状态，归还前解除对原正文缓冲的引用。
    /// </summary>
    private static UaJsonWriterState? _cachedState;

    /// <summary>
    /// 句柄副本共用同一租约状态，释放任一副本后其余副本均不可再访问正文。
    /// </summary>
    private readonly UaJsonWriterState? _state;

    /// <summary>
    /// 状态每次租出和释放均推进代次，过期句柄不能访问后来复用的词法器。
    /// </summary>
    private readonly long _lease;

    /// <summary>
    /// 已释放实例拒绝访问已转交的词法器，避免旧调用污染后续独立编码。
    /// </summary>
    private Utf8JsonWriter Writer => _state != null && Volatile.Read(ref _state.Lease) == _lease
        ? _state.Writer : throw new ObjectDisposedException(nameof(UaJsonWriter));

    /// <summary>无参构造建立有效的默认租约，零初始化的句柄不持有资源。</summary>
    public UaJsonWriter() : this(null, null, null) { }

    /// <summary>
    /// 绑定当前会话URI目录和不可变配额，不借用可变namespace表。
    /// </summary>
    public UaJsonWriter(UaTextEncodingContext? context = null, UaEncodingLimits? limits = null, UaJsonEncodingOptions? options = null)
    {
        _context = context ?? StandardContext;
        _limits = limits ?? UaEncodingLimits.Default;
        _options = options ?? UaJsonEncodingOptions.Compact;
        var writerOptions = new JsonWriterOptions { MaxDepth = Limits.MaxDepth, Indented = Options.Indented };
        var output = Context.RentJsonBuffer();
        var state = !Options.Indented && Limits.MaxDepth == UaEncodingLimits.Default.MaxDepth
            ? Interlocked.Exchange(ref _cachedState, null) : null;
        try
        {
            if (state == null)
                state = new UaJsonWriterState(output, writerOptions);
            else
            {
                state.Output = output;
                state.Writer.Reset(output);
            }
            _state = state;
            _lease = Interlocked.Increment(ref state.Lease);
        }
        catch
        {
            state?.Writer.Dispose();
            Context.ReturnJsonBuffer(output);
            throw;
        }
    }

    /// <summary>
    /// 所有身份使用同一目录，未知本地URI不会隐式注册。
    /// </summary>
    public UaTextEncodingContext Context => _context ?? StandardContext;

    /// <summary>上下文由句柄持有，空闲状态不延长会话目录的生命周期。</summary>
    private readonly UaTextEncodingContext? _context;

    /// <summary>
    /// 结构、字符串、数组与整体消息共用的配额。
    /// </summary>
    public UaEncodingLimits Limits => _limits ?? UaEncodingLimits.Default;

    /// <summary>固定本次租约的配额，复用状态不能替换调用方配置。</summary>
    private readonly UaEncodingLimits? _limits;

    /// <summary>
    /// 所有标准、业务及嵌套编码共享同一个不可变规则，不在递归时重置模式。
    /// </summary>
    public UaJsonEncodingOptions Options => _options ?? UaJsonEncodingOptions.Compact;

    /// <summary>格式选择属于句柄，默认值句柄也使用合法的只读配置。</summary>
    private readonly UaJsonEncodingOptions? _options;

    /// <summary>
    /// 复制一份独立完成的消息；后续释放编码器不会使结果失效。
    /// </summary>
    public byte[] GetEncodedBytes()
    {
        Writer.Flush();
        CheckWritten();
        if (Writer.CurrentDepth != 0 || _state!.Output!.Length == 0)
            throw new UaException(UaStatusCodes.BadEncodingError, "The JSON value is incomplete.");
        return _state!.Output!.Span.ToArray();
    }

    /// <summary>
    /// 在递归前拒绝超深对象，避免交给运行时栈或词法器决定业务配额。
    /// </summary>
    public void StartObject()
    {
        CheckDepth();
        Writer.WriteStartObject();
        CheckWritten();
    }

    /// <summary>
    /// 完成当前对象，字段预算仍计入整条消息。
    /// </summary>
    public void EndObject()
    {
        Writer.WriteEndObject();
        CheckWritten();
    }

    /// <summary>
    /// 提前检查完整数组元素数，null与空数组按JSON合同归一为空数组。
    /// </summary>
    public void StartArray(int length)
    {
        if (length < 0 || length > Limits.MaxArrayLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON array exceeds its element limit.");
        CheckDepth();
        Writer.WriteStartArray();
        CheckWritten();
    }

    /// <summary>
    /// 完成当前数组而不转移其源值所有权。
    /// </summary>
    public void EndArray()
    {
        Writer.WriteEndArray();
        CheckWritten();
    }

    /// <summary>
    /// 开始已声明秩的结构矩阵并写出Dimensions，调用方随后写准确元素数组并结束对象。
    /// </summary>
    public void StartMatrix(UaMatrix value, int rank)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Dimensions.Length != rank)
            throw new UaException(UaStatusCodes.BadTypeMismatch, "The JSON matrix rank does not match its declared field.");
        if (value.ShapeLength > Limits.MaxArrayLength || value.Values.Length > Limits.MaxArrayLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON matrix exceeds its element limit.");
        StartObject();
        WriteProperty("Dimensions");
        StartArray(value.Dimensions.Length);
        foreach (var dimension in value.Dimensions)
            WriteInt32(dimension);
        EndArray();
        WriteProperty("Array");
    }

    /// <summary>
    /// 字段名也须遵守严格UTF8和变长字段预算。
    /// </summary>
    public void WriteProperty(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        CheckText(name);
        Writer.WritePropertyName(name);
        CheckWritten();
    }

    /// <summary>
    /// 写入JSON空值，类型身份由外层Variant或字段声明决定。
    /// </summary>
    public void WriteNull()
    {
        Writer.WriteNullValue();
        CheckWritten();
    }

    /// <summary>
    /// 布尔值不经过字符串转换或装箱。
    /// </summary>
    public void WriteBoolean(bool value)
    {
        Writer.WriteBooleanValue(value);
        CheckWritten();
    }

    /// <summary>
    /// 小宽度有符号整数保持其声明范围。
    /// </summary>
    public void WriteSByte(sbyte value) => WriteInt32(value);

    /// <summary>
    /// 小宽度无符号整数按JSON数值写出。
    /// </summary>
    public void WriteByte(byte value) => WriteUInt32(value);

    /// <summary>
    /// Int16不借用浮点中间表示。
    /// </summary>
    public void WriteInt16(short value) => WriteInt32(value);

    /// <summary>
    /// UInt16在线上仍为精确JSON整数。
    /// </summary>
    public void WriteUInt16(ushort value) => WriteUInt32(value);

    /// <summary>
    /// Int32在JSON安全整数区间内直接输出。
    /// </summary>
    public void WriteInt32(int value)
    {
        Writer.WriteNumberValue(value);
        CheckWritten();
    }

    /// <summary>
    /// UInt32完整位值不按signed解释。
    /// </summary>
    public void WriteUInt32(uint value)
    {
        Writer.WriteNumberValue(value);
        CheckWritten();
    }

    /// <summary>
    /// Int64使用十进制字符串，避免JavaScript数值精度损失。
    /// </summary>
    public void WriteInt64(long value)
    {
        Span<byte> text = stackalloc byte[IntegerTextCapacity];
        if (!value.TryFormat(text, out var written, provider: CultureInfo.InvariantCulture))
            throw new UaException(UaStatusCodes.BadEncodingError, "The JSON integer could not be formatted.");
        WriteFormattedString(text[..written]);
    }

    /// <summary>
    /// UInt64极值按完整十进制字符串保存。
    /// </summary>
    public void WriteUInt64(ulong value)
    {
        Span<byte> text = stackalloc byte[IntegerTextCapacity];
        if (!value.TryFormat(text, out var written, provider: CultureInfo.InvariantCulture))
            throw new UaException(UaStatusCodes.BadEncodingError, "The JSON integer could not be formatted.");
        WriteFormattedString(text[..written]);
    }

    /// <summary>
    /// 枚举符号只是提示；未知值仍输出完整整数，宽枚举保留十进制字符串的精度合同。
    /// </summary>
    public void WriteEnumeration(long value, string? symbol = null, bool stringEncoded = false)
    {
        if (!Options.EnumerationAsNumber)
        {
            var number = value.ToString(CultureInfo.InvariantCulture);
            WriteString(string.IsNullOrEmpty(symbol) ? number : string.Concat(symbol, "_", number));
        }
        else if (stringEncoded)
            WriteInt64(value);
        else
        {
            Writer.WriteNumberValue(value);
            CheckWritten();
        }
    }

    /// <summary>
    /// 无符号枚举不借用有符号中间值，最高位和未知组合值均可精确编码。
    /// </summary>
    public void WriteUnsignedEnumeration(ulong value, string? symbol = null, bool stringEncoded = false)
    {
        if (!Options.EnumerationAsNumber)
        {
            var number = value.ToString(CultureInfo.InvariantCulture);
            WriteString(string.IsNullOrEmpty(symbol) ? number : string.Concat(symbol, "_", number));
        }
        else if (stringEncoded)
            WriteUInt64(value);
        else
        {
            Writer.WriteNumberValue(value);
            CheckWritten();
        }
    }

    /// <summary>
    /// Float有限值保持单精度输出，特殊值使用标准字符串标记。
    /// </summary>
    public void WriteFloat(float value)
    {
        if (float.IsFinite(value))
            Writer.WriteNumberValue(value);
        else
            Writer.WriteStringValue(float.IsNaN(value) ? "NaN" : value > 0 ? "Infinity" : "-Infinity");
        CheckWritten();
    }

    /// <summary>
    /// Double不将NaN或无穷作为非法JSON数字输出。
    /// </summary>
    public void WriteDouble(double value)
    {
        if (double.IsFinite(value))
            Writer.WriteNumberValue(value);
        else
            Writer.WriteStringValue(double.IsNaN(value) ? "NaN" : value > 0 ? "Infinity" : "-Infinity");
        CheckWritten();
    }

    /// <summary>
    /// 字符串保持null与空的区别，拒绝孤立代理项和超额UTF8正文。
    /// </summary>
    public void WriteString(string? value)
    {
        CheckText(value);
        Writer.WriteStringValue(value);
        CheckWritten();
    }

    /// <summary>
    /// UTC文本保留百纳秒精度；未指定Kind的协议时间按UTC解释。
    /// </summary>
    public void WriteDateTime(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        if (utc == DateTime.MaxValue)
        {
            WriteString("9999-12-31T23:59:59Z");
            return;
        }
        Span<byte> text = stackalloc byte[TimestampTextCapacity];
        if (!utc.TryFormat(text, out var written, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture))
            throw new UaException(UaStatusCodes.BadEncodingError, "The JSON timestamp could not be formatted.");
        WriteFormattedString(text[..written]);
    }

    /// <summary>
    /// GUID采用标准带连字符表示，不使用Binary字序文本。
    /// </summary>
    public void WriteGuid(Guid value)
    {
        if (Options.OmitDefaultVariantValues && value == Guid.Empty)
        {
            WriteNull();
            return;
        }
        Span<byte> text = stackalloc byte[GuidTextCapacity];
        if (!value.TryFormat(text, out var written, "D"))
            throw new UaException(UaStatusCodes.BadEncodingError, "The JSON GUID could not be formatted.");
        WriteFormattedString(text[..written]);
    }

    /// <summary>
    /// 字节串预算按解码后字节数判断，JSON中的base64扩张仍计入消息预算。
    /// </summary>
    public void WriteByteString(byte[]? value)
    {
        if (!UaBinaryFieldValidation.IsValid(value, Limits))
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON byte string exceeds its byte limit.");
        if (value == null)
            Writer.WriteNullValue();
        else
            Writer.WriteBase64StringValue(value);
        CheckWritten();
    }

    /// <summary>
    /// XmlElement在JSON中是保存原XML正文的字符串。
    /// </summary>
    public void WriteXmlElement(string? value) => WriteString(value);

    /// <summary>
    /// 标准namespace空身份归一为null，业务namespace的零标识仍明确保留URI。
    /// </summary>
    public void WriteNodeId(UaNodeId value) => WriteString(value.IsNull ? null : Context.FormatNodeId(value, Options.ForceNamespaceUri));

    /// <summary>
    /// 远程服务器和绝对namespace归属不能被本地空NodeId覆盖。
    /// </summary>
    public void WriteExpandedNodeId(UaExpandedNodeId value) => WriteString(value.NodeId.IsNull
        && value.NamespaceUri == null && value.ServerIndex == 0 ? null : Context.FormatExpandedNodeId(value, Options.ForceNamespaceUri));

    /// <summary>
    /// JSON无法携带非零namespace的null名称，明确拒绝而不改写为空串。
    /// </summary>
    public void WriteQualifiedName(UaQualifiedName value)
    {
        if (value.NamespaceIndex != 0 && value.Name == null)
            throw new UaException(UaStatusCodes.BadEncodingError, "A JSON qualified name requires a name for a nonzero namespace.");
        WriteString(Context.FormatQualifiedName(value, Options.ForceNamespaceUri));
    }

    /// <summary>
    /// LocalizedText的空字段按JSON标准省略，两个字段皆空时归一为null。
    /// </summary>
    public void WriteLocalizedText(UaLocalizedText value)
    {
        if (string.IsNullOrEmpty(value.Text) && string.IsNullOrEmpty(value.Locale))
        {
            WriteNull();
            return;
        }
        StartObject();
        if (!string.IsNullOrEmpty(value.Text))
        {
            WriteProperty("Text");
            WriteString(value.Text);
        }
        if (!string.IsNullOrEmpty(value.Locale))
        {
            WriteProperty("Locale");
            WriteString(value.Locale);
        }
        EndObject();
    }

    /// <summary>
    /// 品质以完整Code为权威，非Compact模式附带标准符号，Good始终为空对象。
    /// </summary>
    public void WriteStatusCode(uint value)
    {
        StartObject();
        if (value != UaStatusCodes.Good)
        {
            WriteProperty("Code");
            WriteUInt32(value);
            if (!Options.OmitStatusCodeSymbol && UaStatusCodes.GetSymbol(value & UaStatusCodeMasks.CodeBits) is { } symbol)
            {
                WriteProperty("Symbol");
                WriteString(symbol);
            }
        }
        EndObject();
    }

    /// <summary>
    /// 保留诊断索引零，缺失索引不写；共享JSON深度限制也保护内层诊断。
    /// </summary>
    public void WriteDiagnosticInfo(UaDiagnosticInfo? value)
    {
        if (value == null)
        {
            WriteNull();
            return;
        }
        StartObject();
        WriteDiagnosticIndex("SymbolicId", value.SymbolicId);
        WriteDiagnosticIndex("NamespaceUri", value.NamespaceUri);
        WriteDiagnosticIndex("Locale", value.Locale);
        WriteDiagnosticIndex("LocalizedText", value.LocalizedText);
        if (value.AdditionalInfo != null)
        {
            WriteProperty("AdditionalInfo");
            WriteString(value.AdditionalInfo);
        }
        if (value.InnerStatusCode is { } status && status != UaStatusCodes.Good)
        {
            WriteProperty("InnerStatusCode");
            WriteStatusCode(status);
        }
        if (value.InnerDiagnosticInfo != null)
        {
            WriteProperty("InnerDiagnosticInfo");
            WriteDiagnosticInfo(value.InnerDiagnosticInfo);
        }
        EndObject();
    }

    /// <summary>
    /// Opaque正文使用现代信封；已知Binary编码映射到数据类型身份，未知身份原样保留。
    /// </summary>
    public void WriteExtensionObject(UaExtensionObject value)
    {
        if (value.Encoding == UaExtensionObjectEncodings.Json)
        {
            WriteJsonExtension(value);
            return;
        }
        if (value.Encoding > UaExtensionObjectEncodings.Xml || value.Encoding == UaExtensionObjectEncodings.None && value.Body != null)
            throw new UaException(UaStatusCodes.BadEncodingError, "The extension object encoding and body do not agree.");
        if (value.EncodingId.IsNull && value.Encoding == UaExtensionObjectEncodings.None)
        {
            WriteNull();
            return;
        }
        if (value.Encoding == UaExtensionObjectEncodings.Binary && value.Body != null
            && value.EncodingId.NamespaceIndex == 0 && value.EncodingId.Kind == 0
            && UaProtocolCodec.DataTypeForEncoding(value.EncodingId.NumericIdentifier) != 0)
        {
            var known = UaMessageEncoding.DecodeExtension(value, Limits)
                ?? throw new UaException(UaStatusCodes.BadEncodingError, "The JSON extension type has no registered binary decoder.");
            try { UaJsonProtocolCodec.WriteMessage(this, known, true); }
            finally { UaJsonEncoding.ClearTemporaryIdentity(known); }
            return;
        }
        if (value.Encoding == UaExtensionObjectEncodings.Binary && value.Body != null
            && Context.TryGetJsonEncoding(value.EncodingId, out var model))
        {
            model.Codec.WriteExtensionObject(this, model.Descriptor, value);
            return;
        }
        StartObject();
        var typeId = value.EncodingId;
        if (typeId.NamespaceIndex == 0 && typeId.Kind == 0 && value.Encoding == UaExtensionObjectEncodings.Binary
            && UaProtocolCodec.DataTypeForEncoding(typeId.NumericIdentifier) is var knownDataType && knownDataType != 0)
            typeId = new UaNodeId(knownDataType);
        else if (value.Encoding == UaExtensionObjectEncodings.Binary && Context.TryGetJsonEncoding(typeId, out var mappedModel))
            typeId = mappedModel.Descriptor.DataTypeId;
        if (!typeId.IsNull)
        {
            WriteProperty("UaTypeId");
            WriteNodeId(typeId);
        }
        if (value.Encoding != UaExtensionObjectEncodings.None)
        {
            WriteProperty("UaEncoding");
            WriteByte(value.Encoding);
            WriteProperty("UaBody");
            if (value.Encoding == UaExtensionObjectEncodings.Binary)
                WriteByteString(value.Body);
            else
            {
                UaJsonReader.ValidateXmlBytes(value.Body, Limits);
                if (value.Body == null)
                    WriteNull();
                else
                {
                    Writer.WriteStringValue(value.Body);
                    CheckWritten();
                }
            }
        }
        EndObject();
    }

    /// <summary>
    /// Variant采用UaType/Value/Dimensions，静态分派避免数组逐元素装箱。
    /// </summary>
    public void WriteVariant(UaVariant value)
    {
        if (value.Type == UaBuiltInType.Null)
        {
            if (value.IsArray || value.Dimensions != null || value.Value != null)
                throw new UaException(UaStatusCodes.BadEncodingError, "A null JSON variant cannot carry a value or dimensions.");
            WriteNull();
            return;
        }
        StartObject();
        WriteVariantFields(value);
        EndObject();
    }

    /// <summary>
    /// DataValue直接携带Variant字段，状态与双时标不能嵌套进另一个Value对象。
    /// </summary>
    public void WriteDataValue(UaDataValue value)
    {
        if (value.Value is { Type: UaBuiltInType.Null } empty && (empty.IsArray || empty.Dimensions != null || empty.Value != null))
            throw new UaException(UaStatusCodes.BadEncodingError, "A null JSON variant cannot carry a value or dimensions.");
        if (value.SourcePicoseconds > UaDataValue.MaximumPicoseconds || value.ServerPicoseconds > UaDataValue.MaximumPicoseconds
            || value.SourcePicoseconds != 0 && value.SourceTimestamp == null || value.ServerPicoseconds != 0 && value.ServerTimestamp == null)
            throw new UaException(UaStatusCodes.BadEncodingError, "The data value has invalid picoseconds or a missing timestamp.");
        StartObject();
        if (value.Value is { } variant && variant.Type != UaBuiltInType.Null)
            WriteVariantFields(variant, !Options.SuppressArtifacts);
        if (value.StatusCode != UaStatusCodes.Good)
        {
            WriteProperty("Status");
            WriteStatusCode(value.StatusCode);
        }
        WriteTimestamp("SourceTimestamp", "SourcePicoseconds", value.SourceTimestamp, value.SourcePicoseconds);
        WriteTimestamp("ServerTimestamp", "ServerPicoseconds", value.ServerTimestamp, value.ServerPicoseconds);
        EndObject();
    }

    /// <summary>
    /// 保持Variant数组形状，显式矩阵必须有非空扁平值及匹配的正维度乘积。
    /// </summary>
    private void WriteVariantFields(UaVariant value, bool includeType = true)
    {
        if (!UaVariantCodec.HasValidStorage(value) || value.Type == UaBuiltInType.DiagnosticInfo
            || value.Type == UaBuiltInType.Variant && !value.IsArray)
            throw new UaException(UaStatusCodes.BadEncodingError, "The value is not a valid JSON variant.");
        if (value.Dimensions is { } dimensions)
        {
            if (!value.IsArray || value.Value is not Array { Length: > 0 } array || dimensions.Length == 0)
                throw new UaException(UaStatusCodes.BadEncodingError, "The JSON matrix requires nonempty array storage and dimensions.");
            long count = 1;
            foreach (var dimension in dimensions)
            {
                if (dimension <= 0 || count > array.Length / dimension)
                    throw new UaException(UaStatusCodes.BadEncodingError, "The JSON matrix dimensions do not match its value.");
                count *= dimension;
            }
            if (count != array.Length)
                throw new UaException(UaStatusCodes.BadEncodingError, "The JSON matrix dimensions do not match its value.");
        }
        if (includeType)
        {
            WriteProperty("UaType");
            WriteByte((byte)value.Type);
        }
        if (!includeType || !Options.OmitDefaultVariantValues || !IsDefaultVariantValue(value))
        {
            WriteProperty("Value");
            UaJsonVariantCodec.WriteBody(this, value);
        }
        if (value.Dimensions is { } shape)
        {
            WriteProperty("Dimensions");
            StartArray(shape.Length);
            foreach (var dimension in shape)
                WriteInt32(dimension);
            EndArray();
        }
    }

    /// <summary>
    /// 只省略可由UaType恢复的空标量；数组和显式DataValue保留正文，非法存储已由外层校验拒绝。
    /// </summary>
    private static bool IsDefaultVariantValue(UaVariant value)
    {
        if (value.IsArray)
            return false;
        return value.Type switch
        {
            UaBuiltInType.DateTime => value.GetDateTime() == default,
            UaBuiltInType.Guid => (Guid)value.Value! == Guid.Empty,
            UaBuiltInType.String or UaBuiltInType.ByteString or UaBuiltInType.XmlElement => value.Value == null,
            UaBuiltInType.NodeId => value.GetNodeId().IsNull,
            UaBuiltInType.ExpandedNodeId => (UaExpandedNodeId)value.Value! is { NodeId.IsNull: true, NamespaceUri: null, ServerIndex: 0 },
            UaBuiltInType.QualifiedName => (UaQualifiedName)value.Value! is { NamespaceIndex: 0 } name && string.IsNullOrEmpty(name.Name),
            UaBuiltInType.LocalizedText => value.GetLocalizedText() is var text
                && string.IsNullOrEmpty(text.Text) && string.IsNullOrEmpty(text.Locale),
            UaBuiltInType.ExtensionObject => (UaExtensionObject)value.Value! is { EncodingId.IsNull: true, Encoding: (byte)UaExtensionObjectEncodings.None, Body: null },
            _ => false
        };
    }

    /// <summary>
    /// JSON专有未知正文保持完整对象与类型身份，禁止在别的URI目录下静默改绑。
    /// </summary>
    private void WriteJsonExtension(UaExtensionObject value)
    {
        if (value.Body == null || value.Body.Length > Limits.MaxByteStringLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON extension body is missing or too large.");
        var reader = new UaJsonReader(value.Body, Context, Limits, Writer.CurrentDepth);
        var parsed = reader.ReadExtensionObject(false);
        reader.EnsureEnd();
        if (parsed.Encoding != UaExtensionObjectEncodings.Json || parsed.EncodingId != value.EncodingId)
            throw new UaException(UaStatusCodes.BadEncodingError, "The JSON extension body does not preserve its type identity.");
        try
        {
            Writer.WriteRawValue(value.Body, skipInputValidation: false);
        }
        catch (JsonException exception)
        {
            throw new UaException(UaStatusCodes.BadEncodingError, "The JSON extension body exceeds its enclosing depth.", exception);
        }
        CheckWritten();
    }

    /// <summary>
    /// 单独保存时标与其有效皮秒，不为缺失时标产生虚构UTC值。
    /// </summary>
    private void WriteTimestamp(string name, string picosecondsName, DateTime? timestamp, ushort picoseconds)
    {
        if (timestamp is not { } present)
            return;
        WriteProperty(name);
        WriteDateTime(present);
        if (picoseconds != 0)
        {
            WriteProperty(picosecondsName);
            WriteUInt16(picoseconds);
        }
    }

    /// <summary>
    /// 负索引代表缺省诊断，索引零仍是有效的第一条StringTable记录。
    /// </summary>
    private void WriteDiagnosticIndex(string name, int? value)
    {
        if (value is >= 0)
        {
            WriteProperty(name);
            WriteInt32(value.Value);
        }
    }

    /// <summary>
    /// 所有字符串在词法写入前检查原始Unicode与UTF8成本。
    /// </summary>
    private void CheckText(string? value)
    {
        if (!UaBinaryFieldValidation.IsValid(value, Limits))
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON string is invalid or exceeds its UTF8 limit.");
    }

    /// <summary>
    /// 内部格式化产生合法UTF8，按有效字节数检查字段配额并同步写入，不保留栈缓冲。
    /// </summary>
    private void WriteFormattedString(ReadOnlySpan<byte> value)
    {
        if (value.Length > Limits.MaxByteStringLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON string is invalid or exceeds its UTF8 limit.");
        Writer.WriteStringValue(value);
        CheckWritten();
    }

    /// <summary>
    /// 把词法缓冲中尚未提交的字节也计入整体消息，不能只检查已flush部分。
    /// </summary>
    private void CheckWritten()
    {
        if (Writer.BytesCommitted + Writer.BytesPending > Limits.MaxMessageLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON message exceeds its byte limit.");
    }

    /// <summary>
    /// 数组与对象共用实际JSON嵌套层数。
    /// </summary>
    private void CheckDepth()
    {
        if (Writer.CurrentDepth >= Limits.MaxDepth)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON value exceeds its nesting limit.");
    }

    /// <summary>
    /// 回收词法资源并清零编码器独占正文；返回数组、源值和上下文继续归调用方持有。
    /// </summary>
    public void Dispose()
    {
        var state = _state;
        if (state == null || Interlocked.CompareExchange(ref state.Lease, unchecked(_lease + 1), _lease) != _lease)
            return;
        var writer = state.Writer;
        var output = state.Output;
        state.Output = null;
        var cached = false;
        try
        {
            writer.Flush();
            if (!Options.Indented && Limits.MaxDepth == UaEncodingLimits.Default.MaxDepth)
            {
                writer.Reset(DetachedOutput);
                cached = Interlocked.CompareExchange(ref _cachedState, state, null) == null;
            }
        }
        finally
        {
            try { if (!cached) writer.Dispose(); }
            finally { Context.ReturnJsonBuffer(output!); }
        }
    }
}
