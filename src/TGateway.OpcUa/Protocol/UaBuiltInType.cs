using System.Text.Json.Serialization;

namespace TGateway.OpcUa;

/// <summary>
/// UA Variant 在线编码中的内置类型编号，数值与 Part 6 保持一致。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<UaBuiltInType>))]
public enum UaBuiltInType : byte
{
    /// <summary>
    /// 无值。
    /// </summary>
    Null = 0,
    /// <summary>
    /// 布尔值。
    /// </summary>
    Boolean = 1,
    /// <summary>
    /// 有符号八位整数。
    /// </summary>
    SByte = 2,
    /// <summary>
    /// 无符号八位整数。
    /// </summary>
    Byte = 3,
    /// <summary>
    /// 有符号十六位整数。
    /// </summary>
    Int16 = 4,
    /// <summary>
    /// 无符号十六位整数。
    /// </summary>
    UInt16 = 5,
    /// <summary>
    /// 有符号三十二位整数。
    /// </summary>
    Int32 = 6,
    /// <summary>
    /// 无符号三十二位整数。
    /// </summary>
    UInt32 = 7,
    /// <summary>
    /// 有符号六十四位整数。
    /// </summary>
    Int64 = 8,
    /// <summary>
    /// 无符号六十四位整数。
    /// </summary>
    UInt64 = 9,
    /// <summary>
    /// IEEE 单精度浮点。
    /// </summary>
    Float = 10,
    /// <summary>
    /// IEEE 双精度浮点。
    /// </summary>
    Double = 11,
    /// <summary>
    /// 可空 UTF-8 字符串。
    /// </summary>
    String = 12,
    /// <summary>
    /// 自 1601 年起的百纳秒 UTC 时间。
    /// </summary>
    DateTime = 13,
    /// <summary>
    /// 混合字节序 GUID。
    /// </summary>
    Guid = 14,
    /// <summary>
    /// 可空字节串。
    /// </summary>
    ByteString = 15,
    /// <summary>
    /// 以 UTF-8 字符串承载的 XML。
    /// </summary>
    XmlElement = 16,
    /// <summary>
    /// 会话命名空间索引下的节点标识。
    /// </summary>
    NodeId = 17,
    /// <summary>
    /// 携带 URI 或服务器索引的节点标识。
    /// </summary>
    ExpandedNodeId = 18,
    /// <summary>
    /// 状态码及信息位。
    /// </summary>
    StatusCode = 19,
    /// <summary>
    /// 带命名空间索引的名称。
    /// </summary>
    QualifiedName = 20,
    /// <summary>
    /// 带语言标签的文本。
    /// </summary>
    LocalizedText = 21,
    /// <summary>
    /// 扩展类型标识及已编码正文。
    /// </summary>
    ExtensionObject = 22,
    /// <summary>
    /// 值、品质及可选时标。
    /// </summary>
    DataValue = 23,
    /// <summary>
    /// 嵌套 Variant。
    /// </summary>
    Variant = 24,
    /// <summary>
    /// 服务或操作诊断。
    /// </summary>
    DiagnosticInfo = 25
}
