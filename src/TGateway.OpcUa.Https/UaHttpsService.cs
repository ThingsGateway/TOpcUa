using System;
using System.Diagnostics;
using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TUtility;

using TouchSocket.Core;
using TouchSocket.Http;
using TouchSocket.Sockets;

namespace TGateway.OpcUa.Https;

/// <summary>TouchSocket原生HTTPS宿主，握手通过执行上下文关联唯一连接，不通过HTTP头或证书到达顺序猜测身份。</summary>
public sealed class UaHttpsService : HttpService<UaHttpsSessionClient>
{
    /// <summary>NewClient在框架单连接初始化任务中同步调用，异步握手继承该上下文，各并发连接彼此隔离。</summary>
    private static readonly AsyncLocal<UaHttpsSessionClient?> HandshakeSession = new();

    /// <summary>只在真实TLS回调中关联具体SslStream，弱键不延长已关闭TLS连接的生命周期。</summary>
    private readonly ConditionalWeakTable<SslStream, UaHttpsSessionClient> _handshakes = new();

    /// <summary>服务器证书由调用方拥有，须在宿主停止后释放。</summary>
    private readonly X509Certificate2? _certificate;
    /// <summary>固定证书模式向真实请求公布原叶，动态组模式由各连接自己的身份提供。</summary>
    internal ReadOnlyMemory<byte> FixedTlsCertificate => _certificate?.RawDataMemory ?? ReadOnlyMemory<byte>.Empty;

    /// <summary>可选在线TLS组拥有已提交身份，各连接保持本代完整链的引用直到原生TLS退场。</summary>
    private readonly UaServerConfiguration? _configuration;
    /// <summary>低频轮换通知与单次退场调度串行，不给普通HTTP请求增加周期工作。</summary>
    private readonly object _retirementGate = new();
    /// <summary>只有配置成功变更或旧握手迟到时才创建的一秒宽限调度。</summary>
    private TimerX? _retirement;
    /// <summary>扫描期间的新提交必须再次复核，不能因已有单次任务而丢失通知。</summary>
    private long _revision;
    /// <summary>释放后不再注册回调，已经开始的原生关闭自行退出。</summary>
    private bool _disposed;
    /// <summary>Part12证书变更至少保留一秒发送宽限，与应用通道采用同一最小要求。</summary>
    private const int CertificateChangeGraceMilliseconds = 1000;

    /// <summary>显式配置时请求客户端证书；返回允许后才向UA入口发布该次握手的公共叶。</summary>
    private readonly RemoteCertificateValidationCallback? _clientValidation;

    /// <summary>固定借用的服务器证书和可选客户端TLS验证，不安装证书或修改系统信任。</summary>
    public UaHttpsService(X509Certificate2 certificate, RemoteCertificateValidationCallback? clientValidation = null)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        if (!certificate.HasPrivateKey) throw new ArgumentException("The HTTPS server certificate must have a private key.", nameof(certificate));
        _certificate = certificate;
        _clientValidation = clientValidation;
    }

    /// <summary>原生握手消费已启用的HTTPS组，额外客户端回调只能进一步限制独立目录已经允许的身份。</summary>
    public UaHttpsService(UaServerConfiguration configuration, RemoteCertificateValidationCallback? clientValidation = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        using var identity = configuration.CopyHttpsIdentity();
        _configuration = configuration; _clientValidation = clientValidation;
        configuration.HttpsChanged += ScheduleRetirement;
    }

    /// <summary>生成原生TouchSocket配置，调用方可继续配置插件、容量和日志；TLS回调始终归本宿主。</summary>
    public TouchSocketConfig CreateConfiguration(IPHost listenAddress)
        => new TouchSocketConfig().SetListenIPHosts(listenAddress).SetServiceSslOption(options =>
        {
            options.Certificate = _certificate;
            options.ClientCertificateRequired = _clientValidation != null || _configuration?.RequestsHttpsClientCertificate == true;
            options.ServerCertificateSelectionCallback = SelectServerCertificate;
            options.CertificateValidationCallback = ValidateClientCertificate;
        });

    /// <summary>同步进入框架所属的单连接执行上下文，再由框架完成实际TLS握手与HTTP接收。</summary>
    protected override UaHttpsSessionClient NewClient()
    {
        var session = new UaHttpsSessionClient(this, _configuration != null);
        HandshakeSession.Value = session;
        return session;
    }

    /// <summary>将本次实际SslStream与创建它的连接绑定，缺少框架上下文时拒绝握手，不能回退到最近连接。</summary>
    private X509Certificate SelectServerCertificate(object sender, string? hostName)
    {
        if (sender is not SslStream stream) throw new System.Security.Authentication.AuthenticationException("The HTTPS handshake has no TLS stream.");
        var session = BindHandshake(stream);
        return _configuration == null ? _certificate! : session.AcquireTlsIdentity(_configuration).Certificate;
    }

    /// <summary>绑定实际原生TLS流与唯一单连接上下文，固定和在线证书选择共用同一来源检查。</summary>
    private UaHttpsSessionClient BindHandshake(SslStream stream)
    {
        if (HandshakeSession.Value is not { } session || !ReferenceEquals(session.Owner, this))
            throw new System.Security.Authentication.AuthenticationException("The HTTPS handshake has no matching TouchSocket session.");
        if (_handshakes.TryGetValue(stream, out var previous))
        {
            if (!ReferenceEquals(previous, session)) throw new System.Security.Authentication.AuthenticationException("The HTTPS handshake session changed.");
        }
        else _handshakes.Add(stream, session);
        return session;
    }

    /// <summary>只有同一SslStream的验证成功才能保存客户端叶；空证书可供发现，业务是否允许由UA策略判断。</summary>
    private bool ValidateClientCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (sender is not SslStream stream || !_handshakes.TryGetValue(stream, out var session)) return false;
        var raw = certificate?.GetRawCertData() ?? Array.Empty<byte>();
        object? trustEpoch = null;
        if (_configuration != null && raw.Length != 0)
        {
            try
            {
                var validator = _configuration.HttpsValidator;
                using var leaf = X509CertificateLoader.LoadCertificate(raw);
                validator.ValidateHttpsCertificate(leaf); trustEpoch = validator.Epoch;
            }
            catch (UaException) { _configuration.RecordRejected(raw, https: true); return false; }
        }
        var allowed = _clientValidation == null ? _configuration != null || certificate == null : _clientValidation(sender, certificate, chain, errors);
        if (allowed) session.SetTlsClientCertificate(raw, trustEpoch);
        return allowed;
    }

    /// <summary>握手迟于原提交扫描完成时重新登记旧代次，不让在途握手绕过轮换。</summary>
    internal void Connected(UaHttpsSessionClient session)
    {
        if (_configuration != null && NeedsTlsReview(session)) ScheduleRetirement();
    }

    /// <summary>轻量代次比较只识别过期候选，是否仍可信由宽限到期后的完整密码校验决定。</summary>
    private bool NeedsTlsReview(UaHttpsSessionClient session) => session.TlsServerEpoch != _configuration!.HttpsIdentityEpoch
        || !session.TlsClientCertificate.IsEmpty && session.TlsTrustEpoch != _configuration.HttpsValidator.Epoch;

    /// <summary>复用非重入TimerX单次回调，成功提交无等待地登记，网络操作不占配置门。</summary>
    private void ScheduleRetirement()
    {
        lock (_retirementGate)
        {
            if (_disposed) return;
            _revision++;
            var now = Stopwatch.GetTimestamp();
            foreach (var session in Clients)
                if (session.Online && NeedsTlsReview(session)) session.MarkTlsRetirement(now);
            _retirement ??= new TimerX(RetireConnectionsAsync, null, CertificateChangeGraceMilliseconds, -1);
        }
    }

    /// <summary>仅关闭旧服务器身份或实际撤权的TLS连接；仍可信叶刷新轻量代次而不保留退休目录。</summary>
    private async ValueTask RetireConnectionsAsync(object? state)
    {
        long revision; var pending = false;
        lock (_retirementGate) { if (_disposed) return; revision = _revision; }
        try
        {
            foreach (var session in Clients)
            {
                if (!session.Online) continue;
                if (NeedsTlsReview(session)) session.MarkTlsRetirement(Stopwatch.GetTimestamp());
                var started = session.TlsRetirementStarted;
                if (started == 0) continue;
                if (Stopwatch.GetElapsedTime(started).TotalMilliseconds < CertificateChangeGraceMilliseconds) { pending = true; continue; }
                var retire = session.TlsServerEpoch != _configuration!.HttpsIdentityEpoch;
                if (!retire && !session.TlsClientCertificate.IsEmpty)
                {
                    var validator = _configuration.HttpsValidator;
                    if (session.TlsTrustEpoch != validator.Epoch)
                    {
                        try
                        {
                            using var leaf = X509CertificateLoader.LoadCertificate(session.TlsClientCertificate.Span);
                            validator.ValidateHttpsCertificate(leaf); session.TlsTrustEpoch = validator.Epoch;
                        }
                        catch (UaException) { _configuration.RecordRejected(session.TlsClientCertificate.Span, https: true); retire = true; }
                    }
                }
                if (retire) await session.CloseAsync("The HTTPS certificate configuration changed.").ConfigureAwait(false);
                else session.ClearTlsRetirement();
            }
        }
        finally
        {
            lock (_retirementGate)
            {
                _retirement?.Dispose(); _retirement = null;
                if (!_disposed && (pending || revision != _revision)) _retirement = new TimerX(RetireConnectionsAsync, null, CertificateChangeGraceMilliseconds, -1);
            }
        }
    }

    /// <summary>释放时解除配置拥有者对宿主的引用并停止后继调度，连接句柄随各自原生退场释放。</summary>
    protected override void SafetyDispose(bool disposing)
    {
        if (disposing)
        {
            if (_configuration != null) _configuration.HttpsChanged -= ScheduleRetirement;
            lock (_retirementGate) { _disposed = true; _retirement?.Dispose(); _retirement = null; }
        }
        base.SafetyDispose(disposing);
    }
}
