using System;

namespace TGateway.OpcUa;

/// <summary>HTTPS单个传输实例的固定编码、配额和认证头，TLS及HttpClient资源由宿主拥有。</summary>
public sealed record UaHttpsTransportOptions
{
    /// <summary>消息端点或Part6 G.3标准服务路由；WebApi要求JSON且地址作为固定服务基路径。</summary>
    public UaHttpServiceMapping ServiceMapping { get; init; }

    /// <summary>入口固定Binary或现代Compact JSON，不在单次请求中自动协商或降级。</summary>
    public UaServiceMessageEncoding MessageEncoding { get; init; }

    /// <summary>JSON必须显式提供实际服务器的URI目录及可选源生成业务codec；构造完成后的目录不可变。</summary>
    public UaTextEncodingContext? JsonContext { get; init; }

    /// <summary>从准入到完整解码的总期限，调用方更短的TimeoutHint继续生效。</summary>
    public TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>同时准入的服务数，达到上限立即拒绝，不建立无界等待队列。</summary>
    public int MaximumPendingRequests { get; init; } = 256;

    /// <summary>请求编码和响应读取/解码共用的不可变消息、数组及嵌套预算。</summary>
    public UaEncodingLimits Limits { get; init; } = UaEncodingLimits.Default;

    /// <summary>显式固定逻辑会话令牌；空值保留每个请求自己提供的认证头，不隐式创建或切换Session。</summary>
    public UaNodeId AuthenticationToken { get; init; }

    /// <summary>HTTPS内容头所声明的UA安全策略；None省略该头，TLS安全仍由宿主HttpClient实施。</summary>
    public string SecurityPolicyUri { get; init; } = UaSecurityPolicies.None;

    /// <summary>本实例的UTC时间和请求期限来源，不修改进程或机器时钟。</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}
