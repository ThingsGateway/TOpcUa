using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace TGateway.OpcUa;

/// <summary>
/// 直接向调用方拥有的缓冲写入 UA Binary，所有长度在写入前检查。
/// </summary>
public ref struct UaBinaryWriter
{
    /// <summary>
    /// 严格 UTF-8 编码器，拒绝无法表示的孤立代理项。
    /// </summary>
    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>
    /// 协议日期纪元对应的 .NET tick 数，用于写出一六〇一年起的时间差。
    /// </summary>
    private const long DateTimeEpochTicks = 504911232000000000L;

    /// <summary>
    /// 数据值携带 Variant 正文的存在位。
    /// </summary>
    private const byte DataValueValueFlag = 1;

    /// <summary>
    /// 数据值携带非 Good 品质的存在位。
    /// </summary>
    private const byte DataValueStatusFlag = 2;

    /// <summary>
    /// 数据值携带源时标的存在位。
    /// </summary>
    private const byte DataValueSourceTimestampFlag = 4;

    /// <summary>
    /// 数据值携带服务时标的存在位。
    /// </summary>
    private const byte DataValueServerTimestampFlag = 8;

    /// <summary>
    /// 数据值携带源时标皮秒的存在位。
    /// </summary>
    private const byte DataValueSourcePicosecondsFlag = 16;

    /// <summary>
    /// 数据值携带服务时标皮秒的存在位。
    /// </summary>
    private const byte DataValueServerPicosecondsFlag = 32;

    /// <summary>
    /// 外部输出及不可变配额，不持有可跨挂起点使用的 Span。
    /// </summary>
    private readonly IBufferWriter<byte> _output;

    /// <summary>
    /// 当前消息共享的编码配额。
    /// </summary>
    private readonly UaEncodingLimits _limits;

    /// <summary>
    /// 已经提交的字节数，用于防止长度相加溢出。
    /// </summary>
    private int _written;

    /// <summary>
    /// 当前递归深度，所有生成结构共用此计数。
    /// </summary>
    private int _depth;

    /// <summary>
    /// 绑定输出所有者；编码器本身不负责归还或释放输出。
    /// </summary>
    public UaBinaryWriter(IBufferWriter<byte> output, UaEncodingLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        _output = output;
        _limits = limits ?? UaEncodingLimits.Default;
    }

    /// <summary>
    /// 当前消息已编码字节数。
    /// </summary>
    public readonly int WrittenCount => _written;

    /// <summary>
    /// 取得有界写入区域，仅在当前同步调用中使用，写完后单独提交。
    /// </summary>
    private Span<byte> Reserve(int length)
    {
        if (length < 0 || length > _limits.MaxMessageLength - _written)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "UA message exceeds the encoding limit.");
        var span = _output.GetSpan(length)[..length];
        return span;
    }

    /// <summary>
    /// 仅在目标区域已写完后提交，遵守外部 IBufferWriter 的所有权约定。
    /// </summary>
    private void Commit(int length)
    {
        _output.Advance(length);
        _written += length;
    }

    /// <summary>
    /// 增加结构深度；超出上限时不进入结构。
    /// </summary>
    public void EnterStructure()
    {
        if (_depth >= _limits.MaxDepth)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "UA structure nesting limit exceeded.");
        _depth++;
    }

    /// <summary>
    /// 离开已进入的结构，生成编码器在 finally 中调用。
    /// </summary>
    public void ExitStructure()
    {
        _depth--;
    }

    /// <summary>
    /// 写入已经验证形状的原始字节，仍检查总消息预算。
    /// </summary>
    public void WriteRaw(scoped ReadOnlySpan<byte> value)
    {
        value.CopyTo(Reserve(value.Length));
        Commit(value.Length);
    }

    /// <summary>
    /// 写入无长度前缀的有符号小端整数，直接填充最终输出缓冲；外层正文负责提供长度边界。
    /// </summary>
    internal void WriteSignedInteger(BigInteger value)
    {
        var length = value.GetByteCount();
        CheckByteLength(length);
        if (!value.TryWriteBytes(Reserve(length), out var written) || written != length)
        {
            throw new UaException(UaStatusCodes.BadEncodingError, "The signed integer could not be encoded.");
        }
        Commit(length);
    }

    /// <summary>
    /// 编码一个规范布尔字节。
    /// </summary>
    public void WriteBoolean(bool value)
    {
        WriteByte(value ? (byte)1 : (byte)0);
    }

    /// <summary>
    /// 编码有符号八位值。
    /// </summary>
    public void WriteSByte(sbyte value)
    {
        WriteByte(unchecked((byte)value));
    }

    /// <summary>
    /// 编码无符号八位值。
    /// </summary>
    public void WriteByte(byte value)
    {
        Reserve(1)[0] = value;
        Commit(1);
    }

    /// <summary>
    /// 编码小端有符号十六位值。
    /// </summary>
    public void WriteInt16(short value)
    {
        BinaryPrimitives.WriteInt16LittleEndian(Reserve(2), value);
        Commit(2);
    }

    /// <summary>
    /// 编码小端无符号十六位值。
    /// </summary>
    public void WriteUInt16(ushort value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(Reserve(2), value);
        Commit(2);
    }

    /// <summary>
    /// 编码小端有符号三十二位值。
    /// </summary>
    public void WriteInt32(int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(Reserve(4), value);
        Commit(4);
    }

    /// <summary>
    /// 编码小端无符号三十二位值。
    /// </summary>
    public void WriteUInt32(uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(Reserve(4), value);
        Commit(4);
    }

    /// <summary>
    /// 编码小端有符号六十四位值。
    /// </summary>
    public void WriteInt64(long value)
    {
        BinaryPrimitives.WriteInt64LittleEndian(Reserve(8), value);
        Commit(8);
    }

    /// <summary>
    /// 编码小端无符号六十四位值。
    /// </summary>
    public void WriteUInt64(ulong value)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(Reserve(8), value);
        Commit(8);
    }

    /// <summary>
    /// 保留单精度浮点的完整位模式。
    /// </summary>
    public void WriteFloat(float value)
    {
        WriteInt32(BitConverter.SingleToInt32Bits(value));
    }

    /// <summary>
    /// 保留双精度浮点的完整位模式。
    /// </summary>
    public void WriteDouble(double value)
    {
        WriteInt64(BitConverter.DoubleToInt64Bits(value));
    }

    /// <summary>
    /// 直接编码 UTF-8，不创建中间字节数组；null 编码为负一长度。
    /// </summary>
    public void WriteString(string? value)
    {
        if (value == null)
        {
            WriteInt32(-1);
            return;
        }
        var length = Utf8.GetByteCount(value);
        CheckByteLength(length);
        WriteInt32(length);
        Utf8.GetBytes(value.AsSpan(), Reserve(length));
        Commit(length);
    }

    /// <summary>
    /// 字节串保持 null 与空数组的区别。
    /// </summary>
    public void WriteByteString(byte[]? value)
    {
        if (value == null)
        {
            WriteInt32(-1);
            return;
        }
        CheckByteLength(value.Length);
        WriteInt32(value.Length);
        WriteRaw(value);
    }

    /// <summary>
    /// 写入 1601 UTC 起的百纳秒时间，规范边界分别编码为零和最大值。
    /// </summary>
    public void WriteDateTime(DateTime value)
    {
        WriteInt64(EncodeDateTime(value));
    }

    /// <summary>
    /// 本地时间只转换一次，最小值和最大值分别写成协议约定的边界哨兵。
    /// </summary>
    private static long EncodeDateTime(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value;
        var ticks = utc.Ticks;
        return ticks <= DateTimeEpochTicks ? 0 : ticks == DateTime.MaxValue.Ticks ? long.MaxValue : ticks - DateTimeEpochTicks;
    }

    /// <summary>
    /// 按 UA 规定的 GUID 字节布局写入。
    /// </summary>
    public void WriteGuid(Guid value)
    {
        value.TryWriteBytes(Reserve(16));
        Commit(16);
    }

    /// <summary>
    /// 为数值节点选择最短允许编码，其他形式保留完整内容。
    /// </summary>
    public void WriteNodeId(UaNodeId value)
    {
        WriteNodeIdCore(value, 0);
    }

    /// <summary>
    /// 在节点编码头中合并 ExpandedNodeId 存在位。
    /// </summary>
    private void WriteNodeIdCore(UaNodeId value, byte flags)
    {
        switch (value.Kind)
        {
            case 0 when value.NamespaceIndex == 0 && value.NumericIdentifier <= byte.MaxValue:
                WriteByte(flags);
                WriteByte((byte)value.NumericIdentifier);
                break;
            case 0 when value.NamespaceIndex <= byte.MaxValue && value.NumericIdentifier <= ushort.MaxValue:
                WriteByte((byte)(flags | 1));
                WriteByte((byte)value.NamespaceIndex);
                WriteUInt16((ushort)value.NumericIdentifier);
                break;
            case 0:
                WriteByte((byte)(flags | 2));
                WriteUInt16(value.NamespaceIndex);
                WriteUInt32(value.NumericIdentifier);
                break;
            case 1:
                WriteByte((byte)(flags | 3));
                WriteUInt16(value.NamespaceIndex);
                WriteString(value.StringIdentifier);
                break;
            case 2:
                WriteByte((byte)(flags | 4));
                WriteUInt16(value.NamespaceIndex);
                WriteGuid(value.GuidIdentifier);
                break;
            case 3:
                WriteByte((byte)(flags | 5));
                WriteUInt16(value.NamespaceIndex);
                CheckByteLength(value.OpaqueIdentifier.Length);
                WriteInt32(value.OpaqueIdentifier.Length);
                WriteRaw(value.OpaqueIdentifier.Span);
                break;
            default:
                throw new UaException(UaStatusCodes.BadEncodingError, "Invalid NodeId identifier kind.");
        }
    }

    /// <summary>
    /// URI 存在时将在线命名空间索引置零，不修改原值。
    /// </summary>
    public void WriteExpandedNodeId(UaExpandedNodeId value)
    {
        var node = value.NodeId;
        if (value.NamespaceUri != null && node.NamespaceIndex != 0)
        {
            node = node.Kind switch
            {
                0 => new UaNodeId(node.NumericIdentifier),
                1 => new UaNodeId(node.StringIdentifier!),
                2 => new UaNodeId(node.GuidIdentifier),
                _ => new UaNodeId(node.OpaqueIdentifier.Span)
            };
        }
        WriteNodeIdCore(node, (byte)((value.NamespaceUri != null ? 0x80 : 0) | (value.ServerIndex != 0 ? 0x40 : 0)));
        if (value.NamespaceUri != null)
            WriteString(value.NamespaceUri);
        if (value.ServerIndex != 0)
            WriteUInt32(value.ServerIndex);
    }

    /// <summary>
    /// 编码命名空间索引及可空名称。
    /// </summary>
    public void WriteQualifiedName(UaQualifiedName value)
    {
        WriteUInt16(value.NamespaceIndex);
        WriteString(value.Name);
    }

    /// <summary>
    /// 按各字段存在位编码本地化文本。
    /// </summary>
    public void WriteLocalizedText(UaLocalizedText value)
    {
        WriteByte((byte)((value.Locale != null ? 1 : 0) | (value.Text != null ? 2 : 0)));
        if (value.Locale != null)
            WriteString(value.Locale);
        if (value.Text != null)
            WriteString(value.Text);
    }

    /// <summary>
    /// 原样写出扩展正文，不进行运行时类型扫描。
    /// </summary>
    public void WriteExtensionObject(UaExtensionObject value)
    {
        if (value.Encoding > 2 || value.Encoding == 0 && value.Body != null)
            throw new UaException(UaStatusCodes.BadEncodingError, "Invalid ExtensionObject encoding.");
        WriteNodeId(value.EncodingId);
        WriteByte(value.Encoding);
        if (value.Encoding != 0)
            WriteByteString(value.Body);
    }

    /// <summary>
    /// 验证并写出数组元素数，负一代表空引用。
    /// </summary>
    public void WriteArrayLength(int length)
    {
        if (length < -1 || length > _limits.MaxArrayLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "UA array length exceeds the encoding limit.");
        WriteInt32(length);
    }

    /// <summary>
    /// 无长度前缀的矩阵正文也遵守数组元素配额，供外部源生成编码器复用。
    /// </summary>
    public readonly void CheckArrayCount(int count)
    {
        if (count < 0 || count > _limits.MaxArrayLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "UA array length exceeds the encoding limit.");
    }

    /// <summary>
    /// 一次取得长度前缀及全部数值的输出区域，避免缓冲增长造成的重复分配和复制。
    /// </summary>
    public void WriteUnmanagedArray<T>(T[]? values) where T : unmanaged
    {
        if (!BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("Bulk UA encoding requires a little-endian host.");
        if (values == null)
        {
            WriteArrayLength(-1);
            return;
        }
        CheckArrayCount(values.Length);
        var byteCount = 4L + (long)values.Length * Unsafe.SizeOf<T>();
        if (byteCount > _limits.MaxMessageLength - _written)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "UA array exceeds the encoding message limit.");
        var destination = Reserve((int)byteCount);
        BinaryPrimitives.WriteInt32LittleEndian(destination, values.Length);
        MemoryMarshal.AsBytes(values.AsSpan()).CopyTo(destination[4..]);
        Commit((int)byteCount);
    }

    /// <summary>
    /// 写出 Variant 类型与形状位，数值数组使用生成的静态批量路径。
    /// </summary>
    public void WriteVariant(UaVariant value)
    {
        EnterStructure();
        try
        {
            if ((byte)value.Type > 25 || value.Type == UaBuiltInType.Null && (value.Value != null || value.IsArray || value.Dimensions != null))
                throw new UaException(UaStatusCodes.BadEncodingError, "Invalid Variant type or null shape.");
            if (value.Dimensions != null)
                ValidateDimensions(value);
            WriteByte((byte)((byte)value.Type | (value.IsArray ? 0x80 : 0) | (value.Dimensions != null ? 0x40 : 0)));
            if (value.Type != UaBuiltInType.Null)
                UaVariantCodec.WriteBody(ref this, value);
            if (value.Dimensions != null)
                WriteUnmanagedArray(value.Dimensions);
        }
        finally
        {
            ExitStructure();
        }
    }

    /// <summary>
    /// 检查多维值的维度乘积，拒绝负维度、溢出和标量伪装成矩阵。
    /// </summary>
    internal static void ValidateDimensions(UaVariant value)
    {
        if (!value.IsArray || value.Value is not Array array || value.Dimensions is not { Length: > 0 } dimensions)
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid Variant matrix shape.");
        long product = 1;
        foreach (var dimension in dimensions)
        {
            if (dimension <= 0 || product > int.MaxValue / dimension)
                throw new UaException(UaStatusCodes.BadDecodingError, "Invalid Variant matrix dimensions.");
            product *= dimension;
        }
        if (product != array.Length)
            throw new UaException(UaStatusCodes.BadDecodingError, "Variant matrix dimensions do not match array length.");
    }

    /// <summary>
    /// 编码数据值的存在位、品质与时标，皮秒必须依附相应时标。
    /// </summary>
    public void WriteDataValue(UaDataValue value)
    {
        var variant = value.Value;
        var source = value.SourceTimestamp;
        var server = value.ServerTimestamp;
        var status = value.StatusCode;
        var sourcePicoseconds = value.SourcePicoseconds;
        var serverPicoseconds = value.ServerPicoseconds;
        if (sourcePicoseconds > UaDataValue.MaximumPicoseconds || serverPicoseconds > UaDataValue.MaximumPicoseconds ||
            sourcePicoseconds != 0 && source == null || serverPicoseconds != 0 && server == null)
            throw new UaException(UaStatusCodes.BadEncodingError, "Invalid DataValue picosecond fields.");
        var mask = (byte)((variant != null ? DataValueValueFlag : 0) | (status != UaStatusCodes.Good ? DataValueStatusFlag : 0) |
            (source != null ? DataValueSourceTimestampFlag : 0) | (server != null ? DataValueServerTimestampFlag : 0) |
            (sourcePicoseconds != 0 ? DataValueSourcePicosecondsFlag : 0) | (serverPicoseconds != 0 ? DataValueServerPicosecondsFlag : 0));
        WriteByte(mask);
        if (variant is { } content)
            WriteVariant(content);
        var length = (status != UaStatusCodes.Good ? sizeof(uint) : 0) + (source != null ? sizeof(long) : 0)
            + (sourcePicoseconds != 0 ? sizeof(ushort) : 0) + (server != null ? sizeof(long) : 0)
            + (serverPicoseconds != 0 ? sizeof(ushort) : 0);
        if (length == 0)
            return;
        if (length > _limits.MaxMessageLength - _written)
        {
            if (status != UaStatusCodes.Good)
                WriteUInt32(status);
            if (source is { } limitedSource)
                WriteDateTime(limitedSource);
            if (sourcePicoseconds != 0)
                WriteUInt16(sourcePicoseconds);
            if (server is { } limitedServer)
                WriteDateTime(limitedServer);
            if (serverPicoseconds != 0)
                WriteUInt16(serverPicoseconds);
            return;
        }
        var destination = Reserve(length);
        var offset = 0;
        if (status != UaStatusCodes.Good)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(destination, status);
            offset += sizeof(uint);
        }
        if (source is { } sourceTimestamp)
        {
            BinaryPrimitives.WriteInt64LittleEndian(destination[offset..], EncodeDateTime(sourceTimestamp));
            offset += sizeof(long);
        }
        if (sourcePicoseconds != 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(destination[offset..], sourcePicoseconds);
            offset += sizeof(ushort);
        }
        if (server is { } serverTimestamp)
        {
            BinaryPrimitives.WriteInt64LittleEndian(destination[offset..], EncodeDateTime(serverTimestamp));
            offset += sizeof(long);
        }
        if (serverPicoseconds != 0)
            BinaryPrimitives.WriteUInt16LittleEndian(destination[offset..], serverPicoseconds);
        Commit(length);
    }

    /// <summary>
    /// 编码诊断存在位并限制嵌套深度，索引字段保持协议规定的读取顺序。
    /// </summary>
    public void WriteDiagnosticInfo(UaDiagnosticInfo? value)
    {
        if (value == null)
        {
            WriteByte(0);
            return;
        }
        EnterStructure();
        try
        {
            WriteByte((byte)((value.SymbolicId != null ? 1 : 0) | (value.NamespaceUri != null ? 2 : 0) |
                (value.LocalizedText != null ? 4 : 0) | (value.Locale != null ? 8 : 0) | (value.AdditionalInfo != null ? 16 : 0) |
                (value.InnerStatusCode != null ? 32 : 0) | (value.InnerDiagnosticInfo != null ? 64 : 0)));
            if (value.SymbolicId is { } symbolic)
                WriteInt32(symbolic);
            if (value.NamespaceUri is { } ns)
                WriteInt32(ns);
            if (value.Locale is { } locale)
                WriteInt32(locale);
            if (value.LocalizedText is { } text)
                WriteInt32(text);
            if (value.AdditionalInfo != null)
                WriteString(value.AdditionalInfo);
            if (value.InnerStatusCode is { } status)
                WriteUInt32(status);
            if (value.InnerDiagnosticInfo != null)
                WriteDiagnosticInfo(value.InnerDiagnosticInfo);
        }
        finally
        {
            ExitStructure();
        }
    }

    /// <summary>
    /// 限制变长字段的字节数，避免单个字段吞掉无界内存。
    /// </summary>
    private readonly void CheckByteLength(int length)
    {
        if (length > _limits.MaxByteStringLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "UA string length exceeds the encoding limit.");
    }
}
