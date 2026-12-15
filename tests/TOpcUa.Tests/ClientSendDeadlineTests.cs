using System;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>发送门后排队的请求须在自己的服务期限内结束，不能在过期后再发出业务。</summary>
public sealed class ClientSendDeadlineTests
{
    /// <summary>实际帧构包屏障保持发送门占用，核对超时先于放行及后继通道仍可用。</summary>
    [Test]
    public async Task QueuedRequestTimesOutBeforeReleaseAndIsNotSentLater()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var observation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { OperationTimeout = 1500 };
        await peer.ConnectAsync(client, timeout.Token);
        var channel = (TcpClientChannel)client.Channel!;
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(1, false, CancellationToken.None, resumeChunk, timeout.Token);
        channel.SetDataHandlingAdapter(adapter);
        var receiving = peer.ServeEndpointsUntilAsync("after-deadline", timeout.Token);
        var first = Task.Run(async () => await client.GetEndpointsAsync(new() { EndpointUrl = "blocked-sender" }, timeout.Token));
        Task<GetEndpointsResponse>? queued = null;
        var completedBeforeRelease = false;
        try
        {
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            queued = client.GetEndpointsAsync(new() { EndpointUrl = "expired-queued-request" }, timeout.Token).AsTask();
            completedBeforeRelease = await Task.WhenAny(queued, Task.Delay(client.OperationTimeout * 3, observation.Token)) == queued;
        }
        finally
        {
            resumeChunk.Set();
            observation.Cancel();
        }
        var firstFailure = await ObserveAsync(first, timeout.Token);
        var queuedFailure = await ObserveAsync(queued!, timeout.Token);
        var following = await client.GetEndpointsAsync(new() { EndpointUrl = "after-deadline" }, timeout.Token);
        var requests = await receiving;
        Assert.Multiple(() =>
        {
            Assert.That(completedBeforeRelease, Is.True, "The response deadline must wake a request waiting for the send gate.");
            Assert.That(firstFailure, Is.Null.Or.TypeOf<TimeoutException>(),
                "The already-submitting request may receive its reply before the shared response timeout scan.");
            Assert.That(queuedFailure, Is.TypeOf<TimeoutException>());
            Assert.That(requests, Has.Count.EqualTo(2), "An expired queued request must not appear on the wire.");
            Assert.That(((GetEndpointsRequest)requests[0].Request).EndpointUrl, Is.EqualTo("blocked-sender"));
            Assert.That(((GetEndpointsRequest)requests[^1].Request).EndpointUrl, Is.EqualTo("after-deadline"));
            Assert.That(following.Endpoints![0].EndpointUrl, Is.EqualTo("after-deadline"));
            Assert.That(channel.Online, Is.True);
            Assert.That(timeout.IsCancellationRequested, Is.False);
        });
    }

    /// <summary>正常排队保持调用时已编码的正文；调用者后续修改同一请求不能改变线上值或独占请求头。</summary>
    [Test]
    public async Task QueuedRequestKeepsItsOriginalEncodedSnapshot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(1, false, CancellationToken.None, resumeChunk, timeout.Token);
        ((TcpClientChannel)client.Channel!).SetDataHandlingAdapter(adapter);
        var receiving = peer.ServeEndpointsUntilAsync("after-snapshot", timeout.Token);
        var first = Task.Run(async () => await client.GetEndpointsAsync(new() { EndpointUrl = "snapshot-blocker" }, timeout.Token));
        Task<GetEndpointsResponse>? queued = null;
        var request = new GetEndpointsRequest
        {
            EndpointUrl = "original-snapshot",
            LocaleIds = new[] { "en-US" },
            RequestHeader = new RequestHeader { AuditEntryId = "original-audit" }
        };
        try
        {
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            queued = client.GetEndpointsAsync(request, timeout.Token).AsTask();
            request.EndpointUrl = "mutated-request";
            request.LocaleIds[0] = "zh-CN";
            request.RequestHeader.AuditEntryId = "mutated-audit";
        }
        finally
        {
            resumeChunk.Set();
        }
        Assert.That((await first.WaitAsync(timeout.Token)).Endpoints![0].EndpointUrl, Is.EqualTo("snapshot-blocker"));
        Assert.That((await queued!.WaitAsync(timeout.Token)).Endpoints![0].EndpointUrl, Is.EqualTo("original-snapshot"));
        await client.GetEndpointsAsync(new() { EndpointUrl = "after-snapshot" }, timeout.Token);
        var requests = await receiving;
        Assert.That(requests, Has.Count.EqualTo(3));
        var received = (GetEndpointsRequest)requests[1].Request;
        Assert.That(received.EndpointUrl, Is.EqualTo("original-snapshot"));
        Assert.That(received.LocaleIds, Is.EqualTo(new[] { "en-US" }));
        Assert.That(received.RequestHeader.AuditEntryId, Is.EqualTo("original-audit"));
        Assert.That(client.Channel!.Online, Is.True);
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>传输先关闭时队列立即收到通道错误，无须等到发送者归还许可，也不将通道关闭误报为服务超时。</summary>
    [Test]
    public async Task ClosedTransportWakesQueuedRequestBeforeSendGateRelease()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var observation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var channel = (TcpClientChannel)client.Channel!;
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(1, false, CancellationToken.None, resumeChunk, timeout.Token);
        channel.SetDataHandlingAdapter(adapter);
        var first = Task.Run(async () => await client.GetEndpointsAsync(new() { EndpointUrl = "closed-blocker" }, timeout.Token));
        Task<GetEndpointsResponse>? queued = null;
        var wokeBeforeRelease = false;
        try
        {
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            queued = client.GetEndpointsAsync(new() { EndpointUrl = "must-not-send-after-close" }, timeout.Token).AsTask();
            peer.CloseConnection();
            wokeBeforeRelease = await Task.WhenAny(queued, Task.Delay(TimeSpan.FromSeconds(3), observation.Token)) == queued;
        }
        finally
        {
            resumeChunk.Set();
            observation.Cancel();
        }
        var firstError = await ObserveAsync(first, timeout.Token);
        var queuedError = await ObserveAsync(queued!, timeout.Token);
        Assert.That(wokeBeforeRelease, Is.True);
        Assert.That(queuedError, Is.TypeOf<UaException>());
        Assert.That(((UaException)queuedError!).StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
        Assert.That(firstError, Is.Not.Null);
        Assert.That(adapter.ObservedChunks, Is.EqualTo(1));
        Assert.That(channel.ClosedToken.IsCancellationRequested, Is.True);
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>公开同步编码扩展耗尽原请求期限时，即使发送门空闲也拒绝开始构包并保持后继请求健康。</summary>
    [Test]
    public async Task RequestExpiredDuringEncodingIsNeverSubmitted()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { OperationTimeout = 1000 };
        await peer.ConnectAsync(client, timeout.Token);
        using var resumeEncoding = new ManualResetEventSlim();
        var request = new UaDeadlineEncodingRequest(resumeEncoding, timeout.Token);
        var receiving = peer.ServeEndpointsUntilAsync("after-slow-encoding", timeout.Token);
        var pending = Task.Run(async () => await client.InvokeAsync(request, UaProtocolCodec.ReadGetEndpointsResponse, timeout.Token));
        try
        {
            await request.Entered.Task.WaitAsync(timeout.Token);
            await Task.Delay(client.OperationTimeout + 300, timeout.Token);
            Assert.That(pending.IsCompleted, Is.False);
        }
        finally
        {
            resumeEncoding.Set();
        }
        var error = await ObserveAsync(pending, timeout.Token);
        var following = await client.GetEndpointsAsync(new() { EndpointUrl = "after-slow-encoding" }, timeout.Token);
        var requests = await receiving;
        Assert.That(error, Is.TypeOf<TimeoutException>());
        Assert.That(requests, Has.Count.EqualTo(1));
        Assert.That(((GetEndpointsRequest)requests[0].Request).EndpointUrl, Is.EqualTo("after-slow-encoding"));
        Assert.That(following.Endpoints![0].EndpointUrl, Is.EqualTo("after-slow-encoding"));
        Assert.That(client.Channel!.Online, Is.True);
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>续期请求还在等待开通许可时使用自己的期限，不能等待另一条已提交的续期退出后才超时。</summary>
    [Test]
    public async Task OpeningRequestTimesOutBeforeTheOpeningGateIsReleased()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var observation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using var server = new UaServer("urn:topcua:deadline-server");
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { OperationTimeout = 1500 };
        await client.ConnectAsync(endpoint, timeout.Token);
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(1, false, CancellationToken.None, resumeChunk, timeout.Token);
        ((TcpClientChannel)client.Channel!).SetDataHandlingAdapter(adapter);
        var first = Task.Run(async () => await client.OpenSecureChannelAsync(new OpenSecureChannelRequest
        {
            RequestType = SecurityTokenRequestType.Renew,
            SecurityMode = MessageSecurityMode.None,
            RequestedLifetime = 60000
        }, timeout.Token));
        Task<OpenSecureChannelResponse>? queued = null;
        var completedBeforeRelease = false;
        try
        {
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            queued = client.OpenSecureChannelAsync(new OpenSecureChannelRequest
            {
                RequestType = SecurityTokenRequestType.Renew,
                SecurityMode = MessageSecurityMode.None,
                RequestedLifetime = 60000
            }, timeout.Token).AsTask();
            completedBeforeRelease = await Task.WhenAny(queued, Task.Delay(client.OperationTimeout * 3, observation.Token)) == queued;
        }
        finally
        {
            resumeChunk.Set();
            observation.Cancel();
        }
        var firstFailure = await ObserveAsync(first, timeout.Token);
        var queuedFailure = await ObserveAsync(queued!, timeout.Token);
        Assert.Multiple(() =>
        {
            Assert.That(completedBeforeRelease, Is.True);
            Assert.That(queuedFailure, Is.TypeOf<TimeoutException>());
            Assert.That(firstFailure, Is.Null.Or.TypeOf<TimeoutException>());
            Assert.That(adapter.ObservedChunks, Is.EqualTo(1));
            Assert.That(timeout.IsCancellationRequested, Is.False);
        });
    }

    /// <summary>统一收取测试自有请求的结果，断言之前不留下未观察的异常任务。</summary>
    private static async Task<Exception?> ObserveAsync<T>(Task<T> request, CancellationToken token)
    {
        try
        {
            await request.WaitAsync(token);
            return null;
        }
        catch (Exception error)
        {
            return error;
        }
    }
}
