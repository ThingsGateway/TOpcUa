using System;
using System.Buffers.Binary;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Https;
using TOpcUa.Protocol;

using TouchSocket.Http.WebSockets;

namespace TOpcUa.Tests;

/// <summary>真实原生升级、连接准入和服务器根停机的协议及资源边界。</summary>
public sealed class WebSocketLifecycleTests
{
    /// <summary>WSS对端不完成TLS握手时，取消及释放都关闭物理连接，不留下等待升级的任务。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task StalledTlsHandshakeEndsOnCancellationOrDispose(bool dispose)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = new Uri("wss://" + listener.LocalEndpoint + "/ua");
        using var connection = new UaWebSocketConnection(UaWebSocketProfiles.UacpSubProtocol, new());
        var pending = connection.OpenAsync(endpoint, cancellation.Token);
        using var socket = await listener.AcceptTcpClientAsync(budget.Token);
        Assert.That(await socket.GetStream().ReadAsync(new byte[1], budget.Token), Is.EqualTo(1));
        Assert.That(pending.IsCompleted, Is.False);
        if (dispose) connection.Dispose();
        else cancellation.Cancel();
        if (dispose)
            Assert.That((await Assert.ThrowsAsync<UaException>(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5))))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadCommunicationError));
        else
            await Assert.CatchAsync<OperationCanceledException>(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        var remaining = new byte[512];
        while (await socket.GetStream().ReadAsync(remaining, budget.Token) != 0) { }
    }

    /// <summary>只承载本例挂起业务，业务已经进入后才允许触发服务器停止。</summary>
    private static readonly UaNodeId HoldId = new("WebSocket.Hold", 1);

    /// <summary>重复 WSS 拨号被拒绝时，已有应用身份仍可完成加密通道续期及业务读取。</summary>
    [Test]
    public async Task DuplicateWebSocketConnectPreservesTheApplicationIdentity()
    {
        await using var fixture = new WebSocketFixture(MessageSecurityMode.SignAndEncrypt);
        await fixture.StartAsync();
        var client = await fixture.ConnectAsync();
        await client.OpenSessionAsync(fixture.Token);
        var channel = client.Channel;
        var authentication = client.AuthenticationToken;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await client.ConnectWebSocketAsync(
            fixture.Endpoint.AbsoluteUri, new() { TrustedRoot = fixture.Root }, fixture.Token));
        Assert.That(client.Channel, Is.SameAs(channel));
        Assert.That(client.AuthenticationToken, Is.EqualTo(authentication));
        await client.RenewSecureChannelAsync(fixture.Token);
        Assert.That(WebSocketFixture.Value(await client.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>错误升级在 UA 业务之前拒绝，固定入口不会接受错误路径、版本、密钥、扩展或子协议。</summary>
    [TestCase("path")]
    [TestCase("version")]
    [TestCase("key")]
    [TestCase("extension")]
    [TestCase("subprotocol")]
    [TestCase("missing-subprotocol")]
    [TestCase("body")]
    public async Task InvalidUpgradePreservesTheFollowingRealSession(string invalid)
    {
        await using var fixture = new WebSocketFixture();
        await fixture.StartAsync();
        await using (var wire = new HttpsWireConnection())
        {
            await wire.ConnectAsync(fixture.Endpoint, fixture.TlsCertificate, fixture.Token);
            var target = invalid == "path" ? "/other" : fixture.Endpoint.PathAndQuery;
            var version = invalid == "version" ? "12" : "13";
            var key = invalid == "key" ? "invalid" : Convert.ToBase64String("0123456789abcdef"u8);
            var protocol = invalid == "missing-subprotocol" ? string.Empty : "Sec-WebSocket-Protocol: "
                + (invalid == "subprotocol" ? UaWebSocketProfiles.UaJsonSubProtocol : UaWebSocketProfiles.UacpSubProtocol) + "\r\n";
            var extra = invalid == "extension" ? "Sec-WebSocket-Extensions: permessage-deflate\r\n"
                : invalid == "body" ? "Content-Length: 1\r\n" : string.Empty;
            await wire.SendAsync($"GET {target} HTTP/1.1\r\nHost: {fixture.Endpoint.Authority}\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: {version}\r\nSec-WebSocket-Key: {key}\r\n{protocol}{extra}\r\n", fixture.Token);
            var response = await wire.ReadResponseAsync(fixture.Token);
            Assert.That(response.Header, Does.StartWith(invalid == "path" ? "HTTP/1.1 404 " : "HTTP/1.1 400 "));
            Assert.That(response.Body, Is.Empty);
        }
        var next = await fixture.ConnectAsync();
        await next.OpenSessionAsync(fixture.Token);
        Assert.That(WebSocketFixture.Value(await next.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>客户端校验服务器实际确认的子协议；原生 101 本身不能证明所选 UA 映射正确。</summary>
    [TestCase("missing")]
    [TestCase("different")]
    [TestCase("extension")]
    public async Task ClientRejectsAnIncorrectNativeUpgradeResponse(string invalid)
    {
        await using var fixture = new WebSocketFixture();
        await fixture.StartAsync();
        fixture.Host.Run(async (session, context) =>
        {
            if (invalid != "missing") context.Response.Headers["Sec-WebSocket-Protocol"] = invalid == "different"
                ? UaWebSocketProfiles.UaJsonSubProtocol : UaWebSocketProfiles.UacpSubProtocol;
            if (invalid == "extension") context.Response.Headers["Sec-WebSocket-Extensions"] = "permessage-deflate";
            await session.SwitchProtocolToWebSocketAsync(autoReceive: false);
        });
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await fixture.ConnectAsync()))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNotSupported));
        fixture.Host.Run((session, context) => fixture.Entry.OnHttpRequest(session, new(context)));
        var next = await fixture.ConnectAsync(); await next.OpenSessionAsync(fixture.Token);
        Assert.That(WebSocketFixture.Value(await next.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>尚未 HEL 的升级连接也占准入额度；完整回调退出后额度可以供后继真实业务复用。</summary>
    [Test]
    public async Task UpgradedIdleConnectionConsumesAndReturnsItsAdmission()
    {
        await using var fixture = new WebSocketFixture();
        await fixture.StartAsync(options: new() { MaximumConnections = 1 });
        var firstEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connections = 0;
        fixture.Host.Run(async (session, context) =>
        {
            var first = Interlocked.Increment(ref connections) == 1;
            try { await fixture.Entry.OnHttpRequest(session, new(context)); }
            finally { if (first) firstEnded.TrySetResult(); }
        });
        using (var first = await fixture.ConnectIndependentAsync())
        {
            Assert.That(await Assert.ThrowsAsync<WebSocketException>(async () => { using var rejected = await fixture.ConnectIndependentAsync(); }), Is.Not.Null);
            await first.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, fixture.Token);
        }
        await firstEnded.Task.WaitAsync(fixture.Token);
        var next = await fixture.ConnectAsync(); await next.OpenSessionAsync(fixture.Token);
        Assert.That(WebSocketFixture.Value(await next.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>空握手和半个帧头不能长期占用唯一连接；超时关闭后合法 Session 仍可完成。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task IncompleteOpeningExpiresAndReleasesCapacity(bool partialHeader)
    {
        await using var fixture = new WebSocketFixture();
        await fixture.StartAsync(options: new() { MaximumConnections = 1, OperationTimeout = 800 });
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Host.Run(async (session, context) =>
        {
            try { await fixture.Entry.OnHttpRequest(session, new(context)); }
            finally { ended.TrySetResult(); }
        });
        await using (var wire = new WebSocketWireConnection())
        {
            await wire.ConnectAsync(fixture.Endpoint, fixture.TlsCertificate, fixture.Token);
            if (partialHeader) await wire.SendRawAsync(new[] { (byte)(WebSocketWireConnection.FinalFlag | (byte)WSDataType.Binary) }, fixture.Token);
            Assert.That((await wire.ReadAsync(fixture.Token)).Opcode, Is.EqualTo(WSDataType.Close));
        }
        await ended.Task.WaitAsync(fixture.Token);
        var next = await fixture.ConnectAsync(); await next.OpenSessionAsync(fixture.Token);
        Assert.That(WebSocketFixture.Value(await next.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>累计分片超过分块预算时不能作为部分 UA 消息执行，单帧合法也不能绕过完整消息上限。</summary>
    [Test]
    public async Task AccumulatedFragmentsCannotExceedTheChunkBudget()
    {
        await using var fixture = new WebSocketFixture(); await fixture.StartAsync();
        await using (var wire = new WebSocketWireConnection())
        {
            await wire.ConnectAsync(fixture.Endpoint, fixture.TlsCertificate, fixture.Token);
            await wire.SendAsync(WSDataType.Binary, new byte[UaTcpDevice.DefaultMaximumChunkLength], fixture.Token, final: false);
            await wire.SendAsync(WSDataType.Cont, new byte[1], fixture.Token);
            var close = await wire.ReadAsync(fixture.Token);
            Assert.That(close.Opcode, Is.EqualTo(WSDataType.Close));
            Assert.That(BinaryPrimitives.ReadUInt16BigEndian(close.Payload), Is.EqualTo((ushort)WebSocketCloseStatus.MessageTooBig));
        }
        var next = await fixture.ConnectAsync(); await next.OpenSessionAsync(fixture.Token);
        Assert.That(WebSocketFixture.Value(await next.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>服务器根停止覆盖空升级连接及已进入的方法，原方法真实取消后才完成停止，另一实例继续服务。</summary>
    [Test]
    public async Task ServerStopDrainsIdleWebSocketsAndCancelsEnteredBusiness()
    {
        await using var fixture = new WebSocketFixture(); await using var other = new WebSocketFixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Server.AddressSpace.AddMethod(UaNodeIds.Server, new(HoldId, NodeClass.Method, new(1, "Hold"), default,
            method: new(Array.Empty<Argument>(), Array.Empty<Argument>(), async (_, token) =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); return new(); }
                finally { exited.TrySetResult(); }
            })));
        await fixture.StartAsync(); await other.StartAsync();
        using var idle = await fixture.ConnectIndependentAsync();
        var client = await fixture.ConnectAsync(); await client.OpenSessionAsync(fixture.Token);
        var stable = await other.ConnectAsync(); await stable.OpenSessionAsync(other.Token);
        var pending = client.CallAsync(new() { MethodsToCall = new[] { new CallMethodRequest { ObjectId = UaNodeIds.Server, MethodId = HoldId } } }, fixture.Token).AsTask();
        await entered.Task.WaitAsync(fixture.Token);
        await fixture.Server.DisposeAsync();
        Assert.That(exited.Task.IsCompletedSuccessfully, Is.True);
        Assert.That(await Assert.CatchAsync(async () => await pending), Is.Not.Null);
        var bytes = new byte[256];
        Assert.That((await idle.ReceiveAsync(bytes.AsMemory(), fixture.Token)).MessageType, Is.EqualTo(WebSocketMessageType.Close));
        Assert.That(await Assert.ThrowsAsync<WebSocketException>(async () => { using var rejected = await fixture.ConnectIndependentAsync(); }), Is.Not.Null);
        Assert.That(WebSocketFixture.Value(await stable.ReadAsync(WebSocketFixture.Read(), other.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }
}
