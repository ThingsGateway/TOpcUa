using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Https;
using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>物理 TCP、反向通道与 WSS 都使用实例分块配置，不能只改 HEL 中的数字。</summary>
public sealed class TransportChunkConfigurationTests
{
    /// <summary>超过原 64 KiB 的单块，真实负载必须越过旧适配器边界。</summary>
    private const int LargeChunk = 128 * 1024;

    /// <summary>固定业务节点用于比较跨帧值的完整内容。</summary>
    private static readonly UaNodeId ValueId = new("chunk-configuration", 1);

    /// <summary>128 KiB 的真实 TCP 帧成功双向传输，重连保持相同尺寸及原会话。</summary>
    [Test]
    public async Task TcpChunkLargerThanOldDefaultSurvivesReconnect()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var server = new UaServer { MaximumChunkLength = LargeChunk };
        var expected = Enumerable.Range(0, 100000).Select(static value => (byte)value).ToArray();
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), default,
            UaNodeIds.ByteString, new UaDataValue(new UaVariant(UaBuiltInType.ByteString, expected)), true));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { MaximumChunkLength = LargeChunk };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        Assert.That((await client.ReadAsync(Read(), timeout.Token)).Results![0].Value!.Value.Value, Is.EqualTo(expected));
        Assert.That((await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
        {
            NodeId = ValueId, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(new UaVariant(UaBuiltInType.ByteString, expected))
        } }
        }, timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        await using var next = await client.ReconnectAsync(timeout.Token);
        Assert.That(next.MaximumChunkLength, Is.EqualTo(LargeChunk));
        Assert.That((await next.ReadAsync(Read(), timeout.Token)).Results![0].Value!.Value.Value, Is.EqualTo(expected));
    }

    /// <summary>反向接受端的物理监听较小仍能协商分块并迁移会话，客户端配置不冒充监听器能力。</summary>
    [Test]
    public async Task ReverseTcpClampsToListenerAndRestoresSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var server = new UaServer { MaximumChunkLength = LargeChunk };
        var expected = new string('界', 40000);
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), default,
            UaNodeIds.String, new UaDataValue(new UaVariant(UaBuiltInType.String, expected))));
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var listener = new UaReverseConnectListener { MaximumChunkLength = 16 * 1024 };
        await listener.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var first = new UaClient { MaximumChunkLength = LargeChunk };
        var accepting = first.ConnectReverseAsync(listener, server.Endpoint!.AbsoluteUri, server.ApplicationUri, timeout.Token).AsTask();
        await using var outgoing = await server.ConnectReverseAsync(listener.Endpoint!.AbsoluteUri, cancellationToken: timeout.Token);
        await accepting;
        await first.OpenSessionAsync(timeout.Token);
        Assert.That((await first.ReadAsync(Read(), timeout.Token)).Results![0].Value!.Value.Value, Is.EqualTo(expected));
        using var recovery = first.CaptureSessionRecovery();
        var token = first.AuthenticationToken;
        await first.DisposeAsync();
        await using var next = new UaClient { MaximumChunkLength = 32 * 1024 };
        var recovering = next.ConnectReverseAsync(listener, server.Endpoint.AbsoluteUri, server.ApplicationUri, timeout.Token).AsTask();
        await using var nextOutgoing = await server.ConnectReverseAsync(listener.Endpoint.AbsoluteUri, cancellationToken: timeout.Token);
        await recovering;
        await next.RecoverSessionAsync(recovery, timeout.Token);
        Assert.That(next.AuthenticationToken, Is.EqualTo(token));
        Assert.That((await next.ReadAsync(Read(), timeout.Token)).Results![0].Value!.Value.Value, Is.EqualTo(expected));
    }

    /// <summary>WSS 的实际消息读取器和发起端都放行 128 KiB 帧，回调重连也保留相同限额。</summary>
    [Test]
    public async Task WebSocketUsesConfiguredChunkSizeAcrossReconnect()
    {
        await using var fixture = new WebSocketFixture(maximumChunkLength: LargeChunk);
        await fixture.StartAsync();
        await using var client = new UaClient { MaximumChunkLength = LargeChunk };
        await client.ConnectWebSocketAsync(fixture.Endpoint.AbsoluteUri, new() { TrustedRoot = fixture.Root }, fixture.Token);
        await client.OpenSessionAsync(fixture.Token);
        var expected = new string('中', 80000);
        Assert.That((await client.ReadAsync(WebSocketFixture.Read(WebSocketFixture.TextId), fixture.Token)).Results![0].Value!.Value.Value,
            Is.EqualTo(expected));
        Assert.That((await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
        {
            NodeId = WebSocketFixture.TextId, AttributeId = UaAttributeIds.Value,
            Value = new UaDataValue(new UaVariant(UaBuiltInType.String, expected))
        } }
        }, fixture.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        await using var next = await client.ReconnectAsync(fixture.Token);
        Assert.That(next.MaximumChunkLength, Is.EqualTo(LargeChunk));
        Assert.That((await next.ReadAsync(WebSocketFixture.Read(WebSocketFixture.TextId), fixture.Token)).Results![0].Value!.Value.Value,
            Is.EqualTo(expected));
    }

    /// <summary>反向 WSS 使用双方各自的真实分块能力，不能在原生帧层残留固定 64 KiB 上限。</summary>
    [Test]
    public async Task ReverseWebSocketUsesBothConfiguredPhysicalLimits()
    {
        await using var fixture = new WebSocketFixture(maximumChunkLength: LargeChunk);
        await fixture.StartAsync();
        await using var reverse = new WebSocketReverseFixture(fixture, maximumChunkLength: LargeChunk);
        await reverse.StartAsync();
        await using var client = new UaClient { MaximumChunkLength = LargeChunk };
        var accepting = client.ConnectReverseAsync(reverse.Listener, fixture.Endpoint.AbsoluteUri, fixture.Server.ApplicationUri, fixture.Token).AsTask();
        await using var outgoing = await fixture.Server.ConnectReverseWebSocketAsync(reverse.Endpoint.AbsoluteUri,
            new() { TrustedRoot = fixture.Root }, cancellationToken: fixture.Token);
        await accepting;
        await client.OpenSessionAsync(fixture.Token);
        Assert.That((await client.ReadAsync(WebSocketFixture.Read(WebSocketFixture.TextId), fixture.Token)).Results![0].Value!.Value.Value,
            Is.EqualTo(new string('中', 80000)));
    }

    /// <summary>读固定业务节点并避免动态时间字段影响载荷比较。</summary>
    private static ReadRequest Read() => new()
    {
        TimestampsToReturn = TimestampsToReturn.Neither,
        NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
    };
}
