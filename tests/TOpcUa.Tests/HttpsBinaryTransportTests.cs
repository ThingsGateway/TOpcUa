using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>验证HTTPS Binary的线上头、关联、配额、失败恢复和借用资源，不绕过源生成编解码。</summary>
public sealed class HttpsBinaryTransportTests
{
    /// <summary>包含路径和查询参数的原端点必须完整保留，不能改为TCP或固定根路径。</summary>
    private static readonly Uri Endpoint = new("https://ua.example.test/ua/binary?tenant=sample");

    /// <summary>验收时间限制只约束本例资源，不替代被测请求本身的期限。</summary>
    private static readonly TimeSpan TestBudget = TimeSpan.FromSeconds(15);

    /// <summary>不同负载标记用于区分共享请求、正常后继和错误输出。</summary>
    private const int SampleValue = 42, SuccessorValue = 93, ConcurrentCount = 8;

    /// <summary>并发同一请求使用独占头；固定令牌、诊断及附加头不污染调用方对象。</summary>
    [TestCase(false, TestName = "HttpsHeaders_PerRequestToken")]
    [TestCase(true, TestName = "HttpsHeaders_FixedToken")]
    public async Task ConcurrentCallsOwnTheirHeadersAndDecodeOnlyTheirMatchingResponses(bool fixedToken)
    {
        using var budget = new CancellationTokenSource(TestBudget);
        var clock = new CertificateClock(CertificateFixture.Now);
        var original = new RequestHeader
        {
            AuthenticationToken = new UaNodeId("request-session", 1),
            RequestHandle = uint.MaxValue,
            Timestamp = DateTime.UnixEpoch,
            TimeoutHint = 4000,
            ReturnDiagnostics = 3,
            AuditEntryId = "audit-original",
            AdditionalHeader = UaMessageEncoding.EncodeExtension(new ReadValueId { NodeId = UaNodeIds.NamespaceArray })
        };
        var request = NewRequest();
        request.RequestHeader = original;
        var handles = new ConcurrentDictionary<uint, byte>();
        var bodies = new ConcurrentBag<ReadOnlyMemory<byte>>();
        var arrived = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            Assert.That(message.Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(message.RequestUri, Is.EqualTo(Endpoint));
            Assert.That(message.Content!.Headers.ContentType!.MediaType, Is.EqualTo("application/octet-stream"));
            Assert.That(message.Headers.Accept.Single().MediaType, Is.EqualTo("application/octet-stream"));
            Assert.That(message.Content.Headers.GetValues("OPCUA-SecurityPolicy").Single(), Is.EqualTo(UaSecurityPolicies.Basic256Sha256));
            using var capture = new HttpsBinaryRequestCapture();
            await message.Content.CopyToAsync(capture, token);
            bodies.Add(capture.Body);
            var received = DecodeRequest(capture.Body.Span);
            var header = received.RequestHeader;
            Assert.That(header.RequestHandle, Is.Not.Zero);
            Assert.That(handles.TryAdd(header.RequestHandle, 0), Is.True);
            Assert.That(header.AuthenticationToken, Is.EqualTo(new UaNodeId(fixedToken ? "fixed-session" : "request-session", 1)));
            Assert.That(header.Timestamp, Is.EqualTo(CertificateFixture.Now.UtcDateTime));
            Assert.That(header.TimeoutHint, Is.EqualTo(original.TimeoutHint));
            Assert.That(header.ReturnDiagnostics, Is.EqualTo(original.ReturnDiagnostics));
            Assert.That(header.AuditEntryId, Is.EqualTo(original.AuditEntryId));
            Assert.That(header.AdditionalHeader.Body, Is.EqualTo(original.AdditionalHeader.Body));
            Assert.That(received.NodesToRead!.Single().NodeId, Is.EqualTo(UaNodeIds.NamespaceArray));
            if (Interlocked.Increment(ref arrived) == ConcurrentCount) release.TrySetResult();
            await release.Task.WaitAsync(token);
            return Reply(EncodeResponse(header.RequestHandle, checked((int)header.RequestHandle)));
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http, new()
        {
            TimeProvider = clock,
            SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256,
            AuthenticationToken = fixedToken ? new UaNodeId("fixed-session", 1) : default
        });
        var pending = Enumerable.Range(0, ConcurrentCount).Select(_ => transport.ReadAsync(request, budget.Token).AsTask()).ToArray();
        var results = await Task.WhenAll(pending);
        Assert.That(results.Select(Value).OrderBy(value => value), Is.EqualTo(handles.Keys.Select(value => (int)value).OrderBy(value => value)));
        Assert.That(request.RequestHeader, Is.SameAs(original));
        Assert.That(original.RequestHandle, Is.EqualTo(uint.MaxValue));
        Assert.That(original.Timestamp, Is.EqualTo(DateTime.UnixEpoch));
        Assert.That(original.AuthenticationToken, Is.EqualTo(new UaNodeId("request-session", 1)));
        Assert.That(bodies.All(body => body.Span.IndexOfAnyExcept((byte)0) == -1), Is.True, "Owned request bodies must be cleared after sending.");
        Assert.That(handler.Calls, Is.EqualTo(ConcurrentCount));
    }

    /// <summary>错误编码、句柄、故障严重度和不完整消息必须准确拒绝；同实例后继成功且无重放。</summary>
    [TestCase("wrong-type", UaStatusCodes.BadDecodingError, TestName = "HttpsResponse_WrongType")]
    [TestCase("string-id", UaStatusCodes.BadDecodingError, TestName = "HttpsResponse_StringEncodingId")]
    [TestCase("namespace-id", UaStatusCodes.BadDecodingError, TestName = "HttpsResponse_NonzeroNamespace")]
    [TestCase("wrong-handle", UaStatusCodes.BadDecodingError, TestName = "HttpsResponse_WrongHandle")]
    [TestCase("bad-result", UaStatusCodes.BadUserAccessDenied, TestName = "HttpsResponse_ServiceFailure")]
    [TestCase("fault", UaStatusCodes.BadNotWritable, TestName = "HttpsResponse_ServiceFault")]
    [TestCase("fault-good", UaStatusCodes.BadDecodingError, TestName = "HttpsResponse_GoodServiceFault")]
    [TestCase("fault-uncertain", UaStatusCodes.BadDecodingError, TestName = "HttpsResponse_UncertainServiceFault")]
    [TestCase("fault-handle", UaStatusCodes.BadDecodingError, TestName = "HttpsResponse_FaultHandle")]
    [TestCase("fault-tail", UaStatusCodes.BadDecodingError, TestName = "HttpsResponse_FaultTrailingByte")]
    [TestCase("empty", UaStatusCodes.BadDecodingError, TestName = "HttpsResponse_Empty")]
    [TestCase("truncated", UaStatusCodes.BadDecodingError, TestName = "HttpsResponse_Truncated")]
    [TestCase("tail", UaStatusCodes.BadDecodingError, TestName = "HttpsResponse_TrailingByte")]
    [TestCase("length-short", UaStatusCodes.BadDecodingError, TestName = "HttpsResponse_DeclaredShorter")]
    [TestCase("length-long", UaStatusCodes.BadDecodingError, TestName = "HttpsResponse_DeclaredLonger")]
    public async Task InvalidBinaryResponsesAreRejectedWithoutReplayAndAllowASuccessor(string fault, uint status)
    {
        HttpsBinaryStream? stream = null;
        var submitted = 0;
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            var request = DecodeRequest(await message.Content!.ReadAsByteArrayAsync(token));
            var handle = request.RequestHeader.RequestHandle;
            if (++submitted != 1) return Reply(EncodeResponse(handle, SuccessorValue));
            var body = FaultBody(fault, handle);
            stream = new(body, blockSize: 7);
            return Reply(stream, fault == "length-short" ? body.Length - 1 : fault == "length-long" ? body.Length + 1 : null);
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http, new() { MaximumPendingRequests = 1 });
        var error = await Assert.ThrowsAsync<UaException>(async () => await transport.ReadAsync(NewRequest()));
        Assert.That(error!.StatusCode, Is.EqualTo(status));
        Assert.That(handler.Calls, Is.EqualTo(1));
        Assert.That(stream!.Disposed, Is.True);
        AssertCleared(stream);
        Assert.That(Value(await transport.ReadAsync(NewRequest())), Is.EqualTo(SuccessorValue));
        Assert.That(handler.Calls, Is.EqualTo(2));
    }

    /// <summary>已知长度在读取前拒绝，未知长度逐块限额；预算精确边界不依赖池实际租用长度。</summary>
    [TestCase(true, -1, TestName = "HttpsBudget_DeclaredBelow")]
    [TestCase(true, 0, TestName = "HttpsBudget_DeclaredExact")]
    [TestCase(true, 1, TestName = "HttpsBudget_DeclaredAbove")]
    [TestCase(false, -1, TestName = "HttpsBudget_StreamingBelow")]
    [TestCase(false, 0, TestName = "HttpsBudget_StreamingExact")]
    [TestCase(false, 1, TestName = "HttpsBudget_StreamingAbove")]
    public async Task ResponseBudgetsAreAppliedBeforeAllocationAndDuringStreaming(bool declared, int delta)
    {
        var bodySize = EncodeBudgetResponse(1).Length;
        var maximum = bodySize - delta;
        HttpsBinaryStream? stream = null;
        var calls = 0;
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            var request = DecodeRequest(await message.Content!.ReadAsByteArrayAsync(token));
            if (++calls != 1) return Reply(EncodeResponse(request.RequestHeader.RequestHandle, SuccessorValue));
            var body = EncodeBudgetResponse(request.RequestHeader.RequestHandle);
            stream = new(body, blockSize: 3001);
            return Reply(stream, declared ? body.Length : null);
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http, new()
        {
            MaximumPendingRequests = 1,
            Limits = new UaEncodingLimits(maximum, maximum)
        });
        if (delta > 0)
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await transport.ReadAsync(NewRequest()));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResponseTooLarge));
            Assert.That(stream!.Reads, declared ? Is.Zero : Is.GreaterThan(1));
        }
        else
        {
            var result = await transport.ReadAsync(NewRequest());
            Assert.That(result.ResponseHeader.AdditionalHeader.EncodingId, Is.EqualTo(new UaNodeId("PaddingEncoding", 1)));
            Assert.That(result.ResponseHeader.AdditionalHeader.Body, Is.EqualTo(Enumerable.Repeat((byte)7, 40000).ToArray()));
        }
        Assert.That(stream!.Disposed, Is.True);
        AssertCleared(stream);
        Assert.That(Value(await transport.ReadAsync(NewRequest())), Is.EqualTo(SuccessorValue));
        Assert.That(handler.Calls, Is.EqualTo(2));
    }

    /// <summary>HTTP失败不解码错误正文、不重试；所有响应均释放且容量归还。</summary>
    [TestCase(HttpStatusCode.TooManyRequests, UaStatusCodes.BadServerTooBusy, TestName = "HttpsHttp_RateLimited")]
    [TestCase(HttpStatusCode.ServiceUnavailable, UaStatusCodes.BadServerTooBusy, TestName = "HttpsHttp_Unavailable")]
    [TestCase(HttpStatusCode.Unauthorized, UaStatusCodes.BadUserAccessDenied, TestName = "HttpsHttp_Unauthorized")]
    [TestCase(HttpStatusCode.Forbidden, UaStatusCodes.BadUserAccessDenied, TestName = "HttpsHttp_Forbidden")]
    [TestCase(HttpStatusCode.RequestEntityTooLarge, UaStatusCodes.BadRequestTooLarge, TestName = "HttpsHttp_RequestTooLarge")]
    [TestCase(HttpStatusCode.RequestTimeout, UaStatusCodes.BadRequestTimeout, TestName = "HttpsHttp_RequestTimeout")]
    [TestCase(HttpStatusCode.GatewayTimeout, UaStatusCodes.BadRequestTimeout, TestName = "HttpsHttp_GatewayTimeout")]
    [TestCase(HttpStatusCode.InternalServerError, UaStatusCodes.BadUnknownResponse, TestName = "HttpsHttp_ServerError")]
    [TestCase(HttpStatusCode.Redirect, UaStatusCodes.BadUnknownResponse, TestName = "HttpsHttp_RedirectNotFollowed")]
    public async Task HttpFailuresAreMappedWithoutRetry(HttpStatusCode httpStatus, uint status)
    {
        var stream = new HttpsBinaryStream([1]);
        var calls = 0;
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            var request = DecodeRequest(await message.Content!.ReadAsByteArrayAsync(token));
            if (++calls != 1) return Reply(EncodeResponse(request.RequestHeader.RequestHandle, SuccessorValue));
            var response = Reply(stream);
            response.StatusCode = httpStatus;
            return response;
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http, new() { MaximumPendingRequests = 1 });
        var error = await Assert.ThrowsAsync<UaException>(async () => await transport.ReadAsync(NewRequest()));
        Assert.That(error!.StatusCode, Is.EqualTo(status));
        Assert.That(handler.Calls, Is.EqualTo(1));
        Assert.That(stream.Reads, Is.Zero);
        Assert.That(stream.Disposed, Is.True);
        Assert.That(Value(await transport.ReadAsync(NewRequest())), Is.EqualTo(SuccessorValue));
    }

    /// <summary>媒体类型与最终端点属于响应协议合同；拒绝时不得读取或泄漏正文。</summary>
    [TestCase("json", UaStatusCodes.BadDecodingError, TestName = "HttpsEnvelope_JsonMediaType")]
    [TestCase("absent", UaStatusCodes.BadDecodingError, TestName = "HttpsEnvelope_MissingMediaType")]
    [TestCase("redirected", UaStatusCodes.BadSecurityChecksFailed, TestName = "HttpsEnvelope_ChangedEndpoint")]
    public async Task InvalidHttpEnvelopesAreRejectedBeforeReading(string kind, uint status)
    {
        var stream = new HttpsBinaryStream([1]);
        using var handler = new HttpsBinaryHandler((_, _) =>
        {
            var response = Reply(stream);
            if (kind == "json") response.Content.Headers.ContentType = new("application/json");
            if (kind == "absent") response.Content.Headers.ContentType = null;
            if (kind == "redirected") response.RequestMessage = new(HttpMethod.Post, new Uri(Endpoint, "/other"));
            return Task.FromResult(response);
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http);
        var error = await Assert.ThrowsAsync<UaException>(async () => await transport.ReadAsync(NewRequest()));
        Assert.That(error!.StatusCode, Is.EqualTo(status));
        Assert.That(handler.Calls, Is.EqualTo(1));
        Assert.That(stream.Reads, Is.Zero);
        Assert.That(stream.Disposed, Is.True);
    }

    /// <summary>网络与TLS错误保留不同状态，失败后传输和共享客户端仍可执行正常后继。</summary>
    [TestCase(HttpRequestError.ConnectionError, UaStatusCodes.BadCommunicationError, TestName = "HttpsNetwork_Connection")]
    [TestCase(HttpRequestError.SecureConnectionError, UaStatusCodes.BadSecurityChecksFailed, TestName = "HttpsNetwork_Tls")]
    public async Task NetworkErrorsPreserveTheirCategoryAndReleaseCapacity(HttpRequestError kind, uint status)
    {
        var calls = 0;
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            if (++calls == 1) throw new HttpRequestException(kind, "Injected HTTP transport failure.");
            var request = DecodeRequest(await message.Content!.ReadAsByteArrayAsync(token));
            return Reply(EncodeResponse(request.RequestHeader.RequestHandle, SuccessorValue));
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http, new() { MaximumPendingRequests = 1 });
        var error = await Assert.ThrowsAsync<UaException>(async () => await transport.ReadAsync(NewRequest()));
        Assert.That(error!.StatusCode, Is.EqualTo(status));
        Assert.That(handler.Calls, Is.EqualTo(1));
        Assert.That(Value(await transport.ReadAsync(NewRequest())), Is.EqualTo(SuccessorValue));
    }

    /// <summary>流在写入后抛错时，所有可能写入的池区域仍须清理且正确释放响应。</summary>
    [Test]
    public async Task StreamFailureClearsTheEntireAttemptedReadAndAllowsASuccessor()
    {
        var stream = new HttpsBinaryStream(Enumerable.Repeat((byte)7, 100).ToArray(), failAfterWrite: true);
        var calls = 0;
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            if (++calls == 1) return Reply(stream);
            var request = DecodeRequest(await message.Content!.ReadAsByteArrayAsync(token));
            return Reply(EncodeResponse(request.RequestHeader.RequestHandle, SuccessorValue));
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http, new() { MaximumPendingRequests = 1 });
        var error = await Assert.ThrowsAsync<UaException>(async () => await transport.ReadAsync(NewRequest()));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadCommunicationError));
        Assert.That(stream.Reads, Is.EqualTo(1));
        Assert.That(stream.Disposed, Is.True);
        AssertCleared(stream);
        Assert.That(Value(await transport.ReadAsync(NewRequest())), Is.EqualTo(SuccessorValue));
    }

    /// <summary>调用方取消和传输期限均退出真正挂起的读取，容量随后可立即复用。</summary>
    [TestCase("caller", TestName = "HttpsCancellation_CallerDuringRead")]
    [TestCase("deadline", TestName = "HttpsCancellation_OperationDeadline")]
    [TestCase("hint", TestName = "HttpsCancellation_ShorterRequestHint")]
    public async Task CancellationAndDeadlinesDrainTheReadAndAllowASuccessor(string cause)
    {
        using var budget = new CancellationTokenSource(TestBudget);
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new HttpsBinaryStream([1], beforeRead: async token => { entered.TrySetResult(); await release.Task.WaitAsync(token); });
        var calls = 0;
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            if (++calls == 1) return Reply(stream);
            var request = DecodeRequest(await message.Content!.ReadAsByteArrayAsync(token));
            return Reply(EncodeResponse(request.RequestHeader.RequestHandle, SuccessorValue));
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http, new()
        {
            MaximumPendingRequests = 1,
            OperationTimeout = cause == "deadline" ? TimeSpan.FromMilliseconds(500) : TestBudget
        });
        var request = NewRequest();
        if (cause == "hint") request.RequestHeader.TimeoutHint = 500;
        var pending = transport.ReadAsync(request, cancellation.Token).AsTask();
        await entered.Task.WaitAsync(budget.Token);
        var capacityError = await Assert.ThrowsAsync<UaException>(async () => await transport.ReadAsync(NewRequest(), budget.Token));
        Assert.That(capacityError!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyOperations));
        if (cause == "caller")
        {
            cancellation.Cancel();
            var error = await Assert.CatchAsync<OperationCanceledException>(async () => await pending.WaitAsync(budget.Token));
            Assert.That(error!.CancellationToken, Is.EqualTo(cancellation.Token));
        }
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await pending.WaitAsync(budget.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadRequestTimeout));
        }
        Assert.That(stream.Disposed, Is.True);
        AssertCleared(stream);
        Assert.That(handler.Calls, Is.EqualTo(1));
        Assert.That(Value(await transport.ReadAsync(NewRequest(), budget.Token)), Is.EqualTo(SuccessorValue));
    }

    /// <summary>解码期间到达的取消仍不能把过期结果交给调用方；回调按公开解码委托控制边界。</summary>
    [Test]
    public async Task CancellationDuringDecodeDoesNotReturnAResultAndReleasesItsSlot()
    {
        using var cancellation = new CancellationTokenSource();
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            var request = DecodeRequest(await message.Content!.ReadAsByteArrayAsync(token));
            return Reply(EncodeResponse(request.RequestHeader.RequestHandle, SampleValue));
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http, new() { MaximumPendingRequests = 1 });
        var error = await Assert.CatchAsync<OperationCanceledException>(async () => await transport.InvokeAsync(NewRequest(),
            (ref UaBinaryReader reader) => { var result = UaProtocolCodec.ReadReadResponse(ref reader); cancellation.Cancel(); return result; }, cancellation.Token));
        Assert.That(error!.CancellationToken, Is.EqualTo(cancellation.Token));
        Assert.That(Value(await transport.ReadAsync(NewRequest())), Is.EqualTo(SampleValue));
        Assert.That(handler.Calls, Is.EqualTo(2));
    }

    /// <summary>异步停止必须等所有已准入操作清理；重复释放共享完成任务，借用HttpClient保持可用。</summary>
    [Test]
    public async Task ShutdownCancelsAndDrainsOwnedRequestsWithoutDisposingTheBorrowedClient()
    {
        using var budget = new CancellationTokenSource(TestBudget);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new HttpsBinaryStream([1], beforeRead: async token =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { canceled.TrySetResult(); await release.Task.WaitAsync(budget.Token); throw; }
        });
        var calls = 0;
        using var handler = new HttpsBinaryHandler((_, _) => Task.FromResult(++calls == 1 ? Reply(stream) : Reply([1])));
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http);
        var pending = transport.ReadAsync(NewRequest()).AsTask();
        await entered.Task.WaitAsync(budget.Token);
        var stopping = transport.DisposeAsync().AsTask();
        var repeated = transport.DisposeAsync().AsTask();
        try
        {
            await canceled.Task.WaitAsync(budget.Token);
            Assert.That(stopping.IsCompleted, Is.False);
            Assert.That(repeated, Is.SameAs(stopping));
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await transport.ReadAsync(NewRequest(), budget.Token));
            Assert.That(handler.Calls, Is.EqualTo(1));
        }
        finally { release.TrySetResult(); }
        var error = await Assert.ThrowsAsync<UaException>(async () => await pending.WaitAsync(budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadConnectionClosed));
        await stopping.WaitAsync(budget.Token);
        Assert.That(stream.Disposed, Is.True);
        AssertCleared(stream);
        Assert.That(handler.Disposed, Is.False);
        using var independent = await http.GetAsync(Endpoint, budget.Token);
        Assert.That(independent.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(handler.Calls, Is.EqualTo(2));
    }

    /// <summary>请求编码超额、预先取消及UASC服务均在HTTP提交前拒绝，不占用后继容量。</summary>
    [TestCase("encoding", TestName = "HttpsAdmission_RequestTooLarge")]
    [TestCase("canceled", TestName = "HttpsAdmission_PreCanceled")]
    [TestCase("open-channel", TestName = "HttpsAdmission_OpenSecureChannel")]
    [TestCase("close-channel", TestName = "HttpsAdmission_CloseSecureChannel")]
    public async Task LocalRejectionsDoNotSubmitOrConsumeCapacity(string kind)
    {
        using var cancellation = new CancellationTokenSource();
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            var request = DecodeRequest(await message.Content!.ReadAsByteArrayAsync(token));
            Assert.That(message.Content.Headers.Contains("OPCUA-SecurityPolicy"), Is.False);
            return Reply(EncodeResponse(request.RequestHeader.RequestHandle, SuccessorValue));
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http, new()
        {
            MaximumPendingRequests = 1,
            Limits = new UaEncodingLimits(1024, 1024)
        });
        if (kind == "canceled")
        {
            cancellation.Cancel();
            var error = await Assert.CatchAsync<OperationCanceledException>(async () => await transport.ReadAsync(NewRequest(), cancellation.Token));
            Assert.That(error!.CancellationToken, Is.EqualTo(cancellation.Token));
        }
        else
        {
            IUaServiceRequest request = kind switch
            {
                "open-channel" => new OpenSecureChannelRequest(),
                "close-channel" => new CloseSecureChannelRequest(),
                _ => new ReadRequest { RequestHeader = new() { AuditEntryId = new string('x', 2000) } }
            };
            var error = await Assert.ThrowsAsync<UaException>(async () => await transport.InvokeAsync(request, UaProtocolCodec.ReadReadResponse));
            Assert.That(error!.StatusCode, Is.EqualTo(kind == "encoding" ? UaStatusCodes.BadRequestTooLarge : UaStatusCodes.BadServiceUnsupported));
        }
        Assert.That(handler.Calls, Is.Zero);
        Assert.That(Value(await transport.ReadAsync(NewRequest())), Is.EqualTo(SuccessorValue));
        Assert.That(handler.Calls, Is.EqualTo(1));
    }

    /// <summary>空头和零/相等/更长提示沿用传输期限，更短提示精确保留；共享配置与请求均不回写。</summary>
    [TestCase(-1, 3000u, TestName = "HttpsTimeoutHeader_MissingRequestHeader")]
    [TestCase(0, 3000u, TestName = "HttpsTimeoutHeader_ZeroHint")]
    [TestCase(2999, 2999u, TestName = "HttpsTimeoutHeader_ShorterHint")]
    [TestCase(3000, 3000u, TestName = "HttpsTimeoutHeader_EqualHint")]
    [TestCase(3001, 3000u, TestName = "HttpsTimeoutHeader_LongerHint")]
    public async Task RequestHeadersUseTheBoundedDeadlineWithoutMutatingTheirSource(int hint, uint expected)
    {
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            var received = DecodeRequest(await message.Content!.ReadAsByteArrayAsync(token));
            Assert.That(received.RequestHeader.TimeoutHint, Is.EqualTo(expected));
            return Reply(EncodeResponse(received.RequestHeader.RequestHandle, SampleValue));
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http, new() { OperationTimeout = TimeSpan.FromSeconds(3) });
        var request = NewRequest();
        request.RequestHeader = hint < 0 ? null! : new() { TimeoutHint = (uint)hint };
        var original = request.RequestHeader;
        Assert.That(Value(await transport.ReadAsync(request)), Is.EqualTo(SampleValue));
        Assert.That(request.RequestHeader, Is.SameAs(original));
        if (original != null) Assert.That(original.TimeoutHint, Is.EqualTo((uint)hint));
    }

    /// <summary>响应中的ByteString和附加正文拥有独立副本，逐项坏状态、时标和诊断仍正常返回。</summary>
    [Test]
    public async Task ReturnedBytesRemainOwnedAfterTheResponseBufferIsClearedAndReused()
    {
        var bytes = Enumerable.Range(0, 257).Select(value => (byte)value).ToArray();
        var timestamp = DateTime.UnixEpoch.AddTicks(12345);
        HttpsBinaryStream? stream = null;
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            var request = DecodeRequest(await message.Content!.ReadAsByteArrayAsync(token));
            var response = new ReadResponse
            {
                ResponseHeader = new()
                {
                    RequestHandle = request.RequestHeader.RequestHandle,
                    StringTable = ["operation-diagnostic"],
                    AdditionalHeader = new UaExtensionObject(new UaNodeId("metadata", 1),
                    (byte)UaExtensionObjectEncodings.Binary, bytes)
                },
                Results = [new(new UaVariant(UaBuiltInType.ByteString, bytes), UaStatusCodes.BadNotReadable, timestamp)],
                DiagnosticInfos = [new() { SymbolicId = 0, InnerStatusCode = UaStatusCodes.BadNotReadable }]
            };
            stream = new(UaMessageEncoding.EncodeMessage(response), blockSize: 11);
            return Reply(stream);
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http);
        var first = await transport.ReadAsync(NewRequest());
        AssertCleared(stream!);
        var next = await transport.ReadAsync(NewRequest());
        var result = first.Results!.Single();
        var actual = (byte[])result.Value!.Value.Value!;
        var diagnostic = first.DiagnosticInfos!.Single()!;
        Assert.That(actual, Is.EqualTo(bytes));
        Assert.That(actual, Is.Not.SameAs(next.Results!.Single().Value!.Value.Value));
        Assert.That(first.ResponseHeader.AdditionalHeader.Body, Is.EqualTo(bytes));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadNotReadable));
        Assert.That(result.SourceTimestamp, Is.EqualTo(timestamp));
        Assert.That(first.ResponseHeader.StringTable, Is.EqualTo(new[] { "operation-diagnostic" }));
        Assert.That(diagnostic.SymbolicId, Is.Zero);
        Assert.That(diagnostic.InnerStatusCode, Is.EqualTo(UaStatusCodes.BadNotReadable));
        AssertCleared(stream!);
    }

    /// <summary>超出32位的HTTP长度也必须在转换和首读之前拒绝，不能溢出为小分配。</summary>
    [Test]
    public async Task OversizedHttpLengthIsRejectedBeforeNarrowingOrReading()
    {
        var stream = new HttpsBinaryStream([1]);
        using var handler = new HttpsBinaryHandler((_, _) => Task.FromResult(Reply(stream, long.MaxValue)));
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http);
        var error = await Assert.ThrowsAsync<UaException>(async () => await transport.ReadAsync(NewRequest()));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResponseTooLarge));
        Assert.That(stream.Reads, Is.Zero);
        Assert.That(stream.Disposed, Is.True);
    }

    /// <summary>自定义解码委托不能通过空模型或丢失响应头绕过协议关联检查。</summary>
    [TestCase(false, TestName = "HttpsDecoder_NullResult")]
    [TestCase(true, TestName = "HttpsDecoder_MissingHeader")]
    public async Task InvalidDecoderResultsAreRejectedAndReleaseCapacity(bool removeHeader)
    {
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            var request = DecodeRequest(await message.Content!.ReadAsByteArrayAsync(token));
            return Reply(EncodeResponse(request.RequestHeader.RequestHandle, SuccessorValue));
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http, new() { MaximumPendingRequests = 1 });
        var error = await Assert.ThrowsAsync<UaException>(async () => await transport.InvokeAsync(NewRequest(), (ref UaBinaryReader reader) =>
        {
            var result = UaProtocolCodec.ReadReadResponse(ref reader);
            if (!removeHeader) return null!;
            result.ResponseHeader = null!;
            return result;
        }));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Value(await transport.ReadAsync(NewRequest())), Is.EqualTo(SuccessorValue));
    }

    /// <summary>带凭据、片段或明文协议的端点不得提交任何请求，避免把认证材料送往错误地址。</summary>
    [TestCase("http://ua.example.test/ua", TestName = "HttpsEndpoint_PlainHttp")]
    [TestCase("opc.tcp://ua.example.test/ua", TestName = "HttpsEndpoint_UaTcp")]
    [TestCase("https://user:secret@ua.example.test/ua", TestName = "HttpsEndpoint_EmbeddedCredentials")]
    [TestCase("https://ua.example.test/ua#fragment", TestName = "HttpsEndpoint_Fragment")]
    [TestCase("/ua", TestName = "HttpsEndpoint_Relative")]
    public void InvalidEndpointsCannotSendBusiness(string address)
    {
        using var handler = new HttpsBinaryHandler((_, _) => Task.FromResult(Reply([1])));
        using var http = new HttpsTestClient(handler);
        Assert.Throws<ArgumentException>(() => _ = new UaHttpsTransport(new Uri(address, UriKind.RelativeOrAbsolute), http));
        Assert.That(handler.Calls, Is.Zero);
    }

    /// <summary>宿主HTTP取消回调抛错仍须排空在途请求，并把同一真实清理失败交给所有释放等待者。</summary>
    [Test]
    public async Task ShutdownCallbackFailureStillWaitsForTheOwnedRequestToExit()
    {
        using var budget = new CancellationTokenSource(TestBudget);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new HttpsBinaryHandler(async (_, token) =>
        {
            using var registration = token.Register(() => { canceled.TrySetResult(); throw new InvalidOperationException("Injected cancellation callback failure."); });
            entered.TrySetResult();
            await release.Task.WaitAsync(budget.Token);
            token.ThrowIfCancellationRequested();
            return Reply([1]);
        });
        using var http = new HttpsTestClient(handler);
        var transport = new UaHttpsTransport(Endpoint, http);
        var pending = transport.ReadAsync(NewRequest()).AsTask();
        Task? stopping = null;
        try
        {
            await entered.Task.WaitAsync(budget.Token);
            stopping = transport.DisposeAsync().AsTask();
            await canceled.Task.WaitAsync(budget.Token);
            Assert.That(stopping.IsCompleted, Is.False);
            Assert.That(transport.DisposeAsync().AsTask(), Is.SameAs(stopping));
        }
        finally { release.TrySetResult(); }
        var requestError = await Assert.ThrowsAsync<UaException>(async () => await pending.WaitAsync(budget.Token));
        Assert.That(requestError!.StatusCode, Is.EqualTo(UaStatusCodes.BadConnectionClosed));
        var cleanupError = await Assert.ThrowsAsync<AggregateException>(async () => await stopping!.WaitAsync(budget.Token));
        Assert.That(cleanupError!.Flatten().InnerExceptions.Single(), Is.TypeOf<InvalidOperationException>());
        Assert.That(handler.Disposed, Is.False);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await transport.ReadAsync(NewRequest(), budget.Token));
    }

    /// <summary>将标准Read服务作用到标准节点，避免在夹具中引入匿名协议编号。</summary>
    internal static ReadRequest NewRequest() => new()
    {
        RequestHeader = new(),
        TimestampsToReturn = TimestampsToReturn.Both,
        NodesToRead = [new() { NodeId = UaNodeIds.NamespaceArray, AttributeId = UaAttributeIds.Value }]
    };

    /// <summary>对端读取真正提交的Binary类型身份和完整正文，拒绝额外字节。</summary>
    internal static ReadRequest DecodeRequest(ReadOnlySpan<byte> bytes)
    {
        var reader = new UaBinaryReader(bytes);
        Assert.That(reader.ReadNodeId(), Is.EqualTo(new UaNodeId(new ReadRequest().BinaryEncodingId)));
        var request = UaProtocolCodec.ReadReadRequest(ref reader);
        reader.EnsureEnd();
        return request;
    }

    /// <summary>构造带关联头与业务值的真实源生成响应。</summary>
    internal static byte[] EncodeResponse(uint handle, int value) => UaMessageEncoding.EncodeMessage(new ReadResponse
    {
        ResponseHeader = new() { RequestHandle = handle, Timestamp = CertificateFixture.Now.UtcDateTime },
        Results = [new(new UaVariant(UaBuiltInType.Int32, value))]
    });

    /// <summary>大ByteString正文避免字符串的UTF-16最坏预算先于HTTP精确字节边界生效。</summary>
    private static byte[] EncodeBudgetResponse(uint handle) => UaMessageEncoding.EncodeMessage(new ReadResponse
    {
        ResponseHeader = new()
        {
            RequestHandle = handle,
            AdditionalHeader = new UaExtensionObject(new UaNodeId("PaddingEncoding", 1),
            (byte)UaExtensionObjectEncodings.Binary, Enumerable.Repeat((byte)7, 40000).ToArray())
        }
    });

    /// <summary>从响应的业务字段读取标记，使成功断言依赖完整解码与有效载荷。</summary>
    internal static int Value(ReadResponse response) => (int)response.Results!.Single().Value!.Value.Value!;

    /// <summary>已知长度HTTP响应仍由生产传输验证Content-Length和完整UA消息。</summary>
    internal static HttpResponseMessage Reply(byte[] body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return response;
    }

    /// <summary>流式响应允许显式伪报长度，以区分预检、累计预算和完整性检查。</summary>
    private static HttpResponseMessage Reply(HttpsBinaryStream stream, long? length = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (length.HasValue) response.Content.Headers.ContentLength = length;
        return response;
    }

    /// <summary>返回后只读检查借用区域，不重新租用或修改归还池的数组。</summary>
    private static void AssertCleared(HttpsBinaryStream stream)
    {
        foreach (var target in stream.Targets) Assert.That(target.Span.IndexOfAnyExcept((byte)0), Is.EqualTo(-1));
    }

    /// <summary>独立改变一种响应不变量，正常后继始终由无损响应证明传输可继续使用。</summary>
    private static byte[] FaultBody(string fault, uint handle)
    {
        if (fault == "wrong-type") return UaMessageEncoding.EncodeMessage(new GetEndpointsResponse { ResponseHeader = new() { RequestHandle = handle } });
        if (fault.StartsWith("fault", StringComparison.Ordinal))
        {
            var encoded = UaMessageEncoding.EncodeMessage(new ServiceFault
            {
                ResponseHeader = new()
                {
                    RequestHandle = fault == "fault-handle" ? handle + 1 : handle,
                    ServiceResult = fault == "fault-good" ? UaStatusCodes.Good : fault == "fault-uncertain" ? UaStatusCodes.Uncertain : UaStatusCodes.BadNotWritable
                }
            });
            return fault == "fault-tail" ? [.. encoded, 0] : encoded;
        }
        var body = EncodeResponse(fault == "wrong-handle" ? handle + 1 : handle, SampleValue);
        if (fault is "string-id" or "namespace-id")
        {
            var source = new UaBinaryReader(body);
            source.ReadNodeId();
            var output = new ArrayBufferWriter<byte>();
            var writer = new UaBinaryWriter(output);
            writer.WriteNodeId(fault == "string-id" ? new UaNodeId("wrong-encoding") : new UaNodeId(new ReadResponse().BinaryEncodingId, 1));
            var response = UaProtocolCodec.ReadReadResponse(ref source);
            response.Encode(ref writer);
            return output.WrittenSpan.ToArray();
        }
        if (fault == "bad-result") return UaMessageEncoding.EncodeMessage(new ReadResponse
        {
            ResponseHeader = new()
            {
                RequestHandle = handle,
                ServiceResult = UaStatusCodes.BadUserAccessDenied
            }
        });
        return fault switch { "empty" => [], "truncated" => body[..^1], "tail" => [.. body, 0], _ => body };
    }
}
