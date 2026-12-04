namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// 一项具名线格式负载保存双方原生值，名称区分标量、空数组、空正文和矩阵身份。
/// </summary>
public sealed record BuiltInBinaryInput(string Name, UaVariant Candidate, Opc.Ua.Variant Official)
{
    /// <summary>
    /// 基准报告保留稳定语义身份，不把不同空值或相同显示值的输入折叠。
    /// </summary>
    public override string ToString() => Name;
}
