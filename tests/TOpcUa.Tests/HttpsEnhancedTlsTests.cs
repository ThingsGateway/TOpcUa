using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Https;
using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实TLS回调确认增强证明使用独立通道与应用叶，平台验证、换连接、用户名临时密钥和证书用户均经TouchSocket。</summary>
public sealed class HttpsEnhancedTlsTests
{
    /// <summary>独立RSA TLS承载RSA-DH或不同曲线UA应用证明，错误服务器pin零HTTP，另一受信TLS客户端不能盗用原Token。</summary>
    [TestCase(UaSecurityPolicies.RSA_DH_AesGcm, UserTokenType.UserName, false, TestName = "HttpsEnhanced_RealTlsRsaDhUserName")]
    [TestCase(UaSecurityPolicies.ECC_nistP256_AesGcm, UserTokenType.UserName, false, TestName = "HttpsEnhanced_RealTlsP256UserName")]
    [TestCase(UaSecurityPolicies.ECC_nistP384_AesGcm, UserTokenType.Certificate, false, TestName = "HttpsEnhanced_RealTlsP384Certificate")]
    [TestCase(UaSecurityPolicies.RSA_DH_AesGcm, UserTokenType.UserName, true, TestName = "TouchSocketClient_RealTlsRsaDhUserName")]
    [TestCase(UaSecurityPolicies.ECC_nistP256_AesGcm, UserTokenType.UserName, true, TestName = "TouchSocketClient_RealTlsP256UserName")]
    [TestCase(UaSecurityPolicies.ECC_nistP384_AesGcm, UserTokenType.Certificate, true, TestName = "TouchSocketClient_RealTlsP384Certificate")]
    public async Task RealTlsCallbackBindsDistinctLeavesAcrossConnectionsAndRejectsTheft(string policy, UserTokenType identity, bool nativeClient)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        await using var fixture = new HttpsEnhancedFixture(policy);
        var now = DateTimeOffset.UtcNow;
        using var root = CertificateFixture.CreateAuthority(null, "CN=Enhanced HTTPS TLS Root", notBefore: now.AddMinutes(-1), notAfter: now.AddDays(2));
        using var issuer = new CertificateFixture();
        using var tlsServer = TlsCertificate(issuer, root, SecurityHandshakeFixture.ServerUri);
        using var tlsClient = TlsCertificate(issuer, root, SecurityHandshakeFixture.ClientUri);
        using var otherTlsClient = TlsCertificate(issuer, root, SecurityHandshakeFixture.ClientUri);
        var tlsTrust = new UaCertificateValidator(new() { TrustedCertificates = new[] { root }, CheckRevocation = false });
        var connections = new HashSet<string>(StringComparer.Ordinal);
        var requests = 0;
        UaHttpsEndpoint? endpoint = null;
        await using var app = new HttpsTlsHost(tlsServer, (_, certificate, _, _) =>
        {
            if (certificate == null) return false;
            using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            try { tlsTrust.Validate(leaf, SecurityHandshakeFixture.ClientUri); return true; }
            catch (UaException) { return false; }
        });
        app.Run(async (session, context) =>
        {
            Interlocked.Increment(ref requests);
            lock (connections) connections.Add(session.Id);
            await HttpsTlsHost.HandleAsync(endpoint!, session, context);
        });
        await app.StartAsync(budget.Token);
        try
        {
            var uri = new Uri(app.Address, "/ua/enhanced");
            endpoint = new(await fixture.Server.Server.CreateHttpsTransportAsync(uri.AbsoluteUri,
                new() { RequireClientCertificate = true, TlsServerCertificate = tlsServer.RawDataMemory }, budget.Token));
            var wrongBinding = new UaHttpsTlsBinding(uri, fixture.ServerApplication, tlsClient);
            using (var wrongHttp = new HttpsTestClient(Handler(uri, nativeClient, root, tlsClient, wrongBinding)))
            {
                await using var wrong = new UaHttpsClient(uri, wrongHttp, fixture.Options(identity) with { TlsBinding = wrongBinding });
                var rejected = await Assert.ThrowsAsync<UaException>(async () => await wrong.OpenSessionAsync(budget.Token));
                Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
                Assert.That(requests, Is.Zero); Assert.That(wrong.AuthenticationToken.IsNull, Is.True);
            }
            var binding = new UaHttpsTlsBinding(uri, tlsServer, tlsClient);
            using var http = new HttpsTestClient(Handler(uri, nativeClient, root, tlsClient, binding)) { Timeout = Timeout.InfiniteTimeSpan };
            await using var client = new UaHttpsClient(uri, http, fixture.Options(identity) with { TlsBinding = binding });
            await client.OpenSessionAsync(budget.Token);
            var original = client.AuthenticationToken; var captured = client.CaptureSession();
            await client.ReactivateSessionAsync(budget.Token);
            Assert.That(client.AuthenticationToken, Is.EqualTo(original));
            Assert.That(HttpsClientTests.Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), budget.Token)), Is.EqualTo(10));
            var thiefBinding = new UaHttpsTlsBinding(uri, tlsServer, otherTlsClient);
            using var thiefHttp = new HttpsTestClient(Handler(uri, nativeClient, root, otherTlsClient, thiefBinding));
            await using var thief = new UaHttpsTransport(uri, thiefHttp, new() { AuthenticationToken = original, SecurityPolicyUri = policy });
            var theft = await Assert.ThrowsAsync<UaException>(async () => await thief.ReadAsync(HttpsServerFixture.ReadValue(), budget.Token));
            Assert.That(theft!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateInvalid));
            Assert.That((await captured.WriteAsync(new()
            {
                NodesToWrite = new[] { new WriteValue { NodeId = HttpsServerFixture.ValueId,
                AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(74)) } }
            }, budget.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            Assert.That(HttpsClientTests.Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), budget.Token)), Is.EqualTo(74));
            await client.ReactivateSessionAsync(budget.Token);
            await client.CloseSessionAsync(budget.Token);
            Assert.That((await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(HttpsServerFixture.ReadValue(), budget.Token)))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSessionClosed));
            lock (connections)
            {
                if (nativeClient) Assert.That(connections.Count, Is.EqualTo(2));
                else Assert.That(connections.Count, Is.GreaterThanOrEqualTo(10));
            }
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StopAsync(cleanup.Token);
        }
    }

    /// <summary>原生池复用和独立BCL换连接均先验证根、用途及主机，再由真实回调发布固定TLS双叶。</summary>
    private static HttpMessageHandler Handler(Uri endpoint, bool nativeClient, X509Certificate2 root, X509Certificate2 client, UaHttpsTlsBinding binding)
        => nativeClient ? new HttpsPoolMessageHandler(new UaHttpsConnectionPool(endpoint, new()
        { TrustedRoot = root, ClientCertificate = client, MaximumConnections = 1, ServerCertificateValidation = binding.ValidateServerCertificate })) : new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.Zero,
            SslOptions = new()
            {
                ClientCertificates = new X509CertificateCollection { client },
                CertificateChainPolicy = new()
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    CustomTrustStore = { root },
                    RevocationMode = X509RevocationMode.NoCheck,
                    DisableCertificateDownloads = true
                },
                RemoteCertificateValidationCallback = binding.ValidateServerCertificate
            }
        };

    /// <summary>TLS证书有效期围绕实际系统时间，UA应用证书继续使用独立固定时钟；Schannel句柄随测试释放。</summary>
    private static X509Certificate2 TlsCertificate(CertificateFixture issuer, X509Certificate2 root, string uri)
    {
        var now = DateTimeOffset.UtcNow;
        using var ephemeral = issuer.CreateApplication(uri, "localhost", issuer: root, notBefore: now.AddSeconds(-30), notAfter: now.AddDays(1));
        var pfx = ephemeral.Export(X509ContentType.Pkcs12);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet); }
        finally { pfx.AsSpan().Clear(); }
    }
}
