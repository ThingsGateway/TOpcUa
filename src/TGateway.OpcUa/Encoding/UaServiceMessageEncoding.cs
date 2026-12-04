using System.Text.Json.Serialization;

namespace TGateway.OpcUa;

/// <summary>固定服务传输的线上编码，消息不能按远端正文或媒体类型隐式切换协议。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<UaServiceMessageEncoding>))]
public enum UaServiceMessageEncoding
{
    /// <summary>使用标准Binary编码身份和正文，不包含传输自身的UASC头。</summary>
    Binary,

    /// <summary>使用现代Compact JSON的数据类型信封和源生成字段。</summary>
    Json
}
