namespace TGateway.OpcUa.QuickStart;

/// <summary>应用实际使用的class即模型声明，生成器产生准确类型描述和静态成员投影。</summary>
[UaDataType(Telemetry.NamespaceUri, "s=Telemetry", BinaryEncodingId = "s=Telemetry.Binary", GenerateClassBinding = true,
    ModelNamespace = "TGateway.OpcUa.QuickStart.Models", ModelName = "TelemetryModel")]
public sealed class Telemetry
{
    /// <summary>类型URI独立于地址空间分配的命名空间索引。</summary>
    public const string NamespaceUri = "urn:example:node-values";
    /// <summary>完整六十四位计数保留为UInt64。</summary>
    [UaField(0)]
    public ulong Sequence { get; set; }
    /// <summary>测量数组发布后由节点拥有编码快照，后继修改原数组不影响已发布值。</summary>
    [UaField(1)]
    public double[]? Samples { get; set; }
    /// <summary>显式存在位允许缺失和存在的null文本。</summary>
    [UaField(2, IsOptional = true, PresenceMember = nameof(HasLabel))]
    public string? Label { get; set; }
    /// <summary>该控制成员不作为独立协议字段。</summary>
    public bool HasLabel { get; set; }
}
