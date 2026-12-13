using System;
using System.Collections.Generic;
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

/// <summary>真实TouchSocket TLS上以Compact JSON验证三种用户，独立TLS根和换连接不能替代UA原会话身份。</summary>
public sealed class HttpsJsonTlsTests
{
    /// <summary>错误TLS根零HTTP、零用户账户；正确宿主经过真实JSON媒体和新TLS连接保持原Token完成读写及关闭。</summary>
    [TestCase(UserTokenType.Anonymous)]
    [TestCase(UserTokenType.UserName)]
    [TestCase(UserTokenType.Certificate)]
    public async Task RealJsonTlsPreservesTrustOriginalSessionsAndAllUserIdentities(UserTokenType identity)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        await using var fixture = new HttpsCertificateUserFixture();
        var now = DateTimeOffset.UtcNow;
        using var root = CertificateFixture.CreateAuthority(null, "CN=HTTPS JSON TLS Root", notBefore: now.AddMinutes(-1), notAfter: now.AddDays(2));
        using var unrelated = CertificateFixture.CreateAuthority(null, "CN=Unrelated HTTPS JSON TLS Root", notBefore: now.AddMinutes(-1), notAfter: now.AddDays(2));
        using var issuer = new CertificateFixture();
        using var ephemeral = issuer.CreateApplication("urn:https:json:tls", "localhost", issuer: root,
            notBefore: now.AddSeconds(-30), notAfter: now.AddDays(1));
        var pfx = ephemeral.Export(X509ContentType.Pkcs12);
        using var tlsServer = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet);
        pfx.AsSpan().Clear();
        UaHttpsEndpoint? endpoint = null;
        var requests = 0;
        var connections = new HashSet<string>(StringComparer.Ordinal);
        await using var app = new HttpsTlsHost(tlsServer);
        app.Run(async (session, context) =>
        {
            Interlocked.Increment(ref requests);
            lock (connections) connections.Add(session.Id);
            Assert.That(context.Request.ContentType.ToString(), Is.EqualTo("application/opcua+uajson"));
            Assert.That(session.TlsClientCertificate.IsEmpty, Is.True);
            await HttpsTlsHost.HandleAsync(endpoint!, session, context);
        });
        await app.StartAsync(budget.Token);
        try
        {
            var uri = new Uri(app.Address, "/ua/json?tenant=real-tls");
            endpoint = new(await fixture.Server.Server.CreateHttpsTransportAsync(uri.AbsoluteUri,
                new() { MessageEncoding = UaServiceMessageEncoding.Json, UserCertificateSecurityPolicyUri = fixture.Policy.Uri }, budget.Token));
            var certificateOptions = fixture.Options();
            var options = certificateOptions with
            {
                Transport = certificateOptions.Transport with
                {
                    MessageEncoding = UaServiceMessageEncoding.Json,
                    JsonContext = fixture.Server.Server.AddressSpace.TextEncodingContext
                },
                CertificateIdentity = identity == UserTokenType.Certificate ? certificateOptions.CertificateIdentity : null,
                CertificateUserSecurity = identity == UserTokenType.Certificate ? certificateOptions.CertificateUserSecurity : null,
                UserIdentity = identity == UserTokenType.UserName ? new() { UserName = "operator", PasswordUtf8 = "password"u8.ToArray() } : null
            };
            using (var wrongHttp = new HttpsTestClient(Handler(unrelated)))
            {
                await using var wrong = new UaHttpsClient(uri, wrongHttp, options);
                Assert.That((await Assert.ThrowsAsync<UaException>(async () => await wrong.OpenSessionAsync(budget.Token)))!.StatusCode,
                    Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
                Assert.That(requests, Is.Zero); Assert.That(fixture.UserCalls, Is.Zero); Assert.That(wrong.AuthenticationToken.IsNull, Is.True);
            }
            using var http = new HttpsTestClient(Handler(root)) { Timeout = Timeout.InfiniteTimeSpan };
            await using var client = new UaHttpsClient(uri, http, options);
            await client.OpenSessionAsync(budget.Token);
            var original = client.AuthenticationToken; var session = client.SessionId; var captured = client.CaptureSession();
            await Task.WhenAll(client.ReactivateSessionAsync(budget.Token).AsTask(), client.ReactivateSessionAsync(budget.Token).AsTask());
            Assert.That(client.AuthenticationToken, Is.EqualTo(original)); Assert.That(client.SessionId, Is.EqualTo(session));
            Assert.That((await captured.WriteAsync(new()
            {
                NodesToWrite = new[] { new WriteValue { NodeId = HttpsServerFixture.ValueId,
                AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(87)) } }
            }, budget.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            Assert.That(HttpsClientTests.Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), budget.Token)), Is.EqualTo(87));
            await client.CloseSessionAsync(budget.Token);
            Assert.That((await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(HttpsServerFixture.ReadValue(), budget.Token)))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSessionClosed));
            Assert.That(fixture.UserCalls, Is.EqualTo(identity == UserTokenType.Certificate ? 3 : 0));
            lock (connections) Assert.That(connections.Count, Is.EqualTo(requests));
            Assert.That(requests, Is.GreaterThanOrEqualTo(8));
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StopAsync(cleanup.Token);
        }
    }

    /// <summary>离线根仅影响本处理器，BCL保留主机/用途/链校验且每次请求强制新TLS连接。</summary>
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
