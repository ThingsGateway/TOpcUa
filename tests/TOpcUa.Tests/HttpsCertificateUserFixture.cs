using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>None/TLS独立用户策略使用RSA服务器和独立RSA/ECC用户，协议夹具不模拟任何客户端应用或TLS证书。</summary>
internal sealed class HttpsCertificateUserFixture : IAsyncDisposable
{
    /// <summary>本例独占CA、原文应用链和固定时间，不修改系统信任。</summary>
    internal SecurityHandshakeFixture Pki { get; } = new();

    /// <summary>端点主机与服务器SAN匹配，完整路径和查询保持不变。</summary>
    internal static readonly Uri Endpoint = new UriBuilder(HttpsServerFixture.EndpointUrl) { Host = CertificateFixture.HostName }.Uri;

    /// <summary>用户签名独立选定，不能拿服务器RSA算法替代ECC用户策略。</summary>
    internal UaSecurityPolicy Policy { get; }

    /// <summary>用户叶只要求签名及客户端用途，不携带应用URI或私钥封装要求。</summary>
    internal X509Certificate2 User { get; }

    /// <summary>账户按独立公共字节匹配，不借用调用方可能已经释放的证书句柄。</summary>
    private readonly byte[] _userLeaf;

    /// <summary>真实服务及地址空间拥有本例所有会话，容量用于验证失败后的清理。</summary>
    internal HttpsServerFixture Server { get; }

    /// <summary>签名和用户信任成功后才计数，拒绝路径不得提前访问账户。</summary>
    internal int UserCalls { get; private set; }

    /// <summary>测试自己拥有的账户授权状态，拒绝后可恢复同一原挑战。</summary>
    internal bool AcceptUser { get; set; } = true;

    /// <summary>构造独立用户身份及服务器，失败按获得顺序释放证书。</summary>
    internal HttpsCertificateUserFixture(string policy = UaSecurityPolicies.Basic256Sha256)
    {
        try
        {
            Policy = UaSecurityPolicy.Resolve(policy);
            User = Policy is UaEccSecurityPolicy ecc ? Pki.Certificates.CreateEllipticApplication(ecc.Curve, uri: null)
                : Pki.Certificates.CreateApplication(uri: null, host: null, usage: X509KeyUsageFlags.DigitalSignature, server: false);
            _userLeaf = User.RawData;
            Server = new(new(SecurityHandshakeFixture.ServerUri, Pki.Clock)
            {
                MaximumSessions = 1,
                Security = Pki.ServerOptions(MessageSecurityMode.SignAndEncrypt),
                UserNameValidator = (name, password) => name == "operator" && password.SequenceEqual("password"u8),
                UserCertificateAuthentication = new()
                {
                    CertificateValidator = new(new()
                    {
                        TrustedCertificates = new[] { Pki.Certificates.Root },
                        IssuerCertificates = new[] { Pki.Certificates.Issuer },
                        CheckRevocation = false,
                        TimeProvider = Pki.Clock
                    }),
                    Validator = certificate => { UserCalls++; return AcceptUser && certificate.RawDataMemory.Span.SequenceEqual(_userLeaf); }
                }
            });
        }
        catch { User?.Dispose(); Pki.Dispose(); throw; }
    }

    /// <summary>只有独立用户策略显式启用，宿主无需请求TLS客户端证书。</summary>
    internal Task StartAsync() => Server.StartAsync(new() { UserCertificateSecurityPolicyUri = Policy.Uri }, Endpoint.AbsoluteUri);

    /// <summary>固定服务器完整链及其RSA验证策略，用户签名计划另行配置。</summary>
    internal UaHttpsClientOptions Options() => new()
    {
        ApplicationUri = SecurityHandshakeFixture.ClientUri,
        Transport = new() { TimeProvider = Pki.Clock },
        CertificateIdentity = new() { Certificate = User },
        CertificateUserSecurity = new()
        {
            SecurityPolicyUri = Policy.Uri,
            ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
            ServerCertificate = CertificateFixture.EncodeChain(Pki.ServerCertificate, Pki.Certificates.Issuer),
            CertificateValidator = Pki.Validator
        }
    };

    /// <summary>服务及活动会话先排空，再释放用户和应用证书。</summary>
    public async ValueTask DisposeAsync()
    {
        try { await Server.DisposeAsync(); }
        finally { User.Dispose(); Pki.Dispose(); }
    }
}
