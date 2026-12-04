using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Http;

namespace TGateway.OpcUa.Https;

/// <summary>将宿主实际验证的HTTP认证映射为UA主体；无身份返回空值，凭据无效应抛出身份拒绝异常。</summary>
/// <param name="client">本次真实TLS连接，可读取已验证的公共客户端叶。</param>
/// <param name="context">当前请求的原生HTTP上下文，认证不得只信任用户名或角色自述。</param>
/// <param name="cancellationToken">包含正文、认证、业务及响应的总期限，停止入口时同时取消。</param>
/// <returns>已验证且具有准确到期时间的主体；不转移HTTP连接或证书所有权。</returns>
public delegate ValueTask<UaSessionlessIdentity?> UaHttpsIdentityProvider(UaHttpsSessionClient client,
    HttpContext context, CancellationToken cancellationToken);
