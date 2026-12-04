namespace TGateway.OpcUa.Tests;

/// <summary>抽象业务父class只声明继承前缀，不生成可实例化的根绑定。</summary>
[UaDataType(BoundPacket.NamespaceUri, "s=Counter", GenerateClassBinding = true,
    ModelNamespace = "TGateway.OpcUa.Models", ModelName = "NodeValueModel")]
internal abstract class BoundCounter
{
    /// <summary>父字段必须在线正文中先于派生字段，不通过运行时类型扫描获得。</summary>
    [UaField(0)]
    public ulong Counter { get; set; }
}
