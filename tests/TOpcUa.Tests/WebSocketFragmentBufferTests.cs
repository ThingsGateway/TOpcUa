using System;
using System.Net.WebSockets;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>终片合并仍交付完整独占正文，空首片、空终片和缓冲边界都通过真实TLS请求验证。</summary>
public sealed class WebSocketFragmentBufferTests
{
    /// <summary>同一连接连续传输不同句柄的大小消息，确认终片合并没有截断、残留或越过原帧边界。</summary>
    [TestCase(UaWebSocketProfiles.UaJsonSubProtocol, 2)]
    [TestCase(UaWebSocketProfiles.OpenApiSubProtocol, 2)]
    [TestCase(UaWebSocketProfiles.UaJsonSubProtocol, 3)]
    [TestCase(UaWebSocketProfiles.OpenApiSubProtocol, 3)]
    [TestCase(UaWebSocketProfiles.UaJsonSubProtocol, 4)]
    [TestCase(UaWebSocketProfiles.OpenApiSubProtocol, 4)]
    [TestCase(UaWebSocketProfiles.UaJsonSubProtocol, 0)]
    [TestCase(UaWebSocketProfiles.OpenApiSubProtocol, 0)]
    [TestCase(UaWebSocketProfiles.UaJsonSubProtocol, -1)]
    [TestCase(UaWebSocketProfiles.OpenApiSubProtocol, -1)]
    public async Task FinalFragmentPreservesFullRequestsAndSuccessors(string protocol, int fragments)
    {
        await using var fixture = new WebSocketFixture();
        await fixture.StartJsonAsync(options: new() { SubProtocol = protocol });
        using var socket = await fixture.ConnectIndependentAsync(protocol);
        for (var iteration = 0; iteration < 3; iteration++)
        {
            var handle = (uint)(91 + iteration);
            var request = new GetEndpointsRequest
            {
                RequestHeader = new() { RequestHandle = handle },
                EndpointUrl = new string('x', iteration == 1 ? 65537 : 257)
            };
            var bytes = UaJsonEncoding.EncodeMessage(request);
            await SendFragments(socket, bytes, fragments, fixture);
            var response = (GetEndpointsResponse)UaJsonEncoding.DecodeMessage(
                await WebSocketJsonTests.ReceiveBytesAsync(socket, fixture.Token), fixture.Server.AddressSpace.TextEncodingContext);
            Assert.That(response.ResponseHeader.RequestHandle, Is.EqualTo(handle));
            Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(response.Endpoints, Has.Length.EqualTo(1));
            Assert.That(response.Endpoints![0].EndpointUrl, Is.EqualTo(fixture.Endpoint.AbsoluteUri));
        }
    }

    /// <summary>独立BCL发送者显式构造两到四片及空首尾片，不借用产品重组实现。</summary>
    private static async Task SendFragments(ClientWebSocket socket, byte[] bytes, int fragments, WebSocketFixture fixture)
    {
        if (fragments == 0)
        {
            await socket.SendAsync(ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Text, false, fixture.Token);
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, fixture.Token);
            return;
        }
        if (fragments == -1)
        {
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, false, fixture.Token);
            await socket.SendAsync(ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Text, true, fixture.Token);
            return;
        }
        for (var offset = 0; offset < bytes.Length;)
        {
            var length = Math.Min(bytes.Length - offset, (bytes.Length + fragments - 1) / fragments);
            await socket.SendAsync(bytes.AsMemory(offset, length), WebSocketMessageType.Text, offset + length == bytes.Length, fixture.Token);
            offset += length;
        }
    }
}
