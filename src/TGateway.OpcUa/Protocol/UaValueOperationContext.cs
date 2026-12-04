using System;

namespace TGateway.OpcUa;

/// <summary>
/// 一次深复制或内容比较共享的深度与遍历字节预算，按引用传递避免嵌套字段重新获得完整配额。
/// </summary>
public struct UaValueOperationContext
{
    /// <summary>
    /// 调用方的不可变资源限制；默认结构也使用库的缺省限制。
    /// </summary>
    private readonly UaEncodingLimits? _limits;

    /// <summary>
    /// 已经进入但尚未退场的结构、Variant 或诊断层数。
    /// </summary>
    private int _depth;

    /// <summary>
    /// 当前操作已复制或扫描的近似字节数，不随嵌套调用退场而返还。
    /// </summary>
    private long _claimed;

    /// <summary>
    /// 创建一次独立操作预算，不持有待处理值或任何进程级缓存。
    /// </summary>
    public UaValueOperationContext(UaEncodingLimits? limits = null)
    {
        _limits = limits;
    }

    /// <summary>
    /// 供直接生成的方法复用相同字段、数组和深度上限。
    /// </summary>
    public readonly UaEncodingLimits Limits => _limits ?? UaEncodingLimits.Default;

    /// <summary>
    /// 进入递归前检查深度，失败不增加层数；成功后必须在 finally 中退场。
    /// </summary>
    public void EnterStructure()
    {
        if (_depth >= Limits.MaxDepth)
        {
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The value operation exceeds its nesting limit.");
        }
        _depth++;
    }

    /// <summary>
    /// 仅归还当前调用的深度，累计遍历和复制成本仍属于整个操作。
    /// </summary>
    public void ExitStructure()
    {
        if (_depth <= 0)
        {
            throw new InvalidOperationException("The value operation has no active structure.");
        }
        _depth--;
    }

    /// <summary>
    /// 在分配或线性遍历之前申请近似字节预算，使用减法避免累计加法溢出。
    /// </summary>
    public void Claim(long bytes)
    {
        if (bytes < 0 || bytes > Limits.MaxMessageLength - _claimed)
        {
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The value operation exceeds its shared byte budget.");
        }
        _claimed += bytes;
    }

    /// <summary>
    /// 元素数与实际 CLR 元素宽度分别检查，空数组不产生按元素成本，容器计入固定开销。
    /// </summary>
    public void CheckArray(int length, int elementSize)
    {
        if (length < 0 || length > Limits.MaxArrayLength || elementSize < 1)
        {
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The value operation array exceeds its element limit.");
        }
        Claim(24L + (long)length * elementSize);
    }

    /// <summary>
    /// 字节串的字节配额独立于普通数组元素上限，完整正文和累计预算都在复制或比较前检查。
    /// </summary>
    public void CheckByteString(int length)
    {
        if (length < 0 || length > Limits.MaxByteStringLength)
        {
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The value operation byte string exceeds its field limit.");
        }
        Claim(24L + length);
    }

    /// <summary>
    /// 固定秩矩阵的空维度不能屏蔽其余维度的配额，检查维度容器并限制非零维度乘积。
    /// </summary>
    public void CheckMatrix(UaMatrix matrix, int rank)
    {
        ArgumentNullException.ThrowIfNull(matrix);
        if (matrix.Dimensions.Length != rank)
        {
            throw new UaException(UaStatusCodes.BadTypeMismatch, "The value operation matrix rank does not match its field.");
        }
        long shape = 1;
        foreach (var dimension in matrix.Dimensions)
        {
            if (dimension > 0)
            {
                if (shape > Limits.MaxArrayLength / (long)dimension)
                {
                    throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The value operation matrix exceeds its shape limit.");
                }
                shape *= dimension;
            }
        }
        CheckArray(rank, sizeof(int));
    }
}
