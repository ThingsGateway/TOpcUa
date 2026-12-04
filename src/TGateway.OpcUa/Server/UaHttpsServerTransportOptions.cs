using System;

namespace TGateway.OpcUa;

/// <summary>由可信HTTPS宿主调用的固定编码服务入口配额，不拥有TLS证书、监听器或HTTP连接池。</summary>
public sealed record UaHttpsServerTransportOptions
{
    /// <summary>消息映射复用单端点；WebApi按标准路径解码具体JSON类型并保持同一逻辑Session入口。</summary>
    public UaHttpServiceMapping ServiceMapping { get; init; }

    /// <summary>WebApi的标准路由范围；无会话子集需显式配置Sessionless，消息映射不能使用该子集。</summary>
    public UaWebApiServiceSet WebApiServiceSet { get; init; }

    /// <summary>仅WebApi可显式发布基路径下的openapi.json，默认不增加文档HTTP入口。</summary>
    public bool ExposeOpenApiDocument { get; init; }

    /// <summary>显式文档可包含编译期生成的完整Compact字段和组件；默认只列object正文以减少公开文档大小。</summary>
    public bool IncludeOpenApiSchemas { get; init; }

    /// <summary>入口固定Binary或现代Compact JSON；JSON使用None模式并由宿主TLS保护。</summary>
    public UaServiceMessageEncoding MessageEncoding { get; init; }

    /// <summary>可选固定JSON目录及源生成业务codec；未指定时使用地址空间当前原子文本目录。</summary>
    public UaTextEncodingContext? JsonContext { get; init; }

    /// <summary>从正文准入至响应发送完成的总期限，防止慢上传或慢响应长期占用入口。</summary>
    public TimeSpan OperationTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>包括正文读取在内的在途请求上限，满额立即拒绝，不排队积累请求对象。</summary>
    public int MaximumPendingRequests { get; init; } = 256;

    /// <summary>请求解码及响应编码的固定预算，Session协商只能进一步收紧响应大小。</summary>
    public UaEncodingLimits Limits { get; init; } = UaEncodingLimits.Default;

    /// <summary>是否公布并接受匿名身份；禁用后只能通过已配置的用户名验证器或管理目录激活。</summary>
    public bool AllowAnonymous { get; init; } = true;

    /// <summary>显式启用Part4允许的无会话业务；缺省继续要求原Session，不将未知Session令牌降级为匿名。</summary>
    public UaSessionlessOptions? Sessionless { get; init; }

    /// <summary>显式启用应用证书策略；可信宿主必须为每个会话请求提供真实TLS客户端叶，不能使用HTTP头代替。</summary>
    public bool RequireClientCertificate { get; init; }

    /// <summary>未启用在线HTTPS组时固定增强策略TLS服务器单叶；原生动态宿主优先使用本次真实握手叶。</summary>
    public ReadOnlyMemory<byte> TlsServerCertificate { get; init; }

    /// <summary>None/TLS端点显式启用的独立证书用户签名策略；须配置服务器Security和用户信任，不要求TLS客户端证书。</summary>
    public string? UserCertificateSecurityPolicyUri { get; init; }
}
