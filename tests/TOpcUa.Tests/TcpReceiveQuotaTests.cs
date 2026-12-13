using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>独立 TCP 对端有意不遵循服务器广告，验证服务端真实重组和解码边界。</summary>
public sealed class TcpReceiveQuotaTests
{
    /// <summary>足够容纳三块小包，并与正常客户端的预发送拒绝路径分开验证。</summary>
    private const int MessageLimit = 24000;

    /// <summary>手工分块请求使用独立线编号，与客户端自动分配的请求编号区分。</summary>
    private const uint RequestId = 101;

    /// <summary>原始对端在消息边界处正常处理，超一字节则关闭本连接，服务器继续接纳后继连接。</summary>
    [TestCase(0)]
    [TestCase(1)]
    public async Task ServerRejectsPeerThatExceedsAdvertisedMessageBytes(int excess)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer { Limits = new UaEncodingLimits(MessageLimit, MessageLimit) };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer();
        await peer.ConnectAsync(endpoint, timeout.Token);
        await SendBodyAsync(peer, MessageLimit + excess, timeout.Token);
        if (excess == 0)
        {
            var response = await peer.ReadResponseAsync(timeout.Token);
            Assert.That(response.RequestId, Is.EqualTo(RequestId));
            Assert.That(response.Response, Is.TypeOf<GetEndpointsResponse>());
            Assert.That(response.Response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
            await VerifySameConnectionAsync(peer, timeout.Token);
        }
        else
            await Assert.CatchAsync<IOException>(async () => await peer.ReadResponseAsync(timeout.Token));
        await VerifySuccessorAsync(endpoint, timeout.Token);
    }

    /// <summary>服务器收到第三块时执行独立块数限制，不能只依赖客户端读取 ACK 后主动拒绝。</summary>
    [TestCase(2)]
    [TestCase(3)]
    public async Task ServerRejectsPeerThatExceedsAdvertisedChunkCount(int chunks)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer
        {
            MaximumMessageChunks = 2,
            Limits = new UaEncodingLimits(MessageLimit, MessageLimit)
        };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer();
        await peer.ConnectAsync(endpoint, timeout.Token);
        await SendBodyAsync(peer, (chunks - 1) * UaTcpTestPeer.PayloadLength + 1, timeout.Token);
        if (chunks == 2)
        {
            Assert.That((await peer.ReadResponseAsync(timeout.Token)).Response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
            await VerifySameConnectionAsync(peer, timeout.Token);
        }
        else
            await Assert.CatchAsync<IOException>(async () => await peer.ReadResponseAsync(timeout.Token));
        await VerifySuccessorAsync(endpoint, timeout.Token);
    }

    /// <summary>只用测试持有的会话 Token 构包，分块不经过生产客户端的发送预算。</summary>
    private static async Task SendBodyAsync(UaTcpTestPeer peer, int length, CancellationToken token)
    {
        var headerType = new UaNodeId("quota-body", 1);
        var request = new GetEndpointsRequest
        {
            RequestHeader = new()
            {
                AuthenticationToken = peer.AuthenticationToken,
                RequestHandle = RequestId,
                AdditionalHeader = new(headerType, (byte)UaExtensionObjectEncodings.Binary, Array.Empty<byte>())
            },
            EndpointUrl = ""
        };
        request.RequestHeader.AdditionalHeader = new(headerType, (byte)UaExtensionObjectEncodings.Binary,
            new byte[length - UaMessageEncoding.EncodeMessage(request).Length]);
        var body = UaMessageEncoding.EncodeMessage(request);
        Assert.That(body, Has.Length.EqualTo(length));
        for (var offset = 0; offset < body.Length;)
        {
            var count = Math.Min(UaTcpTestPeer.PayloadLength, body.Length - offset);
            await peer.SendChunkAsync(UaTcpMessageType.Message, offset + count == body.Length ? (byte)'F' : (byte)'C',
                RequestId, body.AsMemory(offset, count), token);
            offset += count;
        }
    }

    /// <summary>接受边界后，下一服务使用正常线编号并保持序号连续。</summary>
    private static async Task VerifySameConnectionAsync(UaTcpTestPeer peer, CancellationToken token)
    {
        var id = await peer.SendAsync(new GetEndpointsRequest(), RequestId + 1, token);
        var response = await peer.ReadResponseAsync(token);
        Assert.That(response.RequestId, Is.EqualTo(id));
        Assert.That(response.Response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>被拒绝连接退场之后，同一服务器真实接受新的通道与逻辑会话。</summary>
    private static async Task VerifySuccessorAsync(string endpoint, CancellationToken token)
    {
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, token);
        await client.OpenSessionAsync(token);
        Assert.That((await client.GetEndpointsAsync(new(), token)).Endpoints, Is.Not.Empty);
    }
}
