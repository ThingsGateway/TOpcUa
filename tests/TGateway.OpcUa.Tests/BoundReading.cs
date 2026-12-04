namespace TGateway.OpcUa.Tests;

/// <summary>嵌套应用class使用相同绑定类，字段协议名独立于实际CLR成员名。</summary>
[UaDataType(BoundPacket.NamespaceUri, "s=Reading", BinaryEncodingId = "s=Reading.Binary", GenerateClassBinding = true,
    ModelNamespace = "TGateway.OpcUa.Models", ModelName = "NodeValueModel")]
internal sealed class BoundReading
{
    /// <summary>原始成员名与线上字段名不同，生成投影按语义成员访问。</summary>
    [UaField(0, Name = "Value")]
    public double Measurement { get; set; }
}
