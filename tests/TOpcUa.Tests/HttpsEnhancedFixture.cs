using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>增强HTTPS协议的独立应用与TLS双叶夹具，模拟回调只验证协议，实际握手由TouchSocket用例单独证明。</summary>
internal sealed class HttpsEnhancedFixture : IAsyncDisposable
{
    /// <summary>单例独占CA、CRL和时间，不向机器存储安装测试证书。</summary>
    private readonly SecurityHandshakeFixture _pki = new();

    /// <summary>构造失败及正常释放均按获得顺序清理独占应用与用户私钥。</summary>
    private readonly List<X509Certificate2> _certificates = new();

    /// <summary>固定协议地址匹配证书SAN，保留路径与查询。</summary>
    internal static readonly Uri Endpoint = new UriBuilder(HttpsServerFixture.EndpointUrl) { Host = CertificateFixture.HostName }.Uri;

    /// <summary>本例唯一源生成密码计划，算法不从证书或字符串猜测。</summary>
    internal UaSecurityPolicy Policy { get; }

    /// <summary>UA端点模式由本例显式选择，独立于真实TLS始终提供的消息加密。</summary>
    private readonly MessageSecurityMode _mode;

    /// <summary>客户端应用叶与客户端TLS叶明确不同，能检出混用两种证书的签名实现。</summary>
    internal X509Certificate2 ClientApplication { get; }

    /// <summary>服务器应用叶与服务器TLS叶明确不同。</summary>
    internal X509Certificate2 ServerApplication { get; }

    /// <summary>独立用户签名私钥与两端应用/TLS身份全部分离。</summary>
    internal X509Certificate2 UserCertificate { get; }

    /// <summary>模拟宿主的实际TLS服务器叶，公开副本进入绑定。</summary>
    internal X509Certificate2 TlsServer => _pki.ServerCertificate;

    /// <summary>模拟宿主的实际TLS客户端叶，正式ASP.NET适配从连接读取它。</summary>
    internal X509Certificate2 TlsClient => _pki.ClientCertificate;

    /// <summary>固定双叶的宿主验证回调对象，未观察成功回调时不能用于创建增强会话。</summary>
    internal UaHttpsTlsBinding Binding { get; }

    /// <summary>真实地址空间、Session和Binary服务的唯一所有者。</summary>
    internal HttpsServerFixture Server { get; }

    /// <summary>创建四种证书身份和精确信任，单Session容量用于核对失败清理；构造失败不泄漏已取得私钥。</summary>
    internal HttpsEnhancedFixture(string policyUri, MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt)
    {
        try
        {
            Policy = UaSecurityPolicy.Resolve(policyUri);
            _mode = mode;
            ClientApplication = CreateApplication(SecurityHandshakeFixture.ClientUri);
            ServerApplication = CreateApplication(SecurityHandshakeFixture.ServerUri);
            UserCertificate = CreateApplication(null);
            Binding = new(Endpoint, TlsServer, TlsClient);
            Server = new(new(SecurityHandshakeFixture.ServerUri, _pki.Clock)
            {
                MaximumSessions = 1,
                Security = new()
                {
                    ApplicationCertificate = ServerApplication,
                    ApplicationCertificateChain = CertificateFixture.EncodeChain(ServerApplication, _pki.Certificates.Issuer),
                    SecurityPolicyUri = Policy.Uri,
                    SecurityMode = mode,
                    CertificateValidator = _pki.Validator
                },
                UserNameValidator = (name, password) => name == "operator" && password.SequenceEqual("enhanced-password"u8),
                UserCertificateAuthentication = new()
                {
                    CertificateValidator = new(new()
                    {
                        TrustedCertificates = new[] { _pki.Certificates.Root },
                        IssuerCertificates = new[] { _pki.Certificates.Issuer },
                        CheckRevocation = false,
                        TimeProvider = _pki.Clock
                    }),
                    Validator = certificate => certificate.RawDataMemory.Span.SequenceEqual(UserCertificate.RawDataMemory.Span)
                }
            })
            { TlsClientCertificate = TlsClient };
        }
        catch { foreach (var certificate in _certificates) certificate.Dispose(); _pki.Dispose(); throw; }
    }

    /// <summary>明确选定与密码计划同族的应用/用户签名叶，TLS仍可使用独立RSA证书。</summary>
    private X509Certificate2 CreateApplication(string? uri)
    {
        var certificate = Policy is UaEccSecurityPolicy ecc ? _pki.Certificates.CreateEllipticApplication(ecc.Curve, uri)
            : _pki.Certificates.CreateApplication(uri, usage: X509KeyUsageFlags.DigitalSignature);
        _certificates.Add(certificate);
        return certificate;
    }

    /// <summary>固定宿主的真实TLS服务器单叶，调用方可另持原数组检验复制所有权。</summary>
    internal Task StartAsync(ReadOnlyMemory<byte>? serverTls = null) => Server.StartAsync(new()
    {
        RequireClientCertificate = true,
        TlsServerCertificate = serverTls ?? TlsServer.RawDataMemory
    }, Endpoint.AbsoluteUri);

    /// <summary>协议测试显式模拟宿主已完成平台TLS校验；真实回调来源另由网络测试核对。</summary>
    internal bool ValidateTls(X509Certificate2? supplied = null, SslPolicyErrors errors = SslPolicyErrors.None)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        return Binding.ValidateServerCertificate(request, supplied ?? TlsServer, null, errors);
    }

    /// <summary>应用固定完整链和离线信任，身份策略只选择本例实际启用的用户类型。</summary>
    internal UaHttpsClientOptions Options(UserTokenType type = UserTokenType.Anonymous, MessageSecurityMode? mode = null) => new()
    {
        ApplicationUri = SecurityHandshakeFixture.ClientUri,
        TlsBinding = Binding,
        Transport = new() { TimeProvider = _pki.Clock },
        Security = new()
        {
            ApplicationCertificate = ClientApplication,
            SecurityMode = mode ?? _mode,
            ApplicationCertificateChain = CertificateFixture.EncodeChain(ClientApplication, _pki.Certificates.Issuer),
            ServerCertificate = CertificateFixture.EncodeChain(ServerApplication, _pki.Certificates.Issuer),
            ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
            SecurityPolicyUri = Policy.Uri,
            CertificateValidator = _pki.Validator
        },
        UserIdentity = type == UserTokenType.UserName ? new() { UserName = "operator", PasswordUtf8 = "enhanced-password"u8.ToArray() } : null,
        CertificateIdentity = type == UserTokenType.Certificate ? new() { Certificate = UserCertificate } : null
    };

    /// <summary>所有业务和HTTP上下文退出后才释放证书，不释放其它用例的信任或进程资源。</summary>
    public async ValueTask DisposeAsync()
    {
        try { await Server.DisposeAsync(); }
        finally { foreach (var certificate in _certificates) certificate.Dispose(); _pki.Dispose(); }
    }
}
