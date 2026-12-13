using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Https;
using TOpcUa.Protocol;
using TOpcUa.Verification;

using TouchSocket.Core;

namespace TOpcUa.Tests;

/// <summary>TouchSocket专属真实网络边界：并发TLS身份、未完成正文、拒绝响应收尾和停止释放。</summary>
public sealed class HttpsTouchSocketTests
{
    /// <summary>两条不同受信叶同时建立会话并并发换连接，不能因握手交错把一条叶绑定到另一条会话。</summary>
    [Test]
    public async Task ConcurrentTlsHandshakesKeepDistinctLeavesAndRejectStolenTokens()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var pki = new CertificateFixture();
        using var certificate = Certificate(pki, SecurityHandshakeFixture.ServerUri);
        using var firstCertificate = Certificate(pki, SecurityHandshakeFixture.ClientUri);
        using var secondCertificate = Certificate(pki, SecurityHandshakeFixture.ClientUri);
        var trust = new UaCertificateValidator(new() { TrustedCertificates = new[] { firstCertificate, secondCertificate }, CheckRevocation = false });
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri)
        {
            Security = new() { ApplicationCertificate = certificate, CertificateValidator = trust }
        };
        UaHttpsEndpoint? endpoint = null;
        await using var host = new HttpsTlsHost(certificate, (_, peer, _, _) => peer == null
            || peer.GetRawCertData().AsSpan().SequenceEqual(firstCertificate.RawDataMemory.Span)
            || peer.GetRawCertData().AsSpan().SequenceEqual(secondCertificate.RawDataMemory.Span));
        host.Run((session, context) => HttpsTlsHost.HandleAsync(endpoint!, session, context));
        await host.StartAsync(budget.Token);
        var uri = new Uri(host.Address, "/ua/concurrent");
        var transport = await server.CreateHttpsTransportAsync(uri.AbsoluteUri, new() { RequireClientCertificate = true }, budget.Token);
        endpoint = new(transport);
        using var firstHttp = new HttpsTestClient(Handler(certificate, firstCertificate));
        using var secondHttp = new HttpsTestClient(Handler(certificate, secondCertificate));
        await using var first = new UaHttpsClient(uri, firstHttp, Options(certificate, firstCertificate));
        await using var second = new UaHttpsClient(uri, secondHttp, Options(certificate, secondCertificate));
        await Task.WhenAll(first.OpenSessionAsync(budget.Token).AsTask(), second.OpenSessionAsync(budget.Token).AsTask());
        Assert.That(first.AuthenticationToken.IsNull, Is.False);
        Assert.That(first.AuthenticationToken, Is.Not.EqualTo(second.AuthenticationToken));
        var read = new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.NamespaceArray, AttributeId = UaAttributeIds.Value } } };
        for (var iteration = 0; iteration < 4; iteration++)
        {
            var responses = await Task.WhenAll(first.ReadAsync(read, budget.Token).AsTask(), second.ReadAsync(read, budget.Token).AsTask());
            Assert.That(responses.All(response => response.Results!.Single().StatusCode == UaStatusCodes.Good), Is.True);
        }
        await using var stolenFirst = new UaHttpsTransport(uri, secondHttp, new() { AuthenticationToken = first.AuthenticationToken, SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256 });
        await using var stolenSecond = new UaHttpsTransport(uri, firstHttp, new() { AuthenticationToken = second.AuthenticationToken, SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256 });
        var denials = await Task.WhenAll(
            Assert.ThrowsAsync<UaException>(async () => await stolenFirst.ReadAsync(read, budget.Token)),
            Assert.ThrowsAsync<UaException>(async () => await stolenSecond.ReadAsync(read, budget.Token)));
        Assert.That(denials.Select(error => error!.StatusCode), Is.All.EqualTo(UaStatusCodes.BadCertificateInvalid));
        await Task.WhenAll(first.ReactivateSessionAsync(budget.Token).AsTask(), second.ReactivateSessionAsync(budget.Token).AsTask());
        await Task.WhenAll(first.CloseSessionAsync(budget.Token).AsTask(), second.CloseSessionAsync(budget.Token).AsTask());
    }

    /// <summary>客户端只发送头部或超限片段，宿主必须先返回真实拒绝/ServiceFault并关闭，不能等待整条上传。</summary>
    [TestCase("media", TestName = "TouchSocketHttps_RejectMediaWithoutBodyDrain")]
    [TestCase("declared", TestName = "TouchSocketHttps_RejectDeclaredLimitWithoutBodyDrain")]
    [TestCase("chunked", TestName = "TouchSocketHttps_RejectChunkedLimitWithoutBodyDrain")]
    [TestCase("policy", TestName = "TouchSocketHttps_RejectRepeatedPolicyWithoutBodyDrain")]
    public async Task RejectedUploadsCompleteTheResponseWithoutDrainingTheBody(string invalid)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var pki = new CertificateFixture();
        using var certificate = Certificate(pki, SecurityHandshakeFixture.ServerUri);
        await using var server = new UaServer();
        UaHttpsEndpoint? endpoint = null;
        await using var host = new HttpsTlsHost(certificate);
        host.Run((session, context) => HttpsTlsHost.HandleAsync(endpoint!, session, context));
        await host.StartAsync(budget.Token);
        var uri = new Uri(host.Address, "/ua/limits");
        var transport = await server.CreateHttpsTransportAsync(uri.AbsoluteUri, new()
        { MaximumPendingRequests = 1, Limits = new(1024, 1024) }, budget.Token);
        endpoint = new(transport);
        await using (var connection = new HttpsWireConnection())
        {
            await connection.ConnectAsync(uri, certificate, budget.Token);
            var headers = "POST /ua/limits HTTP/1.1\r\nHost: " + uri.Authority + "\r\nContent-Type: "
                + (invalid == "media" ? "application/json" : UaHttpsServerTransport.ContentType) + "\r\n"
                + (invalid == "chunked" ? "Transfer-Encoding: chunked\r\n" : "Content-Length: 1025\r\n")
                + (invalid == "policy" ? "OPCUA-SecurityPolicy: " + UaSecurityPolicies.None + "\r\nOPCUA-SecurityPolicy: " + UaSecurityPolicies.None + "\r\n" : "")
                + "\r\n";
            await connection.SendAsync(headers, budget.Token);
            if (invalid == "chunked") await connection.SendAsync("401\r\n" + new string('x', 1025), budget.Token);
            var response = await connection.ReadResponseAsync(budget.Token);
            Assert.That(response.Header, Does.StartWith(invalid == "media" ? "HTTP/1.1 415" : invalid == "policy" ? "HTTP/1.1 400" : "HTTP/1.1 200"));
            Assert.That(response.Header, Does.Contain("Connection: close").IgnoreCase);
            if (invalid is "declared" or "chunked")
                Assert.That(HttpsServerFixture.Decode(response.Body).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadRequestTooLarge));
            else Assert.That(response.Body, Is.Empty);
            Assert.That(await connection.Stream.ReadAsync(new byte[1], budget.Token), Is.Zero);
        }
        using var http = new HttpsTestClient(Handler(certificate));
        await using var client = new UaHttpsTransport(uri, http);
        Assert.That((await client.GetEndpointsAsync(new(), budget.Token)).Endpoints, Has.Length.EqualTo(1));
    }

    /// <summary>断连和入口停止都必须结束正在读半截正文的真实回调；随后验证准入恢复或监听端口释放。</summary>
    [TestCase(false, TestName = "TouchSocketHttps_DisconnectReleasesBodyAdmission")]
    [TestCase(true, TestName = "TouchSocketHttps_StopDrainsIncompleteUpload")]
    public async Task IncompleteUploadsReleaseAdmissionAndStopTheOwnedListener(bool stop)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var pki = new CertificateFixture();
        using var certificate = Certificate(pki, SecurityHandshakeFixture.ServerUri);
        await using var server = new UaServer();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        UaHttpsEndpoint? endpoint = null;
        await using var host = new HttpsTlsHost(certificate);
        host.Run(async (session, context) =>
        {
            entered.TrySetResult();
            try { await HttpsTlsHost.HandleAsync(endpoint!, session, context); }
            finally { exited.TrySetResult(); }
        });
        await host.StartAsync(budget.Token);
        var uri = new Uri(host.Address, "/ua/incomplete");
        var transport = await server.CreateHttpsTransportAsync(uri.AbsoluteUri, new() { MaximumPendingRequests = 1 }, budget.Token);
        endpoint = new(transport);
        await using var connection = new HttpsWireConnection();
        await connection.ConnectAsync(uri, certificate, budget.Token);
        await connection.SendAsync("POST /ua/incomplete HTTP/1.1\r\nHost: " + uri.Authority
            + "\r\nContent-Type: application/octet-stream\r\nContent-Length: 1000\r\n\r\n", budget.Token);
        await entered.Task.WaitAsync(budget.Token);
        if (stop) await transport.DisposeAsync();
        else await connection.DisposeAsync();
        await exited.Task.WaitAsync(budget.Token);
        if (stop)
        {
            var response = await connection.ReadResponseAsync(budget.Token);
            Assert.That(response.Header, Does.StartWith("HTTP/1.1 503"));
            await host.StopAsync(budget.Token);
            using var refused = new System.Net.Sockets.TcpClient();
            await Assert.ThrowsAsync<SocketException>(async () => await refused.ConnectAsync(uri.Host, uri.Port, budget.Token));
        }
        else
        {
            using var http = new HttpsTestClient(Handler(certificate));
            await using var client = new UaHttpsTransport(uri, http);
            Assert.That((await client.GetEndpointsAsync(new(), budget.Token)).Endpoints, Has.Length.EqualTo(1));
        }
    }

    /// <summary>即使误将正式插件注册到明文TouchSocket监听器，也不能凭请求头自述TLS或进入UA服务。</summary>
    [Test]
    public async Task PlainHttpCannotImpersonateTheTlsTransport()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var pki = new CertificateFixture();
        using var certificate = Certificate(pki, SecurityHandshakeFixture.ServerUri);
        await using var server = new UaServer();
        var transport = await server.CreateHttpsTransportAsync("https://127.0.0.1/ua/plain", cancellationToken: budget.Token);
        using var host = new UaHttpsService(certificate);
        await host.SetupAsync(new TouchSocketConfig().SetListenIPHosts("127.0.0.1:0")
            .ConfigurePlugins(plugins => plugins.Add(new UaHttpsEndpoint(transport))));
        await host.StartAsync(budget.Token);
        try
        {
            var address = (IPEndPoint)host.Monitors.Single().Socket.LocalEndPoint!;
            using var http = new HttpsTestClient(new SocketsHttpHandler { UseProxy = false });
            using var message = new HttpRequestMessage(HttpMethod.Post, "http://" + address + "/ua/plain")
            { Content = new ByteArrayContent(UaMessageEncoding.EncodeMessage(new GetEndpointsRequest())) };
            message.Headers.Add("X-Forwarded-Proto", "https");
            message.Content.Headers.ContentType = new(UaHttpsServerTransport.ContentType);
            using var response = await http.SendAsync(message, budget.Token);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await response.Content.ReadAsByteArrayAsync(budget.Token), Is.Empty);
        }
        finally { Assert.That((await host.StopAsync(budget.Token)).IsSuccess, Is.True); }
    }

    /// <summary>每个连接都由BCL握手选择显式客户端叶，并保留主机名校验和精确服务器信任。</summary>
    private static SocketsHttpHandler Handler(X509Certificate2 server, X509Certificate2? client = null) => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.Zero,
        SslOptions = new()
        {
            ClientCertificates = client == null ? null : new X509CertificateCollection { client },
            RemoteCertificateValidationCallback = (_, peer, _, errors) => peer != null
                && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None
                && peer.GetRawCertData().AsSpan().SequenceEqual(server.RawDataMemory.Span)
        }
    };

    /// <summary>两个客户端各自固定应用私钥和同一受信服务器身份，不能通过共享客户端选项掩盖证书串线。</summary>
    private static UaHttpsClientOptions Options(X509Certificate2 server, X509Certificate2 client) => new()
    {
        ApplicationUri = SecurityHandshakeFixture.ClientUri,
        Security = new()
        {
            ApplicationCertificate = client,
            ServerCertificate = server.RawDataMemory,
            ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
            CertificateValidator = new(new() { TrustedCertificates = new[] { server }, CheckRevocation = false })
        }
    };

    /// <summary>按实际时间签发有效叶，默认密钥容器用于Schannel，导出临时私钥字节立即清零。</summary>
    private static X509Certificate2 Certificate(CertificateFixture pki, string applicationUri)
    {
        var now = DateTimeOffset.UtcNow;
        using var ephemeral = pki.CreateApplication(applicationUri, "localhost", selfSigned: true,
            notBefore: now.AddSeconds(-30), notAfter: now.AddDays(1));
        var pfx = ephemeral.Export(X509ContentType.Pkcs12);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet); }
        finally { pfx.AsSpan().Clear(); }
    }
}
