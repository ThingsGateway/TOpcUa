using System;

namespace TGateway.OpcUa;

/// <summary>
/// 客户端显式选择的用户名身份；密码缓冲由调用方拥有，在会话建立完成前不得修改或释放。
/// </summary>
public sealed class UaUserNameIdentity
{
    /// <summary>
    /// 传给目标服务器凭据验证器的用户名，不以应用证书主题替代。
    /// </summary>
    public required string UserName { get; init; }

    /// <summary>
    /// 原始 UTF-8 密码；客户端只创建可清零的短期加密副本，不取得调用方缓冲所有权。
    /// </summary>
    public required ReadOnlyMemory<byte> PasswordUtf8 { get; init; }
}
