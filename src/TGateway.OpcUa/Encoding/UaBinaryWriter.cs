using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

using TouchSocket.Core;

namespace TGateway.OpcUa;

/// <summary>
/// 直接向调用方拥有的缓冲写入 UA Binary，所有长度在写入前检查。
/// </summary>
public ref struct UaBinaryWriter
{
    /// <summary>
    /// 严格 UTF-8 编码器，拒绝无法表示的孤立代理项。
    /// </summary>
    private static readonly UTF8Encoding Utf8 = UaBinaryFieldValidation.Utf8;

    /// <summary>
    /// 协议日期纪元对应的 .NET tick 数，用于写出一六〇一年起的时间差。
    /// </summary>
    internal const long DateTimeEpochTicks = 504911232000000000L;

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

    /// <summary>本地化文本携带语言标签时设置此位。</summary>
    private const byte LocalizedTextLocaleFlag = 1;

    /// <summary>本地化文本携带正文时设置此位，空串仍有正文。</summary>
    private const byte LocalizedTextTextFlag = 2;

    /// <summary>
    /// 扩展节点头声明后续绝对命名空间 URI，同时要求线上命名空间索引归零。
    /// </summary>
    private const byte ExpandedNodeIdNamespaceUriFlag = 128;

    /// <summary>
    /// 扩展节点头声明后续远端服务器索引。
    /// </summary>
    private const byte ExpandedNodeIdServerIndexFlag = 64;

    /// <summary>
    /// 小变长数组沿用单遍写入，大数组才预留已验证的连续输出容量。
    /// </summary>
    private const int VariableArrayPreallocationThreshold = 32;

    /// <summary>数值节点标识的形式编号，与节点值的缺省形式一致。</summary>
    private const byte NumericIdentifierKind = 0;

    /// <summary>字符串节点标识的形式编号。</summary>
    private const byte StringIdentifierKind = 1;

    /// <summary>零命名空间和单字节数值使用双字节节点编码。</summary>
    private const byte TwoByteNodeIdEncoding = 0;

    /// <summary>单字节命名空间和双字节数值使用四字节节点编码。</summary>
    private const byte FourByteNodeIdEncoding = 1;

    /// <summary>完整命名空间和数值使用七字节节点编码。</summary>
    private const byte NumericNodeIdEncoding = 2;

    /// <summary>字符串节点编码包含完整命名空间和带长度的 UTF-8 正文。</summary>
    private const byte StringNodeIdEncoding = 3;

    /// <summary>GUID 节点编码保留完整命名空间和十六字节标识。</summary>
    private const byte GuidNodeIdEncoding = 4;

    /// <summary>不透明节点编码包含完整命名空间和带长度的字节正文。</summary>
    private const byte OpaqueNodeIdEncoding = 5;

    /// <summary>未知形式只交给实际编码入口报告，不让容量预检提前改变失败位置。</summary>
    private const byte InvalidNodeIdEncoding = byte.MaxValue;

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

    /// <summary>嵌套模型正文同时受外层消息和本层字节串预算限制，离开本层后恢复外层上限。</summary>
    private int _maximumWritten;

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
        _maximumWritten = _limits.MaxMessageLength;
    }

    /// <summary>
    /// 当前消息已编码字节数。
    /// </summary>
    public readonly int WrittenCount => _written;

    /// <summary>
    /// 取得有界写入区域。保留调用边界，避免每个生成字段重复展开配额检查和底层缓冲增长逻辑。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Span<byte> Reserve(int length)
    {
        if (length < 0 || length > _maximumWritten - _written)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "UA message exceeds the encoding limit.");
        return _output.GetSpan(length)[..length];
    }

    /// <summary>
    /// 写完后才推进外部游标，生成字段共用一次编译的缓冲提交逻辑。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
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
    /// 字符串数组先提交原有长度字段，再为大数组预留连续空间，元素仍按原规则逐项校验和提交。
    /// </summary>
    internal void WriteStringArray(string?[]? values)
    {
        WriteArrayLength(values?.Length ?? -1);
        if (values == null)
            return;
        ReserveStringArray(values);
        foreach (var value in values)
            WriteString(value);
    }

    /// <summary>
    /// 只为框架连续数组缓冲消除扩容副本；其他输出保留各自的容量申请和失败前缀。
    /// </summary>
    private void ReserveStringArray(string?[] values)
    {
        if (values.Length < VariableArrayPreallocationThreshold || _output is not ArrayBufferWriter<byte>)
            return;
        var available = _maximumWritten - _written;
        long length = 0;
        foreach (var value in values)
        {
            if (!UaBinaryFieldValidation.TryGetStringLength(value, _limits, out var contentLength))
                return;
            length += sizeof(int) + (long)contentLength;
            if (length > available)
                return;
        }
        _output.GetSpan((int)length);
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
        WriteByteString(value.AsSpan());
    }

    /// <summary>
    /// 字节串数组逐项保留空引用和空正文，较大连续输出先预留完整容量。
    /// </summary>
    internal void WriteByteStringArray(byte[]?[]? values)
    {
        WriteArrayLength(values?.Length ?? -1);
        if (values == null)
            return;
        ReserveByteStringArray(values);
        foreach (var value in values)
            WriteByteString(value);
    }

    /// <summary>
    /// 容量预检只读取已有正文长度，字段超限或消息预算不足时保留原逐项失败位置。
    /// </summary>
    private void ReserveByteStringArray(byte[]?[] values)
    {
        if (values.Length < VariableArrayPreallocationThreshold || _output is not ArrayBufferWriter<byte>)
            return;
        var available = _maximumWritten - _written;
        long length = 0;
        foreach (var value in values)
        {
            var contentLength = value?.Length ?? 0;
            if (contentLength > _limits.MaxByteStringLength)
                return;
            length += sizeof(int) + (long)contentLength;
            if (length > available)
                return;
        }
        _output.GetSpan((int)length);
    }

    /// <summary>已存在的字节串直接写入最终目标，数组和稳定正文切片共用长度与配额校验。</summary>
    private void WriteByteString(scoped ReadOnlySpan<byte> value)
    {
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

    /// <summary>大时标数组在连续输出上一次申请正文，逐项保留时区转换和边界哨兵。受限输出按原顺序提交。</summary>
    internal void WriteDateTimeArray(DateTime[]? values)
    {
        WriteArrayLength(values?.Length ?? -1);
        if (values == null) return;
        if (values.Length < VariableArrayPreallocationThreshold || _output is not (ByteBlock or ArrayBufferWriter<byte>)
            || values.Length > (_maximumWritten - _written) / sizeof(long))
        {
            foreach (var value in values) WriteDateTime(value);
            return;
        }
        var length = values.Length * sizeof(long);
        var bytes = Reserve(length);
        foreach (var value in values)
        {
            BinaryPrimitives.WriteInt64LittleEndian(bytes, EncodeDateTime(value));
            bytes = bytes[sizeof(long)..];
        }
        Commit(length);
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
    /// GUID 数组保留逐项混合字节序编码，仅对连续缓冲预留足额空间以避免重复扩容。
    /// </summary>
    internal void WriteGuidArray(Guid[]? values)
    {
        WriteArrayLength(values?.Length ?? -1);
        if (values == null)
            return;
        if (values.Length >= VariableArrayPreallocationThreshold && _output is ArrayBufferWriter<byte>)
        {
            var length = (long)values.Length * Unsafe.SizeOf<Guid>();
            if (length <= _maximumWritten - _written)
                _output.GetSpan((int)length);
        }
        foreach (var value in values)
            WriteGuid(value);
    }

    /// <summary>
    /// 为数值节点选择最短允许编码，其他形式保留完整内容。
    /// </summary>
    public void WriteNodeId(UaNodeId value)
    {
        WriteNodeIdCore(value, 0);
    }

    /// <summary>
    /// 节点数组共享原标量编码和身份所有权，仅为较大连续输出预留所需空间。
    /// </summary>
    internal void WriteNodeIdArray(UaNodeId[]? values)
    {
        WriteArrayLength(values?.Length ?? -1);
        if (values == null)
            return;
        ReserveNodeIdArray(values);
        foreach (var value in values)
            WriteNodeId(value);
    }

    /// <summary>
    /// 普通节点沿相同宽度规则预估连续容量，异常字段仍由原逐项编码报告。
    /// </summary>
    private void ReserveNodeIdArray(UaNodeId[] values)
    {
        if (values.Length < VariableArrayPreallocationThreshold || _output is not ArrayBufferWriter<byte>)
            return;
        var available = _maximumWritten - _written;
        long length = 0;
        foreach (var value in values)
        {
            if (!TryGetNodeIdLength(value, 0, out var elementLength))
                return;
            length += elementLength;
            if (length > available)
                return;
        }
        _output.GetSpan((int)length);
    }

    /// <summary>
    /// 合并扩展节点存在位，仅覆盖线上命名空间索引，不重建或复制调用方标识。
    /// </summary>
    private void WriteNodeIdCore(UaNodeId value, byte flags)
    {
        var namespaceIndex = (flags & ExpandedNodeIdNamespaceUriFlag) != 0 ? (ushort)0 : value.NamespaceIndex;
        switch (GetNodeIdEncoding(value, flags))
        {
            case TwoByteNodeIdEncoding:
                WriteByte(flags);
                WriteByte((byte)value.NumericIdentifier);
                break;
            case FourByteNodeIdEncoding:
                WriteByte((byte)(flags | FourByteNodeIdEncoding));
                WriteByte((byte)namespaceIndex);
                WriteUInt16((ushort)value.NumericIdentifier);
                break;
            case NumericNodeIdEncoding:
                WriteByte((byte)(flags | NumericNodeIdEncoding));
                WriteUInt16(namespaceIndex);
                WriteUInt32(value.NumericIdentifier);
                break;
            case StringNodeIdEncoding:
                WriteByte((byte)(flags | StringNodeIdEncoding));
                WriteUInt16(namespaceIndex);
                WriteString(value.StringIdentifier);
                break;
            case GuidNodeIdEncoding:
                WriteByte((byte)(flags | GuidNodeIdEncoding));
                WriteUInt16(namespaceIndex);
                WriteGuid(value.GuidIdentifier);
                break;
            case OpaqueNodeIdEncoding:
                WriteByte((byte)(flags | OpaqueNodeIdEncoding));
                WriteUInt16(namespaceIndex);
                CheckByteLength(value.OpaqueIdentifier.Length);
                WriteInt32(value.OpaqueIdentifier.Length);
                WriteRaw(value.OpaqueIdentifier.Span);
                break;
            default:
                throw new UaException(UaStatusCodes.BadEncodingError, "Invalid NodeId identifier kind.");
        }
    }

    /// <summary>
    /// 实际编码和容量预检共用节点宽度选择，URI 标志只覆盖线上的命名空间索引。
    /// </summary>
    private static byte GetNodeIdEncoding(UaNodeId value, byte flags)
    {
        var namespaceIndex = (flags & ExpandedNodeIdNamespaceUriFlag) != 0 ? (ushort)0 : value.NamespaceIndex;
        return value.Kind switch
        {
            NumericIdentifierKind when namespaceIndex == 0 && value.NumericIdentifier <= byte.MaxValue => TwoByteNodeIdEncoding,
            NumericIdentifierKind when namespaceIndex <= byte.MaxValue && value.NumericIdentifier <= ushort.MaxValue => FourByteNodeIdEncoding,
            NumericIdentifierKind => NumericNodeIdEncoding,
            StringIdentifierKind => StringNodeIdEncoding,
            UaNodeId.GuidKind => GuidNodeIdEncoding,
            UaNodeId.OpaqueKind => OpaqueNodeIdEncoding,
            _ => InvalidNodeIdEncoding
        };
    }

    /// <summary>
    /// URI 存在时将在线命名空间索引置零，不修改原值。
    /// </summary>
    public void WriteExpandedNodeId(UaExpandedNodeId value)
    {
        WriteNodeIdCore(value.NodeId, (byte)((value.NamespaceUri != null ? ExpandedNodeIdNamespaceUriFlag : 0)
            | (value.ServerIndex != 0 ? ExpandedNodeIdServerIndexFlag : 0)));
        if (value.NamespaceUri != null)
            WriteString(value.NamespaceUri);
        if (value.ServerIndex != 0)
            WriteUInt32(value.ServerIndex);
    }

    /// <summary>
    /// 扩展节点数组仍逐项提交完整字段，大数组只提前预留满足当前正文预算的连续空间。
    /// </summary>
    internal void WriteExpandedNodeIdArray(UaExpandedNodeId[]? values)
    {
        WriteArrayLength(values?.Length ?? -1);
        if (values == null)
            return;
        ReserveExpandedNodeIdArray(values);
        foreach (var value in values)
            WriteExpandedNodeId(value);
    }

    /// <summary>
    /// 仅预留可增长框架缓冲，任一字段非法或预算不足时保留逐项编码的原失败前缀。
    /// </summary>
    private void ReserveExpandedNodeIdArray(UaExpandedNodeId[] values)
    {
        if (values.Length < VariableArrayPreallocationThreshold || _output is not ArrayBufferWriter<byte>)
            return;
        var available = _maximumWritten - _written;
        long length = 0;
        foreach (var value in values)
        {
            if (!TryGetExpandedNodeIdLength(value, out var elementLength))
                return;
            length += elementLength;
            if (length > available)
                return;
        }
        _output.GetSpan((int)length);
    }

    /// <summary>
    /// 根据实际节点编码计算线长度，URI 的存在性和远端服务器字段分别计入。
    /// </summary>
    private readonly bool TryGetExpandedNodeIdLength(UaExpandedNodeId value, out long length)
    {
        var flags = value.NamespaceUri != null ? ExpandedNodeIdNamespaceUriFlag : (byte)0;
        if (!TryGetNodeIdLength(value.NodeId, flags, out length))
            return false;
        if (value.NamespaceUri != null)
        {
            if (!UaBinaryFieldValidation.TryGetStringLength(value.NamespaceUri, _limits, out var uriLength))
                return false;
            length += sizeof(int) + (long)uriLength;
        }
        if (value.ServerIndex != 0)
            length += sizeof(uint);
        return true;
    }

    /// <summary>
    /// 普通和扩展节点共用线长度事实，数值宽度由实际编码入口的选择方法决定。
    /// </summary>
    private readonly bool TryGetNodeIdLength(UaNodeId node, byte flags, out long length)
    {
        length = 0;
        switch (GetNodeIdEncoding(node, flags))
        {
            case TwoByteNodeIdEncoding:
                length = sizeof(byte) + sizeof(byte);
                break;
            case FourByteNodeIdEncoding:
                length = sizeof(byte) + sizeof(byte) + sizeof(ushort);
                break;
            case NumericNodeIdEncoding:
                length = sizeof(byte) + sizeof(ushort) + sizeof(uint);
                break;
            case StringNodeIdEncoding:
                if (!UaBinaryFieldValidation.TryGetStringLength(node.StringIdentifier, _limits, out var stringLength))
                    return false;
                length = sizeof(byte) + sizeof(ushort) + sizeof(int) + (long)stringLength;
                break;
            case GuidNodeIdEncoding:
                length = sizeof(byte) + sizeof(ushort) + Unsafe.SizeOf<Guid>();
                break;
            case OpaqueNodeIdEncoding:
                var opaqueLength = node.OpaqueIdentifier.Length;
                if (opaqueLength > _limits.MaxByteStringLength)
                    return false;
                length = sizeof(byte) + sizeof(ushort) + sizeof(int) + (long)opaqueLength;
                break;
            default:
                return false;
        }
        return true;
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
    /// 限定名称数组按协议顺序写入；大数组预留 UTF-8 正文和命名空间索引的连续空间。
    /// </summary>
    internal void WriteQualifiedNameArray(UaQualifiedName[]? values)
    {
        WriteArrayLength(values?.Length ?? -1);
        if (values == null)
            return;
        ReserveQualifiedNameArray(values);
        foreach (var value in values)
            WriteQualifiedName(value);
    }

    /// <summary>
    /// 容量预估不提交字节，遇到字段或当前正文预算不足仍由逐项编码保留原失败位置。
    /// </summary>
    private void ReserveQualifiedNameArray(UaQualifiedName[] values)
    {
        if (values.Length < VariableArrayPreallocationThreshold || _output is not ArrayBufferWriter<byte>)
            return;
        var available = _maximumWritten - _written;
        long length = 0;
        foreach (var value in values)
        {
            if (!UaBinaryFieldValidation.TryGetStringLength(value.Name, _limits, out var contentLength))
                return;
            length += sizeof(ushort) + sizeof(int) + (long)contentLength;
            if (length > available)
                return;
        }
        _output.GetSpan((int)length);
    }

    /// <summary>
    /// 按各字段存在位编码本地化文本。
    /// </summary>
    public void WriteLocalizedText(UaLocalizedText value)
    {
        WriteByte((byte)((value.Locale != null ? LocalizedTextLocaleFlag : 0) | (value.Text != null ? LocalizedTextTextFlag : 0)));
        if (value.Locale != null)
            WriteString(value.Locale);
        if (value.Text != null)
            WriteString(value.Text);
    }

    /// <summary>
    /// 本地化文本数组保留缺省与空串差异，较大数组在原顺序编码前预留输出容量。
    /// </summary>
    internal void WriteLocalizedTextArray(UaLocalizedText[]? values)
    {
        WriteArrayLength(values?.Length ?? -1);
        if (values == null)
            return;
        ReserveLocalizedTextArray(values);
        foreach (var value in values)
            WriteLocalizedText(value);
    }

    /// <summary>
    /// 只为连续数组缓冲预估语言标签及正文；不合法字段和不足预算仍交给逐项编码报告。
    /// </summary>
    private void ReserveLocalizedTextArray(UaLocalizedText[] values)
    {
        if (values.Length < VariableArrayPreallocationThreshold || _output is not ArrayBufferWriter<byte>)
            return;
        var available = _maximumWritten - _written;
        long length = 0;
        foreach (var value in values)
        {
            if (!UaBinaryFieldValidation.TryGetStringLength(value.Locale, _limits, out var localeLength)
                || !UaBinaryFieldValidation.TryGetStringLength(value.Text, _limits, out var textLength))
                return;
            length += sizeof(byte) + (value.Locale != null ? sizeof(int) + (long)localeLength : 0)
                + (value.Text != null ? sizeof(int) + (long)textLength : 0);
            if (length > available)
                return;
        }
        _output.GetSpan((int)length);
    }

    /// <summary>
    /// 原样写出连续或分段扩展正文，分段先检查整体配额再逐段写入，避免合并临时数组。
    /// </summary>
    public void WriteExtensionObject(UaExtensionObject value)
    {
        if (value.Encoding > UaExtensionObjectEncodings.Xml)
            throw new UaException(UaStatusCodes.BadEncodingError, "Invalid ExtensionObject encoding.");
        if (value.Encoding == UaExtensionObjectEncodings.Binary && value.DeferredBody is { } deferred
            && deferred.TryWriteModel(ref this, value.EncodingId)) return;
        if (value.Encoding == UaExtensionObjectEncodings.Binary && value.DeferredBody is { } segmented
            && segmented.TryGetSequence(out var sequence))
        {
            var length = sequence.Length;
            WriteNodeId(value.EncodingId);
            WriteByte(value.Encoding);
            CheckByteLength(length);
            WriteInt32((int)length);
            if (length > _maximumWritten - _written)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "UA message exceeds the encoding limit.");
            foreach (var memory in sequence) WriteRaw(memory.Span);
            return;
        }
        var body = value.EncodedBody;
        if (value.Encoding == UaExtensionObjectEncodings.None && body.HasValue)
            throw new UaException(UaStatusCodes.BadEncodingError, "Invalid ExtensionObject encoding.");
        WriteNodeId(value.EncodingId);
        WriteByte(value.Encoding);
        if (value.Encoding != UaExtensionObjectEncodings.None)
        {
            if (body.HasValue) WriteByteString(body.Value.Span);
            else WriteInt32(-1);
        }
    }

    /// <summary>
    /// 扩展数组保留逐项编码；只有原始正文组成的大数组才预留完整连续输出容量。
    /// </summary>
    internal void WriteExtensionObjectArray(UaExtensionObject[]? values)
    {
        WriteArrayLength(values?.Length ?? -1);
        if (values == null)
            return;
        ReserveExtensionObjectArray(values);
        foreach (var value in values)
            WriteExtensionObject(value);
    }

    /// <summary>
    /// 长度检查不物化延后正文或执行业务模型，遇到此类元素继续沿原单遍编码路径处理。
    /// </summary>
    private void ReserveExtensionObjectArray(UaExtensionObject[] values)
    {
        if (values.Length < VariableArrayPreallocationThreshold || _output is not ArrayBufferWriter<byte>)
            return;
        var available = _maximumWritten - _written;
        long length = 0;
        foreach (var value in values)
        {
            if (value.Encoding > UaExtensionObjectEncodings.Xml || value.DeferredBody != null
                || !TryGetNodeIdLength(value.EncodingId, 0, out var identifierLength))
                return;
            var body = value.EncodedBody;
            if (value.Encoding == UaExtensionObjectEncodings.None && body.HasValue
                || body.HasValue && body.Value.Length > _limits.MaxByteStringLength)
                return;
            length += identifierLength + sizeof(byte);
            if (value.Encoding != UaExtensionObjectEncodings.None)
                length += sizeof(int) + (long)(body?.Length ?? 0);
            if (length > available)
                return;
        }
        _output.GetSpan((int)length);
    }

    /// <summary>
    /// 可回填的发送缓冲直接编码一次并写回长度；其他输出先使用有界临时缓冲，均继承当前递归与消息预算。
    /// </summary>
    internal void WriteModelBody(IUaEncodable model)
    {
        var buffer = _output as ByteBlock ?? (_output as UaClientRequestLease)?.EncodingBuffer;
        if (buffer == null)
        {
            using var temporary = UaMessageEncoding.CreateBuffer();
            var nested = new UaBinaryWriter(temporary, _limits)
            {
                _depth = _depth,
                _maximumWritten = Math.Min(_limits.MaxByteStringLength, Math.Max(0, _maximumWritten - _written - sizeof(int)))
            };
            model.Encode(ref nested);
            WriteByteString(temporary.Span);
            return;
        }
        var lengthOffset = buffer.Position;
        WriteInt32(0);
        var start = _written;
        var outerMaximum = _maximumWritten;
        _maximumWritten = start + Math.Min(_limits.MaxByteStringLength, outerMaximum - start);
        try
        {
            model.Encode(ref this);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.TotalMemory.Span.Slice(lengthOffset, sizeof(int)), _written - start);
        }
        finally
        {
            _maximumWritten = outerMaximum;
        }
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
        if (length > _maximumWritten - _written)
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
    /// 数据值数组沿用逐项编码，较大数组先为可直接计算的正文预留连续容量。
    /// </summary>
    internal void WriteDataValueArray(UaDataValue[]? values)
    {
        WriteArrayLength(values?.Length ?? -1);
        if (values == null)
            return;
        if (_output is ByteBlock && values.Length >= VariableArrayPreallocationThreshold
            && TryWriteTimestampedDoubles(values)) return;
        ReserveDataValueArray(values);
        foreach (var value in values)
            WriteDataValue(value);
    }

    /// <summary>确认整批为双时标 Double 后按精确长度预留连续请求缓冲。异构数组仍逐字段编码。</summary>
    private bool TryWriteTimestampedDoubles(UaDataValue[] values)
    {
        if (_depth >= _limits.MaxDepth || values.Length > (_maximumWritten - _written) / UaHistoryBinaryBody.RowBytes) return false;
        foreach (ref readonly var value in values.AsSpan())
            if (!TryGetTimestampedDouble(value, out _, out _, out _)) return false;
        var bytes = Reserve(values.Length * UaHistoryBinaryBody.RowBytes);
        var index = 0;
        foreach (ref readonly var value in values.AsSpan())
        {
            if (!TryGetTimestampedDouble(value, out var number, out var source, out var server)) break;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes, UaHistoryBinaryBody.RowHeader);
            BinaryPrimitives.WriteDoubleLittleEndian(bytes[2..], number);
            BinaryPrimitives.WriteInt64LittleEndian(bytes[10..], EncodeDateTime(source));
            BinaryPrimitives.WriteInt64LittleEndian(bytes[18..], EncodeDateTime(server));
            bytes = bytes[UaHistoryBinaryBody.RowBytes..];
            index++;
        }
        Commit(index * UaHistoryBinaryBody.RowBytes);
        for (; index < values.Length; index++) WriteDataValue(values[index]);
        return true;
    }

    /// <summary>只合并内联 Double、Good 品质和无皮秒的双时标；外部构造的其它 Variant 仍由标准写入器校验。</summary>
    private static bool TryGetTimestampedDouble(in UaDataValue value, out double number, out DateTime source, out DateTime server)
    {
        if (value.StatusCode == UaStatusCodes.Good && value.SourcePicoseconds == 0 && value.ServerPicoseconds == 0
            && value.Value is { HasInlineScalar: true, Type: UaBuiltInType.Double } scalar
            && value.SourceTimestamp is { } sourceTime && value.ServerTimestamp is { } serverTime)
        {
            number = scalar.GetDouble();
            source = sourceTime;
            server = serverTime;
            return true;
        }
        number = default;
        source = server = default;
        return false;
    }

    /// <summary>
    /// 预留固定宽度标量及文本正文，重复不可变文本复用字节长度；复杂值及不足预算保留原顺序写入。
    /// </summary>
    private void ReserveDataValueArray(UaDataValue[] values)
    {
        if (values.Length < VariableArrayPreallocationThreshold || _output is not ArrayBufferWriter<byte>)
            return;
        var available = _maximumWritten - _written;
        long length = 0;
        string? previousText = null;
        var previousTextLength = 0;
        foreach (var value in values)
        {
            var source = value.SourceTimestamp;
            var server = value.ServerTimestamp;
            var sourcePicoseconds = value.SourcePicoseconds;
            var serverPicoseconds = value.ServerPicoseconds;
            if (sourcePicoseconds > UaDataValue.MaximumPicoseconds || serverPicoseconds > UaDataValue.MaximumPicoseconds
                || sourcePicoseconds != 0 && source == null || serverPicoseconds != 0 && server == null)
                return;
            length += sizeof(byte) + (value.StatusCode != UaStatusCodes.Good ? sizeof(uint) : 0)
                + (source != null ? sizeof(long) : 0) + (server != null ? sizeof(long) : 0)
                + (sourcePicoseconds != 0 ? sizeof(ushort) : 0) + (serverPicoseconds != 0 ? sizeof(ushort) : 0);
            if (value.Value is { } variant)
            {
                if (variant.IsArray || variant.Dimensions != null)
                    return;
                var type = variant.Type;
                long bodyLength = type switch
                {
                    UaBuiltInType.Null => 0,
                    UaBuiltInType.Boolean or UaBuiltInType.SByte or UaBuiltInType.Byte => sizeof(byte),
                    UaBuiltInType.Int16 or UaBuiltInType.UInt16 => sizeof(short),
                    UaBuiltInType.Int32 or UaBuiltInType.UInt32 or UaBuiltInType.Float or UaBuiltInType.StatusCode => sizeof(int),
                    UaBuiltInType.Int64 or UaBuiltInType.UInt64 or UaBuiltInType.Double or UaBuiltInType.DateTime => sizeof(long),
                    UaBuiltInType.Guid => Unsafe.SizeOf<Guid>(),
                    _ => -1
                };
                if (type is UaBuiltInType.String or UaBuiltInType.XmlElement)
                {
                    var text = variant.Value;
                    if (text != null && text is not string)
                        return;
                    if (!ReferenceEquals(previousText, text))
                    {
                        if (!UaBinaryFieldValidation.TryGetStringLength((string?)text, _limits, out previousTextLength))
                            return;
                        previousText = (string?)text;
                    }
                    bodyLength = sizeof(int) + (long)previousTextLength;
                }
                if (bodyLength < 0 || type == UaBuiltInType.Null && variant.Value != null)
                    return;
                length += sizeof(byte) + bodyLength;
            }
            if (length > available)
                return;
        }
        _output.GetSpan((int)length);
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
    private readonly void CheckByteLength(long length)
    {
        if (length > _limits.MaxByteStringLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "UA string length exceeds the encoding limit.");
    }
}
