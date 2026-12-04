using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>由宿主验证凭据后返回的无会话用户证明，不保存密码、访问令牌或可修改的角色集合。</summary>
public sealed class UaSessionlessIdentity
{
    /// <summary>实际完成认证的用户身份种类，匿名身份由入口策略独立决定。</summary>
    public UserTokenType TokenType { get; }

    /// <summary>已验证的稳定主体，供现有角色解析与方法、历史审计使用。</summary>
    public string Subject { get; }

    /// <summary>凭据失效时刻；异步业务完成和响应发送前仍检查此期限。</summary>
    public DateTimeOffset ExpiresAt { get; }

    /// <summary>仅接受非匿名的标准身份和有效主体，不能通过空用户名伪造完成认证的用户。</summary>
    public UaSessionlessIdentity(UserTokenType tokenType, string subject, DateTimeOffset expiresAt)
    {
        if (tokenType is not (UserTokenType.UserName or UserTokenType.Certificate or UserTokenType.IssuedToken))
            throw new ArgumentOutOfRangeException(nameof(tokenType));
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        TokenType = tokenType;
        Subject = subject;
        ExpiresAt = expiresAt;
    }
}
