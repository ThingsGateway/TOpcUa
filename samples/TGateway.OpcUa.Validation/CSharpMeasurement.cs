using TGateway.OpcUa;

namespace TGateway.OpcUa.Validation;

/// <summary>
/// 编译期业务声明，实际网络读写使用生成的 CSharpBindings.CSharpMeasurementValue。
/// </summary>
[UaDataType(SampleCSharpModel.NamespaceUri, "s=CSharpMeasurement", BinaryEncodingId = "s=CSharpMeasurement.Binary",
    XmlEncodingId = "s=CSharpMeasurement.Xml",
    ModelNamespace = "TGateway.OpcUa.Validation.Models", ModelName = "CSharpBindings")]
internal sealed class CSharpMeasurement
{
    /// <summary>
    /// 完整 UInt64 序号，不经过浮点转换。
    /// </summary>
    [UaField(0)]
    public ulong Sequence { get; set; }

    /// <summary>
    /// 采样数组区分 null、空数组和有效数值。
    /// </summary>
    [UaField(1)]
    public double[]? Samples { get; set; }

    /// <summary>
    /// 存在位单独保存，存在的 null 不能被编码为缺失。
    /// </summary>
    [UaField(2, IsOptional = true)]
    public string? Label { get; set; }
}
