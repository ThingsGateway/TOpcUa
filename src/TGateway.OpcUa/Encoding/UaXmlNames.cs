namespace TGateway.OpcUa;

/// <summary>
/// 固定 Part 6 XML 与数据编码名称，避免命名空间或默认编码在调用链中使用不同文本。
/// </summary>
public static class UaXmlNames
{
    /// <summary>
    /// 标准内置值和标准结构字段使用的 XML 命名空间。
    /// </summary>
    public const string TypesNamespace = "http://opcfoundation.org/UA/2008/02/Types.xsd";

    /// <summary>
    /// 空值属性使用的 XML Schema Instance 命名空间。
    /// </summary>
    public const string SchemaInstanceNamespace = "http://www.w3.org/2001/XMLSchema-instance";

    /// <summary>
    /// Value 属性请求默认二进制编码时使用的 BrowseName。
    /// </summary>
    public const string DefaultBinary = "Default Binary";

    /// <summary>
    /// Value 属性请求默认 XML 编码时使用的 BrowseName。
    /// </summary>
    public const string DefaultXml = "Default XML";

    /// <summary>
    /// Value 属性请求默认 JSON 编码时使用的 BrowseName。
    /// </summary>
    public const string DefaultJson = "Default JSON";
}
