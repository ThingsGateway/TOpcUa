using System;
using System.Buffers;
using System.Linq;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Https;
using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>两个真实 TouchSocket JSON 子协议的会话、源生成消息、并发及独立线协议验证。</summary>
public sealed class WebSocketJsonTests
{
    /// <summary>独立线请求的句柄与客户端内部自动关联来源分开，断言以实际线响应为依据。</summary>
    private const uint IndependentHandle = 71, HeldHandle = 72, ReadHandle = 73, CancelHandle = 74;

    /// <summary>挂起方法只属于当前夹具，标准 Cancel 必须结束已进入的真实业务。</summary>
    private static readonly UaNodeId HoldId = new("WebSocket.JsonHold", 1);

    /// <summary>准确 WSS profile、两种 scheme、并发读写、大字符串和重新激活都沿用原 Session 代次。</summary>
    [TestCase(UaWebSocketProfiles.UaJsonSubProtocol, "wss")]
    [TestCase(UaWebSocketProfiles.UaJsonSubProtocol, "opc.wss")]
    [TestCase(UaWebSocketProfiles.OpenApiSubProtocol, "wss")]
    [TestCase(UaWebSocketProfiles.OpenApiSubProtocol, "opc.wss")]
    public async Task NativeJsonSessionsPreserveProfilesValuesAndReactivation(string protocol, string scheme)
    {
        await using var fixture = new WebSocketFixture();
        await fixture.StartJsonAsync(scheme, new() { SubProtocol = protocol });
        var client = fixture.CreateJsonClient();
        var profile = protocol == UaWebSocketProfiles.OpenApiSubProtocol ? UaWebSocketProfiles.OpenApiTransport : UaWebSocketProfiles.UaJsonTransport;
        var endpoints = await client.GetEndpointsAsync(new() { ProfileUris = new[] { profile } }, fixture.Token);
        Assert.That(endpoints.Endpoints!.Single().EndpointUrl, Is.EqualTo(fixture.Endpoint.AbsoluteUri));
        Assert.That(endpoints.Endpoints!.Single().TransportProfileUri, Is.EqualTo(profile));
        Assert.That((await client.GetEndpointsAsync(new() { ProfileUris = new[] { UaHttpsServerTransport.JsonTransportProfileUri } }, fixture.Token)).Endpoints, Is.Empty);
        await client.OpenSessionAsync(fixture.Token);
        var token = client.AuthenticationToken; var captured = client.CaptureSession();
        var reads = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ => await captured.ReadAsync(WebSocketFixture.Read(), fixture.Token)));
        Assert.That(reads.Select(WebSocketFixture.Value), Is.All.EqualTo(WebSocketFixture.InitialValue));
        Assert.That((await client.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue { NodeId = WebSocketFixture.ValueId,
            AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(43)) } }
        }, fixture.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        await client.ReactivateSessionAsync(fixture.Token);
        Assert.That(client.AuthenticationToken, Is.EqualTo(token));
        Assert.That(WebSocketFixture.Value(await client.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(43));
        var text = await client.ReadAsync(WebSocketFixture.Read(WebSocketFixture.TextId), fixture.Token);
        Assert.That(text.Results!.Single().Value!.Value.Value, Is.EqualTo(new string('中', 80000)));
        await client.CloseSessionAsync(fixture.Token);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(WebSocketFixture.Read(), fixture.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSessionClosed));
    }

    /// <summary>独立 BCL 连接发送分片文本请求，原生服务器回应现代 UaTypeId 内联字段信封及准确线句柄。</summary>
    [TestCase(UaWebSocketProfiles.UaJsonSubProtocol)]
    [TestCase(UaWebSocketProfiles.OpenApiSubProtocol)]
    public async Task IndependentTextMessagesUseTheModernStandardEnvelope(string protocol)
    {
        await using var fixture = new WebSocketFixture(); await fixture.StartJsonAsync(options: new() { SubProtocol = protocol });
        using var socket = await fixture.ConnectIndependentAsync(protocol);
        var request = UaJsonEncoding.EncodeMessage(new GetEndpointsRequest { RequestHeader = new() { RequestHandle = IndependentHandle } });
        await socket.SendAsync(request.AsMemory(0, 5), WebSocketMessageType.Text, false, fixture.Token);
        await socket.SendAsync(request.AsMemory(5), WebSocketMessageType.Text, true, fixture.Token);
        var response = await ReceiveBytesAsync(socket, fixture.Token);
        using var json = JsonDocument.Parse(response);
        Assert.That(json.RootElement.TryGetProperty("UaTypeId", out _), Is.True);
        Assert.That(json.RootElement.TryGetProperty("Body", out _), Is.False);
        var decoded = (GetEndpointsResponse)UaJsonEncoding.DecodeMessage(response, fixture.Server.AddressSpace.TextEncodingContext);
        Assert.That(decoded.ResponseHeader.RequestHandle, Is.EqualTo(IndependentHandle));
        Assert.That(decoded.Endpoints!.Single().TransportProfileUri, Is.EqualTo(protocol == UaWebSocketProfiles.OpenApiSubProtocol
            ? UaWebSocketProfiles.OpenApiTransport : UaWebSocketProfiles.UaJsonTransport));
    }

    /// <summary>挂起 Publish 期间真实 Read 仍完成；OpenAPI 只用一条升级连接，UAJSON 各服务分别拥有连接。</summary>
    [TestCase(UaWebSocketProfiles.UaJsonSubProtocol)]
    [TestCase(UaWebSocketProfiles.OpenApiSubProtocol)]
    public async Task PendingPublishDoesNotBlockReadAndRetainsNotifications(string protocol)
    {
        var clock = new HandshakeClock();
        await using var fixture = new WebSocketFixture(timeProvider: clock); await fixture.StartJsonAsync(options: new() { SubProtocol = protocol });
        var upgrades = 0;
        fixture.Host.Run(async (session, context) =>
        {
            Interlocked.Increment(ref upgrades); await fixture.JsonEntry!.OnHttpRequest(session, new(context));
        });
        var client = fixture.CreateJsonClient(); await client.OpenSessionAsync(fixture.Token);
        var subscription = await client.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 100,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }, fixture.Token);
        var monitored = await client.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = WebSocketFixture.ValueId,
                AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new() { ClientHandle = IndependentHandle, SamplingInterval = 10, QueueSize = 2, DiscardOldest = true } } }
        }, fixture.Token);
        Assert.That(monitored.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var publish = client.PublishAsync(new(), fixture.Token).AsTask();
        Assert.That(publish.IsCompleted, Is.False);
        Assert.That(WebSocketFixture.Value(await client.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
        Assert.That(publish.IsCompleted, Is.False);
        clock.Advance(TimeSpan.FromMilliseconds(20)); fixture.Server.Subscriptions.ProcessDueWork();
        var delivered = await publish.WaitAsync(fixture.Token);
        Assert.That(delivered.SubscriptionId, Is.EqualTo(subscription.SubscriptionId));
        var extension = delivered.NotificationMessage.NotificationData!.Single();
        var change = (DataChangeNotification)UaMessageEncoding.DecodeExtension(extension)!;
        Assert.That(change.MonitoredItems!.Single().ClientHandle, Is.EqualTo(IndependentHandle));
        Assert.That(change.MonitoredItems!.Single().Value.Value!.Value.GetInt32(), Is.EqualTo(WebSocketFixture.InitialValue));
        var replay = await client.RepublishAsync(new()
        {
            SubscriptionId = subscription.SubscriptionId,
            RetransmitSequenceNumber = delivered.NotificationMessage.SequenceNumber
        }, fixture.Token);
        Assert.That(replay.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(extension.Body).And.Not.SameAs(extension.Body));
        if (protocol == UaWebSocketProfiles.OpenApiSubProtocol) Assert.That(upgrades, Is.EqualTo(1));
        else Assert.That(upgrades, Is.GreaterThan(1));
    }

    /// <summary>一个独立 OpenAPI 连接上的长方法、普通 Read 与标准 Cancel 按不同线句柄正确并发及关联。</summary>
    [Test]
    public async Task IndependentOpenApiCancelTargetsTheEnteredMethodAndKeepsTheSocket()
    {
        await using var fixture = new WebSocketFixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Server.AddressSpace.AddMethod(UaNodeIds.Server, new(HoldId, NodeClass.Method, new(1, "JsonHold"), default,
            method: new(Array.Empty<Argument>(), Array.Empty<Argument>(), async (_, token) =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); return new(); }
                finally { exited.TrySetResult(); }
            })));
        await fixture.StartJsonAsync(options: new() { SubProtocol = UaWebSocketProfiles.OpenApiSubProtocol });
        var client = fixture.CreateJsonClient(); await client.OpenSessionAsync(fixture.Token);
        using var socket = await fixture.ConnectIndependentAsync(UaWebSocketProfiles.OpenApiSubProtocol);
        await SendAsync(socket, new CallRequest
        {
            RequestHeader = Header(client, HeldHandle),
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = UaNodeIds.Server, MethodId = HoldId } }
        }, fixture);
        await entered.Task.WaitAsync(fixture.Token);
        var read = WebSocketFixture.Read(); read.RequestHeader = Header(client, ReadHandle);
        await SendAsync(socket, read, fixture);
        var response = (ReadResponse)UaJsonEncoding.DecodeMessage(await ReceiveBytesAsync(socket, fixture.Token), fixture.Server.AddressSpace.TextEncodingContext);
        Assert.That(response.ResponseHeader.RequestHandle, Is.EqualTo(ReadHandle));
        Assert.That(WebSocketFixture.Value(response), Is.EqualTo(WebSocketFixture.InitialValue));
        await SendAsync(socket, new CancelRequest { RequestHeader = Header(client, CancelHandle), RequestHandle = HeldHandle }, fixture);
        var replies = new[] { (IUaServiceResponse)UaJsonEncoding.DecodeMessage(await ReceiveBytesAsync(socket, fixture.Token)),
            (IUaServiceResponse)UaJsonEncoding.DecodeMessage(await ReceiveBytesAsync(socket, fixture.Token)) };
        Assert.That(replies.Select(reply => reply.ResponseHeader.RequestHandle), Is.EquivalentTo(new[] { HeldHandle, CancelHandle }));
        Assert.That(replies.OfType<CancelResponse>().Single().CancelCount, Is.EqualTo(1));
        Assert.That(replies.OfType<ServiceFault>().Single().ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadRequestCancelledByClient));
        Assert.That(exited.Task.IsCompletedSuccessfully, Is.True);
        await SendAsync(socket, read, fixture);
        Assert.That(WebSocketFixture.Value((ReadResponse)UaJsonEncoding.DecodeMessage(await ReceiveBytesAsync(socket, fixture.Token))), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>独立请求的认证始终固定原 Session，句柄只在本测试的物理连接内关联。</summary>
    private static RequestHeader Header(UaWebSocketJsonClient client, uint handle) => new()
    { AuthenticationToken = client.AuthenticationToken, RequestHandle = handle, TimeoutHint = 10000 };

    /// <summary>独立 BCL 对端只借用完整生成正文到发送结束，不调用产品原生收发实现。</summary>
    private static async Task SendAsync(ClientWebSocket socket, IUaServiceRequest request, WebSocketFixture fixture)
    {
        var bytes = UaJsonEncoding.EncodeMessage(request, fixture.Server.AddressSpace.TextEncodingContext);
        try { await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, fixture.Token); }
        finally { bytes.AsSpan().Clear(); }
    }

    /// <summary>独立读取完整文本响应，片段累积受固定上限约束，不把一个 Receive 返回当作完整消息。</summary>
    internal static async Task<byte[]> ReceiveBytesAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[4096]; var bytes = new ArrayBufferWriter<byte>();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), token);
            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Text));
            if (bytes.WrittenCount + result.Count > 1024 * 1024) throw new InvalidOperationException("The independent JSON response exceeds its test budget.");
            bytes.Write(buffer.AsSpan(0, result.Count));
            if (result.EndOfMessage) return bytes.WrittenSpan.ToArray();
        }
    }
}
