using System;

namespace TGateway.OpcUa;

/// <summary>
/// 运行时结构字段的多维数组，元素按最右维变化最快的顺序展平。
/// </summary>
public sealed class UaMatrix
{
    /// <summary>
    /// 保存维度副本，调用方不能在验证后改变矩阵布局。
    /// </summary>
    private readonly int[] _dimensions;

    /// <summary>
    /// 固定维度与元素数量，将非正维度归一为空维度，元素存储由调用方交给矩阵持有。
    /// </summary>
    public UaMatrix(Array values, ReadOnlySpan<int> dimensions)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Rank != 1 || dimensions.Length is < 2 or > 32)
            throw new ArgumentException("A matrix requires flattened values and between two and thirty-two dimensions.");
        _dimensions = dimensions.ToArray();
        var empty = false;
        var shapeLength = 1;
        for (var index = 0; index < _dimensions.Length; index++)
        {
            var dimension = _dimensions[index];
            if (dimension <= 0)
            {
                _dimensions[index] = 0;
                empty = true;
                continue;
            }
            if (shapeLength > int.MaxValue / dimension)
                throw new ArgumentException("Invalid matrix dimension product.", nameof(dimensions));
            shapeLength *= dimension;
        }
        if ((empty ? 0 : shapeLength) != values.Length)
            throw new ArgumentException("Matrix dimensions do not match the flattened values.", nameof(dimensions));
        Values = values;
        ShapeLength = shapeLength;
    }

    /// <summary>
    /// 元素存储使用实际内置类型数组或结构值数组，不逐元素装箱。
    /// </summary>
    public Array Values { get; }

    /// <summary>
    /// 固定维度，不使用 Variant 的数组后置维度线格式。
    /// </summary>
    public ReadOnlySpan<int> Dimensions => _dimensions;

    /// <summary>
    /// 非零维度的乘积也受消息配额限制，空维度不能屏蔽其余维度的成本。
    /// </summary>
    internal int ShapeLength { get; }
}
