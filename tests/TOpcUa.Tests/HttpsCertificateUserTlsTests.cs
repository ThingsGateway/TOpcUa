using System;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Https;
using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实TouchSocket与平台TLS验证上的独立证书用户，不发送客户端TLS证书或UA应用证明。</summary>
public sealed class HttpsCertificateUserTlsTests
{
    /// <summary>独立RSA服务器接受经典RSA、增强RSA和P384用户；错误TLS根先阻止HTTP，正确宿主保持原会话读写。</summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256, TestName = "HttpsCertificateUser_RealTlsClassicRsa")]
    [TestCase(UaSecurityPolicies.RSA_DH_AesGcm, TestName = "HttpsCertificateUser_RealTlsEnhancedRsa")]
    [TestCase(UaSecurityPolicies.ECC_nistP384_AesGcm, TestName = "HttpsCertificateUser_RealTlsEnhancedP384")]
    public async Task RealTlsRequiresServerTrustWithoutRequestingClientCertificates(string policy)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        await using var fixture = new HttpsCertificateUserFixture(policy);
        var now = DateTimeOffset.UtcNow;
        using var root = CertificateFixture.CreateAuthority(null, "CN=Independent HTTPS TLS Root", notBefore: now.AddMinutes(-1), notAfter: now.AddDays(2));
        using var unrelated = CertificateFixture.CreateAuthority(null, "CN=Unrelated HTTPS TLS Root", notBefore: now.AddMinutes(-1), notAfter: now.AddDays(2));
        using var issuer = new CertificateFixture();
        using var ephemeral = issuer.CreateApplication(SecurityHandshakeFixture.ServerUri, "localhost", issuer: root,
            notBefore: now.AddSeconds(-30), notAfter: now.AddDays(1));
        var pfx = ephemeral.Export(X509ContentType.Pkcs12);
        using var tlsServer = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet);
        pfx.AsSpan().Clear();
        var requests = 0;
        UaHttpsEndpoint? endpoint = null;
        await using var app = new HttpsTlsHost(tlsServer);
        app.Run(async (session, context) =>
        {
            Interlocked.Increment(ref requests);
            Assert.That(session.TlsClientCertificate.IsEmpty, Is.True);
            await HttpsTlsHost.HandleAsync(endpoint!, session, context);
        });
        await app.StartAsync(budget.Token);
        try
        {
            var uri = new Uri(app.Address, "/ua/certificate-user");
            endpoint = new(await fixture.Server.Server.CreateHttpsTransportAsync(uri.AbsoluteUri,
                new() { UserCertificateSecurityPolicyUri = policy }, budget.Token));
            using (var wrongHttp = new HttpsTestClient(Handler(unrelated)))
            {
                await using var wrong = new UaHttpsClient(uri, wrongHttp, fixture.Options());
                var rejected = await Assert.ThrowsAsync<UaException>(async () => await wrong.OpenSessionAsync(budget.Token));
                Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
                Assert.That(wrong.AuthenticationToken.IsNull, Is.True); Assert.That(requests, Is.Zero); Assert.That(fixture.UserCalls, Is.Zero);
            }
            using var http = new HttpsTestClient(Handler(root)) { Timeout = Timeout.InfiniteTimeSpan };
            await using var client = new UaHttpsClient(uri, http, fixture.Options());
            await client.OpenSessionAsync(budget.Token);
            var original = client.AuthenticationToken; var session = client.SessionId; var captured = client.CaptureSession();
            await Task.WhenAll(client.ReactivateSessionAsync(budget.Token).AsTask(), client.ReactivateSessionAsync(budget.Token).AsTask());
            Assert.That(client.AuthenticationToken, Is.EqualTo(original)); Assert.That(client.SessionId, Is.EqualTo(session));
            Assert.That(fixture.UserCalls, Is.EqualTo(3));
            Assert.That((await captured.WriteAsync(new()
            {
                NodesToWrite = new[] { new WriteValue { NodeId = HttpsServerFixture.ValueId,
                AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(86)) } }
            }, budget.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            Assert.That(HttpsClientTests.Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), budget.Token)), Is.EqualTo(86));
            await client.CloseSessionAsync(budget.Token);
            Assert.That((await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(HttpsServerFixture.ReadValue(), budget.Token)))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSessionClosed));
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StopAsync(cleanup.Token);
        }
    }

    /// <summary>仅固定离线TLS根，保留BCL主机名和链错误，每个HTTP请求重建连接证明不依赖连接亲和性。</summary>
    private static SocketsHttpHandler Handler(X509Certificate2 root) => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.Zero,
        SslOptions = new()
        {
            CertificateChainPolicy = new()
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                CustomTrustStore = { root },
                RevocationMode = X509RevocationMode.NoCheck,
                DisableCertificateDownloads = true
            },
            RemoteCertificateValidationCallback = (_, _, _, errors) => errors == SslPolicyErrors.None
        }
    };
}
