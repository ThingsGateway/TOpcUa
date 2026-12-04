using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>可信HTTPS宿主提供的真实来源和认证映射；不得从客户端自述的用户、角色或转发头直接构造认证证明。</summary>
/// <param name="PeerAddress">真实连接的网络地址；未提供时所有调用共同使用入口默认地址预算。</param>
/// <param name="ResolveIdentity">在总期限及无会话预算内验证上游身份；仅无会话业务调用，返回空值表示没有上游身份。</param>
public readonly record struct UaHttpsRequestContext(string? PeerAddress,
    Func<CancellationToken, ValueTask<UaSessionlessIdentity?>>? ResolveIdentity = null)
{
    /// <summary>可信宿主从本次实际TLS连接取得的服务器单叶，用于增强应用签名绑定，不接受HTTP头或UA正文自述。</summary>
    public ReadOnlyMemory<byte> TlsServerCertificate { get; init; }
}
