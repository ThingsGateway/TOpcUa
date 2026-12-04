using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>显式启用HTTPS无会话业务，认证验证及业务至响应完成共同占用独立的有界预算。</summary>
public sealed record UaSessionlessOptions
{
    /// <summary>访问令牌正文的最大UTF16字符数，认证提供者不接收无限长度的客户端凭据。</summary>
    public const int MaximumAccessTokenLength = 16 * 1024;

    /// <summary>所有来源合计允许执行的无会话请求数，不能用会话数量预算替代。</summary>
    public int MaximumPendingRequests { get; init; } = 64;

    /// <summary>同一真实网络地址的并发上限，代理后的用户共享地址预算，不信任转发头。</summary>
    public int MaximumPendingRequestsPerPeer { get; init; } = 16;

    /// <summary>无访问令牌且无上游认证时是否允许匿名；还须满足入口本身的匿名身份策略。</summary>
    public bool AllowAnonymous { get; init; }

    /// <summary>验证String NodeId携带的访问令牌；返回空值表示拒绝，不回退为匿名身份。</summary>
    public Func<string, CancellationToken, ValueTask<UaSessionlessIdentity?>>? ValidateAccessToken { get; init; }

    /// <summary>首次监听前拒绝无界或非法容量，不在业务期间重新读取可变配置。</summary>
    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumPendingRequests, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumPendingRequestsPerPeer, 1);
    }
}
