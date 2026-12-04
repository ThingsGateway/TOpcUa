using System;
using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>
/// 结构位集合的低位优先访问规则，未声明位与未修改字节均原样保留，不折叠空字节串。
/// </summary>
public static class UaOptionSetBits
{
    /// <summary>
    /// 每个 ByteString 元素按最低有效位开始编号，与整数位集合和 EnumDefinition 的位索引一致。
    /// </summary>
    private const int BitsPerByte = sizeof(byte) * 8;

    /// <summary>
    /// 有效位缺失时返回 null；有效但 Value 未覆盖的位按零解释，读取不扩展或规范化任何输入。
    /// </summary>
    public static bool? GetBit(ReadOnlySpan<byte> value, ReadOnlySpan<byte> validBits, int bitIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bitIndex);
        var index = bitIndex / BitsPerByte;
        var mask = 1 << (bitIndex % BitsPerByte);
        if (index >= validBits.Length || (validBits[index] & mask) == 0)
        {
            return null;
        }
        return index < value.Length && (value[index] & mask) != 0;
    }

    /// <summary>
    /// 修改调用方拥有的字节串，按需扩展并设置有效位；null 只清有效位，超过字段配额在修改前失败。
    /// </summary>
    public static void SetBit(ref byte[]? value, ref byte[]? validBits, int bitIndex, bool? state, UaEncodingLimits? limits = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bitIndex);
        var index = bitIndex / BitsPerByte;
        var mask = (byte)(1 << (bitIndex % BitsPerByte));
        var maximum = (limits ?? UaEncodingLimits.Default).MaxByteStringLength;
        if (state.HasValue && index >= maximum || value?.Length > maximum || validBits?.Length > maximum)
        {
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "OptionSet bit exceeds the byte string limit.");
        }
        if (!state.HasValue)
        {
            if (validBits != null && index < validBits.Length)
            {
                if (ReferenceEquals(value, validBits))
                {
                    validBits = validBits.AsSpan().ToArray();
                }
                validBits[index] &= (byte)~mask;
            }
            return;
        }
        if (ReferenceEquals(value, validBits) && value != null)
        {
            validBits = validBits.AsSpan().ToArray();
        }
        if (value == null || value.Length <= index)
        {
            Array.Resize(ref value, index + 1);
        }
        if (validBits == null || validBits.Length <= index)
        {
            Array.Resize(ref validBits, index + 1);
        }
        value[index] = state.Value ? (byte)(value[index] | mask) : (byte)(value[index] & ~mask);
        validBits[index] |= mask;
    }

    /// <summary>
    /// 按描述器名称取得位索引，运行时字段容器必须明确属于结构 OptionSet。
    /// </summary>
    public static bool? GetBit(UaStructureValue value, string name)
    {
        var bit = FindBit(value, name);
        return GetBit((byte[]?)value[0], (byte[]?)value[1], bit);
    }

    /// <summary>
    /// 修改一个具名位并回填可能增长的两个字段，未知位及其有效状态保持原文。
    /// </summary>
    public static void SetBit(UaStructureValue value, string name, bool? state, UaEncodingLimits? limits = null)
    {
        var bit = FindBit(value, name);
        var bytes = (byte[]?)value[0];
        var validity = (byte[]?)value[1];
        SetBit(ref bytes, ref validity, bit, state, limits);
        value[0] = bytes;
        value[1] = validity;
    }

    /// <summary>
    /// 返回已声明且有效为真的成员名称，不把未命名的线上位误当作模型成员。
    /// </summary>
    public static IReadOnlyList<string> GetSetFieldNames(UaStructureValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Descriptor.Kind != UaTypeKind.OptionSet)
        {
            throw new ArgumentException("Named bit access requires a structure OptionSet.", nameof(value));
        }
        var names = new List<string>();
        foreach (var member in value.Descriptor.EnumMembers)
        {
            if (GetBit((byte[]?)value[0], (byte[]?)value[1], checked((int)member.Value)) == true)
            {
                names.Add(member.Name);
            }
        }
        return names;
    }

    /// <summary>
    /// 元数据只在用户按名称访问时查找，不为每个结构实例创建额外索引或缓存。
    /// </summary>
    private static int FindBit(UaStructureValue value, string name)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(name);
        if (value.Descriptor.Kind != UaTypeKind.OptionSet)
        {
            throw new ArgumentException("Named bit access requires a structure OptionSet.", nameof(value));
        }
        foreach (var member in value.Descriptor.EnumMembers)
        {
            if (string.Equals(member.Name, name, StringComparison.Ordinal))
            {
                return checked((int)member.Value);
            }
        }
        throw new KeyNotFoundException("OptionSet member is not declared: " + name);
    }
}
