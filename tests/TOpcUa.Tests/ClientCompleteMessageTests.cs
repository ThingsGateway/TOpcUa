using System;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

using TouchSocket.Core;

namespace TOpcUa.Tests;

/// <summary>显式完成消息模式保留请求取消、真实发送期限和后继连接的独立合同。</summary>
public sealed class ClientCompleteMessageTests
{
    /// <summary>后继服务只有在首个请求完整提交后才能出现，原始对端同时检查序号。</summary>
    private const string Followup = "complete-message-followup";

    /// <summary>首块、中块、末块及单块取消均完成原消息，再将原调用方令牌返回。</summary>
    [TestCase(1, false)]
    [TestCase(2, false)]
    [TestCase(3, false)]
    [TestCase(1, true)]
    public async Task CancellationCompletesMessageAndPreservesSuccessor(int targetChunk, bool singleChunk)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var operation = new CancellationTokenSource();
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { CompleteMessageOnCancellation = true };
        using var channel = new ClientCompletionChannel(peer.Endpoint) { TargetChunk = targetChunk };
        await ConnectAsync(client, channel, peer, timeout.Token);
        var length = singleChunk ? UaTcpTestServer.PayloadCapacity : 2 * UaTcpTestServer.PayloadCapacity + 1;
        var request = RequestWithBodyLength(length);
        var receiving = peer.ServeEndpointsUntilAsync(Followup, timeout.Token);
        var sending = Task.Run(async () => await client.GetEndpointsAsync(request, operation.Token));
        try
        {
            await channel.Entered.Task.WaitAsync(timeout.Token);
            operation.Cancel();
            Assert.That(channel.ActiveSendToken.IsCancellationRequested, Is.False);
        }
        finally { channel.Release.TrySetResult(); }
        var error = await Assert.CatchAsync<OperationCanceledException>(async () => await sending.WaitAsync(timeout.Token));
        Assert.That(error!.CancellationToken, Is.EqualTo(operation.Token));
        var next = await client.GetEndpointsAsync(new() { EndpointUrl = Followup }, timeout.Token);
        var received = await receiving;
        Assert.Multiple(() =>
        {
            Assert.That(received, Has.Count.EqualTo(2));
            Assert.That(received[0].BodyLength, Is.EqualTo(length));
            Assert.That(received[0].Chunks, Is.EqualTo(singleChunk ? 1 : 3));
            Assert.That(((GetEndpointsRequest)received[0].Request).EndpointUrl, Is.EqualTo(request.EndpointUrl));
            Assert.That(next.Endpoints![0].EndpointUrl, Is.EqualTo(Followup));
            Assert.That(client.Channel!.Online, Is.True);
            Assert.That(timeout.IsCancellationRequested, Is.False);
        });
    }

    /// <summary>取消发生在编码前或排队阶段时不发送目标请求，也不制造序号缺口。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CancellationBeforeSubmissionDoesNotSend(bool queued)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var operation = new CancellationTokenSource();
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { CompleteMessageOnCancellation = true };
        await peer.ConnectAsync(client, timeout.Token);
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(1, false, CancellationToken.None, resumeChunk, timeout.Token);
        ((TcpClientChannel)client.Channel!).SetDataHandlingAdapter(adapter);
        var receiving = peer.ServeEndpointsUntilAsync(Followup, timeout.Token);
        var blocker = Task.Run(async () => await client.GetEndpointsAsync(new() { EndpointUrl = "blocker" }, timeout.Token));
        try
        {
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            if (!queued) operation.Cancel();
            var cancelled = client.GetEndpointsAsync(new() { EndpointUrl = "must-not-send" }, operation.Token).AsTask();
            operation.Cancel();
            var error = await Assert.CatchAsync<OperationCanceledException>(async () => await cancelled.WaitAsync(timeout.Token));
            Assert.That(error!.CancellationToken, Is.EqualTo(operation.Token));
        }
        finally { resumeChunk.Set(); }
        await blocker;
        await client.GetEndpointsAsync(new() { EndpointUrl = Followup }, timeout.Token);
        var received = await receiving;
        Assert.That(received, Has.Count.EqualTo(2));
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>显式完成模式不能吞掉真实发送错误，已编码的任意分块失败仍退役通道。</summary>
    [TestCase(1, false)]
    [TestCase(2, false)]
    [TestCase(3, false)]
    [TestCase(1, true)]
    public async Task ActualSubmissionFailureStillRetiresChannel(int targetChunk, bool singleChunk)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { CompleteMessageOnCancellation = true };
        await peer.ConnectAsync(client, timeout.Token);
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(targetChunk, true, CancellationToken.None, resumeChunk, timeout.Token);
        ((TcpClientChannel)client.Channel!).SetDataHandlingAdapter(adapter);
        var length = singleChunk ? UaTcpTestServer.PayloadCapacity : 2 * UaTcpTestServer.PayloadCapacity + 1;
        var sending = Task.Run(async () => await client.GetEndpointsAsync(RequestWithBodyLength(length), timeout.Token));
        try { await adapter.Entered.Task.WaitAsync(timeout.Token); }
        finally { resumeChunk.Set(); }
        var error = await Assert.ThrowsAsync<UaException>(async () => await sending.WaitAsync(timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
        Assert.That(client.Channel!.Online, Is.False);
        Assert.That(adapter.ObservedChunks, Is.EqualTo(targetChunk));
    }

    /// <summary>无论调用者是否有取消令牌，已开始的发送都不能越过原请求期限。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task PendingFrameUsesOriginalDeadline(bool cancellable)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { CompleteMessageOnCancellation = true, OperationTimeout = 1500 };
        using var channel = new ClientCompletionChannel(peer.Endpoint);
        await ConnectAsync(client, channel, peer, timeout.Token);
        var sending = client.GetEndpointsAsync(new() { EndpointUrl = "deadline" }, cancellable ? timeout.Token : CancellationToken.None).AsTask();
        try
        {
            await channel.Entered.Task.WaitAsync(timeout.Token);
            await Assert.ThrowsAsync<TimeoutException>(async () => await sending.WaitAsync(timeout.Token));
            Assert.That(channel.ActiveSendToken.IsCancellationRequested, Is.True);
            Assert.That(channel.Online, Is.False);
            Assert.That(timeout.IsCancellationRequested, Is.False);
        }
        finally { channel.Release.TrySetResult(); }
    }

    /// <summary>构包已消耗的时间计入同一个服务预算，进入真实发送时不能重新获得完整期限。</summary>
    [Test]
    public async Task EncodingTimeReducesCompletionDeadline()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { CompleteMessageOnCancellation = true, OperationTimeout = 3000 };
        using var channel = new ClientCompletionChannel(peer.Endpoint);
        await ConnectAsync(client, channel, peer, timeout.Token);
        using var resumeEncoding = new ManualResetEventSlim();
        var request = new UaDeadlineEncodingRequest(resumeEncoding, timeout.Token);
        var sending = Task.Run(async () => await client.InvokeAsync(request, UaProtocolCodec.ReadGetEndpointsResponse, timeout.Token));
        try
        {
            await request.Entered.Task.WaitAsync(timeout.Token);
            await Task.Delay(2000, timeout.Token);
            resumeEncoding.Set();
            await channel.Entered.Task.WaitAsync(timeout.Token);
            var sendCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var canceled = channel.ActiveSendToken.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), sendCanceled);
            var window = Task.Delay(2000, timeout.Token);
            Assert.That(await Task.WhenAny(sendCanceled.Task, window), Is.SameAs(sendCanceled.Task));
            await Assert.ThrowsAsync<TimeoutException>(async () => await sending);
            Assert.That(channel.ActiveSendToken.IsCancellationRequested, Is.True);
            Assert.That(channel.Online, Is.False);
        }
        finally
        {
            resumeEncoding.Set();
            channel.Release.TrySetResult();
        }
    }

    /// <summary>调用方先取消时仍等真实发送；原期限用尽后返回其原令牌且退出不完整通道。</summary>
    [Test]
    public async Task CancellationDuringBlockedSendKeepsOriginalTokenAtDeadline()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var operation = new CancellationTokenSource();
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { CompleteMessageOnCancellation = true, OperationTimeout = 1500 };
        using var channel = new ClientCompletionChannel(peer.Endpoint);
        await ConnectAsync(client, channel, peer, timeout.Token);
        var sending = client.GetEndpointsAsync(new() { EndpointUrl = "cancelled-deadline" }, operation.Token).AsTask();
        try
        {
            await channel.Entered.Task.WaitAsync(timeout.Token);
            operation.Cancel();
            Assert.That(sending.IsCompleted, Is.False);
            var error = await Assert.CatchAsync<OperationCanceledException>(async () => await sending.WaitAsync(timeout.Token));
            Assert.That(error!.CancellationToken, Is.EqualTo(operation.Token));
            Assert.That(channel.Online, Is.False);
        }
        finally { channel.Release.TrySetResult(); }
    }

    /// <summary>响应等待阶段取消仍返回原令牌，迟到响应不能污染同通道的下一条请求。</summary>
    [Test]
    public async Task CancellationWhileAwaitingResponseKeepsOriginalToken()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var operation = new CancellationTokenSource();
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { CompleteMessageOnCancellation = true };
        await peer.ConnectAsync(client, timeout.Token);
        var pending = client.GetEndpointsAsync(new() { EndpointUrl = "late-response" }, operation.Token).AsTask();
        var first = await peer.ReadRequestAsync(timeout.Token);
        operation.Cancel();
        var error = await Assert.CatchAsync<OperationCanceledException>(async () => await pending.WaitAsync(timeout.Token));
        Assert.That(error!.CancellationToken, Is.EqualTo(operation.Token));
        await peer.ReplyEndpointsAsync(first, timeout.Token);
        var next = client.GetEndpointsAsync(new() { EndpointUrl = Followup }, timeout.Token).AsTask();
        await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
        Assert.That((await next).Endpoints![0].EndpointUrl, Is.EqualTo(Followup));
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>已接收的完整响应因发送阶段取消而被放弃时，等待租约释放其模型并保留观察器副本。</summary>
    [Test]
    public async Task CancellationDisposesResponseReceivedBeforeSendReturns()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var operation = new CancellationTokenSource();
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { CompleteMessageOnCancellation = true };
        using var channel = new ClientCompletionChannel(peer.Endpoint) { PauseAfterWrite = true };
        await ConnectAsync(client, channel, peer, timeout.Token);
        UaTcpMessage? observed = null;
        byte[]? copy = null;
        var decoded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var observer = client.Channel!.ChannelReceived.Subscribe((_, args, _) =>
        {
            if (args.RequestInfo is UaTcpMessage { Header.Type: UaTcpMessageType.Message } message)
            {
                if (observed == null)
                {
                    observed = message;
                    copy = message.CopyContent();
                }
                else nextReceived.TrySetResult();
            }
            return ValueTask.CompletedTask;
        }, prepend: true);
        var pending = client.InvokeAsync(new GetEndpointsRequest { EndpointUrl = "already-decoded" },
            (ref UaBinaryReader reader) =>
            {
                var response = UaProtocolCodec.ReadGetEndpointsResponse(ref reader);
                decoded.TrySetResult();
                return response;
            }, operation.Token).AsTask();
        try
        {
            await channel.Entered.Task.WaitAsync(timeout.Token);
            var first = await peer.ReadRequestAsync(timeout.Token);
            await peer.ReplyEndpointsAsync(first, timeout.Token);
            await decoded.Task.WaitAsync(timeout.Token);
            await peer.SendResponseAsync(UaTcpMessageType.Message, first.RequestId, new GetEndpointsResponse
            {
                ResponseHeader = new() { RequestHandle = first.Request.RequestHeader.RequestHandle },
                Endpoints = Array.Empty<EndpointDescription>()
            }, timeout.Token);
            await nextReceived.Task.WaitAsync(timeout.Token);
            Assert.That(observed!.Response, Is.Not.Null);
            operation.Cancel();
        }
        finally { channel.Release.TrySetResult(); }
        var error = await Assert.CatchAsync<OperationCanceledException>(async () => await pending.WaitAsync(timeout.Token));
        Assert.That(error!.CancellationToken, Is.EqualTo(operation.Token));
        Assert.That(observed!.Response, Is.Null);
        Assert.That(UaTcpHeader.Read(copy!, int.MaxValue), Is.EqualTo(observed.Header));
        var next = client.GetEndpointsAsync(new() { EndpointUrl = Followup }, timeout.Token).AsTask();
        await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
        Assert.That((await next).Endpoints![0].EndpointUrl, Is.EqualTo(Followup));
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>物理连接关闭应取消帧等待，不能等到调用方或响应期限才结束。</summary>
    [Test]
    public async Task ClosingChannelCancelsPendingFrame()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { CompleteMessageOnCancellation = true };
        using var channel = new ClientCompletionChannel(peer.Endpoint);
        await ConnectAsync(client, channel, peer, timeout.Token);
        var sending = client.GetEndpointsAsync(new() { EndpointUrl = "closing" }, CancellationToken.None).AsTask();
        try
        {
            await channel.Entered.Task.WaitAsync(timeout.Token);
            await channel.CloseAsync("Test connection shutdown.", timeout.Token);
            var error = await Assert.ThrowsAsync<UaException>(async () => await sending.WaitAsync(timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
            Assert.That(channel.ActiveSendToken.IsCancellationRequested, Is.True);
        }
        finally { channel.Release.TrySetResult(); }
    }

    /// <summary>安全通道续期和显式Cancel仍使用立即取消规则，不能静默延长它们的发送。</summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task OpeningAndCancelKeepImmediateCancellation(bool opening)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var operation = new CancellationTokenSource();
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { CompleteMessageOnCancellation = true };
        await peer.ConnectAsync(client, timeout.Token);
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(1, true, operation.Token, resumeChunk, timeout.Token);
        ((TcpClientChannel)client.Channel!).SetDataHandlingAdapter(adapter);
        var sending = Task.Run(async () =>
        {
            if (opening)
                await client.OpenSecureChannelAsync(new()
                {
                    RequestType = SecurityTokenRequestType.Renew,
                    SecurityMode = MessageSecurityMode.None,
                    RequestedLifetime = 60000
                }, operation.Token);
            else
                await client.CancelAsync(new() { RequestHandle = 42 }, operation.Token);
        });
        try
        {
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            operation.Cancel();
        }
        finally { resumeChunk.Set(); }
        var error = await Assert.CatchAsync<OperationCanceledException>(async () => await sending.WaitAsync(timeout.Token));
        Assert.That(error!.CancellationToken, Is.EqualTo(operation.Token));
        Assert.That(client.Channel!.Online, Is.False);
    }

    /// <summary>真实会话的Publish构包中取消完成标准Cancel，随后仍可替换订阅并重连恢复同一会话。</summary>
    [Test]
    public async Task CancelledPublishPreservesSubscriptionReplacementAndReconnect()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var operation = new CancellationTokenSource();
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { CompleteMessageOnCancellation = true };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var created = await client.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 3,
            RequestedLifetimeCount = 30,
            PublishingEnabled = true
        }, timeout.Token);
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(1, false, CancellationToken.None, resumeChunk, timeout.Token);
        ((TcpClientChannel)client.Channel!).SetDataHandlingAdapter(adapter);
        var publishing = Task.Run(async () => await client.PublishAsync(new(), operation.Token));
        try
        {
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            operation.Cancel();
        }
        finally { resumeChunk.Set(); }
        var error = await Assert.CatchAsync<OperationCanceledException>(async () => await publishing.WaitAsync(timeout.Token));
        Assert.That(error!.CancellationToken, Is.EqualTo(operation.Token));
        server.Subscriptions.ProcessDueWork();
        Assert.That(server.CaptureSessionSubscriptionSummary(client.AuthenticationToken).Publishes, Is.Zero);
        var deleted = await client.DeleteSubscriptionsAsync(new() { SubscriptionIds = new[] { created.SubscriptionId } }, timeout.Token);
        Assert.That(deleted.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var replacement = await client.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 3,
            RequestedLifetimeCount = 30,
            PublishingEnabled = true
        }, timeout.Token);
        Assert.That(replacement.SubscriptionId, Is.Not.EqualTo(created.SubscriptionId));
        Assert.That(client.Channel!.Online, Is.True);
        await using var recovered = await client.ReconnectAsync(timeout.Token);
        Assert.That(recovered.CompleteMessageOnCancellation, Is.True);
        Assert.That(recovered.AuthenticationToken, Is.EqualTo(client.AuthenticationToken));
        var final = await recovered.DeleteSubscriptionsAsync(new() { SubscriptionIds = new[] { replacement.SubscriptionId } }, timeout.Token);
        Assert.That(final.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
    }

    /// <summary>外部承载自行绑定协议回调与流解析器，真实 TCP 对端验证 HEL、OPN 和服务序号。</summary>
    private static async Task ConnectAsync(UaClient client, ClientCompletionChannel channel, UaTcpTestServer peer,
        CancellationToken cancellationToken)
    {
        channel.Handler = client;
        channel.Config.SetSingleStreamDataHandlingAdapter(() => (SingleStreamDataHandlingAdapter)client.GetDataAdapter());
        var connecting = client.ConnectWebSocketAsync(new Uri(peer.Endpoint), channel,
            static (_, _, _) => throw new InvalidOperationException("Reconnection is not used by this fixture."), cancellationToken).AsTask();
        var accepting = peer.AcceptAsync(cancellationToken);
        if (await Task.WhenAny(connecting, accepting) == connecting) await connecting;
        await accepting;
        await connecting;
    }

    /// <summary>使用实际生成编码器计算头部长度，避免夹具暗含固定协议布局。</summary>
    private static GetEndpointsRequest RequestWithBodyLength(int length)
    {
        var request = new GetEndpointsRequest { EndpointUrl = string.Empty };
        var overhead = UaMessageEncoding.EncodeMessage(request).Length;
        request.EndpointUrl = new string('x', length - overhead);
        return request;
    }
}
