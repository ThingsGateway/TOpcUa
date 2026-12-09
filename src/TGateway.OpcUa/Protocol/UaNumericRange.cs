using System;
using System.Globalization;
using System.Text;

namespace TGateway.OpcUa;

/// <summary>
/// 不可变的 IndexRange 选择器，按行优先顺序处理扁平矩阵，不修改输入数组。
/// </summary>
public sealed class UaNumericRange
{
    /// <summary>
    /// 每个维度的闭区间，解析后不再接受调用方修改。
    /// </summary>
    private readonly UaRangeBound[] _bounds;

    /// <summary>
    /// 空范围表示使用完整值，共享实例不会缓存请求或节点数据。
    /// </summary>
    public static UaNumericRange Empty { get; } = new(Array.Empty<UaRangeBound>());

    /// <summary>过滤游标计入已解析的维度数组，共享空范围仍按独占上界保守计量。</summary>
    internal long RetainedBytes => 48L + (long)_bounds.Length * sizeof(int) * 2;

    /// <summary>
    /// 绑定已经验证的维度，不保留原始请求文本。
    /// </summary>
    private UaNumericRange(UaRangeBound[] bounds)
    {
        _bounds = bounds;
    }

    /// <summary>
    /// 按标准闭区间语法恢复规范文本，仅在诊断或持久化时格式化，不为每个监控项保留原始请求字符串。
    /// </summary>
    public override string ToString()
    {
        if (_bounds.Length == 0) return string.Empty;
        var text = new StringBuilder();
        foreach (var bound in _bounds)
        {
            if (text.Length != 0) text.Append(',');
            text.Append(bound.Lower.ToString(CultureInfo.InvariantCulture));
            if (bound.Upper != bound.Lower) text.Append(':').Append(bound.Upper.ToString(CultureInfo.InvariantCulture));
        }
        return text.ToString();
    }

    /// <summary>
    /// 严格解析无空白的非负 Int32 索引，冒号两端必须递增；最多接受一百个维度。
    /// </summary>
    public static UaNumericRange Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Empty;
        }

        var count = 1;
        foreach (var character in text)
        {
            if (character == ',' && ++count > 100)
            {
                throw new UaException(UaStatusCodes.BadIndexRangeInvalid, "UA index range has too many dimensions.");
            }
        }

        var bounds = new UaRangeBound[count];
        var remaining = text.AsSpan();
        for (var index = 0; index < count; index++)
        {
            var comma = remaining.IndexOf(',');
            var segment = comma < 0 ? remaining : remaining[..comma];
            var colon = segment.IndexOf(':');
            var lowerText = colon < 0 ? segment : segment[..colon];
            if (!int.TryParse(lowerText, NumberStyles.None, CultureInfo.InvariantCulture, out var lower))
            {
                throw new UaException(UaStatusCodes.BadIndexRangeInvalid, "Invalid UA index range lower bound.");
            }

            var upper = lower;
            if (colon >= 0 && (!int.TryParse(segment[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out upper) || upper <= lower))
            {
                throw new UaException(UaStatusCodes.BadIndexRangeInvalid, "Invalid UA index range upper bound.");
            }

            bounds[index] = new UaRangeBound(lower, upper);
            remaining = comma < 0 ? default : remaining[(comma + 1)..];
        }

        return new UaNumericRange(bounds);
    }

    /// <summary>
    /// 提取范围内的新数组或文本；空范围直接保留原值，越界上界只在读取时裁剪。
    /// </summary>
    public UaVariant Read(UaVariant value)
    {
        if (_bounds.Length == 0)
        {
            return value;
        }

        return UaVariantCodec.ReadRange(value, this);
    }

    /// <summary>
    /// 在独立副本上替换完整选区，类型、形状或边界失败时不修改原值。
    /// </summary>
    public UaVariant Replace(UaVariant value, UaVariant replacement)
    {
        if (value.Type != replacement.Type || value.IsArray != replacement.IsArray)
        {
            throw new UaException(UaStatusCodes.BadTypeMismatch, "UA range replacement has a different value type.");
        }

        if (_bounds.Length == 0)
        {
            return replacement;
        }

        return UaVariantCodec.ReplaceRange(value, replacement, this);
    }

    /// <summary>
    /// 生成的类型分派进入实际数组类型，一次分配最终选区，并保留矩阵的维度个数。
    /// </summary>
    internal UaVariant ReadArray<T>(UaVariant value)
    {
        if (value.Value is not T[] source)
        {
            throw new UaException(UaStatusCodes.BadIndexRangeNoData, "UA range selects no array data.");
        }

        var selection = Select(value, source.Length);
        var result = new T[selection.Count];
        var width = selection.Lengths[^1];
        var elementRange = _bounds.Length > selection.Lengths.Length;
        for (var offset = 0; offset < result.Length; offset += width)
        {
            var start = RowStart(selection, offset / width);
            if (!elementRange)
            {
                source.AsSpan(start, width).CopyTo(result.AsSpan(offset, width));
                continue;
            }

            for (var element = 0; element < width; element++)
            {
                result[offset + element] = ReadElement(source[start + element], _bounds[^1]);
            }
        }

        return value with
        {
            Value = result,
            Dimensions = value.Dimensions == null ? null : selection.Lengths
        };
    }

    /// <summary>
    /// 整体复制旧数组后写入选区，支持 String/ByteString 元素的最后一维子范围。
    /// </summary>
    internal UaVariant ReplaceArray<T>(UaVariant value, UaVariant replacement)
    {
        if (value.Value is not T[] source || replacement.Value is not T[] slice)
        {
            throw new UaException(UaStatusCodes.BadIndexRangeNoData, "UA range replacement has no array data.");
        }

        var selection = Select(value, source.Length, replacement);
        var result = source.AsSpan().ToArray();
        var width = selection.Lengths[^1];
        var elementRange = _bounds.Length > selection.Lengths.Length;
        for (var offset = 0; offset < slice.Length; offset += width)
        {
            var start = RowStart(selection, offset / width);
            if (!elementRange)
            {
                slice.AsSpan(offset, width).CopyTo(result.AsSpan(start, width));
                continue;
            }

            for (var element = 0; element < width; element++)
            {
                result[start + element] = ReplaceElement(source[start + element], slice[offset + element], _bounds[^1]);
            }
        }

        return value with { Value = result };
    }

    /// <summary>
    /// 标量文本和字节串使用同一范围校验，其他标量不存在可索引数据。
    /// </summary>
    internal UaVariant ReadScalar(UaVariant value)
    {
        if (_bounds.Length != 1 || value.Type is not (UaBuiltInType.String or UaBuiltInType.ByteString))
        {
            throw new UaException(UaStatusCodes.BadIndexRangeNoData, "UA scalar range has a different rank.");
        }

        return value with { Value = ReadElement(value.Value, _bounds[0]) };
    }

    /// <summary>
    /// 标量范围写入保持原文本或字节串的总长度，不接受裁剪后的替换片段。
    /// </summary>
    internal UaVariant ReplaceScalar(UaVariant value, UaVariant replacement)
    {
        if (_bounds.Length != 1 || value.Type is not (UaBuiltInType.String or UaBuiltInType.ByteString))
        {
            throw new UaException(UaStatusCodes.BadIndexRangeNoData, "UA scalar range has a different rank.");
        }

        return value with { Value = ReplaceElement(value.Value, replacement.Value, _bounds[0]) };
    }

    /// <summary>
    /// 固定维度、跨度和选区长度；写入先验证替换形状，再拒绝超出目标上界的范围。
    /// </summary>
    private UaRangeSelection Select(UaVariant value, int sourceLength, UaVariant? replacement = null)
    {
        var rank = value.Dimensions?.Length ?? 1;
        var acceptsElementRange = value.Type is UaBuiltInType.String or UaBuiltInType.ByteString;
        if (rank == 0 || _bounds.Length != rank && (!acceptsElementRange || _bounds.Length != rank + 1))
        {
            throw new UaException(UaStatusCodes.BadIndexRangeNoData, "UA index range rank does not match the array.");
        }

        var strides = new int[rank];
        var lengths = new int[rank];
        long sourceCount = 1;
        long selectedCount = 1;
        long start = 0;
        for (var index = rank - 1; index >= 0; index--)
        {
            var size = value.Dimensions == null ? sourceLength : value.Dimensions[index];
            if (size < 0 || sourceCount > int.MaxValue || size != 0 && sourceCount > int.MaxValue / size)
            {
                throw new UaException(UaStatusCodes.BadTypeMismatch, "Invalid UA array dimensions.");
            }

            strides[index] = (int)sourceCount;
            sourceCount *= size;
            var bound = _bounds[index];
            if (bound.Lower >= size)
            {
                throw new UaException(UaStatusCodes.BadIndexRangeNoData, "UA range starts beyond available data.");
            }

            var length = replacement == null ? Math.Min(bound.Upper, size - 1) - bound.Lower + 1L : (long)bound.Upper - bound.Lower + 1;
            if (length > int.MaxValue || selectedCount > int.MaxValue / length)
            {
                throw new UaException(UaStatusCodes.BadIndexRangeDataMismatch, "UA range replacement shape is too large.");
            }

            lengths[index] = (int)length;
            selectedCount *= length;
            start += (long)bound.Lower * strides[index];
        }

        if (sourceCount != sourceLength)
        {
            throw new UaException(UaStatusCodes.BadTypeMismatch, "UA matrix dimensions do not match its elements.");
        }

        if (replacement is { } slice)
        {
            if (slice.Value is not Array elements || elements.Length != selectedCount || (slice.Dimensions?.Length ?? 1) != rank)
            {
                throw new UaException(UaStatusCodes.BadIndexRangeDataMismatch, "UA replacement shape does not match the requested range.");
            }

            for (var index = 0; index < rank; index++)
            {
                var size = slice.Dimensions == null ? elements.Length : slice.Dimensions[index];
                if (size != lengths[index])
                {
                    throw new UaException(UaStatusCodes.BadIndexRangeDataMismatch, "UA replacement dimensions do not match the requested range.");
                }
            }

            for (var index = 0; index < rank; index++)
            {
                var size = value.Dimensions == null ? sourceLength : value.Dimensions[index];
                if (_bounds[index].Upper >= size)
                {
                    throw new UaException(UaStatusCodes.BadIndexRangeNoData, "UA range replacement exceeds the available data.");
                }
            }
        }

        return new UaRangeSelection((int)start, lengths, strides, (int)selectedCount);
    }

    /// <summary>
    /// 仅计算每行起点，最后一维由 Span 批量复制，不逐元素除法或装箱。
    /// </summary>
    private static int RowStart(UaRangeSelection selection, int row)
    {
        var start = selection.Start;
        for (var dimension = selection.Lengths.Length - 2; dimension >= 0; dimension--)
        {
            start += row % selection.Lengths[dimension] * selection.Strides[dimension];
            row /= selection.Lengths[dimension];
        }

        return start;
    }

    /// <summary>
    /// 提取标量或数组元素内的文本/字节范围，空元素与不可索引标量返回无数据。
    /// </summary>
    private static T ReadElement<T>(T value, UaRangeBound bound)
    {
        if (value is string text)
        {
            var length = ReadLength(text.Length, bound);
            return (T)(object)text.Substring(bound.Lower, length);
        }

        if (value is byte[] bytes)
        {
            var length = ReadLength(bytes.Length, bound);
            return (T)(object)bytes.AsSpan(bound.Lower, length).ToArray();
        }

        throw new UaException(UaStatusCodes.BadIndexRangeNoData, "UA range selects no text or byte data.");
    }

    /// <summary>
    /// 生成单个文本或字节串的替换副本，完成完整边界校验后才分配输出。
    /// </summary>
    private static T ReplaceElement<T>(T value, T replacement, UaRangeBound bound)
    {
        if (value is string text && replacement is string inserted)
        {
            WriteLength(text.Length, inserted.Length, bound);
            return (T)(object)string.Concat(text.AsSpan(0, bound.Lower), inserted.AsSpan(), text.AsSpan(bound.Upper + 1));
        }

        if (value is byte[] bytes && replacement is byte[] insertedBytes)
        {
            WriteLength(bytes.Length, insertedBytes.Length, bound);
            var result = bytes.AsSpan().ToArray();
            insertedBytes.CopyTo(result.AsSpan(bound.Lower));
            return (T)(object)result;
        }

        throw new UaException(UaStatusCodes.BadIndexRangeNoData, "UA range replacement has no text or byte data.");
    }

    /// <summary>
    /// 读取允许截断上界，但起点必须指向实际存在的元素。
    /// </summary>
    private static int ReadLength(int available, UaRangeBound bound)
    {
        if (bound.Lower >= available)
        {
            throw new UaException(UaStatusCodes.BadIndexRangeNoData, "UA range selects no data.");
        }

        return Math.Min(bound.Upper, available - 1) - bound.Lower + 1;
    }

    /// <summary>
    /// 区分替换长度不匹配和匹配长度但目标空间不足，两种失败均不裁剪写入。
    /// </summary>
    private static void WriteLength(int available, int inserted, UaRangeBound bound)
    {
        if (bound.Lower >= available)
        {
            throw new UaException(UaStatusCodes.BadIndexRangeNoData, "UA range selects no data.");
        }

        if (inserted != (long)bound.Upper - bound.Lower + 1)
        {
            throw new UaException(UaStatusCodes.BadIndexRangeDataMismatch, "UA replacement length does not match the requested range.");
        }

        if (bound.Upper >= available)
        {
            throw new UaException(UaStatusCodes.BadIndexRangeNoData, "UA range replacement exceeds the available data.");
        }
    }
}

/// <summary>
/// 一个维度的闭区间端点，单索引以相同端点表示。
/// </summary>
internal readonly record struct UaRangeBound(int Lower, int Upper);

/// <summary>
/// 单次选择的固定行跨度与输出形状，不跨请求缓存节点数据。
/// </summary>
internal readonly record struct UaRangeSelection(int Start, int[] Lengths, int[] Strides, int Count);
