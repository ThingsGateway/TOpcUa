using System;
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
    /// 调用方在当前同步解码期间保持有效的输入。
    /// </summary>
    private readonly ReadOnlySpan<byte> _input;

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
    /// 当前读取器最近解码的非空文本，重复 ASCII 名称直接复用，不保留可被调用方改写的输入切片。
    /// </summary>
    private string? _lastString;

    /// <summary>
    /// 前一个不同的非空文本，覆盖名称与语言标签交替出现的情况，存储始终限制为两个字符串引用。
    /// </summary>
    private string? _previousString;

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

    /// <summary>
    /// 已经消费的字节数。
    /// </summary>
    public readonly int Position => _position;

    /// <summary>
    /// 还未消费的字节数。
    /// </summary>
    public readonly int Remaining => _input.Length - _position;

    /// <summary>
    /// 借用一个已检查长度的输入切片。
    /// </summary>
    public ReadOnlySpan<byte> ReadRaw(int length)
    {
        if (length < 0 || length > Remaining)
            throw new UaException(UaStatusCodes.BadDecodingError, "Truncated UA binary payload.");
        var result = _input.Slice(_position, length);
        _position += length;
        return result;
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
    {
        var length = ReadByteLength();
        if (length < 0)
            return null;
        var bytes = ReadRaw(length);
        ClaimAllocation(length * 2L);
        if (length == 0)
            return string.Empty;
        if (_lastString is { } previous && Ascii.Equals(bytes, previous))
            return previous;
        if (_previousString is { } earlier && Ascii.Equals(bytes, earlier))
        {
            _previousString = _lastString;
            return _lastString = earlier;
        }
        try
        {
            var value = Utf8.GetString(bytes);
            _previousString = _lastString;
            return _lastString = value;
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
        var bytes = ReadRaw(length);
        ClaimAllocation(length);
        return bytes.ToArray();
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
        var encoding = ReadByte();
        if ((encoding & 0xc0) != 0)
            throw new UaException(UaStatusCodes.BadDecodingError, "Expanded flags are not allowed in NodeId.");
        return ReadNodeIdCore(encoding);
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
                return new UaNodeId(ReadString() ?? string.Empty, ns);
            }
            case 4:
            {
                var ns = ReadUInt16();
                return new UaNodeId(ReadGuid(), ns);
            }
            case 5:
            {
                var ns = ReadUInt16();
                var length = ReadByteLength();
                if (length < 0)
                    length = 0;
                ClaimAllocation(length);
                return new UaNodeId(ReadRaw(length), ns);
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
    {
        var mask = ReadByte();
        if ((mask & ~3) != 0)
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid LocalizedText mask.");
        var locale = (mask & 1) != 0 ? ReadString() : null;
        var text = (mask & 2) != 0 ? ReadString() : null;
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
        return new UaExtensionObject(id, encoding, encoding == 0 ? null : ReadByteString());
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
        var bytes = ReadRaw(checked(length * Unsafe.SizeOf<T>()));
        var result = GC.AllocateUninitializedArray<T>(length);
        bytes.CopyTo(MemoryMarshal.AsBytes(result.AsSpan()));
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
