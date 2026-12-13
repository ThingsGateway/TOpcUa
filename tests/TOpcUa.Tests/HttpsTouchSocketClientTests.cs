using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Https;
using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实TouchSocket客户端的TLS信任、连接租约、独立原始分帧及失败恢复验证。</summary>
public sealed class HttpsTouchSocketClientTests
{
    /// <summary>新建及复用连接等待响应头时，调用方取消或停池都结束请求；停池同时唤醒无取消令牌的排队者。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task HeaderCancellationReleasesNewAndReusedConnections(bool warm, bool stopPool)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var certificates = new HttpsTouchSocketClientFixture();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = 0;
        await using var peer = new HttpsScriptedPeer(certificates.Certificate, async (stream, sequence, token) =>
        {
            await HttpsScriptedPeer.ReadRequestAsync(stream, token);
            Interlocked.Increment(ref received);
            if (sequence != 1)
            {
                await HttpsScriptedPeer.WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok", token);
                return;
            }
            if (warm)
            {
                await HttpsScriptedPeer.WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok", token);
                await HttpsScriptedPeer.ReadRequestAsync(stream, token);
                Interlocked.Increment(ref received);
            }
            waiting.TrySetResult();
            Assert.That(await stream.ReadAsync(new byte[1], token), Is.Zero);
        });
        using var pool = new UaHttpsConnectionPool(peer.Endpoint, new() { TrustedRoot = certificates.Root, MaximumConnections = 1 });
        if (warm)
        {
            var response = await pool.SendAsync(peer.Endpoint, "warm"u8.ToArray(), "application/octet-stream", cancellationToken: budget.Token);
            using var body = response.Body;
            using var copy = new MemoryStream();
            await body.CopyToAsync(copy, budget.Token);
            Assert.That(copy.ToArray(), Is.EqualTo("ok"u8.ToArray()));
        }
        var pending = pool.SendAsync(peer.Endpoint, "wait"u8.ToArray(), "application/octet-stream",
            cancellationToken: stopPool ? CancellationToken.None : cancellation.Token).AsTask();
        await waiting.Task.WaitAsync(budget.Token);
        Assert.That(pending.IsCompleted, Is.False);
        var queued = stopPool ? pool.SendAsync(peer.Endpoint, "queued"u8.ToArray(), "application/octet-stream").AsTask() : null;
        if (queued != null) Assert.That(queued.IsCompleted, Is.False);
        if (stopPool) pool.Dispose();
        else cancellation.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        if (queued != null)
            await Assert.CatchAsync<OperationCanceledException>(async () => await queued.WaitAsync(TimeSpan.FromSeconds(5)));
        else
        {
            var response = await pool.SendAsync(peer.Endpoint, "next"u8.ToArray(), "application/octet-stream", cancellationToken: budget.Token);
            using var body = response.Body;
            using var copy = new MemoryStream();
            await body.CopyToAsync(copy, budget.Token);
            Assert.That(copy.ToArray(), Is.EqualTo("ok"u8.ToArray()));
        }
        Assert.That(Volatile.Read(ref received), Is.EqualTo((warm ? 2 : 1) + (stopPool ? 0 : 1)));
        Assert.That(peer.Accepted, Is.EqualTo(stopPool ? 1 : 2));
    }

    /// <summary>对端只接收ClientHello而不完成TLS握手时，取消和停池都能结束建连及排队等待。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task TlsHandshakeCancellationEndsPendingConnection(bool stopPool)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var certificates = new HttpsTouchSocketClientFixture();
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = new Uri("https://" + listener.LocalEndpoint + "/ua");
        using var pool = new UaHttpsConnectionPool(endpoint, new() { TrustedRoot = certificates.Root, MaximumConnections = 1 });
        var pending = pool.SendAsync(endpoint, "wait"u8.ToArray(), "application/octet-stream",
            cancellationToken: stopPool ? CancellationToken.None : cancellation.Token).AsTask();
        using var socket = await listener.AcceptTcpClientAsync(budget.Token);
        Assert.That(await socket.GetStream().ReadAsync(new byte[1], budget.Token), Is.EqualTo(1));
        Assert.That(pending.IsCompleted, Is.False);
        var queued = stopPool ? pool.SendAsync(endpoint, "queued"u8.ToArray(), "application/octet-stream").AsTask() : null;
        if (queued != null) Assert.That(queued.IsCompleted, Is.False);
        if (stopPool) pool.Dispose();
        else cancellation.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        var remaining = new byte[512];
        while (await socket.GetStream().ReadAsync(remaining, budget.Token) != 0) { }
        if (stopPool)
        {
            await Assert.CatchAsync<OperationCanceledException>(async () => await queued!.WaitAsync(TimeSpan.FromSeconds(5)));
            await Assert.CatchAsync<OperationCanceledException>(async () => await pool.SendAsync(endpoint,
                "next"u8.ToArray(), "application/octet-stream").AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        }
        else
        {
            var successor = pool.SendAsync(endpoint, "next"u8.ToArray(), "application/octet-stream",
                cancellationToken: budget.Token).AsTask();
            using var successorSocket = await listener.AcceptTcpClientAsync(budget.Token);
            await using var stream = new System.Net.Security.SslStream(successorSocket.GetStream());
            await stream.AuthenticateAsServerAsync(new System.Net.Security.SslServerAuthenticationOptions
            { ServerCertificate = certificates.Certificate }, budget.Token);
            var request = await HttpsScriptedPeer.ReadRequestAsync(stream, budget.Token);
            Assert.That(request.Body, Is.EqualTo("next"u8.ToArray()));
            await HttpsScriptedPeer.WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok", budget.Token);
            var response = await successor.WaitAsync(TimeSpan.FromSeconds(5));
            using var body = response.Body;
            using var copy = new MemoryStream();
            await body.CopyToAsync(copy, budget.Token);
            Assert.That(copy.ToArray(), Is.EqualTo("ok"u8.ToArray()));
        }
    }

    /// <summary>停止一个客户端只排空其请求，共享池上另一会话继续使用原连接和认证状态。</summary>
    [Test]
    public async Task DisposingOneClientPreservesAnotherSessionOnTheSharedPool()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = new HttpsTouchSocketClientFixture();
        await fixture.StartAsync(UaServiceMessageEncoding.Binary, budget.Token);
        using var pool = fixture.CreateClient();
        await using var first = new UaHttpsClient(fixture.Endpoint, pool);
        await using var second = new UaHttpsClient(fixture.Endpoint, pool);
        await first.OpenSessionAsync(budget.Token);
        await second.OpenSessionAsync(budget.Token);
        var retainedToken = second.AuthenticationToken;
        await first.DisposeAsync();
        var response = await second.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
        { NodeId = HttpsTouchSocketClientFixture.ValueId, AttributeId = UaAttributeIds.Value } }
        }, budget.Token);
        Assert.That(HttpsClientTests.Value(response), Is.EqualTo(19));
        Assert.That(second.AuthenticationToken, Is.EqualTo(retainedToken));
        lock (fixture.Connections) Assert.That(fixture.Connections, Has.Count.EqualTo(1));
    }

    /// <summary>附加头不能注入新报文或覆盖连接池拥有的分帧长度。</summary>
    [TestCase("Content-Length", "0")]
    [TestCase("X-Identity\r\nInjected", "value")]
    [TestCase("Authorization", "Bearer value\r\nContent-Length: 0")]
    public void InvalidExtraHeadersAreRejectedBeforeConnecting(string name, string value)
    {
        Assert.Throws<ArgumentException>(() =>
        {
            using var pool = new UaHttpsConnectionPool(new Uri("https://localhost/ua"), new()
            { RequestHeaders = new System.Collections.Generic.Dictionary<string, string> { [name] = value } });
        });
    }

    /// <summary>单次请求的内容类型及策略头也必须在网络发送前拒绝换行注入。</summary>
    [TestCase("application/octet-stream\r\nX-Injected: yes", null)]
    [TestCase("application/octet-stream", "urn:policy\r\nX-Injected: yes")]
    public async Task InvalidContentHeadersAreRejectedBeforeConnecting(string contentType, string? policy)
    {
        var endpoint = new Uri("https://localhost/ua");
        using var pool = new UaHttpsConnectionPool(endpoint);
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await pool.SendAsync(endpoint, ReadOnlyMemory<byte>.Empty, contentType, policy));
    }

    /// <summary>两种编码通过真实Session并发读写及重新激活，单连接连续复用且原业务值与退休令牌均准确。</summary>
    [TestCase(UaServiceMessageEncoding.Binary)]
    [TestCase(UaServiceMessageEncoding.Json)]
    public async Task NativeClientPreservesSessionsValuesAndBoundedConnectionReuse(UaServiceMessageEncoding encoding)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fixture = new HttpsTouchSocketClientFixture();
        await fixture.StartAsync(encoding, budget.Token);
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(fixture.Endpoint, http, new()
        { Transport = new() { MessageEncoding = encoding, JsonContext = encoding == UaServiceMessageEncoding.Json ? fixture.Server.AddressSpace.TextEncodingContext : null } });
        await client.OpenSessionAsync(budget.Token);
        var captured = client.CaptureSession();
        var token = client.AuthenticationToken;
        var read = new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = HttpsTouchSocketClientFixture.ValueId, AttributeId = UaAttributeIds.Value } } };
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ => await captured.ReadAsync(read, budget.Token)));
        Assert.That(responses.Select(HttpsClientTests.Value), Is.All.EqualTo(19));
        var write = await client.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue
        { NodeId = HttpsTouchSocketClientFixture.ValueId, AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(91)) } }
        }, budget.Token);
        Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        await client.ReactivateSessionAsync(budget.Token);
        Assert.That(client.AuthenticationToken, Is.EqualTo(token));
        Assert.That(HttpsClientTests.Value(await captured.ReadAsync(read, budget.Token)), Is.EqualTo(91));
        await client.CloseSessionAsync(budget.Token);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(read, budget.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSessionClosed));
        lock (fixture.Connections)
        {
            Assert.That(fixture.Connections, Has.Count.EqualTo(1));
            Assert.That(fixture.Posts, Is.GreaterThanOrEqualTo(15));
        }
    }

    /// <summary>默认平台信任、错误离线根、主机名和附加回调都不能放行错误证书；拒绝后同服务器的合法后继仍可用。</summary>
    [TestCase("platform")]
    [TestCase("root")]
    [TestCase("hostname")]
    [TestCase("callback")]
    public async Task NativeClientRejectsInvalidTrustBeforeAnyHttpAndRecovers(string invalid)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fixture = new HttpsTouchSocketClientFixture(invalid == "hostname" ? "unrelated.example.test" : "localhost");
        await fixture.StartAsync(UaServiceMessageEncoding.Binary, budget.Token);
        var now = DateTimeOffset.UtcNow;
        using var otherRoot = CertificateFixture.CreateAuthority(null, "CN=Unrelated Native Client Root", notBefore: now.AddMinutes(-1), notAfter: now.AddDays(2));
        var endpoint = invalid == "hostname" ? new UriBuilder(fixture.Endpoint) { Host = "localhost" }.Uri : fixture.Endpoint;
        using (var http = new HttpsTestClient(new HttpsPoolMessageHandler(new UaHttpsConnectionPool(endpoint, new()
        {
            TrustedRoot = invalid == "platform" ? null : invalid == "root" ? otherRoot : fixture.Root,
            ServerCertificateValidation = invalid == "callback" ? (_, _, _, _) => false : (_, _, _, _) => true
        }))))
        {
            await using var rejected = new UaHttpsTransport(endpoint, http);
            Assert.That((await Assert.ThrowsAsync<UaException>(async () => await rejected.GetEndpointsAsync(new(), budget.Token)))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        }
        Assert.That(fixture.Posts, Is.Zero);
        using var acceptedHttp = fixture.CreateClient();
        await using var accepted = new UaHttpsTransport(fixture.Endpoint, acceptedHttp);
        Assert.That((await accepted.GetEndpointsAsync(new(), budget.Token)).Endpoints!.Single().EndpointUrl, Is.EqualTo(fixture.Endpoint.AbsoluteUri));
        Assert.That(fixture.Posts, Is.EqualTo(1));
    }

    /// <summary>独立BCL对端发送分块正文；排队取消不发送请求，完整消费后同一真实连接可继续使用。</summary>
    [Test]
    public async Task ResponseLeasePreservesRawChunkFramingQueueCancellationAndReuse()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var certificates = new HttpsTouchSocketClientFixture();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = 0;
        await using var peer = new HttpsScriptedPeer(certificates.Certificate, async (stream, sequence, token) =>
        {
            Assert.That(sequence, Is.EqualTo(1));
            var first = await HttpsScriptedPeer.ReadRequestAsync(stream, token);
            Assert.That(first.Header, Does.StartWith("POST /ua/wire?tenant=raw HTTP/1.1\r\n"));
            Assert.That(first.Header, Does.Contain("Content-Type: application/octet-stream\r\n"));
            Assert.That(first.Body, Is.EqualTo("first"u8.ToArray()));
            Interlocked.Increment(ref received);
            await HttpsScriptedPeer.WriteAsync(stream, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Type: application/octet-stream\r\n\r\n2\r\nab\r\n", token);
            await release.Task.WaitAsync(token);
            foreach (var character in "3;extension=ok\r\ncde\r\n0\r\nX-Checksum: checked\r\n\r\n")
                await HttpsScriptedPeer.WriteAsync(stream, character.ToString(), token);
            var next = await HttpsScriptedPeer.ReadRequestAsync(stream, token);
            Assert.That(next.Body, Is.EqualTo("next"u8.ToArray()));
            Interlocked.Increment(ref received);
            await HttpsScriptedPeer.WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nnext", token);
        });
        using var http = new HttpsTestClient(new HttpsPoolMessageHandler(new UaHttpsConnectionPool(peer.Endpoint, new() { TrustedRoot = certificates.Root, MaximumConnections = 1 })));
        using (var firstRequest = Request(peer.Endpoint, "first"u8.ToArray()))
        using (var first = await http.SendAsync(firstRequest, HttpCompletionOption.ResponseHeadersRead, budget.Token))
        {
            using var canceled = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            using var queuedRequest = Request(peer.Endpoint, "queued"u8.ToArray());
            var queued = http.SendAsync(queuedRequest, HttpCompletionOption.ResponseHeadersRead, canceled.Token);
            Assert.That(queued.IsCompleted, Is.False);
            canceled.Cancel();
            Assert.That((await Assert.ThrowsAsync<TaskCanceledException>(async () => await queued))!.CancellationToken, Is.EqualTo(canceled.Token));
            Assert.That(Volatile.Read(ref received), Is.EqualTo(1));
            release.TrySetResult();
            Assert.That(await first.Content.ReadAsByteArrayAsync(budget.Token), Is.EqualTo("abcde"u8.ToArray()));
        }
        using var nextRequest = Request(peer.Endpoint, "next"u8.ToArray());
        using var response = await http.SendAsync(nextRequest, budget.Token);
        Assert.That(await response.Content.ReadAsByteArrayAsync(budget.Token), Is.EqualTo("next"u8.ToArray()));
        Assert.That(Volatile.Read(ref received), Is.EqualTo(2));
        Assert.That(peer.Accepted, Is.EqualTo(1));
    }

    /// <summary>未消费正文的释放、真实读取取消和整个处理器停止均销毁旧连接；不可取消的读取也必须退出并恢复池容量。</summary>
    [TestCase("dispose", true, "length")]
    [TestCase("cancel", true, "length")]
    [TestCase("shutdown", true, "length")]
    [TestCase("shutdown", false, "length")]
    [TestCase("shutdown", false, "chunked")]
    [TestCase("shutdown", false, "close")]
    public async Task IncompleteResponsesRetireConnectionsAndReleaseQueuedWork(string ending, bool cancellableRead, string framing)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var certificates = new HttpsTouchSocketClientFixture();
        var received = 0;
        await using var peer = new HttpsScriptedPeer(certificates.Certificate, async (stream, sequence, token) =>
        {
            await HttpsScriptedPeer.ReadRequestAsync(stream, token);
            Interlocked.Increment(ref received);
            if (sequence == 1)
            {
                await HttpsScriptedPeer.WriteAsync(stream, framing switch
                {
                    "chunked" => "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n1\r\nx\r\n",
                    "close" => "HTTP/1.1 200 OK\r\nConnection: close\r\n\r\nx",
                    _ => "HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\nx"
                }, token);
                var drain = new byte[1];
                Assert.That(await stream.ReadAsync(drain, token), Is.Zero);
            }
            else await HttpsScriptedPeer.WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nnext", token);
        });
        using var handler = new HttpsPoolMessageHandler(new UaHttpsConnectionPool(peer.Endpoint, new() { TrustedRoot = certificates.Root, MaximumConnections = 1 }));
        using var http = new HttpsTestClient(handler);
        using var firstRequest = Request(peer.Endpoint, "first"u8.ToArray());
        using var first = await http.SendAsync(firstRequest, HttpCompletionOption.ResponseHeadersRead, budget.Token);
        var body = await first.Content.ReadAsStreamAsync(budget.Token);
        var bytes = new byte[1];
        Assert.That(await body.ReadAsync(bytes, budget.Token), Is.EqualTo(1));
        Assert.That(bytes, Is.EqualTo("x"u8.ToArray()));
        using var nextRequest = Request(peer.Endpoint, "next"u8.ToArray());
        var queued = http.SendAsync(nextRequest, HttpCompletionOption.ResponseHeadersRead, budget.Token);
        Assert.That(queued.IsCompleted, Is.False);
        if (ending == "dispose") first.Dispose();
        else
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            var reading = body.ReadAsync(bytes, cancellableRead ? cancellation.Token : CancellationToken.None).AsTask();
            Assert.That(reading.IsCompleted, Is.False);
            if (ending == "cancel") cancellation.Cancel();
            else handler.Dispose();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await reading.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        if (ending == "shutdown")
        {
            await Assert.CatchAsync<OperationCanceledException>(async () => await queued);
            using var successor = new HttpsTestClient(new HttpsPoolMessageHandler(new UaHttpsConnectionPool(peer.Endpoint, new() { TrustedRoot = certificates.Root })));
            using var successorRequest = Request(peer.Endpoint, "next"u8.ToArray());
            using var response = await successor.SendAsync(successorRequest, budget.Token);
            Assert.That(await response.Content.ReadAsByteArrayAsync(budget.Token), Is.EqualTo("next"u8.ToArray()));
        }
        else
        {
            using var response = await queued;
            Assert.That(await response.Content.ReadAsByteArrayAsync(budget.Token), Is.EqualTo("next"u8.ToArray()));
        }
        Assert.That(Volatile.Read(ref received), Is.EqualTo(2));
        Assert.That(peer.Accepted, Is.EqualTo(2));
    }

    /// <summary>独立原始307响应必须原样返回，后继请求仍只能访问完整固定端点，不能把UA身份转发到Location。</summary>
    [Test]
    public async Task RedirectAndDifferentTargetsNeverSendAnAutomaticSecondRequest()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var certificates = new HttpsTouchSocketClientFixture();
        var received = 0;
        await using var peer = new HttpsScriptedPeer(certificates.Certificate, async (stream, sequence, token) =>
        {
            var request = await HttpsScriptedPeer.ReadRequestAsync(stream, token);
            Assert.That(request.Body, Is.EqualTo("proof"u8.ToArray()));
            Interlocked.Increment(ref received);
            await HttpsScriptedPeer.WriteAsync(stream, sequence == 1
                ? "HTTP/1.1 307 Temporary Redirect\r\nLocation: /stolen\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                : "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok", token);
        });
        using var http = new HttpsTestClient(new HttpsPoolMessageHandler(new UaHttpsConnectionPool(peer.Endpoint, new() { TrustedRoot = certificates.Root })));
        using (var request = Request(peer.Endpoint, "proof"u8.ToArray()))
        using (var response = await http.SendAsync(request, budget.Token))
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.TemporaryRedirect));
        using var wrong = Request(new(peer.Endpoint, "/stolen"), "proof"u8.ToArray());
        await Assert.ThrowsAsync<HttpRequestException>(async () => await http.SendAsync(wrong, budget.Token));
        Assert.That(Volatile.Read(ref received), Is.EqualTo(1));
        using var correct = Request(peer.Endpoint, "proof"u8.ToArray());
        using var successor = await http.SendAsync(correct, budget.Token);
        Assert.That(await successor.Content.ReadAsStringAsync(budget.Token), Is.EqualTo("ok"));
        Assert.That(Volatile.Read(ref received), Is.EqualTo(2));
    }

    /// <summary>独立对端的重复分帧、超限或截断头不能被解析器覆盖后接受，失败不重发而合法后继恢复连接池。</summary>
    [TestCase("length")]
    [TestCase("encoding")]
    [TestCase("media")]
    [TestCase("framing")]
    [TestCase("over-limit")]
    [TestCase("incomplete")]
    [TestCase("negative-length")]
    [TestCase("length-overflow")]
    [TestCase("transfer-list")]
    [TestCase("http2")]
    [TestCase("request-line")]
    [TestCase("short-status")]
    [TestCase("long-status")]
    [TestCase("status-control")]
    [TestCase("reason-control")]
    public async Task AmbiguousOrOversizedRawResponseHeadersFailWithoutReplayAndRecover(string invalid)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var certificates = new HttpsTouchSocketClientFixture();
        var received = 0;
        await using var peer = new HttpsScriptedPeer(certificates.Certificate, async (stream, sequence, token) =>
        {
            await HttpsScriptedPeer.ReadRequestAsync(stream, token);
            Interlocked.Increment(ref received);
            var wire = sequence != 1 ? "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok" : invalid switch
            {
                "length" => "HTTP/1.1 200 OK\r\nContent-Length: 2\r\ncontent-length: 2\r\n\r\nok",
                "encoding" => "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\ntransfer-encoding: chunked\r\n\r\n0\r\n\r\n",
                "media" => "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Type: application/octet-stream\r\nContent-Length: 2\r\n\r\nok",
                "framing" => "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n",
                "negative-length" => "HTTP/1.1 200 OK\r\nContent-Length: -1\r\n\r\n",
                "length-overflow" => "HTTP/1.1 200 OK\r\nContent-Length: 9223372036854775808\r\n\r\n",
                "transfer-list" => "HTTP/1.1 200 OK\r\nTransfer-Encoding: gzip, chunked\r\n\r\n0\r\n\r\n",
                "http2" => "HTTP/2.0 200 OK\r\nContent-Length: 2\r\n\r\nok",
                "request-line" => "POST /ua HTTP/1.1\r\nContent-Length: 2\r\n\r\nok",
                "short-status" => "HTTP/1.1 20 OK\r\nContent-Length: 2\r\n\r\nok",
                "long-status" => "HTTP/1.1 2000 OK\r\nContent-Length: 2\r\n\r\nok",
                "status-control" => "HTTP/1.1 2\t0 OK\r\nContent-Length: 2\r\n\r\nok",
                "reason-control" => "HTTP/1.1 200 O\0K\r\nContent-Length: 2\r\n\r\nok",
                "over-limit" => "HTTP/1.1 200 OK\r\nX-Padding: " + new string('a', 16 * 1024),
                _ => "HTTP/1.1 200 OK\r\nContent-Length: 2"
            };
            await HttpsScriptedPeer.WriteAsync(stream, wire, token);
        });
        using var http = new HttpsTestClient(new HttpsPoolMessageHandler(new UaHttpsConnectionPool(peer.Endpoint, new() { TrustedRoot = certificates.Root, MaximumConnections = 1 })));
        using var bad = Request(peer.Endpoint, "first"u8.ToArray());
        await Assert.ThrowsAsync<HttpRequestException>(async () => await http.SendAsync(bad, budget.Token));
        Assert.That(Volatile.Read(ref received), Is.EqualTo(1));
        using var good = Request(peer.Endpoint, "next"u8.ToArray());
        using var successor = await http.SendAsync(good, budget.Token);
        Assert.That(await successor.Content.ReadAsStringAsync(budget.Token), Is.EqualTo("ok"));
        Assert.That(Volatile.Read(ref received), Is.EqualTo(2));
    }

    /// <summary>缺少长度和分块头时以真实TLS关闭界定正文，不能返回假空值或把剩余正文当成后继响应。</summary>
    [TestCase("1.0", "close")]
    [TestCase("1.1", "close")]
    [TestCase("1.1", "keep-alive")]
    public async Task CloseDelimitedResponsesReadUntilRealEofAndNeverReuseTheConnection(string version, string connection)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var certificates = new HttpsTouchSocketClientFixture();
        var received = 0;
        await using var peer = new HttpsScriptedPeer(certificates.Certificate, async (stream, sequence, token) =>
        {
            await HttpsScriptedPeer.ReadRequestAsync(stream, token);
            Interlocked.Increment(ref received);
            await HttpsScriptedPeer.WriteAsync(stream, sequence == 1
                ? "HTTP/" + version + " 200 OK\r\nConnection: " + connection + "\r\n\r\nclose-delimited"
                : "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok", token);
        });
        using var http = new HttpsTestClient(new HttpsPoolMessageHandler(new UaHttpsConnectionPool(peer.Endpoint, new() { TrustedRoot = certificates.Root, MaximumConnections = 1 })));
        using (var first = Request(peer.Endpoint, "first"u8.ToArray()))
        using (var response = await http.SendAsync(first, budget.Token))
        {
            Assert.That(response.Version, Is.EqualTo(Version.Parse(version)));
            Assert.That(await response.Content.ReadAsStringAsync(budget.Token), Is.EqualTo("close-delimited"));
        }
        using var next = Request(peer.Endpoint, "next"u8.ToArray());
        using var successor = await http.SendAsync(next, budget.Token);
        Assert.That(await successor.Content.ReadAsStringAsync(budget.Token), Is.EqualTo("ok"));
        Assert.That(Volatile.Read(ref received), Is.EqualTo(2));
        Assert.That(peer.Accepted, Is.EqualTo(2));
    }

    /// <summary>关闭界定正文必须持续等到真实EOF，分段到达、空正文及取消均不能被原生零长度状态提前结束。</summary>
    [TestCase("fragmented")]
    [TestCase("empty")]
    [TestCase("cancel")]
    public async Task CloseDelimitedBodiesWaitForEofAndCancellationReleasesTheLease(string ending)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var certificates = new HttpsTouchSocketClientFixture();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var peer = new HttpsScriptedPeer(certificates.Certificate, async (stream, sequence, token) =>
        {
            await HttpsScriptedPeer.ReadRequestAsync(stream, token);
            if (sequence == 1)
            {
                await HttpsScriptedPeer.WriteAsync(stream, "HTTP/1.1 200 OK\r\n\r\n" + (ending == "empty" ? "" : "abc"), token);
                await release.Task.WaitAsync(token);
                if (ending == "fragmented") await HttpsScriptedPeer.WriteAsync(stream, "tail", token);
                else if (ending == "cancel") Assert.That(await stream.ReadAsync(new byte[1], token), Is.Zero);
            }
            else await HttpsScriptedPeer.WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok", token);
        });
        using var http = new HttpsTestClient(new HttpsPoolMessageHandler(new UaHttpsConnectionPool(peer.Endpoint, new() { TrustedRoot = certificates.Root, MaximumConnections = 1 })));
        using (var request = Request(peer.Endpoint, "first"u8.ToArray()))
        using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token))
        {
            using var body = await response.Content.ReadAsStreamAsync(budget.Token);
            if (ending != "empty")
            {
                var prefix = new byte[3];
                await body.ReadExactlyAsync(prefix, budget.Token);
                Assert.That(prefix, Is.EqualTo("abc"u8.ToArray()));
            }
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            using var remaining = new MemoryStream();
            var pending = body.CopyToAsync(remaining, cancellation.Token);
            Assert.That(pending.IsCompleted, Is.False);
            if (ending == "cancel")
            {
                cancellation.Cancel();
                await Assert.CatchAsync<OperationCanceledException>(async () => await pending);
            }
            release.TrySetResult();
            if (ending != "cancel")
            {
                await pending;
                Assert.That(remaining.ToArray(), Is.EqualTo(ending == "empty" ? Array.Empty<byte>() : "tail"u8.ToArray()));
            }
        }
        using var next = Request(peer.Endpoint, "next"u8.ToArray());
        using var successor = await http.SendAsync(next, budget.Token);
        Assert.That(await successor.Content.ReadAsStringAsync(budget.Token), Is.EqualTo("ok"));
        Assert.That(peer.Accepted, Is.EqualTo(2));
    }

    /// <summary>100及103不结束一次交换或重发正文，八个信息响应边界合法；升级、错误分帧、超量及无最终响应均失败并恢复。</summary>
    [TestCase("continue", true)]
    [TestCase("hints", true)]
    [TestCase("boundary", true)]
    [TestCase("upgrade", false)]
    [TestCase("framed", false)]
    [TestCase("limit", false)]
    [TestCase("incomplete", false)]
    public async Task InformationalResponsesDoNotReplayRequestsOrReplaceTheFinalResponse(string scenario, bool accepted)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var certificates = new HttpsTouchSocketClientFixture();
        var sent = 0;
        await using var peer = new HttpsScriptedPeer(certificates.Certificate, async (stream, sequence, token) =>
        {
            var wire = await HttpsScriptedPeer.ReadRequestAsync(stream, token);
            Assert.That(wire.Body, Is.EqualTo(sequence == 1 ? "first"u8.ToArray() : "next"u8.ToArray()));
            Interlocked.Increment(ref sent);
            if (sequence == 1)
            {
                var header = scenario switch
                {
                    "continue" or "incomplete" => "HTTP/1.1 100 Continue\r\n\r\n",
                    "upgrade" => "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n\r\n",
                    "framed" => "HTTP/1.1 100 Continue\r\nContent-Length: 0\r\n\r\n",
                    _ => "HTTP/1.1 103 Early Hints\r\nLink: </ignored>\r\n\r\n"
                };
                var count = scenario == "boundary" ? 8 : scenario == "limit" ? 9 : 1;
                for (var index = 0; index < count; index++) await HttpsScriptedPeer.WriteAsync(stream, header, token);
                if (!accepted) return;
            }
            await HttpsScriptedPeer.WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok", token);
        });
        using var http = new HttpsTestClient(new HttpsPoolMessageHandler(new UaHttpsConnectionPool(peer.Endpoint, new() { TrustedRoot = certificates.Root, MaximumConnections = 1 })));
        using (var first = Request(peer.Endpoint, "first"u8.ToArray()))
        {
            if (accepted)
            {
                using var response = await http.SendAsync(first, budget.Token);
                Assert.That((int)response.StatusCode, Is.EqualTo(200));
                Assert.That(await response.Content.ReadAsStringAsync(budget.Token), Is.EqualTo("ok"));
            }
            else await Assert.ThrowsAsync<HttpRequestException>(async () => await http.SendAsync(first, budget.Token));
        }
        Assert.That(Volatile.Read(ref sent), Is.EqualTo(1));
        using var next = Request(peer.Endpoint, "next"u8.ToArray());
        using var successor = await http.SendAsync(next, budget.Token);
        Assert.That(await successor.Content.ReadAsStringAsync(budget.Token), Is.EqualTo("ok"));
        Assert.That(Volatile.Read(ref sent), Is.EqualTo(2));
        Assert.That(peer.Accepted, Is.EqualTo(2));
    }

    /// <summary>HTTP/1.0响应保持准确版本与正文，即使声明保活也关闭连接，后继不能复用旧版分帧状态。</summary>
    [Test]
    public async Task OldHttpResponsePreservesItsVersionAndRetiresTheConnection()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var certificates = new HttpsTouchSocketClientFixture();
        var received = 0;
        await using var peer = new HttpsScriptedPeer(certificates.Certificate, async (stream, sequence, token) =>
        {
            await HttpsScriptedPeer.ReadRequestAsync(stream, token);
            Interlocked.Increment(ref received);
            await HttpsScriptedPeer.WriteAsync(stream, (sequence == 1 ? "HTTP/1.0" : "HTTP/1.1")
                + " 200 OK\r\nContent-Length: 2\r\nConnection: keep-alive\r\n\r\nok", token);
        });
        using var http = new HttpsTestClient(new HttpsPoolMessageHandler(new UaHttpsConnectionPool(peer.Endpoint, new() { TrustedRoot = certificates.Root, MaximumConnections = 1 })));
        using (var first = Request(peer.Endpoint, "first"u8.ToArray()))
        using (var response = await http.SendAsync(first, budget.Token))
        {
            Assert.That(response.Version, Is.EqualTo(HttpVersion.Version10));
            Assert.That(await response.Content.ReadAsStringAsync(budget.Token), Is.EqualTo("ok"));
        }
        using var next = Request(peer.Endpoint, "next"u8.ToArray());
        using var successor = await http.SendAsync(next, budget.Token);
        Assert.That(successor.Version, Is.EqualTo(HttpVersion.Version11));
        Assert.That(await successor.Content.ReadAsStringAsync(budget.Token), Is.EqualTo("ok"));
        Assert.That(Volatile.Read(ref received), Is.EqualTo(2));
        Assert.That(peer.Accepted, Is.EqualTo(2));
    }

    /// <summary>完整UA正文也必须具有完整HTTP分块结尾，坏CRLF、尾部身份注入、超长元数据及整数溢出均关闭旧连接。</summary>
    [TestCase("delimiter")]
    [TestCase("final-delimiter")]
    [TestCase("trailer")]
    [TestCase("overflow")]
    [TestCase("line-limit")]
    [TestCase("truncated")]
    public async Task MalformedChunkResponsesCannotBecomeSuccessfulMessagesOrPoisonSuccessors(string invalid)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var certificates = new HttpsTouchSocketClientFixture();
        var received = 0;
        await using var peer = new HttpsScriptedPeer(certificates.Certificate, async (stream, sequence, token) =>
        {
            await HttpsScriptedPeer.ReadRequestAsync(stream, token);
            Interlocked.Increment(ref received);
            if (sequence != 1)
            { await HttpsScriptedPeer.WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok", token); return; }
            var chunks = invalid switch
            {
                "delimiter" => "2\r\nokXX0\r\n\r\n",
                "final-delimiter" => "2\r\nok\r\n0\r\nXX\r\n",
                "trailer" => "2\r\nok\r\n0\r\nContent-Length: 2\r\n\r\n",
                "overflow" => "8000000000000000\r\n",
                "line-limit" => new string('a', 1024),
                _ => "2\r\nok\r\n0\r\n"
            };
            await HttpsScriptedPeer.WriteAsync(stream, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n" + chunks, token);
        });
        using var http = new HttpsTestClient(new HttpsPoolMessageHandler(new UaHttpsConnectionPool(peer.Endpoint, new() { TrustedRoot = certificates.Root, MaximumConnections = 1 })));
        using var bad = Request(peer.Endpoint, "first"u8.ToArray());
        using (var response = await http.SendAsync(bad, HttpCompletionOption.ResponseHeadersRead, budget.Token))
        {
            var stream = await response.Content.ReadAsStreamAsync(budget.Token);
            await Assert.CatchAsync<IOException>(async () => await stream.CopyToAsync(Stream.Null, budget.Token));
        }
        Assert.That(Volatile.Read(ref received), Is.EqualTo(1));
        using var good = Request(peer.Endpoint, "next"u8.ToArray());
        using var successor = await http.SendAsync(good, budget.Token);
        Assert.That(await successor.Content.ReadAsStringAsync(budget.Token), Is.EqualTo("ok"));
        Assert.That(Volatile.Read(ref received), Is.EqualTo(2));
    }

    /// <summary>为消息处理器边界提供独占且明确长度的请求，不经过UA业务编码掩盖HTTP分帧问题。</summary>
    private static HttpRequestMessage Request(Uri endpoint, byte[] bytes)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new("application/octet-stream");
        return request;
    }
}
