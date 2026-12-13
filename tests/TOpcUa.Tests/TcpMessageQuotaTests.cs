using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实 TCP 上的分块、消息大小及恢复配置，区分本地接收能力与对端发送上限。</summary>
public sealed class TcpMessageQuotaTests
{
    /// <summary>一个测试服务只发布一个业务值，大小由本例控制。</summary>
    private static readonly UaNodeId ValueId = new("message-quota", 1);

    /// <summary>使第二个有效分块可以刚好填满总预算，超一个字节时不得交付半条业务响应。</summary>
    private const int MessageLength = 24000;

    /// <summary>原始对端跨过消息字节上限时关闭本通道；合法边界交付完整值并可继续后续请求。</summary>
    [TestCase(0)]
    [TestCase(1)]
    public async Task ReceiveMessageBoundaryCountsEntireReassembledBody(int excess)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { Limits = new UaEncodingLimits(MessageLength, MessageLength) };
        await peer.ConnectAsync(client, timeout.Token);
        var pending = client.ReadAsync(Read(), timeout.Token).AsTask();
        var request = await peer.ReadRequestAsync(timeout.Token);
        var response = ResponseWithLength(request.Request.RequestHeader.RequestHandle, MessageLength + excess);
        await peer.SendResponseAsync(UaTcpMessageType.Message, request.RequestId, response, timeout.Token);
        if (excess == 0)
        {
            var value = (await pending).Results![0].Value!.Value.Value;
            Assert.That(value, Is.EqualTo(response.Results![0].Value!.Value.Value));
            await VerifyFollowupAsync(client, peer, timeout.Token);
        }
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await pending);
            Assert.That(error!.InnerException, Is.TypeOf<UaException>());
            Assert.That(((UaException)error.InnerException!).StatusCode, Is.EqualTo(UaStatusCodes.BadTcpMessageTooLarge));
            Assert.That(((IClientChannel)client.Channel!).ClosedToken.IsCancellationRequested, Is.True);
            await using var next = new UaClient();
            await peer.ConnectAsync(next, timeout.Token);
            await VerifyFollowupAsync(next, peer, timeout.Token);
        }
    }

    /// <summary>服务器限制响应消息整体大小，拒绝完整大响应后仍可通过同一会话读取较小值。</summary>
    [TestCase(0)]
    [TestCase(1)]
    public async Task ServerResponseMessageLimitReturnsFaultAndKeepsSession(int excess)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer { Limits = new UaEncodingLimits(MessageLength, MessageLength) };
        var expected = ResponseWithLength(1, MessageLength + excess).Results![0];
        var node = new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), new UaLocalizedText("Value"),
            UaNodeIds.ByteString, expected);
        server.AddressSpace.AddNode(node);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        if (excess == 0)
            Assert.That((await client.ReadAsync(Read(), timeout.Token)).Results![0].Value!.Value.Value, Is.EqualTo(expected.Value!.Value.Value));
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync(Read(), timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResponseTooLarge));
        }
        node.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ByteString, new byte[] { 3, 5, 8 })));
        Assert.That((await client.ReadAsync(Read(), timeout.Token)).Results![0].Value!.Value.Value, Is.EqualTo(new byte[] { 3, 5, 8 }));
    }

    /// <summary>对端广告的接收块数限制客户端发送，但不会降低本地可接收的响应块数。</summary>
    [Test]
    public async Task PeerSendLimitDoesNotReplaceLocalReceiveBudget()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { Limits = new UaEncodingLimits(64000, 64000), MaximumMessageChunks = 4 };
        await peer.ConnectAsync(client, timeout.Token, maximumMessage: 1000, maximumChunks: 1);
        var pending = client.ReadAsync(Read(), timeout.Token).AsTask();
        var request = await peer.ReadRequestAsync(timeout.Token);
        var response = ResponseWithLength(request.Request.RequestHeader.RequestHandle, MessageLength);
        await peer.SendResponseAsync(UaTcpMessageType.Message, request.RequestId, response, timeout.Token);
        Assert.That((await pending).Results![0].Value!.Value.Value, Is.EqualTo(response.Results![0].Value!.Value.Value));
        await VerifyFollowupAsync(client, peer, timeout.Token);
    }

    /// <summary>接收块数独立于字节数，恰好两块可交付，第三块即使总字节很小也不能绕过上限。</summary>
    [TestCase(2)]
    [TestCase(3)]
    public async Task LocalReceiveChunkLimitIncludesFinalChunk(int chunks)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { Limits = new UaEncodingLimits(64000, 64000), MaximumMessageChunks = 2 };
        await peer.ConnectAsync(client, timeout.Token);
        var pending = client.ReadAsync(Read(), timeout.Token).AsTask();
        var request = await peer.ReadRequestAsync(timeout.Token);
        var response = ResponseWithLength(request.Request.RequestHeader.RequestHandle,
            (chunks - 1) * UaTcpTestServer.PayloadCapacity + 1);
        await peer.SendResponseAsync(UaTcpMessageType.Message, request.RequestId, response, timeout.Token);
        if (chunks == 2)
        {
            Assert.That((await pending).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
            await VerifyFollowupAsync(client, peer, timeout.Token);
        }
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await pending);
            Assert.That(error!.InnerException, Is.TypeOf<UaException>());
            Assert.That(((UaException)error.InnerException!).StatusCode, Is.EqualTo(UaStatusCodes.BadTcpMessageTooLarge));
            await using var next = new UaClient();
            await peer.ConnectAsync(next, timeout.Token);
            await VerifyFollowupAsync(next, peer, timeout.Token);
        }
    }

    /// <summary>客户端知道服务器的块数后拒绝超限请求，不产生半条消息；随后同通道正常读取。</summary>
    [TestCase(2)]
    [TestCase(3)]
    public async Task ServerChunkCountIsAdvertisedAndHonoredBeforeSend(int chunks)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer
        {
            Limits = new UaEncodingLimits(128000, 128000),
            MaximumChunkLength = UaTcpTestServer.ChunkLength,
            MaximumMessageChunks = 2
        };
        var expected = new byte[] { 2, 4, 6 };
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), new UaLocalizedText("Value"),
            UaNodeIds.ByteString, new UaDataValue(new UaVariant(UaBuiltInType.ByteString, expected))));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { Limits = server.Limits };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var length = (chunks - 1) * UaTcpTestServer.PayloadCapacity + 1;
        var request = new GetEndpointsRequest { EndpointUrl = "" };
        request.EndpointUrl = new string('x', length - UaMessageEncoding.EncodeMessage(request).Length);
        if (chunks == 2) await client.GetEndpointsAsync(request, timeout.Token);
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await client.GetEndpointsAsync(request, timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadRequestTooLarge));
        }
        Assert.That((await client.ReadAsync(Read(), timeout.Token)).Results![0].Value!.Value.Value, Is.EqualTo(expected));
    }

    /// <summary>原应用的四项传输配额可直接表达，重连和物理分块均沿用实例配置与本地响应解码。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ReconnectRetainsTransportLimitsAndChunkConfiguration(bool secure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var certificates = new SecurityHandshakeFixture();
        var limits = new UaEncodingLimits(419430400, 4194304, 65535);
        var payload = Enumerable.Range(0, 100000).Select(static index => (byte)index).ToArray();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, certificates.Clock)
        {
            Limits = limits,
            MaximumChunkLength = 32768,
            MaximumMessageChunks = 13000,
            Security = secure ? certificates.ServerOptions(MessageSecurityMode.SignAndEncrypt) : null
        };
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), new UaLocalizedText("Value"),
            UaNodeIds.ByteString, new UaDataValue(new UaVariant(UaBuiltInType.ByteString, payload))));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var first = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            Limits = limits,
            MaximumChunkLength = 16384,
            MaximumMessageChunks = 26000,
            OperationTimeout = 6000000,
            TimeProvider = certificates.Clock,
            Security = secure ? certificates.ClientOptions(MessageSecurityMode.SignAndEncrypt) : null
        };
        await first.ConnectAsync(endpoint, timeout.Token);
        await first.OpenSessionAsync(timeout.Token);
        var original = first.AuthenticationToken;
        await using var next = await first.ReconnectAsync(timeout.Token);
        Assert.That(next.AuthenticationToken, Is.EqualTo(original));
        Assert.That(next.Limits, Is.SameAs(limits));
        Assert.That(next.MaximumChunkLength, Is.EqualTo(16384));
        Assert.That(next.MaximumMessageChunks, Is.EqualTo(26000));
        Assert.That(next.OperationTimeout, Is.EqualTo(6000000));
        Assert.That((await next.ReadAsync(Read(), timeout.Token)).Results![0].Value!.Value.Value, Is.EqualTo(payload));
    }

    /// <summary>固定最终线上包络大小，值长度单独扣除响应头和 DataValue 标记。</summary>
    private static ReadResponse ResponseWithLength(uint handle, int totalLength)
    {
        var response = new ReadResponse
        {
            ResponseHeader = new() { RequestHandle = handle },
            Results = new[] { new UaDataValue(new UaVariant(UaBuiltInType.ByteString, Array.Empty<byte>())) }
        };
        var payload = new byte[totalLength - UaMessageEncoding.EncodeMessage(response).Length];
        for (var index = 0; index < payload.Length; index++) payload[index] = (byte)index;
        response.Results = new[] { new UaDataValue(new UaVariant(UaBuiltInType.ByteString, payload)) };
        Assert.That(UaMessageEncoding.EncodeMessage(response), Has.Length.EqualTo(totalLength));
        return response;
    }

    /// <summary>固定返回无时标的业务值，防止时间字段改变精确消息边界。</summary>
    private static ReadRequest Read() => new()
    {
        TimestampsToReturn = TimestampsToReturn.Neither,
        NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
    };

    /// <summary>用随后实际成功的请求证明正常边界和拒绝前发送状态没有被污染。</summary>
    private static async Task VerifyFollowupAsync(UaClient client, UaTcpTestServer peer, CancellationToken token)
    {
        const string marker = "message-followup";
        var pending = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = marker }, token).AsTask();
        var next = await peer.ReadRequestAsync(token);
        Assert.That(next.Request, Is.TypeOf<GetEndpointsRequest>());
        Assert.That(((GetEndpointsRequest)next.Request).EndpointUrl, Is.EqualTo(marker));
        await peer.ReplyEndpointsAsync(next, token);
        Assert.That((await pending).Endpoints![0].EndpointUrl, Is.EqualTo(marker));
    }
}
