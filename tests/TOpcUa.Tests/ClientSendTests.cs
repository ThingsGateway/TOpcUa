using System;
using System.Buffers.Binary;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 通过真实 Foundation TCP 验证客户端发送配额、消息提交与取消阶段的连接所有权。
/// </summary>
public sealed class ClientSendTests
{
    /// <summary>
    /// 后继业务标记同时证明连接仍可用和被拒绝消息没有写出任何前缀。
    /// </summary>
    private const string Followup = "after-send-review";

    /// <summary>
    /// ACK 的块数与正文预算取最小值，零和最大无符号值不制造意外拒绝或溢出。
    /// </summary>
    [TestCase(1u, 0u, UaTcpTestServer.PayloadCapacity, true, TestName = "ClientQuota_OneChunkExact")]
    [TestCase(1u, 0u, UaTcpTestServer.PayloadCapacity + 1, false, TestName = "ClientQuota_OneChunkOverflow")]
    [TestCase(2u, 0u, 2 * UaTcpTestServer.PayloadCapacity, true, TestName = "ClientQuota_TwoChunksExact")]
    [TestCase(2u, 0u, 2 * UaTcpTestServer.PayloadCapacity + 1, false, TestName = "ClientQuota_TwoChunksOverflow")]
    [TestCase(0u, 0u, 2 * UaTcpTestServer.PayloadCapacity + 1, true, TestName = "ClientQuota_UnlimitedChunks")]
    [TestCase(uint.MaxValue, uint.MaxValue, 2 * UaTcpTestServer.PayloadCapacity + 1, true, TestName = "ClientQuota_MaximumCountNoOverflow")]
    [TestCase(2u, (uint)UaTcpTestServer.PayloadCapacity - 1, UaTcpTestServer.PayloadCapacity - 1, true, TestName = "ClientQuota_MessageLimitExact")]
    [TestCase(2u, (uint)UaTcpTestServer.PayloadCapacity - 1, UaTcpTestServer.PayloadCapacity, false, TestName = "ClientQuota_MessageLimitOverflow")]
    public async Task ClientHonorsAcknowledgedSendQuotas(uint maximumChunks, uint maximumMessage, int bodyLength, bool accepted)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token, maximumMessage, maximumChunks);
        var receiving = peer.ServeEndpointsUntilAsync(Followup, timeout.Token);
        var request = RequestWithBodyLength(bodyLength);
        UaException? rejected = null;
        GetEndpointsResponse? response = null;
        try
        {
            response = await client.GetEndpointsAsync(request, timeout.Token);
        }
        catch (UaException exception)
        {
            rejected = exception;
        }
        var followup = await client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = Followup }, timeout.Token);
        var received = await receiving;
        Assert.That(followup.Endpoints![0].EndpointUrl, Is.EqualTo(Followup));
        Assert.That(received, Has.Count.EqualTo(accepted ? 2 : 1));
        if (accepted)
        {
            Assert.That(rejected, Is.Null);
            Assert.That(response!.Endpoints![0].EndpointUrl, Is.EqualTo(request.EndpointUrl));
            Assert.That(received[0].BodyLength, Is.EqualTo(bodyLength));
            Assert.That(received[0].Chunks, Is.EqualTo((bodyLength + UaTcpTestServer.PayloadCapacity - 1) / UaTcpTestServer.PayloadCapacity));
        }
        else
        {
            Assert.That(rejected, Is.Not.Null);
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadRequestTooLarge));
            Assert.That(response, Is.Null);
        }
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>
    /// 单块及多块提交推进序号后失败必须结束通道，保留原取消结果并阻止排队请求继续发送。
    /// </summary>
    [TestCase(1, false, false, TestName = "ClientSendFailure_FirstChunk")]
    [TestCase(2, false, false, TestName = "ClientSendFailure_MiddleChunk")]
    [TestCase(3, false, false, TestName = "ClientSendFailure_FinalChunk")]
    [TestCase(1, true, false, TestName = "ClientSendCancel_FirstChunk")]
    [TestCase(2, true, false, TestName = "ClientSendCancel_MiddleChunk")]
    [TestCase(3, true, false, TestName = "ClientSendCancel_FinalChunk")]
    [TestCase(1, false, true, TestName = "ClientSendFailure_SingleChunk")]
    [TestCase(1, true, true, TestName = "ClientSendCancel_SingleChunk")]
    public async Task ClientRetiresChannelAfterFailedChunkSubmission(int targetChunk, bool cancel, bool singleChunk)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var operation = new CancellationTokenSource();
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var channel = (TcpClientChannel)client.Channel!;
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(targetChunk, true, operation.Token, resumeChunk, timeout.Token);
        channel.SetDataHandlingAdapter(adapter);
        var bodyLength = singleChunk ? UaTcpTestServer.PayloadCapacity : 2 * UaTcpTestServer.PayloadCapacity + 1;
        var sending = Task.Run(async () => await client.GetEndpointsAsync(RequestWithBodyLength(bodyLength), operation.Token));
        Task<GetEndpointsResponse>? queued = null;
        try
        {
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            for (var index = 1; index < targetChunk; index++)
            {
                var prefix = await peer.ReadFrameAsync(timeout.Token);
                Assert.That(prefix.AsSpan(0, 4).SequenceEqual("MSGC"u8), Is.True);
                Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(prefix.AsSpan(16)), Is.EqualTo((uint)index + 1));
            }
            queued = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = "queued-after-failure" }, timeout.Token).AsTask();
            if (cancel)
            {
                operation.Cancel();
            }
        }
        finally
        {
            resumeChunk.Set();
        }
        if (cancel)
        {
            var error = await Assert.CatchAsync<OperationCanceledException>(async () => await sending.WaitAsync(timeout.Token));
            Assert.That(error!.CancellationToken, Is.EqualTo(operation.Token));
        }
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await sending.WaitAsync(timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
        }
        Assert.That(channel.Online, Is.False);
        Assert.That(channel.ClosedToken.IsCancellationRequested, Is.True);
        Assert.That(await peer.ReadClosureAsync(timeout.Token), Is.Zero, "A queued request must not write bytes after a failed message submission.");
        var queuedError = await Assert.ThrowsAsync<UaException>(async () => await queued!.WaitAsync(timeout.Token));
        Assert.That(queuedError!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
        Assert.That(adapter.ObservedChunks, Is.EqualTo(targetChunk));
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>
    /// 未进入消息构包的取消不结束通道，等待发送许可和预先取消均不产生线上序号缺口。
    /// </summary>
    [TestCase(false, TestName = "ClientSendCancel_BeforeInvocation")]
    [TestCase(true, TestName = "ClientSendCancel_WaitingForSendGate")]
    public async Task ClientCancellationBeforeSubmissionPreservesTheChannel(bool waitForGate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var operation = new CancellationTokenSource();
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(1, false, CancellationToken.None, resumeChunk, timeout.Token);
        var channel = (TcpClientChannel)client.Channel!;
        channel.SetDataHandlingAdapter(adapter);
        var receiving = peer.ServeEndpointsUntilAsync(Followup, timeout.Token);
        var first = Task.Run(async () => await client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = "first" }, timeout.Token));
        try
        {
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            if (!waitForGate)
            {
                operation.Cancel();
            }
            var cancelled = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = "must-not-send" }, operation.Token).AsTask();
            operation.Cancel();
            var error = await Assert.CatchAsync<OperationCanceledException>(async () => await cancelled.WaitAsync(timeout.Token));
            Assert.That(error!.CancellationToken, Is.EqualTo(operation.Token));
        }
        finally
        {
            resumeChunk.Set();
        }
        Assert.That((await first).Endpoints![0].EndpointUrl, Is.EqualTo("first"));
        var followup = await client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = Followup }, timeout.Token);
        var received = await receiving;
        Assert.That(followup.Endpoints![0].EndpointUrl, Is.EqualTo(Followup));
        Assert.That(received, Has.Count.EqualTo(2));
        Assert.That(adapter.ObservedChunks, Is.EqualTo(2));
        Assert.That(client.Channel!.Online, Is.True);
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>
    /// 完整消息已提交后只取消等待，迟到响应不能污染后继请求或导致不必要的断线。
    /// </summary>
    [Test]
    public async Task ClientCancellationWhileWaitingForResponsePreservesTheChannel()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var operation = new CancellationTokenSource();
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var waiting = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = "late-response" }, operation.Token).AsTask();
        var first = await peer.ReadRequestAsync(timeout.Token);
        operation.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await waiting.WaitAsync(timeout.Token));
        await peer.ReplyEndpointsAsync(first, timeout.Token);
        var receiving = peer.ServeEndpointsUntilAsync(Followup, timeout.Token);
        var followup = await client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = Followup }, timeout.Token);
        var received = await receiving;
        Assert.That(followup.Endpoints![0].EndpointUrl, Is.EqualTo(Followup));
        Assert.That(received, Has.Count.EqualTo(1));
        Assert.That(received[0].RequestId, Is.Not.EqualTo(first.RequestId));
        Assert.That(client.Channel!.Online, Is.True);
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>
    /// 首条小缓冲、单块或多块发送受阻时排队不同正文，后续编码及实际发送均不能覆盖在途请求。
    /// </summary>
    [TestCase(false, false, TestName = nameof(ConcurrentQueuedMessagesRetainEncodedBodies))]
    [TestCase(true, false, TestName = "ConcurrentQueuedSingleChunkMessagesRetainEncodedBodies")]
    [TestCase(true, true, TestName = "ConcurrentQueuedSmallMessagesRetainEncodedBodies")]
    public async Task ConcurrentQueuedMessagesRetainEncodedBodies(bool singleChunk, bool smallBuffer)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(1, false, CancellationToken.None, resumeChunk, timeout.Token);
        ((TcpClientChannel)client.Channel!).SetDataHandlingAdapter(adapter);
        var receiving = peer.ServeEndpointsUntilAsync(Followup, timeout.Token);
        var bodyLength = smallBuffer ? 256 : singleChunk ? UaTcpTestServer.PayloadCapacity : 2 * UaTcpTestServer.PayloadCapacity + 1;
        var template = RequestWithBodyLength(bodyLength);
        var expected = new string[8];
        var pending = new Task<GetEndpointsResponse>[expected.Length];
        for (var index = 0; index < expected.Length; index++)
            expected[index] = new string((char)('a' + index), template.EndpointUrl!.Length);
        pending[0] = Task.Run(async () => await client.GetEndpointsAsync(
            new GetEndpointsRequest { EndpointUrl = expected[0] }, timeout.Token));
        try
        {
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            for (var index = 1; index < pending.Length; index++)
                pending[index] = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = expected[index] }, timeout.Token).AsTask();
            for (var index = 0; index < pending.Length; index++)
                Array.Clear(UaMessageEncoding.EncodeMessage(new GetEndpointsRequest { EndpointUrl = expected[index] }));
        }
        finally
        {
            resumeChunk.Set();
        }
        var responses = await Task.WhenAll(pending).WaitAsync(timeout.Token);
        for (var index = 0; index < responses.Length; index++)
            Assert.That(responses[index].Endpoints![0].EndpointUrl, Is.EqualTo(expected[index]));
        var followup = await client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = Followup }, timeout.Token);
        var received = await receiving;
        Assert.That(followup.Endpoints![0].EndpointUrl, Is.EqualTo(Followup));
        Assert.That(received, Has.Count.EqualTo(expected.Length + 1));
        var seen = new bool[expected.Length];
        for (var index = 0; index < expected.Length; index++)
        {
            var request = (GetEndpointsRequest)received[index].Request;
            var identity = Array.IndexOf(expected, request.EndpointUrl);
            Assert.That(identity, Is.InRange(0, expected.Length - 1));
            Assert.That(seen[identity], Is.False);
            seen[identity] = true;
            Assert.That(received[index].Chunks, Is.EqualTo(singleChunk ? 1 : 3));
            Assert.That(received[index].BodyLength, Is.EqualTo(bodyLength));
        }
        Assert.That(seen, Is.All.True);
        Assert.That(client.Channel!.Online, Is.True);
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>
    /// 较大前缀已编码后的失败不提交半条消息，也不污染仍待响应和随后完整提交的请求。
    /// </summary>
    [TestCase(false, TestName = "ClientEncodingFailure_InvalidUtf16PreservesPendingRequest")]
    [TestCase(true, TestName = "ClientEncodingFailure_ArrayLimitPreservesPendingRequest")]
    public async Task ClientEncodingFailurePreservesPendingAndFollowingRequests(bool arrayLimit)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var firstRequest = RequestWithBodyLength(2 * UaTcpTestServer.PayloadCapacity + 1);
        var first = client.GetEndpointsAsync(firstRequest, timeout.Token).AsTask();
        var receivedFirst = await peer.ReadRequestAsync(timeout.Token);
        Assert.That(((GetEndpointsRequest)receivedFirst.Request).EndpointUrl, Is.EqualTo(firstRequest.EndpointUrl));
        Assert.That(receivedFirst.Chunks, Is.EqualTo(3));
        var invalid = new GetEndpointsRequest
        {
            EndpointUrl = new string('e', 2 * UaTcpTestServer.PayloadCapacity),
            LocaleIds = arrayLimit ? new string[UaEncodingLimits.Default.MaxArrayLength + 1] : new[] { "\uD800" }
        };
        if (arrayLimit)
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await client.GetEndpointsAsync(invalid, timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        }
        else
        {
            await Assert.ThrowsAsync<EncoderFallbackException>(async () => await client.GetEndpointsAsync(invalid, timeout.Token));
        }
        Assert.That(first.IsCompleted, Is.False);
        var following = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = Followup }, timeout.Token).AsTask();
        var receivedFollowing = await peer.ReadRequestAsync(timeout.Token);
        Assert.That(((GetEndpointsRequest)receivedFollowing.Request).EndpointUrl, Is.EqualTo(Followup));
        Assert.That(receivedFollowing.RequestId, Is.Not.EqualTo(receivedFirst.RequestId));
        Assert.That(receivedFollowing.Chunks, Is.EqualTo(1));
        await peer.ReplyEndpointsAsync(receivedFollowing, timeout.Token);
        Assert.That((await following.WaitAsync(timeout.Token)).Endpoints![0].EndpointUrl, Is.EqualTo(Followup));
        Assert.That(first.IsCompleted, Is.False);
        await peer.ReplyEndpointsAsync(receivedFirst, timeout.Token);
        Assert.That((await first.WaitAsync(timeout.Token)).Endpoints![0].EndpointUrl, Is.EqualTo(firstRequest.EndpointUrl));
        Assert.That(client.Channel!.Online, Is.True);
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>
    /// UTF8 单字节填充使线上服务正文精确命中预算，固定请求头与客户端独占头具有相同编码尺寸。
    /// </summary>
    private static GetEndpointsRequest RequestWithBodyLength(int length)
    {
        var request = new GetEndpointsRequest { EndpointUrl = string.Empty };
        var overhead = UaMessageEncoding.EncodeMessage(request).Length;
        request.EndpointUrl = new string('x', length - overhead);
        return request;
    }
}
