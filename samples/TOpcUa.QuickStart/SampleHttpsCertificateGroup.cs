using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Https;
using TOpcUa.Protocol;

using TouchSocket.Core;

namespace TOpcUa.QuickStart;

/// <summary>通过原生TouchSocket HTTPS管理员会话更新独立TLS组，应用证书、TLS服务器证书和客户端信任分别配置。</summary>
internal static class SampleHttpsCertificateGroup
{
    /// <summary>示例TLS服务器槽采用标准RSA SHA256类型允许的最低密钥位数。</summary>
    private const int TlsKeySize = 2048;

    /// <summary>TLS服务器增强用途使用标准OID，避免依赖平台本地化友好名称。</summary>
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";

    /// <summary>使用显式应用身份目录启动独立HTTPS服务器，演示暂存、取消、生效及新TLS身份下的真实后继Session。</summary>
    internal static async Task RunAsync(string endpointUrl, string directory, CancellationToken token)
    {
        var endpoint = new Uri(endpointUrl, UriKind.Absolute);
        if (endpoint.Scheme != Uri.UriSchemeHttps || endpoint.Port < 1 || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0
            || !IPAddress.TryParse(endpoint.Host, out var address) && endpoint.Host != "localhost")
            throw new ArgumentException("The HTTPS group sample requires localhost or an explicit IP HTTPS endpoint.", nameof(endpointUrl));
        using var clientApplication = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(directory, "client.pfx"), null, X509KeyStorageFlags.Exportable);
        using var serverApplication = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(directory, "server.pfx"), null, X509KeyStorageFlags.Exportable);
        using var initial = CreateTlsCertificate(endpoint.Host); using var next = CreateTlsCertificate(endpoint.Host);
        using var administrator = new SampleUserName();
        await using var server = new UaServer(SampleSecurity.ServerApplicationUri)
        {
            Security = new()
            {
                ApplicationCertificate = serverApplication,
                SecurityMode = MessageSecurityMode.SignAndEncrypt,
                SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256,
                CertificateValidator = new(new()
                {
                    TrustedCertificates = new[] { clientApplication },
                    CheckRevocation = false
                })
            }
        };
        var configuration = server.EnableServerConfiguration(new()
        {
            HttpsCertificate = new()
            {
                Certificate = initial,
                RequestClientCertificate = true,
                CertificateValidator = new(new() { TrustedCertificates = new[] { clientApplication }, CheckRevocation = false })
            }
        });
        var user = administrator.ClientIdentity;
        server.EnableUserManagement().AddUser(user.UserName, Encoding.UTF8.GetString(user.PasswordUtf8.Span));
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, new() { CriteriaType = IdentityCriteriaType.UserName, Criteria = user.UserName });
        await using var transport = await server.CreateHttpsTransportAsync(endpoint.AbsoluteUri, new() { RequireClientCertificate = true }, token);
        using var service = new UaHttpsService(configuration);
        await service.SetupAsync(service.CreateConfiguration(new(new IPEndPoint(address ?? IPAddress.Loopback, endpoint.Port).ToString()))
            .ConfigurePlugins(plugins => plugins.Add(new UaHttpsEndpoint(transport))));
        await service.StartAsync(token);
        try
        {
            using (var http = new UaHttpsConnectionPool(endpoint, new() { TrustedRoot = initial, ClientCertificate = clientApplication }))
            await using (var client = Client(endpoint, http, clientApplication, serverApplication, user))
            {
                await client.OpenSessionAsync(token); var remote = new UaServerConfigurationClient(client);
                await Stage(remote, next, token); await RequireCertificate(remote, initial, token);
                await remote.CancelChangesAsync(token); await RequireCertificate(remote, initial, token);
                await Stage(remote, next, token); await remote.ApplyChangesAsync(token);
                await client.CloseSessionAsync(token);
            }
            using var successorHttp = new UaHttpsConnectionPool(endpoint, new() { TrustedRoot = next, ClientCertificate = clientApplication });
            await using var successor = Client(endpoint, successorHttp, clientApplication, serverApplication, user);
            await successor.OpenSessionAsync(token); var current = new UaServerConfigurationClient(successor);
            await RequireCertificate(current, next, token);
            var application = await current.GetCertificatesAsync(default, token);
            if (!application.Certificates.Single().AsSpan().SequenceEqual(serverApplication.RawDataMemory.Span))
                throw new InvalidOperationException("The HTTPS group rotation changed the UA application certificate.");
            var result = await successor.ReadAsync(new()
            {
                NodesToRead = new[] { new ReadValueId {
                NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } }
            }, token);
            if (result.Results is not { Length: 1 } values || values[0].StatusCode != UaStatusCodes.Good
                || values[0].Value?.GetInt32() != (int)ServerState.Running)
                throw new InvalidOperationException("The successor HTTPS session did not read a running server.");
            await successor.CloseSessionAsync(token);
            Console.WriteLine("PASS: native HTTPS certificate staging, cancellation, rotation and successor session completed; the UA application identity was retained.");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await service.StopAsync(cleanup.Token);
            if (!result.IsSuccess) throw new InvalidOperationException("The HTTPS group service did not stop: " + result.Message);
        }
    }

    /// <summary>HTTPS客户端固定UA应用身份；TLS叶由各自原生HTTP连接的显式根单独验证。</summary>
    private static UaHttpsClient Client(Uri endpoint, UaHttpsConnectionPool http, X509Certificate2 local, X509Certificate2 peer, UaUserNameIdentity user)
        => new(endpoint, http, new()
        {
            ApplicationUri = SampleSecurity.ClientApplicationUri,
            UserIdentity = user,
            Security = new()
            {
                ApplicationCertificate = local,
                ServerCertificate = peer.RawDataMemory,
                ServerApplicationUri = SampleSecurity.ServerApplicationUri,
                SecurityMode = MessageSecurityMode.SignAndEncrypt,
                SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256,
                CertificateValidator = new(new()
                {
                    TrustedCertificates = new[] { peer },
                    CheckRevocation = false
                })
            }
        });

    /// <summary>只在调用期间持有更新PFX，远端完成暂存后立即清零私钥字节。</summary>
    private static async Task Stage(UaServerConfigurationClient remote, X509Certificate2 certificate, CancellationToken token)
    {
        var pfx = certificate.Export(X509ContentType.Pkcs12);
        try
        {
            await remote.UpdateCertificateAsync(UaServerConfigurationIds.DefaultHttpsGroup, UaServerConfigurationIds.HttpsCertificateType,
            certificate.RawData, null, "PFX", pfx, token);
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    /// <summary>公开读取只返回已提交TLS叶，候选不能提前影响标准GetCertificates结果。</summary>
    private static async Task RequireCertificate(UaServerConfigurationClient remote, X509Certificate2 expected, CancellationToken token)
    {
        var result = await remote.GetCertificatesAsync(UaServerConfigurationIds.DefaultHttpsGroup, token);
        if (!result.Certificates.Single().AsSpan().SequenceEqual(expected.RawDataMemory.Span))
            throw new InvalidOperationException("The HTTPS certificate group returned an unexpected committed leaf.");
    }

    /// <summary>演示TLS叶只有服务器用途与明确主机，不添加UA应用URI，不安装机器证书。</summary>
    private static X509Certificate2 CreateTlsCertificate(string host)
    {
        using var key = RSA.Create(TlsKeySize);
        var request = new CertificateRequest("CN=" + host, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(ServerAuthenticationOid) }, false));
        var names = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(host, out var address)) names.AddIpAddress(address); else names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
    }
}
