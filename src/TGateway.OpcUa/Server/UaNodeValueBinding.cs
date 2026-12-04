using System;

namespace TGateway.OpcUa;

/// <summary>
/// 应用值到准确UA线值的显式绑定；转换委托由源生成器或已知模型提供，不扫描对象或回退为字符串。
/// </summary>
public sealed class UaNodeValueBinding<T>
{
    /// <summary>转换输出必须独占可变正文，节点不保留调用方仍可修改的业务对象。</summary>
    private readonly Func<T, UaEncodingLimits?, UaVariant> _encode;

    /// <summary>类型身份固定在当前服务器命名空间目录，更新时不能接管另一类型的节点。</summary>
    public UaNodeId DataTypeId { get; }

    /// <summary>固定标量、数组或矩阵合同，不能从空数组或null猜测秩。</summary>
    public int ValueRank { get; }

    /// <summary>显式类型与无反射转换共同构成绑定，委托须返回独占且与声明一致的完整值。</summary>
    public UaNodeValueBinding(UaNodeId dataTypeId, Func<T, UaEncodingLimits?, UaVariant> encode, int valueRank = UaValueRanks.Scalar)
    {
        if (dataTypeId.IsNull) throw new ArgumentException("A value binding requires a data type identifier.", nameof(dataTypeId));
        if (valueRank < UaValueRanks.Scalar || valueRank == 0 || valueRank > 32)
            throw new ArgumentOutOfRangeException(nameof(valueRank), "A value binding requires a fixed scalar or array rank.");
        ArgumentNullException.ThrowIfNull(encode);
        DataTypeId = dataTypeId; ValueRank = valueRank; _encode = encode;
    }

    /// <summary>编码失败不会触碰节点；形状不匹配明确拒绝，不能把坏数组当作标量发布。</summary>
    public UaVariant Encode(T value, UaEncodingLimits? limits = null)
    {
        var encoded = _encode(value, limits);
        if (encoded.IsArray != (ValueRank >= UaValueRanks.OneDimension)
            || ValueRank > UaValueRanks.OneDimension && encoded.Dimensions?.Length != ValueRank && encoded.Value != null
            || ValueRank > UaValueRanks.OneDimension && encoded.Dimensions != null && encoded.Dimensions.Length != ValueRank
            || ValueRank <= UaValueRanks.OneDimension && encoded.Dimensions != null)
            throw new UaException(UaStatusCodes.BadTypeMismatch, "The bound value does not match its declared rank.");
        return encoded;
    }
}
