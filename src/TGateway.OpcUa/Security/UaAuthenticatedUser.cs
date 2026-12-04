using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 完成身份证明后才创建的只读主体，Subject为用户名、证书SHA256摘要或匿名应用URI，不保存凭据。
/// </summary>
/// <param name="TokenType">服务器实际验证通过的身份种类。</param>
/// <param name="Subject">认证后稳定主体键，不能从未经验证的角色声明取得。</param>
/// <param name="ApplicationUri">建立会话的客户端应用身份。</param>
/// <param name="SessionToken">当前实例分配的会话认证身份，用于宿主关联自己的授权记录。</param>
public readonly record struct UaAuthenticatedUser(UserTokenType TokenType, string? Subject, string? ApplicationUri, UaNodeId SessionToken);
