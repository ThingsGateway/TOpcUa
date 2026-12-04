namespace TGateway.OpcUa.Tests;

/// <summary>派生class按已声明的父类型和继承字段生成绑定，AddressSpace保持真实HasSubtype关系。</summary>
[UaDataType(BoundPacket.NamespaceUri, "s=InheritedCounter", BinaryEncodingId = "s=InheritedCounter.Binary", GenerateClassBinding = true,
    ModelNamespace = "TGateway.OpcUa.Models", ModelName = "NodeValueModel")]
internal sealed class BoundInheritedCounter : BoundCounter
{
    /// <summary>派生字段的本层顺序从零开始，在线值由统一语义图排在继承前缀之后。</summary>
    [UaField(0)]
    public int Reading { get; set; }
}
