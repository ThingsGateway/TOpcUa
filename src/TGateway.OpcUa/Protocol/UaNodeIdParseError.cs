using System.Text.Json.Serialization;

namespace TGateway.OpcUa;

/// <summary>节点文本解析失败的稳定原因，调用方可据此映射业务诊断而无需匹配异常消息。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<UaNodeIdParseError>))]
public enum UaNodeIdParseError
{
    /// <summary>缺少带等号的节点标识声明。</summary>
    IdentifierMissing,

    /// <summary>命名空间索引缺少结束分号，或不能表示为无符号十六位十进制整数。</summary>
    InvalidNamespaceIndex,

    /// <summary>索引式解析入口不能接收需要命名空间目录解析的 URI 前缀。</summary>
    NamespaceUriNotSupported,

    /// <summary>标识前缀不属于 i、s、g、b 四种支持的形式。</summary>
    InvalidIdentifierType,

    /// <summary>数值标识不是有效的无符号三十二位十进制整数。</summary>
    InvalidNumericIdentifier,

    /// <summary>GUID 标识不满足带连字符的 D 格式。</summary>
    InvalidGuidIdentifier,

    /// <summary>不透明标识不是当前 Base64 合同允许的完整字节串。</summary>
    InvalidOpaqueIdentifier
}
