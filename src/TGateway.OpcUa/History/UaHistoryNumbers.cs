using System;

namespace TGateway.OpcUa;

/// <summary>已验真的历史数值列由首值和步长重建，其余列持有各行实际的 Double。</summary>
internal sealed class UaHistoryNumbers
{
    /// <summary>逐项存储的数值由解码器独占，发布后只读。</summary>
    private readonly double[]? _values;
    /// <summary>零步长表示整列都与首值逐位相同，包括带符号零和非有限值。</summary>
    private readonly double _first, _increment;

    /// <summary>保留接收解码器填入的私有数值数组。</summary>
    internal UaHistoryNumbers(double[] values) => (_values, Length) = (values, values.Length);

    /// <summary>首值、步长及行数共同描述已逐项核对的数值。</summary>
    internal UaHistoryNumbers(double first, double increment, int count) =>
        (_first, _increment, Length) = (first, increment, count);

    /// <summary>原始行数决定规则列的随机读取边界。</summary>
    internal int Length { get; }

    /// <summary>计入列对象及其实际拥有的数值数组。</summary>
    internal long RetainedBytes => 48L + (_values == null ? 0 : UaValueOperations.ArrayRetainedBytes(Length, sizeof(double)));

    /// <summary>保留数组读取的越界语义，每个合法索引返回线上对应的位模式。</summary>
    internal double this[int index]
    {
        get
        {
            if (_values != null) return _values[index];
            if ((uint)index >= (uint)Length) throw new IndexOutOfRangeException();
            return Calculate(_first, _increment, index);
        }
    }

    /// <summary>捕获和交付共用同一浮点运算；首行及恒定列直接返回原始位，保留负零和 NaN 负载。</summary>
    internal static double Calculate(double first, double increment, int index) =>
        increment == 0 || index == 0 ? first : first + increment * index;
}
