using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>显式启用TCP的Part4无会话服务；访问令牌始终要求实际UASC加密，普通Session策略保持独立。</summary>
public sealed record UaTcpSessionlessOptions
{
    /// <summary>认证、业务及完整响应发送共同占用的全局并发上限。</summary>
    public int MaximumPendingRequests { get; init; } = 64;
    /// <summary>同一真实安全通道的并发上限，不以可自述的用户或应用URI划分配额。</summary>
    public int MaximumPendingRequestsPerChannel { get; init; } = 16;
    /// <summary>没有访问令牌时是否明确允许匿名；安全端点仍要求实际受信应用通道。</summary>
    public bool AllowAnonymous { get; init; }
    /// <summary>验证String NodeId的原始访问令牌，返回空值明确拒绝，不回退为匿名。</summary>
    public Func<string, CancellationToken, ValueTask<UaSessionlessIdentity?>>? ValidateAccessToken { get; init; }

    /// <summary>启动前固定合法有限容量，避免业务首次调用才暴露无效配置。</summary>
    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumPendingRequests, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumPendingRequestsPerChannel, 1);
    }
}
