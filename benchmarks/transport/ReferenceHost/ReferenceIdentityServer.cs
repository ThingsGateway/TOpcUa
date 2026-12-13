using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.TransportBenchmarks;

/// <summary>在标准服务器中注册本轮唯一的非匿名身份，凭据解密、签名及信任仍由官方实现处理。</summary>
internal sealed class ReferenceIdentityServer : ReverseConnectServer
{
    /// <summary>服务器只保存公开证书和身份选择，不载入用户私钥。</summary>
    private readonly TransportSecurity _settings;

    /// <summary>应用拥有的完整证书管理器同时负责用户信任库验证。</summary>
    private readonly ICertificateValidatorEx _validator;

    /// <summary>只有磁盘生命周期负载启用官方样例的持久存储与队列。</summary>
    private readonly bool _persistent;

    /// <summary>沿用官方服务器完整生命周期和原有会话实现。</summary>
    internal ReferenceIdentityServer(ITelemetryContext telemetry, TransportSecurity settings, ICertificateValidatorEx validator,
        bool persistent = false) : base(telemetry)
    {
        _settings = settings;
        _validator = validator;
        _persistent = persistent;
    }

    /// <summary>原生样例队列持有真实落盘批次，不复用前一服务器的队列对象。</summary>
    protected override IMonitoredItemQueueFactory? CreateMonitoredItemQueueFactory(IServerInternal server, ApplicationConfiguration configuration)
        => _persistent ? new Quickstarts.Servers.DurableMonitoredItemQueueFactory(server.Telemetry, server.MessageContext)
            : base.CreateMonitoredItemQueueFactory(server, configuration);

    /// <summary>使用固定官方源码提供的磁盘格式及恢复过程。</summary>
    protected override ISubscriptionStore? CreateSubscriptionStore(IServerInternal server, ApplicationConfiguration configuration)
        => _persistent ? new Quickstarts.Servers.SubscriptionStore(server) : base.CreateSubscriptionStore(server, configuration);

    /// <summary>启动后注册准确身份，匿名服务器保持标准认证注册表。</summary>
    protected override void OnServerStarted(IServerInternal server)
    {
        base.OnServerStarted(server);
        if (_settings.Identity == "UserName")
            server.IdentityRegistry.Register(new UserNamePasswordAuthenticator(static (token, ct) => ValidateAsync(token, ct)));
        if (_settings.Identity == "Certificate")
            server.IdentityRegistry.Register(new ReferenceUserCertificateAuthenticator(_validator,
                File.ReadAllBytes(Path.Combine(_settings.PkiDirectory!, "user.der"))));
    }

    /// <summary>翻译前保留意外服务异常的底层详情，默认诊断掩码不能抹掉服务器失败原因。</summary>
    protected override ServiceResultException TranslateException(DiagnosticsMasks diagnosticsMasks,
        ArrayOf<string> preferredLocales, ServiceResultException exception)
    {
        if (exception.StatusCode == StatusCodes.BadUnexpectedError)
            Console.Error.WriteLine($"Unexpected service failure: {exception.AdditionalInfo}{Environment.NewLine}{exception.InnerException}{Environment.NewLine}{exception.InnerResult}");
        return base.TranslateException(diagnosticsMasks, preferredLocales, exception);
    }

    /// <summary>服务器必须已解密完整密码，任何字节不符都拒绝会话激活。</summary>
    private static ValueTask<IUserIdentity> ValidateAsync(UserNameIdentityTokenHandler token, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (token.UserName != TransportSecurity.UserName || token.DecryptedPassword == null
            || !token.DecryptedPassword.AsSpan().SequenceEqual(TransportSecurity.Password))
            throw new ServiceResultException(StatusCodes.BadUserAccessDenied);
        return ValueTask.FromResult<IUserIdentity>(new UserIdentity(token));
    }
}
