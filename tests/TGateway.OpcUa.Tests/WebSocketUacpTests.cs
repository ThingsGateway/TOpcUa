using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Https;
using TGateway.OpcUa.Protocol;

using TouchSocket.Http.WebSockets;

namespace TGateway.OpcUa.Tests;

/// <summary>真实 TouchSocket WSS UACP 的会话、分块、续期与独立协议边界验收。</summary>
public sealed class WebSocketUacpTests
{
    /// <summary>三种安全模式与两种地址映射共用原生成服务，发现不能返回 TCP profile，续期保持真实会话。</summary>
    [TestCase(MessageSecurityMode.None, "wss", UaSecurityPolicies.Basic256Sha256)]
    [TestCase(MessageSecurityMode.None, "opc.wss", UaSecurityPolicies.Basic256Sha256)]
    [TestCase(MessageSecurityMode.Sign, "wss", UaSecurityPolicies.Basic256Sha256)]
    [TestCase(MessageSecurityMode.SignAndEncrypt, "wss", UaSecurityPolicies.Basic256Sha256)]
    [TestCase(MessageSecurityMode.SignAndEncrypt, "wss", UaSecurityPolicies.Aes128_Sha256_RsaOaep)]
    [TestCase(MessageSecurityMode.SignAndEncrypt, "opc.wss", UaSecurityPolicies.Aes256_Sha256_RsaPss)]
    public async Task NativeWebSocketPreservesSessionsProfilesValuesAndRenewal(MessageSecurityMode mode, string scheme, string policy)
    {
        await using var fixture = new WebSocketFixture(mode, policy);
        await fixture.StartAsync(scheme);
        var client = await fixture.ConnectAsync();
        var channel = (IClientChannel)client.Channel!;
        Assert.That(channel.Online, Is.True);
        Assert.That(channel.ClosedToken.IsCancellationRequested, Is.False);
        var endpoints = await client.GetEndpointsAsync(new() { ProfileUris = new[] { UaWebSocketProfiles.UacpTransport } }, fixture.Token);
        Assert.That(endpoints.Endpoints!.Single().EndpointUrl, Is.EqualTo(fixture.Endpoint.AbsoluteUri));
        Assert.That(endpoints.Endpoints!.Single().TransportProfileUri, Is.EqualTo(UaWebSocketProfiles.UacpTransport));
        Assert.That((await client.GetEndpointsAsync(new() { ProfileUris = new[] { UaEndpointSelector.TcpBinaryTransportProfile } }, fixture.Token)).Endpoints, Is.Empty);
        await client.OpenSessionAsync(fixture.Token);
        var session = client.AuthenticationToken;
        var captured = client.CaptureSession();
        var reads = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ => await captured.ReadAsync(WebSocketFixture.Read(), fixture.Token)));
        Assert.That(reads.Select(WebSocketFixture.Value), Is.All.EqualTo(WebSocketFixture.InitialValue));
        Assert.That((await client.WriteAsync(new() { NodesToWrite = new[] { new WriteValue
        { NodeId = WebSocketFixture.ValueId, AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(42)) } } }, fixture.Token)).Results,
            Is.EqualTo(new[] { UaStatusCodes.Good }));
        await client.RenewSecureChannelAsync(fixture.Token);
        Assert.That(client.AuthenticationToken, Is.EqualTo(session));
        Assert.That(WebSocketFixture.Value(await captured.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(42));
        var text = await client.ReadAsync(WebSocketFixture.Read(WebSocketFixture.TextId), fixture.Token);
        Assert.That(text.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(text.Results!.Single().Value!.Value.Value, Is.EqualTo(new string('中', 80000)));
        await client.CloseSessionAsync(new() { DeleteSubscriptions = true }, fixture.Token);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(WebSocketFixture.Read(), fixture.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSessionClosed));
    }

    /// <summary>离线根不能被附加回调豁免；拒绝后同一真实服务器仍可完成合法后继会话。</summary>
    [TestCase("platform")]
    [TestCase("callback")]
    public async Task NativeWebSocketRejectsInvalidTlsAndPreservesSuccessor(string invalid)
    {
        await using var fixture = new WebSocketFixture();
        await fixture.StartAsync();
        Assert.That(await Assert.CatchAsync(async () => await fixture.ConnectAsync(new()
        { TrustedRoot = invalid == "platform" ? null : fixture.Root, ServerCertificateValidation = (_, _, _, _) => invalid != "callback" })), Is.Not.Null);
        var successor = await fixture.ConnectAsync();
        await successor.OpenSessionAsync(fixture.Token);
        Assert.That(WebSocketFixture.Value(await successor.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>独立对端的 WS 分片只产生一条完整 HEL，原生回复必须是一条准确长度的 ACK。</summary>
    [Test]
    public async Task IndependentFragmentedHelloPreservesChunkBoundary()
    {
        await using var fixture = new WebSocketFixture();
        await fixture.StartAsync();
        using var socket = await fixture.ConnectIndependentAsync();
        var hello = Hello(fixture.Endpoint);
        await socket.SendAsync(hello.AsMemory(0, 5), WebSocketMessageType.Binary, false, fixture.Token);
        await socket.SendAsync(hello.AsMemory(5), WebSocketMessageType.Binary, true, fixture.Token);
        var buffer = new byte[1024];
        var result = await socket.ReceiveAsync(buffer.AsMemory(), fixture.Token);
        Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Binary));
        Assert.That(result.EndOfMessage, Is.True);
        var header = UaTcpHeader.Read(buffer.AsSpan(0, result.Count), buffer.Length);
        Assert.That(header.Type, Is.EqualTo(UaTcpMessageType.Acknowledge));
        Assert.That(header.Length, Is.EqualTo(result.Count));
    }

    /// <summary>独立对端的文本、半块或合并块不能进入 UACP；坏连接结束后正常客户端仍可读出业务值。</summary>
    [TestCase("text")]
    [TestCase("partial")]
    [TestCase("coalesced")]
    public async Task IndependentInvalidMessagesCloseOnlyTheirOwnConnection(string invalid)
    {
        await using var fixture = new WebSocketFixture();
        await fixture.StartAsync();
        using (var socket = await fixture.ConnectIndependentAsync())
        {
            var hello = Hello(fixture.Endpoint);
            var bytes = invalid == "partial" ? hello[..^1] : invalid == "coalesced" ? hello.Concat(hello).ToArray() : hello;
            await socket.SendAsync(bytes.AsMemory(), invalid == "text" ? WebSocketMessageType.Text : WebSocketMessageType.Binary, true, fixture.Token);
            var buffer = new byte[256];
            try { Assert.That((await socket.ReceiveAsync(buffer.AsMemory(), fixture.Token)).MessageType, Is.EqualTo(WebSocketMessageType.Close)); }
            catch (WebSocketException) { }
        }
        var successor = await fixture.ConnectAsync();
        await successor.OpenSessionAsync(fixture.Token);
        Assert.That(WebSocketFixture.Value(await successor.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>停止入口取消真实连接和所有等待，不能继续借用旧 Session，也不影响第二独立实例。</summary>
    [Test]
    public async Task EndpointStopRetiresSessionAndPreservesIndependentInstance()
    {
        await using var first = new WebSocketFixture();
        await using var second = new WebSocketFixture();
        await first.StartAsync(); await second.StartAsync();
        var a = await first.ConnectAsync(); var b = await second.ConnectAsync();
        await a.OpenSessionAsync(first.Token); await b.OpenSessionAsync(second.Token);
        var captured = a.CaptureSession();
        await first.Entry.DisposeAsync();
        await a.Channel!.CloseAsync("Observe remote endpoint stop.", first.Token);
        Assert.That(((IClientChannel)a.Channel).ClosedToken.IsCancellationRequested, Is.True);
        Assert.That(await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(WebSocketFixture.Read(), first.Token)), Is.Not.Null);
        Assert.That(WebSocketFixture.Value(await b.ReadAsync(WebSocketFixture.Read(), second.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>原生 WS Pong 完整回显独立 Ping，穿插控制帧不会丢失已缓存的 UA 分片。</summary>
    [Test]
    public async Task NativePongPreservesPayloadAndPendingUacpFragments()
    {
        await using var fixture = new WebSocketFixture(); await fixture.StartAsync();
        await using var wire = new WebSocketWireConnection(); await wire.ConnectAsync(fixture.Endpoint, fixture.TlsCertificate, fixture.Token);
        var hello = Hello(fixture.Endpoint);
        await wire.SendAsync(WSDataType.Binary, hello.AsMemory(0, 5), fixture.Token, final: false);
        await wire.SendAsync(WSDataType.Ping, "ping-body"u8.ToArray(), fixture.Token);
        var pong = await wire.ReadAsync(fixture.Token);
        Assert.That(pong.Opcode, Is.EqualTo(WSDataType.Pong)); Assert.That(pong.Payload, Is.EqualTo("ping-body"u8.ToArray()));
        await wire.SendAsync(WSDataType.Cont, hello.AsMemory(5), fixture.Token);
        var ack = await wire.ReadAsync(fixture.Token);
        Assert.That(ack.Opcode, Is.EqualTo(WSDataType.Binary));
        Assert.That(UaTcpHeader.Read(ack.Payload, ack.Payload.Length).Type, Is.EqualTo(UaTcpMessageType.Acknowledge));
    }

    /// <summary>巨大声明长度在正文发送前被拒绝，掩码、RSV、控制分片及孤立续片均不能进入原生正文分配和业务。</summary>
    [TestCase("oversize")]
    [TestCase("mask")]
    [TestCase("reserved")]
    [TestCase("fragmented-control")]
    [TestCase("orphan-continuation")]
    public async Task InvalidFrameHeadersAreBoundedBeforeBodyAndPermitSuccessor(string invalid)
    {
        await using var fixture = new WebSocketFixture(); await fixture.StartAsync();
        await using (var wire = new WebSocketWireConnection())
        {
            await wire.ConnectAsync(fixture.Endpoint, fixture.TlsCertificate, fixture.Token);
            if (invalid == "oversize")
            {
                var header = new byte[14];
                header[0] = WebSocketWireConnection.FinalFlag | (byte)WSDataType.Binary;
                header[1] = WebSocketWireConnection.MaskFlag | WebSocketWireConnection.LargeLength;
                BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(2), (ulong)int.MaxValue);
                await wire.SendRawAsync(header, fixture.Token);
            }
            else await wire.SendAsync(invalid == "fragmented-control" ? WSDataType.Ping : invalid == "orphan-continuation" ? WSDataType.Cont : WSDataType.Binary,
                Hello(fixture.Endpoint), fixture.Token, final: invalid != "fragmented-control", masked: invalid != "mask", reserved: invalid == "reserved");
            var close = await wire.ReadAsync(fixture.Token);
            Assert.That(close.Opcode, Is.EqualTo(WSDataType.Close));
            Assert.That(BinaryPrimitives.ReadUInt16BigEndian(close.Payload), Is.EqualTo((ushort)(invalid == "oversize"
                ? WebSocketCloseStatus.MessageTooBig : WebSocketCloseStatus.ProtocolError)));
        }
        var successor = await fixture.ConnectAsync(); await successor.OpenSessionAsync(fixture.Token);
        Assert.That(WebSocketFixture.Value(await successor.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>显式重新连接仍通过 WSS 与原 TLS 策略恢复同一 Session，旧通道不能继续借用已迁移身份。</summary>
    [TestCase(MessageSecurityMode.None)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task ExplicitReconnectRetainsWebSocketAndRecoversOriginalSession(MessageSecurityMode mode)
    {
        await using var fixture = new WebSocketFixture(mode); await fixture.StartAsync();
        var original = await fixture.ConnectAsync(); await original.OpenSessionAsync(fixture.Token);
        var token = original.AuthenticationToken;
        await using var recovered = await original.ReconnectAsync(fixture.Token);
        Assert.That(recovered.Endpoint, Is.EqualTo(fixture.Endpoint)); Assert.That(recovered.AuthenticationToken, Is.EqualTo(token));
        Assert.That(WebSocketFixture.Value(await recovered.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await original.ReadAsync(WebSocketFixture.Read(), fixture.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSecureChannelIdInvalid));
    }

    /// <summary>独立构造 HEL 期望，WS 分片不改变 UACP 线长度和完整端点。</summary>
    private static byte[] Hello(Uri endpoint)
    {
        var payload = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(payload);
        writer.WriteUInt32(0); writer.WriteUInt32(UaTcpDevice.DefaultMaximumChunkLength); writer.WriteUInt32(UaTcpDevice.DefaultMaximumChunkLength);
        writer.WriteUInt32(0); writer.WriteUInt32(0); writer.WriteString(endpoint.AbsoluteUri);
        var bytes = new byte[8 + payload.WrittenCount];
        new UaTcpHeader(UaTcpMessageType.Hello, (byte)'F', bytes.Length).Write(bytes);
        payload.WrittenSpan.CopyTo(bytes.AsSpan(8));
        return bytes;
    }
}
