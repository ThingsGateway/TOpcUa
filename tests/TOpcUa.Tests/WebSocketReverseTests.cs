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

/// <summary>原生WSS反向拨号复用原UA角色、UASC、会话恢复、持续重试和精确配对。</summary>
public sealed class WebSocketReverseTests
{
    /// <summary>两种地址和三种安全模式完成反向握手及大消息；匿名Sign重建会话，其它模式恢复原认证和值。</summary>
    [TestCase(MessageSecurityMode.None, "wss")]
    [TestCase(MessageSecurityMode.None, "opc.wss")]
    [TestCase(MessageSecurityMode.Sign, "wss")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, "opc.wss")]
    public async Task ReverseWebSocketPreservesTheUaRolesAndRecoversTheSession(MessageSecurityMode mode, string scheme)
    {
        await using var fixture = new WebSocketFixture(mode); await fixture.StartAsync(scheme);
        await using var reverse = new WebSocketReverseFixture(fixture); await reverse.StartAsync(scheme);
        var first = fixture.CreateClient();
        var accepting = first.ConnectReverseAsync(reverse.Listener, fixture.Endpoint.AbsoluteUri, fixture.Server.ApplicationUri, fixture.Token).AsTask();
        await using var outgoing = await fixture.Server.ConnectReverseWebSocketAsync(reverse.Endpoint.AbsoluteUri,
            new() { TrustedRoot = fixture.Root }, cancellationToken: fixture.Token);
        await accepting;
        Assert.That(outgoing.IsConnected, Is.True);
        await first.OpenSessionAsync(fixture.Token);
        var endpoints = await first.GetEndpointsAsync(new(), fixture.Token);
        Assert.That(endpoints.Endpoints!.Single().EndpointUrl, Is.EqualTo(fixture.Endpoint.AbsoluteUri));
        Assert.That(endpoints.Endpoints!.Single().TransportProfileUri, Is.EqualTo(UaWebSocketProfiles.UacpTransport));
        Assert.That(WebSocketFixture.Value(await first.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
        Assert.That((await first.ReadAsync(WebSocketFixture.Read(WebSocketFixture.TextId), fixture.Token)).Results!.Single().Value!.Value.Value,
            Is.EqualTo(new string('中', 80000)));
        Assert.That((await first.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue { NodeId = WebSocketFixture.ValueId,
            AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(43)) } }
        }, fixture.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        using var recovery = first.CaptureSessionRecovery(); var original = first.AuthenticationToken;
        await first.DisposeAsync(); await outgoing.DisposeAsync();
        var next = fixture.CreateClient();
        var nextAccepting = next.ConnectReverseAsync(reverse.Listener, fixture.Endpoint.AbsoluteUri, fixture.Server.ApplicationUri, fixture.Token).AsTask();
        await using var nextOutgoing = await fixture.Server.ConnectReverseWebSocketAsync(reverse.Endpoint.AbsoluteUri,
            new() { TrustedRoot = fixture.Root }, cancellationToken: fixture.Token);
        await nextAccepting;
        if (mode == MessageSecurityMode.Sign)
        {
            var refused = await Assert.ThrowsAsync<UaException>(async () => await next.RecoverSessionAsync(recovery, fixture.Token));
            Assert.That(refused!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityChangeNotSupported));
            Assert.That(next.AuthenticationToken.IsNull, Is.True);
            await next.OpenSessionAsync(fixture.Token);
            Assert.That(next.AuthenticationToken, Is.Not.EqualTo(original));
        }
        else
        {
            await next.RecoverSessionAsync(recovery, fixture.Token);
            Assert.That(next.AuthenticationToken, Is.EqualTo(original));
        }
        Assert.That(WebSocketFixture.Value(await next.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(43));
    }

    /// <summary>不匹配的服务器RHE得到准确ERR，不能消耗仍在等待的正确身份；合法后继完整建立会话。</summary>
    [Test]
    public async Task WrongIdentityPreservesTheWaiterAndReportsTheOriginalUaError()
    {
        await using var fixture = new WebSocketFixture(); await fixture.StartAsync();
        await using var reverse = new WebSocketReverseFixture(fixture); await reverse.StartAsync();
        var client = fixture.CreateClient();
        var accepting = client.ConnectReverseAsync(reverse.Listener, fixture.Endpoint.AbsoluteUri, fixture.Server.ApplicationUri, fixture.Token).AsTask();
        await using var wrong = new UaServer("urn:websocket:wrong-server");
        await using var wrongEntry = await UaWebSocketEndpoint.CreateAsync(wrong, "wss://localhost:48444/unused", cancellationToken: fixture.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await wrong.ConnectReverseWebSocketAsync(reverse.Endpoint.AbsoluteUri,
            new() { TrustedRoot = fixture.Root }, cancellationToken: fixture.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTcpEndpointUrlInvalid));
        Assert.That(accepting.IsCompleted, Is.False);
        await using var outgoing = await fixture.Server.ConnectReverseWebSocketAsync(reverse.Endpoint.AbsoluteUri,
            new() { TrustedRoot = fixture.Root }, cancellationToken: fixture.Token);
        await accepting; await client.OpenSessionAsync(fixture.Token);
        Assert.That(WebSocketFixture.Value(await client.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>身份拒绝先交付完整 ERR 和 WS Close；确认、沉默或违规续传均结束连接且保留正确身份的等待者。</summary>
    [TestCase("acknowledge")]
    [TestCase("silent")]
    [TestCase("data")]
    public async Task RejectedIdentityDeliversErrorBeforeWebSocketCloseHandshake(string peer)
    {
        await using var fixture = new WebSocketFixture(); await fixture.StartAsync();
        await using var reverse = new WebSocketReverseFixture(fixture); await reverse.StartAsync();
        var client = fixture.CreateClient();
        var accepting = client.ConnectReverseAsync(reverse.Listener, fixture.Endpoint.AbsoluteUri, fixture.Server.ApplicationUri, fixture.Token).AsTask();
        await using (var wire = new WebSocketWireConnection())
        {
            await wire.ConnectAsync(reverse.Endpoint, fixture.TlsCertificate, fixture.Token);
            await wire.SendAsync(WSDataType.Binary,
                UaReverseHelloMessage.Encode("urn:websocket:wrong-server", fixture.Endpoint.AbsoluteUri), fixture.Token);
            var rejected = await wire.ReadAsync(fixture.Token);
            Assert.That(rejected.Opcode, Is.EqualTo(WSDataType.Binary));
            var header = UaTcpHeader.Read(rejected.Payload, UaTcpHeader.DefaultMaximumChunkLength);
            Assert.That(header.Type, Is.EqualTo(UaTcpMessageType.Error));
            Assert.That(header.Length, Is.EqualTo(rejected.Payload.Length));
            var reader = new UaBinaryReader(rejected.Payload.AsSpan(8));
            var error = UaTcpProtocolCodec.ReadError(ref reader);
            reader.EnsureEnd();
            Assert.That(error.StatusCode, Is.EqualTo(UaStatusCodes.BadTcpEndpointUrlInvalid));
            Assert.That(accepting.IsCompleted, Is.False);
            var closed = await wire.ReadAsync(fixture.Token);
            Assert.That(closed.Opcode, Is.EqualTo(WSDataType.Close));
            Assert.That(closed.Payload, Has.Length.EqualTo(sizeof(ushort)));
            Assert.That(BinaryPrimitives.ReadUInt16BigEndian(closed.Payload), Is.EqualTo((ushort)WebSocketCloseStatus.NormalClosure));
            if (peer == "acknowledge")
                await wire.SendAsync(WSDataType.Close, closed.Payload, fixture.Token);
            else if (peer == "data")
                await wire.SendAsync(WSDataType.Binary,
                    UaReverseHelloMessage.Encode(fixture.Server.ApplicationUri, fixture.Endpoint.AbsoluteUri), fixture.Token);
            Assert.That(await wire.ReadEndAsync(fixture.Token), Is.True);
            Assert.That(accepting.IsCompleted, Is.False);
        }
        await using var outgoing = await fixture.Server.ConnectReverseWebSocketAsync(reverse.Endpoint.AbsoluteUri,
            new() { TrustedRoot = fixture.Root }, cancellationToken: fixture.Token);
        await accepting; await client.OpenSessionAsync(fixture.Token);
        Assert.That(WebSocketFixture.Value(await client.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>持续目标通过原TimerX重建物理WSS，客户端重新接纳后恢复原Session，不周期性重放业务。</summary>
    [Test]
    public async Task PersistentWebSocketTargetReconnectsAndStopsWithItsServer()
    {
        await using var fixture = new WebSocketFixture(); await fixture.StartAsync();
        await using var reverse = new WebSocketReverseFixture(fixture); await reverse.StartAsync();
        var first = fixture.CreateClient();
        var accepting = first.ConnectReverseAsync(reverse.Listener, fixture.Endpoint.AbsoluteUri, fixture.Server.ApplicationUri, fixture.Token).AsTask();
        await using var target = fixture.Server.AddReverseWebSocketConnection(new()
        {
            ListenerUrl = reverse.Endpoint.AbsoluteUri,
            ReconnectInterval = 20,
            InitialRetryDelay = 20,
            MaximumRetryDelay = 80,
            OperationTimeout = 2000
        }, new() { TrustedRoot = fixture.Root });
        await accepting; await first.OpenSessionAsync(fixture.Token);
        using var recovery = first.CaptureSessionRecovery(); var original = first.AuthenticationToken;
        await first.DisposeAsync();
        var next = fixture.CreateClient();
        await next.ConnectReverseAsync(reverse.Listener, fixture.Endpoint.AbsoluteUri, fixture.Server.ApplicationUri, fixture.Token);
        await next.RecoverSessionAsync(recovery, fixture.Token);
        Assert.That(next.AuthenticationToken, Is.EqualTo(original));
        Assert.That(WebSocketFixture.Value(await next.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
        Assert.That(target.Status.ConnectionAttempts, Is.GreaterThanOrEqualTo(2));
        await fixture.Server.DisposeAsync();
        Assert.That(target.Status.IsStopped, Is.True);
        Assert.That(target.Status.IsConnected, Is.False);
    }

    /// <summary>取消尚未配对的等待不能吞掉下一连接；监听根释放同时关闭已交接客户端和尚未发送RHE的升级。</summary>
    [Test]
    public async Task ListenerStopDrainsBothHandedOffAndIdleConnectionsAfterCanceledWait()
    {
        await using var fixture = new WebSocketFixture(); await fixture.StartAsync();
        await using var reverse = new WebSocketReverseFixture(fixture); await reverse.StartAsync();
        var canceledClient = fixture.CreateClient();
        using (var canceled = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token))
        {
            var waiting = canceledClient.ConnectReverseAsync(reverse.Listener, fixture.Endpoint.AbsoluteUri, fixture.Server.ApplicationUri, canceled.Token).AsTask();
            await canceled.CancelAsync();
            Assert.That(await Assert.CatchAsync<OperationCanceledException>(async () => await waiting), Is.Not.Null);
        }
        var client = fixture.CreateClient();
        var accepting = client.ConnectReverseAsync(reverse.Listener, fixture.Endpoint.AbsoluteUri, fixture.Server.ApplicationUri, fixture.Token).AsTask();
        await using var outgoing = await fixture.Server.ConnectReverseWebSocketAsync(reverse.Endpoint.AbsoluteUri,
            new() { TrustedRoot = fixture.Root }, cancellationToken: fixture.Token);
        await accepting; await client.OpenSessionAsync(fixture.Token);
        await using var idle = new WebSocketWireConnection();
        await idle.ConnectAsync(reverse.Endpoint, fixture.TlsCertificate, fixture.Token);
        await reverse.Listener.DisposeAsync();
        Assert.That((await idle.ReadAsync(fixture.Token)).Opcode, Is.EqualTo(WSDataType.Close));
        Assert.That(((IClientChannel)client.Channel!).ClosedToken.IsCancellationRequested, Is.True);
        Assert.That(outgoing.IsConnected, Is.False);
        var forward = await fixture.ConnectAsync(); await forward.OpenSessionAsync(fixture.Token);
        Assert.That(WebSocketFixture.Value(await forward.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }
}
