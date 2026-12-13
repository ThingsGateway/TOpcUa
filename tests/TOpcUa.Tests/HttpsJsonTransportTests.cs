using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>HTTPS JSON使用独立线上文本核对媒体、源生成头、双解码合同、配额、错误恢复和真实排空。</summary>
public sealed class HttpsJsonTransportTests
{
    /// <summary>完整路径和查询保持调用方原值，不从JSON正文改写目标。</summary>
    private static readonly Uri Endpoint = new("https://ua.example.test/ua/json?tenant=sample");

    /// <summary>本批固定服务器命名空间，不通过远端文本自动登记未知身份。</summary>
    internal static readonly UaTextEncodingContext Context = new(new[] { UaBinarySchema.UaNamespaceUri, "urn:json:https" });

    /// <summary>黄金响应的业务值与正常后继不同，防止重放或缓存掩盖失败。</summary>
    private const int ExpectedValue = 42, SuccessorValue = 93;

    /// <summary>源生成JSON请求头覆盖允许并发复用原模型，准确URI、关联和敏感正文清零均可观察。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ConcurrentRequestsKeepOriginalHeadersAndIndependentGoldenJson(bool fixedToken)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var handles = new ConcurrentDictionary<uint, byte>();
        var bodies = new ConcurrentBag<ReadOnlyMemory<byte>>();
        var arrived = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = new RequestHeader
        {
            AuthenticationToken = new("external", 1),
            RequestHandle = uint.MaxValue,
            Timestamp = DateTime.UnixEpoch,
            TimeoutHint = 4000,
            ReturnDiagnostics = 3,
            AuditEntryId = "audit-json"
        };
        var request = HttpsServerFixture.ReadValue();
        request.RequestHeader = original;
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            Assert.That(message.Method, Is.EqualTo(HttpMethod.Post)); Assert.That(message.RequestUri, Is.EqualTo(Endpoint));
            Assert.That(message.Content!.Headers.ContentType!.MediaType, Is.EqualTo("application/opcua+uajson"));
            Assert.That(message.Headers.Accept.Single().MediaType, Is.EqualTo("application/opcua+uajson"));
            Assert.That(message.Content.Headers.Contains("OPCUA-SecurityPolicy"), Is.False);
            using var capture = new HttpsBinaryRequestCapture();
            await message.Content.CopyToAsync(capture, token); bodies.Add(capture.Body);
            var text = Encoding.UTF8.GetString(capture.Body.Span);
            Assert.That(text, Does.Contain("\"UaTypeId\":\"i=" + UaDataTypeIds.ReadRequest + "\""));
            Assert.That(text, Does.Contain("nsu=urn:json:https;s=HttpsValue"));
            Assert.That(text, Does.Not.Contain("UaBody"));
            var decoded = (ReadRequest)UaJsonEncoding.DecodeMessage(capture.Body.Span, Context);
            var header = decoded.RequestHeader;
            Assert.That(header.AuthenticationToken, Is.EqualTo(new UaNodeId(fixedToken ? "fixed" : "external", 1)));
            Assert.That(header.Timestamp, Is.EqualTo(CertificateFixture.Now.UtcDateTime));
            Assert.That((header.TimeoutHint, header.ReturnDiagnostics, header.AuditEntryId), Is.EqualTo((4000u, 3u, "audit-json")));
            Assert.That(header.RequestHandle, Is.Not.Zero); Assert.That(handles.TryAdd(header.RequestHandle, 0), Is.True);
            Assert.That(decoded.NodesToRead!.Single().AttributeId, Is.EqualTo(UaAttributeIds.Value));
            if (Interlocked.Increment(ref arrived) == 8) release.TrySetResult();
            await release.Task.WaitAsync(token);
            return Reply(GoldenResponse(header.RequestHandle, checked((int)header.RequestHandle)));
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http, Options() with
        {
            TimeProvider = new CertificateClock(CertificateFixture.Now),
            AuthenticationToken = fixedToken ? new("fixed", 1) : default
        });
        var values = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => transport.ReadAsync(request, budget.Token).AsTask()));
        Assert.That(values.Select(HttpsClientTests.Value).OrderBy(x => x), Is.EqualTo(handles.Keys.Select(x => (int)x).OrderBy(x => x)));
        Assert.That(request.RequestHeader, Is.SameAs(original)); Assert.That(original.RequestHandle, Is.EqualTo(uint.MaxValue));
        Assert.That(original.AuthenticationToken, Is.EqualTo(new UaNodeId("external", 1))); Assert.That(original.Timestamp, Is.EqualTo(DateTime.UnixEpoch));
        Assert.That(bodies.All(body => body.Span.IndexOfAnyExcept((byte)0) < 0), Is.True);
    }

    /// <summary>已解码模型路径不执行Binary委托，显式原委托则必须执行且保持正文消费与自定义结果语义。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task BothDecoderContractsExecuteOnlyTheSelectedPath(bool completeModel)
    {
        var binaryCalls = 0; var modelCalls = 0;
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            var request = (ReadRequest)UaJsonEncoding.DecodeMessage(await message.Content!.ReadAsByteArrayAsync(token), Context);
            return Reply(GoldenResponse(request.RequestHeader.RequestHandle, ExpectedValue));
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http, Options());
        UaResponseDecoder<ReadResponse> binary = (ref UaBinaryReader reader) =>
        {
            binaryCalls++;
            if (completeModel) throw new InvalidOperationException("The binary decoder must not run on the complete JSON model path.");
            var response = UaProtocolCodec.ReadReadResponse(ref reader);
            response.Results = new[] { new UaDataValue(UaVariant.FromInt32(HttpsClientTests.Value(response) + 1)) };
            return response;
        };
        var result = completeModel
            ? await transport.InvokeAsync(HttpsServerFixture.ReadValue(), binary, response => { modelCalls++; return (ReadResponse)response; })
            : await transport.InvokeAsync(HttpsServerFixture.ReadValue(), binary);
        Assert.That(HttpsClientTests.Value(result), Is.EqualTo(completeModel ? ExpectedValue : ExpectedValue + 1));
        Assert.That((binaryCalls, modelCalls), Is.EqualTo(completeModel ? (0, 1) : (1, 0)));
        Assert.That(HttpsClientTests.Value(await transport.ReadAsync(HttpsServerFixture.ReadValue())), Is.EqualTo(ExpectedValue));
    }

    /// <summary>仅实现原接口的已有传输仍可使用新源生成服务；默认重载不能抢先执行完整模型转换器。</summary>
    [Test]
    public async Task ExistingTransportImplementationsKeepTheirOriginalInvocationContract()
    {
        var calls = 0;
        IUaServiceTransport existing = new UaTypeDiscoveryTransport((request, _) =>
        {
            calls++; Assert.That(request, Is.TypeOf<ReadRequest>());
            return Task.FromResult<IUaServiceResponse>(new ReadResponse { ResponseHeader = new(), Results = new[] { new UaDataValue(UaVariant.FromInt32(ExpectedValue)) } });
        });
        var response = await existing.InvokeAsync<ReadResponse>(HttpsServerFixture.ReadValue(), UaProtocolCodec.ReadReadResponse,
            _ => throw new InvalidOperationException("The original transport must own response conversion."));
        Assert.That(HttpsClientTests.Value(response), Is.EqualTo(ExpectedValue));
        Assert.That(HttpsClientTests.Value(await existing.ReadAsync(HttpsServerFixture.ReadValue())), Is.EqualTo(ExpectedValue));
        Assert.That(calls, Is.EqualTo(2));
    }

    /// <summary>JSON对端损坏、错误类型/关联/严重度及媒体均不能返回伪成功，单容量实例无重放且后继恢复。</summary>
    [TestCase("wrong-type", UaStatusCodes.BadDecodingError)]
    [TestCase("request", UaStatusCodes.BadDecodingError)]
    [TestCase("unknown-type", UaStatusCodes.BadDataEncodingUnsupported)]
    [TestCase("missing-type", UaStatusCodes.BadDataEncodingUnsupported)]
    [TestCase("wrong-handle", UaStatusCodes.BadDecodingError)]
    [TestCase("missing-header", UaStatusCodes.BadDecodingError)]
    [TestCase("duplicate-handle", UaStatusCodes.BadDecodingError)]
    [TestCase("tail", UaStatusCodes.BadDecodingError)]
    [TestCase("truncated", UaStatusCodes.BadDecodingError)]
    [TestCase("media", UaStatusCodes.BadDecodingError)]
    [TestCase("fault", UaStatusCodes.BadNotWritable)]
    [TestCase("fault-good", UaStatusCodes.BadDecodingError)]
    [TestCase("fault-uncertain", UaStatusCodes.BadDecodingError)]
    [TestCase("fault-handle", UaStatusCodes.BadDecodingError)]
    [TestCase("bad-result", UaStatusCodes.BadUserAccessDenied)]
    public async Task InvalidJsonCannotSucceedOrReplayAndTheNextRequestRecovers(string invalid, uint status)
    {
        var submitted = 0;
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            var request = (ReadRequest)UaJsonEncoding.DecodeMessage(await message.Content!.ReadAsByteArrayAsync(token), Context);
            var handle = request.RequestHeader.RequestHandle;
            var reply = Reply(++submitted == 1 ? FaultBody(invalid, handle) : GoldenResponse(handle, SuccessorValue));
            if (submitted == 1 && invalid == "media") reply.Content.Headers.ContentType = new("application/json");
            return reply;
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http, Options() with { MaximumPendingRequests = 1 });
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await transport.ReadAsync(HttpsServerFixture.ReadValue())))!.StatusCode, Is.EqualTo(status));
        Assert.That(handler.Calls, Is.EqualTo(1));
        Assert.That(HttpsClientTests.Value(await transport.ReadAsync(HttpsServerFixture.ReadValue())), Is.EqualTo(SuccessorValue));
        Assert.That(handler.Calls, Is.EqualTo(2));
    }

    /// <summary>完整JSON字节上限用于声明及流式正文，精确上限成功、下一字节拒绝且池写入区域清零。</summary>
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task JsonResponseLimitsCoverDeclaredAndChunkedBodies(bool declared, bool excess)
    {
        const int maximum = 1024;
        HttpsBinaryStream? stream = null;
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            var request = (ReadRequest)UaJsonEncoding.DecodeMessage(await message.Content!.ReadAsByteArrayAsync(token), Context);
            var golden = GoldenResponse(request.RequestHeader.RequestHandle, ExpectedValue);
            var body = new byte[maximum + (excess ? 1 : 0)]; body.AsSpan().Fill((byte)' '); golden.CopyTo(body, 0);
            stream = new(body, blockSize: 23);
            var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            reply.Content.Headers.ContentType = new("application/opcua+uajson");
            if (declared) reply.Content.Headers.ContentLength = body.Length;
            return reply;
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(Endpoint, http, Options() with { Limits = new(maximum, maximum) });
        if (excess)
            Assert.That((await Assert.ThrowsAsync<UaException>(async () => await transport.ReadAsync(HttpsServerFixture.ReadValue())))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadResponseTooLarge));
        else Assert.That(HttpsClientTests.Value(await transport.ReadAsync(HttpsServerFixture.ReadValue())), Is.EqualTo(ExpectedValue));
        Assert.That(stream!.Disposed, Is.True);
        Assert.That(stream.Targets.All(memory => memory.Span.IndexOfAnyExcept((byte)0) < 0), Is.True);
        if (declared && excess) Assert.That(stream.Reads, Is.Zero);
    }

    /// <summary>停止会取消并实际等待已进入的JSON流，重复释放共享结果而HttpClient仍供后继实例使用。</summary>
    [Test]
    public async Task DisposalDrainsJsonReadsAndPreservesBorrowedHttp()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = true;
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            var request = (ReadRequest)UaJsonEncoding.DecodeMessage(await message.Content!.ReadAsByteArrayAsync(token), Context);
            if (!first) return Reply(GoldenResponse(request.RequestHeader.RequestHandle, SuccessorValue));
            first = false;
            var stream = new HttpsBinaryStream(GoldenResponse(request.RequestHeader.RequestHandle, ExpectedValue), beforeRead: async canceled =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, canceled); }
                finally { await release.Task.WaitAsync(budget.Token); }
            });
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            response.Content.Headers.ContentType = new("application/opcua+uajson"); return response;
        });
        using var http = new HttpsTestClient(handler);
        var transport = new UaHttpsTransport(Endpoint, http, Options());
        var pending = transport.ReadAsync(HttpsServerFixture.ReadValue(), budget.Token).AsTask();
        await entered.Task.WaitAsync(budget.Token);
        var stop = transport.DisposeAsync().AsTask();
        try { Assert.That(stop.IsCompleted, Is.False); }
        finally { release.TrySetResult(); }
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await pending))!.StatusCode, Is.EqualTo(UaStatusCodes.BadConnectionClosed));
        await Task.WhenAll(stop, transport.DisposeAsync().AsTask()).WaitAsync(budget.Token);
        Assert.That(handler.Disposed, Is.False);
        await using var successor = new UaHttpsTransport(Endpoint, http, Options());
        Assert.That(HttpsClientTests.Value(await successor.ReadAsync(HttpsServerFixture.ReadValue(), budget.Token)), Is.EqualTo(SuccessorValue));
    }

    /// <summary>上下文缺失或非None策略必须在任何HTTP前拒绝，不接管处理器；正确配置后相同宿主可用。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task InvalidJsonConfigurationCannotSendHttpOrOwnTheHandler(bool policy)
    {
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            var request = (ReadRequest)UaJsonEncoding.DecodeMessage(await message.Content!.ReadAsByteArrayAsync(token), Context);
            return Reply(GoldenResponse(request.RequestHeader.RequestHandle, ExpectedValue));
        });
        using var http = new HttpsTestClient(handler);
        Assert.That(Assert.Throws<UaException>(() => new UaHttpsTransport(Endpoint, http, Options() with
        { JsonContext = policy ? Context : null, SecurityPolicyUri = policy ? UaSecurityPolicies.Basic256Sha256 : UaSecurityPolicies.None }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        Assert.That(handler.Calls, Is.Zero); Assert.That(handler.Disposed, Is.False);
        await using var valid = new UaHttpsTransport(Endpoint, http, Options());
        Assert.That(HttpsClientTests.Value(await valid.ReadAsync(HttpsServerFixture.ReadValue())), Is.EqualTo(ExpectedValue));
    }

    /// <summary>测试始终使用明确JSON入口和固定URI上下文，不从消息猜测模式。</summary>
    internal static UaHttpsTransportOptions Options() => new() { MessageEncoding = UaServiceMessageEncoding.Json, JsonContext = Context };

    /// <summary>黄金JSON使用标准具名数据类型和值类型，独立于被测写入器的字段分派。</summary>
    internal static byte[] GoldenResponse(uint handle, int value)
        => Encoding.UTF8.GetBytes("{\"UaTypeId\":\"i=" + UaDataTypeIds.ReadResponse + "\",\"ResponseHeader\":{\"RequestHandle\":" + handle
            + "},\"Results\":[{\"UaType\":" + (byte)UaBuiltInType.Int32 + ",\"Value\":" + value + "}]}");

    /// <summary>HTTP消息包含准确现代UA JSON媒体，普通JSON及Binary均由专门负例覆盖。</summary>
    internal static HttpResponseMessage Reply(byte[] bytes)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentType = new("application/opcua+uajson"); return response;
    }

    /// <summary>每个负例只破坏一个独立协议不变量，错误状态与恢复结果由用例外部断言。</summary>
    private static byte[] FaultBody(string invalid, uint handle)
    {
        var normal = Encoding.UTF8.GetString(GoldenResponse(handle, ExpectedValue));
        if (invalid.StartsWith("fault", StringComparison.Ordinal))
        {
            var code = invalid == "fault-good" ? UaStatusCodes.Good : invalid == "fault-uncertain" ? UaStatusCodes.Uncertain : UaStatusCodes.BadNotWritable;
            return UaJsonEncoding.EncodeMessage(new ServiceFault
            {
                ResponseHeader = new()
                { RequestHandle = invalid == "fault-handle" ? handle + 1 : handle, ServiceResult = code }
            });
        }
        if (invalid == "bad-result") return UaJsonEncoding.EncodeMessage(new ReadResponse
        {
            ResponseHeader = new()
            { RequestHandle = handle, ServiceResult = UaStatusCodes.BadUserAccessDenied }
        });
        var text = invalid switch
        {
            "wrong-type" => "{\"UaTypeId\":\"i=" + UaDataTypeIds.WriteResponse + "\",\"ResponseHeader\":{\"RequestHandle\":" + handle + "}}",
            "request" => "{\"UaTypeId\":\"i=" + UaDataTypeIds.ReadRequest + "\"}",
            "unknown-type" => "{\"UaTypeId\":\"s=UnknownService\"}",
            "missing-type" => "{}",
            "wrong-handle" => Encoding.UTF8.GetString(GoldenResponse(handle + 1, ExpectedValue)),
            "missing-header" => "{\"UaTypeId\":\"i=" + UaDataTypeIds.ReadResponse + "\"}",
            "duplicate-handle" => normal.Replace("\"RequestHandle\":" + handle, "\"RequestHandle\":" + handle + ",\"RequestHandle\":" + handle, StringComparison.Ordinal),
            "tail" => normal + "{}",
            "truncated" => normal[..^1],
            _ => normal
        };
        return Encoding.UTF8.GetBytes(text);
    }
}
