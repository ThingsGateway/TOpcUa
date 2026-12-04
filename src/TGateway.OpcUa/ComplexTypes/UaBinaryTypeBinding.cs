namespace TGateway.OpcUa;

/// <summary>
/// 将字典中的 URI 限定名称绑定到当前会话内的类型与默认二进制编码身份。
/// </summary>
public sealed record UaBinaryTypeBinding(string NamespaceUri, string Name, UaNodeId DataTypeId,
    UaNodeId BinaryEncodingId = default, UaNodeId XmlEncodingId = default, string? XmlNamespaceUri = null);
