using System;
using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 顺序消费借用UTF8输入的UA JSON，不建立DOM；生成codec按字段直接解码，子值共享累计预算。
/// </summary>
public ref struct UaJsonReader
{
    /// <summary>
    /// 标准URI目录不依赖全局可变会话状态。
    /// </summary>
    private static readonly UaTextEncodingContext StandardContext = new(new[] { UaBinarySchema.UaNamespaceUri });

    /// <summary>
    /// 严格Unicode转换避免把非法身份或字符串替换成另一个有效值。
    /// </summary>
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    /// ISO8601秒与百纳秒文本共用固定格式目录，不按每个时间字段创建数组。
    /// </summary>
    private static readonly string[] DateTimeFormats = { "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK" };

    /// <summary>
    /// 小字段直接在当前调用栈中解转义，长字段的临时缓冲独立租借并在finally归还。
    /// </summary>
    private const int StackCharacters = 256;

    /// <summary>
    /// 原始字节在当前同步读取期间归调用方持有，未知正文仅在最终需要保留时复制。
    /// </summary>
    private readonly ReadOnlySpan<byte> _input;

    /// <summary>
    /// 所有切片共用消息的累计分配和URI身份。
    /// </summary>
    private readonly UaJsonDecodingState _state;

    /// <summary>
    /// 切片在原消息中的外层深度，继续切片时不能重新获得已消耗的深度。
    /// </summary>
    private readonly int _outerDepth;

    /// <summary>
    /// System.Text.Json仅负责词法及实际JSON深度，不执行模型反射。
    /// </summary>
    private Utf8JsonReader _reader;

    /// <summary>
    /// 根值已完整消费时保留真实BytesConsumed，不能重置词法状态后丢失尾部校验位置。
    /// </summary>
    private bool _ended;

    /// <summary>当前同步读取器复用近期 GUID 的不可变载体，子读取器保持各自有界状态。</summary>
    private UaGuidNodeIdCache _guidNodeIds;

    /// <summary>
    /// 创建消息读取器并固定整体预算；输入必须在读取结束前保持稳定。
    /// </summary>
    public UaJsonReader(ReadOnlySpan<byte> input, UaTextEncodingContext? context = null, UaEncodingLimits? limits = null)
        : this(input, context, limits, 0)
    {
    }

    /// <summary>
    /// 写入已有JSON正文时按其真实外层深度验证，不能把独立合法的深层对象直接嵌入。
    /// </summary>
    public UaJsonReader(ReadOnlySpan<byte> input, UaTextEncodingContext? context, UaEncodingLimits? limits, int outerDepth)
        : this(input, CreateState(input, context, limits, outerDepth), outerDepth)
    {
    }

    /// <summary>
    /// 子值继承剩余深度和同一累计分配预算，不能通过重新包裹切片绕过限制。
    /// </summary>
    private UaJsonReader(ReadOnlySpan<byte> input, UaJsonDecodingState state, int outerDepth)
    {
        _input = input;
        _state = state;
        _outerDepth = outerDepth;
        if (input.Length > state.Limits.MaxMessageLength || outerDepth > state.Limits.MaxDepth)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON input exceeds its byte or depth limit.");
        _reader = new Utf8JsonReader(input, new JsonReaderOptions { MaxDepth = Math.Max(1, state.Limits.MaxDepth - outerDepth) });
        _ended = false;
        Advance();
        if (_ended)
            throw InvalidValue();
        if (outerDepth == state.Limits.MaxDepth && _reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON value exceeds its enclosing depth.");
    }

    /// <summary>
    /// 当前消息不可变限制，供生成的数组和结构分配入口共用。
    /// </summary>
    public readonly UaEncodingLimits Limits => _state.Limits;

    /// <summary>
    /// 业务模型复用同一不可变URI目录，绑定检查不创建每条消息的新映射。
    /// </summary>
    public readonly UaTextEncodingContext Context => _state.Context;

    /// <summary>
    /// 当前值是否为数组；Variant据此区分标量与数组，而不是挪用UaType高位。
    /// </summary>
    public readonly bool IsArray => !_ended && _reader.TokenType == JsonTokenType.StartArray;

    /// <summary>
    /// 只允许在对象字段或对象结束处检查循环，错误值不会被当作空对象接受。
    /// </summary>
    public readonly bool HasProperty => _reader.TokenType switch
    {
        JsonTokenType.PropertyName => true,
        JsonTokenType.EndObject => false,
        _ => throw InvalidValue()
    };

    /// <summary>
    /// 生成字段使用预编码UTF8字面量匹配，转义后的字段名同样能被识别且无需分配字符串。
    /// </summary>
    public readonly bool PropertyEquals(ReadOnlySpan<byte> name) => _reader.TokenType == JsonTokenType.PropertyName
        && _reader.ValueTextEquals(name);

    /// <summary>
    /// 动态描述器直接匹配已有字段名，不为每个候选字段分配UTF8数组或属性字符串。
    /// </summary>
    public readonly bool PropertyEquals(string name) => _reader.TokenType == JsonTokenType.PropertyName
        && _reader.ValueTextEquals(name.AsSpan());

    /// <summary>
    /// 确认并消费空值，供可空字段恢复缺省状态。
    /// </summary>
    public bool TryReadNull()
    {
        if (_ended || _reader.TokenType != JsonTokenType.Null)
            return false;
        Advance();
        return true;
    }

    /// <summary>
    /// 进入当前对象，后继只能是字段名或结束标记。
    /// </summary>
    public void StartObject()
    {
        Require(JsonTokenType.StartObject);
        Advance();
    }

    /// <summary>
    /// 消费对象结束并把读取位置留给外层结构。
    /// </summary>
    public void EndObject()
    {
        Require(JsonTokenType.EndObject);
        Advance();
    }

    /// <summary>
    /// 消费字段名，调用方随后必须读取一个完整值。
    /// </summary>
    public void ReadPropertyValue()
    {
        Require(JsonTokenType.PropertyName);
        Advance();
    }

    /// <summary>
    /// 未识别字段按完整JSON值跳过，仍由词法器校验语法和深度。
    /// </summary>
    public void SkipProperty()
    {
        ReadPropertyValue();
        ReadRawValue();
    }

    /// <summary>
    /// 检查已知字段唯一性；位索引来自生成声明，转义别名也不能重复覆盖同一字段。
    /// </summary>
    public static void MarkField(ref ulong seen, int index)
    {
        var bit = 1UL << index;
        if ((seen & bit) != 0)
            throw new UaException(UaStatusCodes.BadDecodingError, "A JSON object contains a duplicate field.");
        seen |= bit;
    }

    /// <summary>
    /// 先按借用词法状态计数再分配精确数组，禁止过量元素和整型乘法溢出。
    /// </summary>
    public int ReadArrayLength(int elementBytes)
    {
        if (TryReadNull())
            return -1;
        Require(JsonTokenType.StartArray);
        var scan = _reader;
        var count = 0;
        try
        {
            while (scan.Read() && scan.TokenType != JsonTokenType.EndArray)
            {
                if (++count > Limits.MaxArrayLength)
                    throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON array exceeds its element limit.");
                scan.Skip();
            }
        }
        catch (JsonException exception)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "The JSON array is malformed or too deep.", exception);
        }
        _state.Claim((long)count * elementBytes);
        Advance();
        return count;
    }

    /// <summary>
    /// 精确消费数组结束，元素过多或不足不会被后继字段吸收。
    /// </summary>
    public void EndArray()
    {
        Require(JsonTokenType.EndArray);
        Advance();
    }

    /// <summary>
    /// 捕获结构矩阵的Array切片并验证维度，返回共享状态的元素读取器，字段先后顺序不影响结果。
    /// </summary>
    public UaJsonReader ReadMatrixArray(int rank, out int[] dimensions, out int elementCount)
    {
        var depth = _outerDepth + _reader.CurrentDepth;
        StartObject();
        int[]? shape = null;
        ReadOnlySpan<byte> elements = default;
        ulong seen = 0;
        while (HasProperty)
        {
            if (PropertyEquals("Dimensions"u8))
            {
                MarkField(ref seen, 0);
                ReadPropertyValue();
                var length = ReadArrayLength(sizeof(int));
                if (length != rank || length is < 2 or > 32)
                    throw InvalidValue();
                shape = new int[length];
                for (var index = 0; index < length; index++)
                    shape[index] = ReadInt32();
                EndArray();
            }
            else if (PropertyEquals("Array"u8))
            {
                MarkField(ref seen, 1);
                ReadPropertyValue();
                elements = ReadRawValue();
            }
            else
                SkipProperty();
        }
        EndObject();
        if (shape == null || elements.IsEmpty)
            throw InvalidValue();
        var count = 1;
        var empty = false;
        foreach (var dimension in shape)
        {
            if (dimension < 0 || dimension > 0 && count > int.MaxValue / dimension)
                throw InvalidValue();
            if (dimension == 0)
                empty = true;
            else
                count *= dimension;
        }
        if (count > Limits.MaxArrayLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON matrix exceeds its element limit.");
        _state.Claim((long)rank * sizeof(int) + 32);
        dimensions = shape;
        elementCount = empty ? 0 : count;
        return new UaJsonReader(elements, _state, depth + 1);
    }

    /// <summary>
    /// 结构对象和保留正文也必须在分配前登记共享预算。
    /// </summary>
    public void ClaimAllocation(long bytes) => _state.Claim(bytes);

    /// <summary>
    /// 单个根值后不允许尾随第二条JSON消息。
    /// </summary>
    public readonly void EnsureEnd()
    {
        if (!_ended || _reader.BytesConsumed != _input.Length)
            throw new UaException(UaStatusCodes.BadDecodingError, "The JSON message contains trailing or unread data.");
    }

    /// <summary>
    /// null布尔恢复缺省false，其它非布尔词法类型明确拒绝。
    /// </summary>
    public bool ReadBoolean()
    {
        if (TryReadNull())
            return false;
        if (_reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
            throw InvalidValue();
        var value = _reader.GetBoolean();
        Advance();
        return value;
    }

    /// <summary>
    /// 先精确读取整数，再核对SByte范围。
    /// </summary>
    public sbyte ReadSByte()
    {
        var value = ReadInt32();
        return value is >= sbyte.MinValue and <= sbyte.MaxValue ? (sbyte)value : throw InvalidValue();
    }

    /// <summary>
    /// Byte不接受负数或越界JSON整数。
    /// </summary>
    public byte ReadByte()
    {
        var value = ReadUInt32();
        return value <= byte.MaxValue ? (byte)value : throw InvalidValue();
    }

    /// <summary>
    /// Int16范围在缩窄前验证。
    /// </summary>
    public short ReadInt16()
    {
        var value = ReadInt32();
        return value is >= short.MinValue and <= short.MaxValue ? (short)value : throw InvalidValue();
    }

    /// <summary>
    /// UInt16不通过checked转换泄漏CLR异常。
    /// </summary>
    public ushort ReadUInt16()
    {
        var value = ReadUInt32();
        return value <= ushort.MaxValue ? (ushort)value : throw InvalidValue();
    }

    /// <summary>
    /// Int32只接受完整JSON整数，不把浮点或文本隐式转换成整数。
    /// </summary>
    public int ReadInt32()
    {
        if (TryReadNull())
            return 0;
        if (_reader.TokenType != JsonTokenType.Number || !_reader.TryGetInt32(out var value))
            throw InvalidValue();
        Advance();
        return value;
    }

    /// <summary>
    /// UInt32保留完整无符号位值。
    /// </summary>
    public uint ReadUInt32()
    {
        if (TryReadNull())
            return 0;
        if (_reader.TokenType != JsonTokenType.Number || !_reader.TryGetUInt32(out var value))
            throw InvalidValue();
        Advance();
        return value;
    }

    /// <summary>
    /// Compact枚举是整数，Verbose枚举的名称为提示，末尾下划线后的完整整数决定线值。
    /// </summary>
    public long ReadEnumeration()
    {
        if (TryReadNull())
            return 0;
        if (_reader.TokenType == JsonTokenType.Number)
        {
            if (!_reader.TryGetInt64(out var number))
                throw InvalidValue();
            Advance();
            return number;
        }
        return ReadIntegerText<long>(NumberStyles.AllowLeadingSign, true);
    }

    /// <summary>
    /// 无符号枚举使用完整UInt64范围，名称提示不能覆盖数值后缀或绕过符号检查。
    /// </summary>
    public ulong ReadUnsignedEnumeration()
    {
        if (TryReadNull())
            return 0;
        if (_reader.TokenType == JsonTokenType.Number)
        {
            if (!_reader.TryGetUInt64(out var number))
                throw InvalidValue();
            Advance();
            return number;
        }
        return ReadIntegerText<ulong>(NumberStyles.None, true);
    }

    /// <summary>
    /// 标准Int64文本不经过Double解析，缺省null恢复零。
    /// </summary>
    public long ReadInt64() => ReadIntegerText<long>(NumberStyles.AllowLeadingSign);

    /// <summary>
    /// UInt64文本必须为无空白十进制无符号整数。
    /// </summary>
    public ulong ReadUInt64() => ReadIntegerText<ulong>(NumberStyles.None);

    /// <summary>
    /// 整数与枚举共用原有字符校验和配额，静态数值解析保留有符号范围及枚举末段规则而不产生临时字符串。
    /// </summary>
    private T ReadIntegerText<T>(NumberStyles style, bool enumeration = false) where T : struct, INumberBase<T>
    {
        if (TryReadNull())
            return default;
        Require(JsonTokenType.String);
        char[]? rented = null;
        Span<char> buffer = _reader.ValueSpan.Length <= StackCharacters ? stackalloc char[StackCharacters]
            : rented = ArrayPool<char>.Shared.Rent(_reader.ValueSpan.Length);
        try
        {
            var text = buffer[..CopyValidatedString(buffer)];
            Advance();
            if (enumeration)
                text = text[(text.LastIndexOf('_') + 1)..];
            return T.TryParse(text, style, CultureInfo.InvariantCulture, out var value) ? value : throw InvalidValue();
        }
        finally
        {
            if (rented != null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// 单精度溢出不能静默变成Infinity，标准特殊字符串单独处理。
    /// </summary>
    public float ReadFloat()
    {
        if (TryReadNull())
            return 0;
        if (_reader.TokenType == JsonTokenType.String)
            return (float)ReadSpecialFloat();
        if (_reader.TokenType != JsonTokenType.Number || !_reader.TryGetSingle(out var value) || !float.IsFinite(value))
            throw InvalidValue();
        Advance();
        return value;
    }

    /// <summary>
    /// 双精度数值与特殊字符串使用不同分支，不接受任意数字文本。
    /// </summary>
    public double ReadDouble()
    {
        if (TryReadNull())
            return 0;
        if (_reader.TokenType == JsonTokenType.String)
            return ReadSpecialFloat();
        if (_reader.TokenType != JsonTokenType.Number || !_reader.TryGetDouble(out var value) || !double.IsFinite(value))
            throw InvalidValue();
        Advance();
        return value;
    }

    /// <summary>
    /// 先解转义和验证Unicode，再按精确UTF8与UTF16成本物化独占字符串。
    /// </summary>
    public string? ReadString()
    {
        if (TryReadNull())
            return null;
        Require(JsonTokenType.String);
        char[]? rented = null;
        Span<char> buffer = _reader.ValueSpan.Length <= StackCharacters ? stackalloc char[StackCharacters]
            : rented = ArrayPool<char>.Shared.Rent(_reader.ValueSpan.Length);
        try
        {
            var count = CopyValidatedString(buffer);
            var value = new string(buffer[..count]);
            Advance();
            return value;
        }
        finally
        {
            if (rented != null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// ISO8601日期恢复UTC，显式偏移按其时间点换算，省略偏移时固定按UTC解释。
    /// </summary>
    public DateTime ReadDateTime()
    {
        if (TryReadNull())
            return default;
        Require(JsonTokenType.String);
        char[]? rented = null;
        Span<char> buffer = _reader.ValueSpan.Length <= StackCharacters ? stackalloc char[StackCharacters]
            : rented = ArrayPool<char>.Shared.Rent(_reader.ValueSpan.Length);
        try
        {
            var text = buffer[..CopyValidatedString(buffer)];
            Advance();
            if (text.Length < 19 || text[10] != 'T' || !DateTimeOffset.TryParseExact(text,
                DateTimeFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var value))
                throw InvalidValue();
            return value.UtcDateTime;
        }
        finally
        {
            if (rented != null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// GUID要求标准D形式，null恢复空GUID。
    /// </summary>
    public Guid ReadGuid()
    {
        if (TryReadNull())
            return default;
        Require(JsonTokenType.String);
        char[]? rented = null;
        Span<char> buffer = _reader.ValueSpan.Length <= StackCharacters ? stackalloc char[StackCharacters]
            : rented = ArrayPool<char>.Shared.Rent(_reader.ValueSpan.Length);
        try
        {
            var text = buffer[..CopyValidatedString(buffer)];
            Advance();
            return Guid.TryParseExact(text, "D", out var value) ? value : throw InvalidValue();
        }
        finally
        {
            if (rented != null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Base64按实际解码长度检查，避免编码长度误拒绝恰好达到ByteString配额的输入。
    /// </summary>
    public byte[]? ReadByteString()
    {
        if (TryReadNull())
            return null;
        Require(JsonTokenType.String);
        char[]? rented = null;
        Span<char> buffer = _reader.ValueSpan.Length <= StackCharacters ? stackalloc char[StackCharacters]
            : rented = ArrayPool<char>.Shared.Rent(_reader.ValueSpan.Length);
        try
        {
            var text = buffer[..CopyString(buffer)];
            if (text.Length % 4 != 0 || text.ContainsAny(" \t\n\r"))
                throw InvalidValue();
            var bytes = text.Length / 4 * 3;
            if (text.Length != 0 && text[^1] == '=')
                bytes--;
            if (text.Length > 1 && text[^2] == '=')
                bytes--;
            if (bytes > Limits.MaxByteStringLength)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON byte string exceeds its decoded byte limit.");
            _state.Claim(bytes);
            var value = bytes == 0 ? Array.Empty<byte>() : new byte[bytes];
            if (!Convert.TryFromBase64Chars(text, value, out var written) || written != bytes)
                throw InvalidValue();
            Advance();
            return value;
        }
        finally
        {
            if (rented != null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// JSON中的XML正文按字符串保存，XML解析由实际XML消费者负责。
    /// </summary>
    public string? ReadXmlElement() => ReadString();

    /// <summary>
    /// 将本地URI文本绑定到固定目录，错误身份以协议解码错误报告。
    /// </summary>
    public UaNodeId ReadNodeId()
    {
        if (TryReadNull())
            return default;
        Require(JsonTokenType.String);
        char[]? rented = null;
        Span<char> buffer = _reader.ValueSpan.Length <= StackCharacters ? stackalloc char[StackCharacters]
            : rented = ArrayPool<char>.Shared.Rent(_reader.ValueSpan.Length);
        try
        {
            var text = buffer[..CopyValidatedString(buffer)];
            Advance();
            return _state.Context.ParseNodeIdText(text, ref _guidNodeIds);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or OverflowException)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "The JSON node identity is invalid.", exception);
        }
        finally
        {
            if (rented != null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// 远程身份保留服务器和未知绝对namespace URI。
    /// </summary>
    public UaExpandedNodeId ReadExpandedNodeId()
    {
        if (TryReadNull())
            return default;
        Require(JsonTokenType.String);
        char[]? rented = null;
        Span<char> buffer = _reader.ValueSpan.Length <= StackCharacters ? stackalloc char[StackCharacters]
            : rented = ArrayPool<char>.Shared.Rent(_reader.ValueSpan.Length);
        try
        {
            var text = buffer[..CopyValidatedString(buffer)];
            Advance();
            return _state.Context.ParseExpandedNodeIdText(text, ref _guidNodeIds);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or OverflowException)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "The JSON expanded identity is invalid.", exception);
        }
        finally
        {
            if (rented != null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// QualifiedName的数字和URI歧义由共用上下文处理。
    /// </summary>
    public UaQualifiedName ReadQualifiedName()
    {
        var text = ReadString();
        try
        {
            return _state.Context.ParseQualifiedName(text);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "The JSON qualified name is invalid.", exception);
        }
    }

    /// <summary>
    /// LocalizedText按JSON规则归一空字段，不能声称保留Binary的存在位差异。
    /// </summary>
    public UaLocalizedText ReadLocalizedText()
    {
        if (TryReadNull())
            return default;
        StartObject();
        string? text = null, locale = null;
        ulong seen = 0;
        while (HasProperty)
        {
            var field = PropertyEquals("Text"u8) ? 0 : PropertyEquals("Locale"u8) ? 1 : -1;
            if (field < 0)
            {
                SkipProperty();
                continue;
            }
            MarkField(ref seen, field);
            ReadPropertyValue();
            var value = ReadString();
            if (field == 0)
                text = string.IsNullOrEmpty(value) ? null : value;
            else
                locale = string.IsNullOrEmpty(value) ? null : value;
        }
        EndObject();
        return new UaLocalizedText(text, locale);
    }

    /// <summary>
    /// 品质以Code为权威，不从可选Symbol反查或覆盖数值。
    /// </summary>
    public uint ReadStatusCode()
    {
        if (TryReadNull())
            return UaStatusCodes.Good;
        StartObject();
        uint code = UaStatusCodes.Good;
        ulong seen = 0;
        while (HasProperty)
        {
            if (PropertyEquals("Code"u8))
            {
                MarkField(ref seen, 0);
                ReadPropertyValue();
                code = ReadUInt32();
            }
            else
                SkipProperty();
        }
        EndObject();
        return code;
    }

    /// <summary>
    /// 诊断对象仅物化已请求字段，递归仍使用原词法器的深度限制。
    /// </summary>
    public UaDiagnosticInfo? ReadDiagnosticInfo()
    {
        if (TryReadNull())
            return null;
        StartObject();
        int? symbolic = null, namespaceUri = null, locale = null, localized = null;
        string? additional = null;
        uint? status = null;
        UaDiagnosticInfo? inner = null;
        ulong seen = 0;
        while (HasProperty)
        {
            var field = PropertyEquals("SymbolicId"u8) ? 0 : PropertyEquals("NamespaceUri"u8) ? 1
                : PropertyEquals("Locale"u8) ? 2 : PropertyEquals("LocalizedText"u8) ? 3
                : PropertyEquals("AdditionalInfo"u8) ? 4 : PropertyEquals("InnerStatusCode"u8) ? 5
                : PropertyEquals("InnerDiagnosticInfo"u8) ? 6 : -1;
            if (field < 0)
            {
                SkipProperty();
                continue;
            }
            MarkField(ref seen, field);
            ReadPropertyValue();
            switch (field)
            {
                case 0: symbolic = ReadDiagnosticIndex(); break;
                case 1: namespaceUri = ReadDiagnosticIndex(); break;
                case 2: locale = ReadDiagnosticIndex(); break;
                case 3: localized = ReadDiagnosticIndex(); break;
                case 4: additional = ReadString(); break;
                case 5: status = ReadStatusCode(); break;
                case 6: inner = ReadDiagnosticInfo(); break;
            }
        }
        EndObject();
        _state.Claim(64);
        return new UaDiagnosticInfo
        {
            SymbolicId = symbolic,
            NamespaceUri = namespaceUri,
            Locale = locale,
            LocalizedText = localized,
            AdditionalInfo = additional,
            InnerStatusCode = status,
            InnerDiagnosticInfo = inner
        };
    }

    /// <summary>
    /// 标准Opaque信封反向映射Binary身份；未知内联JSON保留完整独占正文，不能伪装成Binary。
    /// </summary>
    public UaExtensionObject ReadExtensionObject() => ReadExtensionObject(true);

    /// <summary>
    /// 重写未知JSON时只验证其身份和语法，实际解码才物化独占的完整正文。
    /// </summary>
    internal UaExtensionObject ReadExtensionObject(bool retainUnknownBody)
    {
        if (TryReadNull())
            return default;
        var start = (int)_reader.TokenStartIndex;
        var depth = _outerDepth + _reader.CurrentDepth;
        StartObject();
        UaNodeId typeId = default;
        byte encoding = (byte)UaExtensionObjectEncodings.None;
        ReadOnlySpan<byte> body = default;
        var inline = false;
        ulong seen = 0;
        while (HasProperty)
        {
            if (PropertyEquals("UaTypeId"u8))
            {
                MarkField(ref seen, 0);
                ReadPropertyValue();
                typeId = ReadNodeId();
            }
            else if (PropertyEquals("UaEncoding"u8))
            {
                MarkField(ref seen, 1);
                ReadPropertyValue();
                encoding = ReadByte();
                if (encoding != UaExtensionObjectEncodings.Binary && encoding != UaExtensionObjectEncodings.Xml)
                    throw InvalidValue();
            }
            else if (PropertyEquals("UaBody"u8))
            {
                MarkField(ref seen, 2);
                ReadPropertyValue();
                body = ReadRawValue();
            }
            else
            {
                inline = true;
                SkipProperty();
            }
        }
        var end = (int)_reader.BytesConsumed;
        EndObject();
        if (encoding != UaExtensionObjectEncodings.None)
        {
            if (inline || body.IsEmpty)
                throw InvalidValue();
            var content = new UaJsonReader(body, _state, depth + 1);
            var bytes = encoding == UaExtensionObjectEncodings.Binary ? content.ReadByteString() : content.ReadXmlBytes();
            content.EnsureEnd();
            if (encoding == UaExtensionObjectEncodings.Binary && typeId.NamespaceIndex == 0 && typeId.Kind == 0)
            {
                var mapped = UaJsonProtocolCodec.BinaryEncodingForDataType(typeId.NumericIdentifier);
                if (mapped != 0)
                    typeId = new UaNodeId(mapped);
            }
            if (encoding == UaExtensionObjectEncodings.Binary && _state.Context.TryGetJsonDataType(typeId, out var opaqueModel))
                typeId = opaqueModel.Descriptor.BinaryEncodingId;
            return new UaExtensionObject(typeId, encoding, bytes);
        }
        if (!body.IsEmpty)
            throw InvalidValue();
        var raw = _input.Slice(start, end - start);
        var standard = typeId.NamespaceIndex == 0 && typeId.Kind == 0
            && UaJsonProtocolCodec.BinaryEncodingForDataType(typeId.NumericIdentifier) != 0;
        var registered = _state.Context.TryGetJsonDataType(typeId, out var model);
        if (!retainUnknownBody && (inline || standard || registered))
        {
            if (raw.Length > Limits.MaxByteStringLength)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON extension body exceeds its byte limit.");
            return new UaExtensionObject(typeId, (byte)UaExtensionObjectEncodings.Json);
        }
        if (standard)
        {
            var content = new UaJsonReader(raw, _state, depth);
            var known = UaJsonProtocolCodec.ReadBody(ref content, typeId.NumericIdentifier)!;
            try
            {
                content.EnsureEnd();
                using var buffer = new UaJsonBinaryBuffer(_state);
                var writer = new UaBinaryWriter(buffer, Limits);
                known.Encode(ref writer);
                return new UaExtensionObject(new UaNodeId(known.BinaryEncodingId), (byte)UaExtensionObjectEncodings.Binary, buffer.GetEncodedBytes());
            }
            finally { UaJsonEncoding.ClearTemporaryIdentity(known); }
        }
        if (registered)
        {
            var content = new UaJsonReader(raw, _state, depth);
            using var buffer = new UaJsonBinaryBuffer(_state);
            var writer = new UaBinaryWriter(buffer, Limits);
            model.Codec.ReadExtensionObject(ref content, model.Descriptor, ref writer);
            content.EnsureEnd();
            return new UaExtensionObject(model.Descriptor.BinaryEncodingId, (byte)UaExtensionObjectEncodings.Binary, buffer.GetEncodedBytes());
        }
        if (!inline)
            return new UaExtensionObject(typeId);
        if (raw.Length > Limits.MaxByteStringLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON extension body exceeds its byte limit.");
        _state.Claim(raw.Length);
        return new UaExtensionObject(typeId, (byte)UaExtensionObjectEncodings.Json, raw.ToArray());
    }

    /// <summary>
    /// 消息先捕获身份再由同代预算的静态codec消费；省略身份时必须由调用方指定准确数据类型。
    /// </summary>
    public IUaEncodable ReadMessage(UaNodeId? expectedTypeId = null)
    {
        var start = (int)_reader.TokenStartIndex;
        var depth = _outerDepth + _reader.CurrentDepth;
        StartObject();
        UaNodeId typeId = default;
        ulong seen = 0;
        while (HasProperty)
        {
            if (PropertyEquals("UaTypeId"u8))
            {
                MarkField(ref seen, 0);
                ReadPropertyValue();
                typeId = ReadNodeId();
            }
            else
                SkipProperty();
        }
        var end = (int)_reader.BytesConsumed;
        EndObject();
        if (expectedTypeId.HasValue)
        {
            if ((seen & 1UL) != 0 && typeId != expectedTypeId.Value)
                throw new UaException(UaStatusCodes.BadTypeMismatch, "The JSON message data type conflicts with its metadata.");
            typeId = expectedTypeId.Value;
        }
        if (typeId.IsNull || typeId.Kind != 0 || typeId.NamespaceIndex != 0)
            throw new UaException(UaStatusCodes.BadDataEncodingUnsupported, "The JSON message data type is not registered.");
        var body = new UaJsonReader(_input.Slice(start, end - start), _state, depth);
        var value = UaJsonProtocolCodec.ReadBody(ref body, typeId.NumericIdentifier)
            ?? throw new UaException(UaStatusCodes.BadDataEncodingUnsupported, "The JSON message data type is not registered.");
        body.EnsureEnd();
        return value;
    }

    /// <summary>
    /// Variant和DataValue共享现代字段解析，字段顺序任意且Value中的类型精度由UaType决定。
    /// </summary>
    public UaVariant ReadVariant() => TryReadNull() ? default : ReadValueObject(out _);

    /// <summary>
    /// DataValue直接读UaType/Value及附加字段，不把Value当作旧式嵌套Variant。
    /// </summary>
    public UaDataValue ReadDataValue()
    {
        if (TryReadNull())
            return default;
        var value = ReadValueObject(out var dataValue);
        return value.Type == UaBuiltInType.Null ? dataValue : dataValue with { Value = value };
    }

    /// <summary>
    /// 使用明确内置类型与数组形状读取RawData，已有UaType必须匹配，嵌套值仍按自身身份解码。
    /// </summary>
    public UaDataValue ReadDataValue(UaBuiltInType expectedType, bool isArray = false)
    {
        if (expectedType == UaBuiltInType.DiagnosticInfo || (byte)expectedType > (byte)UaBuiltInType.DiagnosticInfo
            || expectedType == UaBuiltInType.Null && isArray || expectedType == UaBuiltInType.Variant && !isArray)
            throw InvalidValue();
        if (TryReadNull())
            return default;
        var value = ReadValueObject(out var dataValue, expectedType, isArray);
        return value.Type == UaBuiltInType.Null ? dataValue : dataValue with { Value = value };
    }

    /// <summary>
    /// 值切片只借用输入；直到类型、秩和附加字段确定后才按静态类型物化。
    /// </summary>
    private UaVariant ReadValueObject(out UaDataValue dataValue, UaBuiltInType? expectedType = null, bool? isArray = null)
    {
        var depth = _outerDepth + _reader.CurrentDepth;
        StartObject();
        UaBuiltInType type = expectedType ?? UaBuiltInType.Null;
        ReadOnlySpan<byte> body = default;
        int[]? dimensions = null;
        uint status = UaStatusCodes.Good;
        DateTime? source = null, server = null;
        ushort sourcePico = 0, serverPico = 0;
        ulong seen = 0;
        while (HasProperty)
        {
            var field = PropertyEquals("UaType"u8) ? 0 : PropertyEquals("Value"u8) ? 1 : PropertyEquals("Dimensions"u8) ? 2
                : PropertyEquals("Status"u8) ? 3 : PropertyEquals("SourceTimestamp"u8) ? 4 : PropertyEquals("ServerTimestamp"u8) ? 5
                : PropertyEquals("SourcePicoseconds"u8) ? 6 : PropertyEquals("ServerPicoseconds"u8) ? 7 : -1;
            if (field < 0)
            {
                SkipProperty();
                continue;
            }
            MarkField(ref seen, field);
            ReadPropertyValue();
            switch (field)
            {
                case 0:
                    type = (UaBuiltInType)ReadByte();
                    if (expectedType.HasValue && type != expectedType.Value)
                        throw new UaException(UaStatusCodes.BadTypeMismatch, "The JSON value type conflicts with its metadata.");
                    break;
                case 1: body = ReadRawValue(); break;
                case 2:
                    var length = ReadArrayLength(sizeof(int));
                    if (length < 1 || length > Limits.MaxDepth)
                        throw InvalidValue();
                    dimensions = new int[length];
                    for (var index = 0; index < length; index++)
                        dimensions[index] = ReadInt32();
                    EndArray();
                    break;
                case 3: status = ReadStatusCode(); break;
                case 4: source = ReadDateTime(); break;
                case 5: server = ReadDateTime(); break;
                case 6: sourcePico = Math.Min(ReadUInt16(), UaDataValue.MaximumPicoseconds); break;
                case 7: serverPico = Math.Min(ReadUInt16(), UaDataValue.MaximumPicoseconds); break;
            }
        }
        EndObject();
        dataValue = new UaDataValue(null, status, source, server, source == null ? (ushort)0 : sourcePico, server == null ? (ushort)0 : serverPico);
        if (expectedType.HasValue && body.IsEmpty && (seen & 1UL) == 0 && dimensions == null)
            return default;
        if (type == UaBuiltInType.Null)
        {
            if (!body.IsEmpty && !body.SequenceEqual("null"u8) || dimensions != null)
                throw InvalidValue();
            return default;
        }
        if (type == UaBuiltInType.DiagnosticInfo || (byte)type > (byte)UaBuiltInType.DiagnosticInfo)
            throw InvalidValue();
        var valueReader = new UaJsonReader(body.IsEmpty ? "null"u8 : body, _state, depth + 1);
        if (type == UaBuiltInType.Variant && !valueReader.IsArray)
            throw InvalidValue();
        var value = UaJsonVariantCodec.ReadBody(ref valueReader, type, isArray);
        valueReader.EnsureEnd();
        if (dimensions != null)
        {
            if (!value.IsArray || value.Value is not Array array || array.Length == 0)
                throw InvalidValue();
            long count = 1;
            foreach (var dimension in dimensions)
            {
                if (dimension <= 0 || count > array.Length / dimension)
                    throw InvalidValue();
                count *= dimension;
            }
            if (count != array.Length)
                throw InvalidValue();
            value = value with { Dimensions = dimensions };
        }
        return value;
    }

    /// <summary>
    /// 捕获一个完整原始值而不建立中间对象，后继仍停留在原读取链的下一词法项。
    /// </summary>
    public ReadOnlySpan<byte> ReadRawValue()
    {
        if (_reader.TokenType is JsonTokenType.None or JsonTokenType.PropertyName or JsonTokenType.EndArray or JsonTokenType.EndObject)
            throw InvalidValue();
        var start = (int)_reader.TokenStartIndex;
        try
        {
            _reader.Skip();
        }
        catch (JsonException exception)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "The JSON value is malformed or too deep.", exception);
        }
        var length = (int)_reader.BytesConsumed - start;
        Advance();
        return _input.Slice(start, length);
    }

    /// <summary>
    /// Opaque XML正文在输出前校验UTF8和字节配额，避免为校验创建中间字符串。
    /// </summary>
    internal static void ValidateXmlBytes(byte[]? bytes, UaEncodingLimits limits)
    {
        if (bytes == null)
            return;
        if (bytes.Length > limits.MaxByteStringLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML extension body exceeds its byte limit.");
        try
        {
            StrictUtf8.GetCharCount(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new UaException(UaStatusCodes.BadEncodingError, "The XML extension body is not valid UTF8.", exception);
        }
    }

    /// <summary>
    /// XML正文直接复制解转义后的UTF8字节，仍按UTF16字符数和字节数扣减共享预算。
    /// </summary>
    private byte[]? ReadXmlBytes()
    {
        if (TryReadNull())
            return null;
        Require(JsonTokenType.String);
        byte[]? rented = null;
        Span<byte> buffer = stackalloc byte[StackCharacters];
        try
        {
            scoped ReadOnlySpan<byte> text = _reader.ValueSpan;
            if (_reader.ValueIsEscaped)
            {
                if (text.Length > buffer.Length)
                    buffer = rented = ArrayPool<byte>.Shared.Rent(text.Length);
                text = buffer[.._reader.CopyString(buffer)];
            }
            var characters = StrictUtf8.GetCharCount(text);
            if (text.Length > Limits.MaxByteStringLength)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON string exceeds its UTF8 limit.");
            _state.Claim((long)characters * sizeof(char));
            _state.Claim(text.Length);
            var value = text.ToArray();
            Advance();
            return value;
        }
        catch (Exception exception) when (exception is InvalidOperationException or DecoderFallbackException)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "The JSON string contains invalid Unicode.", exception);
        }
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// 完整消息只做一次成员唯一性预检，后续切片继承同一状态而不再次扫描全文。
    /// </summary>
    private static UaJsonDecodingState CreateState(ReadOnlySpan<byte> input, UaTextEncodingContext? context, UaEncodingLimits? limits, int outerDepth)
    {
        var actualLimits = limits ?? UaEncodingLimits.Default;
        UaJsonSyntaxValidator.Validate(input, actualLimits, outerDepth);
        return new UaJsonDecodingState(context ?? StandardContext, actualLimits);
    }

    /// <summary>
    /// 特殊浮点值仅接受标准三个标记。
    /// </summary>
    private double ReadSpecialFloat()
    {
        Require(JsonTokenType.String);
        char[]? rented = null;
        Span<char> buffer = _reader.ValueSpan.Length <= StackCharacters ? stackalloc char[StackCharacters]
            : rented = ArrayPool<char>.Shared.Rent(_reader.ValueSpan.Length);
        try
        {
            ReadOnlySpan<char> text = buffer[..CopyValidatedString(buffer)];
            Advance();
            return text switch
            {
                "NaN" => double.NaN,
                "Infinity" => double.PositiveInfinity,
                "-Infinity" => double.NegativeInfinity,
                _ => throw InvalidValue()
            };
        }
        finally
        {
            if (rented != null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// 诊断负索引归一为缺失，合法零索引保留。
    /// </summary>
    private int? ReadDiagnosticIndex()
    {
        var value = ReadInt32();
        return value >= 0 ? value : null;
    }

    /// <summary>
    /// 解转义后验证实际 UTF8 长度，所有文本标量仍按字符数扣除累计预算而不依赖最终存储形态。
    /// </summary>
    private int CopyValidatedString(scoped Span<char> buffer)
    {
        var count = CopyString(buffer);
        try
        {
            if (StrictUtf8.GetByteCount(buffer[..count]) > Limits.MaxByteStringLength)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON string exceeds its UTF8 limit.");
        }
        catch (EncoderFallbackException exception)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "The JSON string contains invalid Unicode.", exception);
        }
        _state.Claim((long)count * sizeof(char));
        return count;
    }

    /// <summary>
    /// 词法器的字符串异常统一为协议解码错误，不把孤立代理项替换成正常文本。
    /// </summary>
    private int CopyString(scoped Span<char> buffer)
    {
        try
        {
            return _reader.CopyString(buffer);
        }
        catch (Exception exception) when (exception is InvalidOperationException or DecoderFallbackException)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "The JSON string contains invalid Unicode.", exception);
        }
    }

    /// <summary>
    /// 所有推进路径保留System.Text.Json语法拒绝，外部只接收具名协议状态。
    /// </summary>
    private void Advance()
    {
        try
        {
            _ended = !_reader.Read();
        }
        catch (JsonException exception)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "The JSON input is malformed or exceeds its nesting limit.", exception);
        }
    }

    /// <summary>
    /// 当前位置必须与声明线类型一致，避免Get方法泄漏运行时类型异常。
    /// </summary>
    private readonly void Require(JsonTokenType type)
    {
        if (_ended || _reader.TokenType != type)
            throw InvalidValue();
    }

    /// <summary>
    /// 所有线类型、范围和形状错误采用同一协议解码状态。
    /// </summary>
    private static UaException InvalidValue() => new(UaStatusCodes.BadDecodingError, "The JSON value does not match its declared UA type.");
}
