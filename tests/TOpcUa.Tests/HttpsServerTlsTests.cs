using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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

/// <summary>由真实TouchSocket处理TLS、HTTP分块和连接重建，UA状态仍来自正式服务器与源生成服务管线。</summary>
public sealed class HttpsServerTlsTests
{
    /// <summary>每个HTTP请求使用新TLS连接，Session仍连续可用；发现同时覆盖声明长度与HTTP分块上传。</summary>
    [TestCase(false, TestName = "HttpsServerTls_DeclaredRequestsAcrossConnections")]
    [TestCase(true, TestName = "HttpsServerTls_ChunkedRequestAcrossConnections")]
    public async Task RealHttpsSessionSurvivesNewTlsConnections(bool chunked)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var fixture = new CertificateFixture();
        using var certificate = CreateCertificate(fixture);
        await using var server = new UaServer();
        var connections = new HashSet<string>(StringComparer.Ordinal);
        UaHttpsEndpoint? endpoint = null;
        await using var app = new HttpsTlsHost(certificate);
        app.Run(async (session, context) =>
        {
            lock (connections) connections.Add(session.Id);
            var handler = Volatile.Read(ref endpoint);
            Assert.That(handler, Is.Not.Null);
            await HttpsTlsHost.HandleAsync(handler!, session, context);
        });
        await app.StartAsync(budget.Token);
        try
        {
            var uri = new Uri(app.Address, "/ua/binary?tenant=tls");
            var transport = await server.CreateHttpsTransportAsync(uri.AbsoluteUri, cancellationToken: budget.Token);
            Volatile.Write(ref endpoint, new UaHttpsEndpoint(transport));
            using var sockets = CreateHandler(certificate);
            using var http = new HttpsTestClient(sockets) { Timeout = Timeout.InfiniteTimeSpan };
            var discovery = new GetEndpointsRequest { RequestHeader = new() { RequestHandle = 31 } };
            var bytes = UaMessageEncoding.EncodeMessage(discovery);
            using var input = new HttpsBinaryStream(bytes, 17);
            using HttpContent content = chunked ? new StreamContent(input) : new ByteArrayContent(bytes);
            content.Headers.ContentType = new(UaHttpsServerTransport.ContentType);
            using var response = await http.PostAsync(uri, content, budget.Token);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            var discovered = (GetEndpointsResponse)HttpsServerFixture.Decode(await response.Content.ReadAsByteArrayAsync(budget.Token));
            Assert.That(discovered.ResponseHeader.RequestHandle, Is.EqualTo(31));
            Assert.That(discovered.Endpoints!.Single().EndpointUrl, Is.EqualTo(uri.AbsoluteUri));
            await using var client = new UaHttpsTransport(uri, http);
            var created = await client.CreateSessionAsync(new CreateSessionRequest(), budget.Token);
            await client.ActivateSessionAsync(new ActivateSessionRequest
            {
                RequestHeader = new() { AuthenticationToken = created.AuthenticationToken },
                UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" })
            }, budget.Token);
            var read = await client.ReadAsync(new ReadRequest
            {
                RequestHeader = new() { AuthenticationToken = created.AuthenticationToken },
                NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.NamespaceArray, AttributeId = UaAttributeIds.Value } }
            }, budget.Token);
            Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(read.Results!.Single().Value!.Value.Type, Is.EqualTo(UaBuiltInType.String));
            await client.CloseSessionAsync(new CloseSessionRequest { RequestHeader = new() { AuthenticationToken = created.AuthenticationToken } }, budget.Token);
            lock (connections) Assert.That(connections.Count, Is.GreaterThanOrEqualTo(4));
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StopAsync(cleanup.Token);
        }
    }

    /// <summary>拒绝真实TLS证书时零HTTP业务请求进入UA；合法后继验证同一服务器仍可用。</summary>
    [Test]
    public async Task CertificateRejectionNeverEntersTheServicePipeline()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var fixture = new CertificateFixture();
        using var certificate = CreateCertificate(fixture);
        await using var server = new UaServer();
        var posts = 0;
        UaHttpsEndpoint? endpoint = null;
        await using var app = new HttpsTlsHost(certificate);
        app.Run(async (session, context) => { Interlocked.Increment(ref posts); await HttpsTlsHost.HandleAsync(endpoint!, session, context); });
        await app.StartAsync(budget.Token);
        try
        {
            var uri = new Uri(app.Address, "/ua/binary");
            var transport = await server.CreateHttpsTransportAsync(uri.AbsoluteUri, cancellationToken: budget.Token);
            endpoint = new(transport);
            using var rejectedHandler = new SocketsHttpHandler { UseProxy = false, SslOptions = new() { RemoteCertificateValidationCallback = (_, _, _, _) => false } };
            using var rejectedHttp = new HttpsTestClient(rejectedHandler);
            await using var rejectedClient = new UaHttpsTransport(uri, rejectedHttp);
            var rejected = await Assert.ThrowsAsync<UaException>(async () => await rejectedClient.GetEndpointsAsync(new GetEndpointsRequest(), budget.Token));
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
            Assert.That(Volatile.Read(ref posts), Is.Zero);
            using var acceptedHandler = CreateHandler(certificate);
            using var acceptedHttp = new HttpsTestClient(acceptedHandler);
            await using var acceptedClient = new UaHttpsTransport(uri, acceptedHttp);
            Assert.That((await acceptedClient.GetEndpointsAsync(new GetEndpointsRequest(), budget.Token)).Endpoints, Has.Length.EqualTo(1));
            Assert.That(Volatile.Read(ref posts), Is.EqualTo(1));
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StopAsync(cleanup.Token);
        }
    }

    /// <summary>只在本例显式信任精确叶证书，BCL仍校验主机名；每次请求强制新连接以证明逻辑Session归属。</summary>
    private static SocketsHttpHandler CreateHandler(X509Certificate2 certificate) => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.Zero,
        SslOptions = new()
        {
            RemoteCertificateValidationCallback = (_, supplied, _, errors) => supplied != null
            && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None
            && supplied.GetRawCertData().AsSpan().SequenceEqual(certificate.RawDataMemory.Span)
        }
    };

    /// <summary>默认密钥容器随证书释放，不依赖Schannel不支持的临时私钥，也不安装机器证书绑定。</summary>
    private static X509Certificate2 CreateCertificate(CertificateFixture fixture)
    {
        var now = DateTimeOffset.UtcNow;
        using var ephemeral = fixture.CreateApplication(selfSigned: true, notBefore: now.AddMinutes(-1), notAfter: now.AddDays(1));
        var pfx = ephemeral.Export(X509ContentType.Pkcs12);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet); }
        finally { pfx.AsSpan().Clear(); }
    }
}
