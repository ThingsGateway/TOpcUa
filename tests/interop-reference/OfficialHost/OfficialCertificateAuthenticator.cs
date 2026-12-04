using System;
using System.Threading;
using System.Threading.Tasks;

using Opc.Ua;
using Opc.Ua.Identity;
using Opc.Ua.Server;

namespace TGateway.OpcUa.InteropReference;

/// <summary>
/// 在完整官方用户证书认证器外核对本批精确叶身份，保留官方信任验证与凭据有效期语义。
/// </summary>
internal sealed class OfficialCertificateAuthenticator : IUserTokenAuthenticator
{
    /// <summary>
    /// 官方实现独立负责证书链、签名用途、信任及身份有效期，不调用新驱动代码。
    /// </summary>
    private readonly X509Authenticator _authenticator;

    /// <summary>
    /// 本批预期的公开用户叶，与应用身份或证书 Subject 字符串无关。
    /// </summary>
    private readonly byte[] _certificate;

    /// <summary>
    /// 只借用应用所有的验证器并保存本批用户公开身份，私钥不会进入服务器。
    /// </summary>
    internal OfficialCertificateAuthenticator(ICertificateValidatorEx validator, byte[] certificate)
    {
        _authenticator = new X509Authenticator(validator);
        _certificate = certificate.AsSpan().ToArray();
    }

    /// <summary>
    /// 当前认证器只参与证书用户身份选择。
    /// </summary>
    public UserTokenType TokenType => UserTokenType.Certificate;

    /// <summary>
    /// X.509 身份没有 IssuedToken profile。
    /// </summary>
    public string? IssuedTokenProfileUri => null;

    /// <summary>
    /// 正确叶也必须通过官方完整验证；只在官方确认接受后输出可审计的协议验收标记。
    /// </summary>
    public async ValueTask<AuthenticationResult> AuthenticateAsync(AuthenticationContext context, CancellationToken ct = default)
    {
        if (context.TokenHandler.Token is not X509IdentityToken token)
            return AuthenticationResult.NotHandled;
        if (!token.CertificateData.Memory.Span.SequenceEqual(_certificate))
            return AuthenticationResult.Reject(new ServiceResult(StatusCodes.BadIdentityTokenRejected));
        var result = await _authenticator.AuthenticateAsync(context, ct);
        if (result.Outcome == AuthenticationOutcome.Accepted)
            Console.WriteLine("IdentityVerification: Certificate; official server validated exact user certificate.");
        return result;
    }
}
