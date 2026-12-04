using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 已认证订阅所有者的稳定身份键，不保存密码或签名；匿名转移还要求受保护的目标通道。
/// </summary>
internal readonly record struct UaSubscriptionOwner(UserTokenType TokenType, string? Key, bool Secure)
{
    /// <summary>
    /// 账号和证书身份按认证后键比较，匿名仅允许相同应用 URI 且目标启用签名的会话取得订阅。
    /// </summary>
    internal bool CanTransferTo(UaSubscriptionOwner target)
    {
        return Key != null && Key == target.Key && TokenType == target.TokenType
            && (TokenType != UserTokenType.Anonymous || target.Secure);
    }
}
