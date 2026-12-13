using System;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>同一响应类型反复经历成功、故障和取消，检查请求状态复用不会串接结果或取消来源。</summary>
public sealed class ClientRequestReuseTests
{
    /// <summary>自定义解码器在接收回调内抛出的原异常只结束本次请求，后继请求和已返回模型继续有效。</summary>
    [Test]
    public async Task CustomResponseDecoderFailurePreservesFollowingRequests()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var expected = new InvalidOperationException("The custom decoder rejected the response.");
        var rejected = client.InvokeAsync<GetEndpointsResponse>(new GetEndpointsRequest { EndpointUrl = "rejected" },
            (ref UaBinaryReader reader) =>
            {
                _ = UaProtocolCodec.ReadGetEndpointsResponse(ref reader);
                throw expected;
            }, timeout.Token).AsTask();
        await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(async () => await rejected);
        Assert.That(actual, Is.SameAs(expected));
        var recovered = client.InvokeAsync(new GetEndpointsRequest { EndpointUrl = "recovered" },
            static (ref UaBinaryReader reader) => UaProtocolCodec.ReadGetEndpointsResponse(ref reader), timeout.Token).AsTask();
        await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
        var response = await recovered;
        Assert.That(response.Endpoints![0].EndpointUrl, Is.EqualTo("recovered"));
        var next = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = "next" }, timeout.Token).AsTask();
        await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
        Assert.That((await next).Endpoints![0].EndpointUrl, Is.EqualTo("next"));
        Assert.That(response.Endpoints[0].EndpointUrl, Is.EqualTo("recovered"));
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>同一请求并发发送时，各头独立关联响应；后续修改调用方选项不污染已经编码的头。</summary>
    [Test]
    public async Task SharedRequestPreservesIndependentInFlightHeaders()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var header = new RequestHeader { AuditEntryId = "first", TimeoutHint = 12000, ReturnDiagnostics = 31 };
        var request = new GetEndpointsRequest { RequestHeader = header, EndpointUrl = "shared" };
        var first = client.GetEndpointsAsync(request, timeout.Token).AsTask();
        var firstWire = await peer.ReadRequestAsync(timeout.Token);
        header.AuditEntryId = "second";
        header.TimeoutHint = 14000;
        var second = client.GetEndpointsAsync(request, timeout.Token).AsTask();
        var secondWire = await peer.ReadRequestAsync(timeout.Token);
        Assert.That(firstWire.Request.RequestHeader.AuditEntryId, Is.EqualTo("first"));
        Assert.That(firstWire.Request.RequestHeader.TimeoutHint, Is.EqualTo(12000));
        Assert.That(secondWire.Request.RequestHeader.AuditEntryId, Is.EqualTo("second"));
        Assert.That(secondWire.Request.RequestHeader.TimeoutHint, Is.EqualTo(14000));
        Assert.That(firstWire.Request.RequestHeader.ReturnDiagnostics, Is.EqualTo(31));
        Assert.That(secondWire.Request.RequestHeader.ReturnDiagnostics, Is.EqualTo(31));
        Assert.That(firstWire.Request.RequestHeader.RequestHandle, Is.Not.EqualTo(secondWire.Request.RequestHeader.RequestHandle));
        Assert.That(request.RequestHeader, Is.SameAs(header));
        Assert.That(header.RequestHandle, Is.Zero);
        Assert.That(header.Timestamp, Is.EqualTo(default(DateTime)));
        await peer.ReplyEndpointsAsync(secondWire, timeout.Token);
        var secondResult = await second;
        Assert.That(first.IsCompleted, Is.False);
        await peer.ReplyEndpointsAsync(firstWire, timeout.Token);
        var firstResult = await first;
        Assert.That(firstResult.ResponseHeader.RequestHandle, Is.EqualTo(firstWire.Request.RequestHeader.RequestHandle));
        Assert.That(secondResult.ResponseHeader.RequestHandle, Is.EqualTo(secondWire.Request.RequestHeader.RequestHandle));
        Assert.That(firstResult.Endpoints![0].EndpointUrl, Is.EqualTo("shared"));
        Assert.That(secondResult.Endpoints![0].EndpointUrl, Is.EqualTo("shared"));
    }

    /// <summary>自定义及派生请求的公开编码器仍接收独占头，后继调用不得覆盖其保留的关联信息。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CustomRequestRetainsOwnedHeaderAndDispatch(bool derived)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var custom = derived ? null : new UaHeaderCaptureRequest();
        var subtype = derived ? new UaDerivedHeaderCaptureRequest { RequestHeader = new RequestHeader() } : null;
        IUaServiceRequest request = custom is null ? subtype! : custom;
        var original = request.RequestHeader;
        original.AuditEntryId = "retained";
        var first = client.InvokeAsync(request, UaProtocolCodec.ReadGetEndpointsResponse, timeout.Token).AsTask();
        var firstWire = await peer.ReadRequestAsync(timeout.Token);
        var firstHeader = custom?.CapturedHeader ?? subtype!.CapturedHeader;
        Assert.That(firstHeader, Is.Not.Null.And.Not.SameAs(original));
        Assert.That(firstHeader!.RequestHandle, Is.EqualTo(firstWire.Request.RequestHeader.RequestHandle));
        Assert.That(firstWire.Request.RequestHeader.AuditEntryId, Is.EqualTo("retained"));
        Assert.That(((GetEndpointsRequest)firstWire.Request).EndpointUrl, Is.EqualTo(derived ? "derived" : "custom"));
        original.AuditEntryId = "following";
        var second = client.InvokeAsync(request, UaProtocolCodec.ReadGetEndpointsResponse, timeout.Token).AsTask();
        var secondWire = await peer.ReadRequestAsync(timeout.Token);
        var secondHeader = custom?.CapturedHeader ?? subtype!.CapturedHeader;
        Assert.That(secondHeader, Is.Not.Null.And.Not.SameAs(firstHeader));
        Assert.That(firstHeader.AuditEntryId, Is.EqualTo("retained"));
        Assert.That(secondHeader!.AuditEntryId, Is.EqualTo("following"));
        Assert.That(secondHeader.RequestHandle, Is.Not.EqualTo(firstHeader.RequestHandle));
        Assert.That(request.RequestHeader, Is.SameAs(original));
        Assert.That(original.RequestHandle, Is.Zero);
        await peer.ReplyEndpointsAsync(secondWire, timeout.Token);
        await second;
        await peer.ReplyEndpointsAsync(firstWire, timeout.Token);
        await first;
        Assert.That(firstHeader.RequestHandle, Is.EqualTo(firstWire.Request.RequestHeader.RequestHandle));
        Assert.That(firstHeader.AuditEntryId, Is.EqualTo("retained"));
    }

    /// <summary>直接等待和转换为 Task 都仅消费一次，迟到响应及异常之后继续取得独立的完整结果。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ReusedRequestsPreserveResultsAndErrors(bool convertToTask)
    {
        const int rounds = 16;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        GetEndpointsResponse? retained = null;
        for (var round = 0; round < rounds; round++)
        {
            using var operation = new CancellationTokenSource();
            var pending = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = "cancelled" }, operation.Token);
            if (convertToTask) pending = new(pending.AsTask());
            var cancelled = await peer.ReadRequestAsync(timeout.Token);
            operation.Cancel();
            var cancellation = await Assert.CatchAsync<OperationCanceledException>(async () => await pending);
            Assert.That(cancellation!.CancellationToken, Is.EqualTo(CancellationToken.None));
            await peer.ReplyEndpointsAsync(cancelled, timeout.Token);

            pending = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = "service-fault" }, timeout.Token);
            if (convertToTask) pending = new(pending.AsTask());
            var faulted = await peer.ReadRequestAsync(timeout.Token);
            await peer.SendResponseAsync(UaTcpMessageType.Message, faulted.RequestId, new ServiceFault
            {
                ResponseHeader = new()
                {
                    RequestHandle = faulted.Request.RequestHeader.RequestHandle,
                    ServiceResult = UaStatusCodes.BadNotSupported
                }
            }, timeout.Token);
            var fault = await Assert.ThrowsAsync<UaException>(async () => await pending);
            Assert.That(fault!.StatusCode, Is.EqualTo(UaStatusCodes.BadNotSupported));
            Assert.That(fault.IsServiceResponse, Is.True);

            pending = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = "wrong-handle" }, timeout.Token);
            if (convertToTask) pending = new(pending.AsTask());
            var invalid = await peer.ReadRequestAsync(timeout.Token);
            await peer.SendResponseAsync(UaTcpMessageType.Message, invalid.RequestId, new GetEndpointsResponse
            {
                ResponseHeader = new() { RequestHandle = invalid.Request.RequestHeader.RequestHandle + 1 },
                Endpoints = Array.Empty<EndpointDescription>()
            }, timeout.Token);
            var decoding = await Assert.ThrowsAsync<UaException>(async () => await pending);
            Assert.That(decoding!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
            Assert.That(decoding.IsServiceResponse, Is.False);

            var identity = "success-" + round;
            pending = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = identity }, timeout.Token);
            if (convertToTask) pending = new(pending.AsTask());
            var accepted = await peer.ReadRequestAsync(timeout.Token);
            await peer.ReplyEndpointsAsync(accepted, timeout.Token);
            var response = await pending;
            Assert.That(response.Endpoints, Has.Length.EqualTo(1));
            Assert.That(response.Endpoints![0].EndpointUrl, Is.EqualTo(identity));
            retained ??= response;
        }
        Assert.That(retained!.Endpoints![0].EndpointUrl, Is.EqualTo("success-0"));
        Assert.That(client.Channel!.Online, Is.True);
    }
}
