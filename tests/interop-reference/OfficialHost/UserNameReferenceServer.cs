using System;
using System.Threading;
using System.Threading.Tasks;

using Opc.Ua;
using Opc.Ua.Server;

namespace TGateway.OpcUa.InteropReference;

/// <summary>
/// 为官方标准服务器注册独立凭据验证器，只启用当前测试批次明确请求的用户名身份。
/// </summary>
internal sealed class UserNameReferenceServer : StandardServer
{
    /// <summary>
    /// 可选官方证书认证器只属于当前隔离服务器，匿名和用户名路径保持原有选择。
    /// </summary>
    private readonly OfficialCertificateAuthenticator? _certificateAuthenticator;

    /// <summary>
    /// 官方实例继续拥有其原始会话、密码解密、地址空间和停止流程。
    /// </summary>
    internal UserNameReferenceServer(ITelemetryContext telemetry, OfficialCertificateAuthenticator? certificateAuthenticator = null) : base(telemetry)
    {
        _certificateAuthenticator = certificateAuthenticator;
    }

    /// <summary>
    /// 使用官方公开注册入口，验证实际解密后的用户名和完整 UTF-8 密码。
    /// </summary>
    protected override void OnServerStarted(IServerInternal server)
    {
        base.OnServerStarted(server);
        if (OfficialUserNames.Enabled)
            server.IdentityRegistry.Register(new UserNamePasswordAuthenticator((token, cancellationToken) =>
                ValidateAsync(token, server.MessageContext, cancellationToken)));
        if (_certificateAuthenticator != null)
            server.IdentityRegistry.Register(_certificateAuthenticator);
    }

    /// <summary>
    /// 全 None 端点由官方处理器展开未加密令牌，再验证独立凭据；安全令牌沿用服务器已解密的结果。
    /// </summary>
    private static async ValueTask<IUserIdentity> ValidateAsync(UserNameIdentityTokenHandler token, IServiceMessageContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (token.DecryptedPassword == null)
            await token.DecryptAsync(null!, null!, SecurityPolicies.None, context, ct: cancellationToken);
        if (token.UserName != OfficialUserNames.UserName || token.DecryptedPassword == null
            || !token.DecryptedPassword.AsSpan().SequenceEqual(OfficialUserNames.Password))
            throw new ServiceResultException(StatusCodes.BadUserAccessDenied);
        Console.WriteLine("IdentityVerification: UserName; official server validated exact credentials.");
        return new UserIdentity(token);
    }
}
