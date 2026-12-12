using System;
using System.Threading;
using System.Threading.Tasks;

using Opc.Ua;
using Opc.Ua.Identity;
using Opc.Ua.Server;

namespace TOpcUa.TransportBenchmarks;

/// <summary>先核对本轮准确用户叶，再委托官方验证器检查签名用途、证书链及有效期。</summary>
internal sealed class ReferenceUserCertificateAuthenticator : IUserTokenAuthenticator
{
    /// <summary>借用服务器拥有的证书验证器，认证器不改变信任策略。</summary>
    private readonly X509Authenticator _authenticator;

    /// <summary>与应用证书分离的独立用户公开叶。</summary>
    private readonly byte[] _certificate;

    /// <summary>固定本轮公开身份并复用官方认证实现。</summary>
    internal ReferenceUserCertificateAuthenticator(ICertificateValidatorEx validator, byte[] certificate)
    {
        _authenticator = new X509Authenticator(validator);
        _certificate = certificate;
    }

    /// <summary>仅处理证书令牌，其他身份由官方注册表独立选择。</summary>
    public UserTokenType TokenType => UserTokenType.Certificate;

    /// <summary>证书用户不使用颁发令牌配置。</summary>
    public string? IssuedTokenProfileUri => null;

    /// <summary>准确叶校验通过后仍执行完整官方认证，不以叶匹配绕过信任。</summary>
    public async ValueTask<AuthenticationResult> AuthenticateAsync(AuthenticationContext context, CancellationToken ct = default)
    {
        if (context.TokenHandler.Token is not X509IdentityToken token) return AuthenticationResult.NotHandled;
        if (!token.CertificateData.Memory.Span.SequenceEqual(_certificate))
            return AuthenticationResult.Reject(new ServiceResult(StatusCodes.BadIdentityTokenRejected));
        return await _authenticator.AuthenticateAsync(context, ct);
    }
}
