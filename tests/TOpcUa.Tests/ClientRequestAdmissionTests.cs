using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过 TCP 请求验证编码前的数量限制、正文总预算以及控制消息的独立配额。</summary>
public sealed class ClientRequestAdmissionTests
{
    /// <summary>超过控制正文额度的None模式OPN用于检测正文拒绝前是否先复制调用方nonce。</summary>
    private const int OversizedOpenNonceLength = 8 * 1024 * 1024;

    /// <summary>保留一个小型合法续期nonce以验证无预算路径变化时线上字段仍保持原值。</summary>
    private const int ValidOpenNonceLength = 32;

    /// <summary>控制正文只允许固定小额度，超长nonce必须在产生同尺寸副本前拒绝。</summary>
    private const int OpenNonceControlBodyBudgetBytes = 4096;

    /// <summary>标记用户nonce输入，续期释放内部状态后验证调用方数组仍保留原字节。</summary>
    private const byte OversizedNonceMarker = 0xA5;

    /// <summary>标记合法续期输入，逐字节验证线正文与调用方数组内容一致。</summary>
    private const byte ValidNonceMarker = 0x5A;

    /// <summary>None通道续期仍使用既有请求期限，不通过夹具变更线协议。</summary>
    private const uint OpenChannelRenewalLifetimeMilliseconds = 60000;

    /// <summary>常规测试给予控制请求独立小额空间，业务预算按各测试边界显式指定。</summary>
    private static UaClientRequestLimits Limits(int requests = 4, long bytes = 64 * 1024) => new()
    {
        MaximumPendingRequests = requests,
        MaximumPendingBodyBytes = bytes,
        MaximumControlRequestsPerKind = 1,
        MaximumControlBodyBytesPerKind = 4096
    };

    /// <summary>第一请求已发出但尚无响应时仍占数量资格，第二请求在公开编码器之前被拒绝。</summary>
    [Test]
    public async Task PendingResponseRetainsRequestCountUntilCompletion()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { RequestLimits = Limits(requests: 1) };
        await peer.ConnectAsync(client, timeout.Token);
        var first = client.GetEndpointsAsync(new() { EndpointUrl = "pending-count" }, timeout.Token).AsTask();
        var firstWire = await peer.ReadRequestAsync(timeout.Token);
        var refused = new UaObservedEncodingRequest();
        var failure = await Assert.ThrowsAsync<UaException>(async () =>
            await client.InvokeAsync(refused, UaProtocolCodec.ReadGetEndpointsResponse, timeout.Token));
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyOperations));
        Assert.That(refused.EncodingCalls, Is.Zero);
        await peer.ReplyEndpointsAsync(firstWire, timeout.Token);
        Assert.That((await first).Endpoints![0].EndpointUrl, Is.EqualTo("pending-count"));
        var next = client.InvokeAsync(refused, UaProtocolCodec.ReadGetEndpointsResponse, timeout.Token).AsTask();
        await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
        Assert.That((await next).Endpoints![0].EndpointUrl, Is.EqualTo("observed-request"));
        Assert.That(refused.EncodingCalls, Is.EqualTo(1));
    }

    /// <summary>对端读到正文后等待本地发送清理完成，在首条响应仍未返回时复用正文额度。</summary>
    [Test]
    public async Task SentBodyBudgetIsReleasedBeforeResponseArrives()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { RequestLimits = Limits(bytes: 512) };
        await peer.ConnectAsync(client, timeout.Token);
        var text = new string('x', 320);
        var first = client.GetEndpointsAsync(new() { EndpointUrl = text }, timeout.Token).AsTask();
        var firstWire = await peer.ReadRequestAsync(timeout.Token);
        Task<GetEndpointsResponse> second;
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            second = client.GetEndpointsAsync(new() { EndpointUrl = text }, timeout.Token).AsTask();
            if (!second.IsCompleted) break;
            try
            {
                await second;
                Assert.Fail("The test peer has not returned either response.");
            }
            catch (UaException error) when (error.StatusCode == UaStatusCodes.BadResourceUnavailable)
            {
                await Task.Delay(1, timeout.Token);
            }
        }
        var secondWire = await peer.ReadRequestAsync(timeout.Token);
        Assert.That(first.IsCompleted, Is.False);
        Assert.That(second.IsCompleted, Is.False);
        await peer.ReplyEndpointsAsync(secondWire, timeout.Token);
        Assert.That((await second).Endpoints![0].EndpointUrl, Is.EqualTo(text));
        await peer.ReplyEndpointsAsync(firstWire, timeout.Token);
        Assert.That((await first).Endpoints![0].EndpointUrl, Is.EqualTo(text));
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>已提交后的调用方取消归还完整请求资格，迟到响应不能占据后继租期。</summary>
    [Test]
    public async Task CallerCancellationReleasesCountAndIgnoresLateResponse()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var operation = new CancellationTokenSource();
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { RequestLimits = Limits(requests: 1) };
        await peer.ConnectAsync(client, timeout.Token);
        var first = client.GetEndpointsAsync(new() { EndpointUrl = "cancel-count" }, operation.Token).AsTask();
        var firstWire = await peer.ReadRequestAsync(timeout.Token);
        operation.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await first.WaitAsync(timeout.Token));
        var next = client.GetEndpointsAsync(new() { EndpointUrl = "after-count-cancel" }, timeout.Token).AsTask();
        var nextWire = await peer.ReadRequestAsync(timeout.Token);
        await peer.ReplyEndpointsAsync(firstWire, timeout.Token);
        await peer.ReplyEndpointsAsync(nextWire, timeout.Token);
        Assert.That((await next).Endpoints![0].EndpointUrl, Is.EqualTo("after-count-cancel"));
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>公开编码异常不变为配额错误，归还数量资格后下一条同样类型请求可正常使用。</summary>
    [Test]
    public async Task EncoderExceptionReturnsCountAndPreservesOriginalFailure()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { RequestLimits = Limits(requests: 1, bytes: 256) };
        await peer.ConnectAsync(client, timeout.Token);
        var expected = new InvalidOperationException("The test encoder rejected its input.");
        var request = new UaObservedEncodingRequest { Failure = expected };
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await client.InvokeAsync(request, UaProtocolCodec.ReadGetEndpointsResponse, timeout.Token));
        Assert.That(actual, Is.SameAs(expected));
        var next = client.GetEndpointsAsync(new() { EndpointUrl = "after-encoder-error" }, timeout.Token).AsTask();
        await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
        Assert.That((await next).Endpoints![0].EndpointUrl, Is.EqualTo("after-encoder-error"));
    }

    /// <summary>单次大字段在扩容前被聚合字节额度拒绝，拒绝成本不随八MiB输入增长。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task OversizedBodyIsRejectedBeforeAllocatingItsStorage(bool nestedModel)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { RequestLimits = Limits(requests: 1, bytes: 4096) };
        await peer.ConnectAsync(client, timeout.Token);
        var request = nestedModel
            ? new UaObservedEncodingRequest
            {
                RequestHeader = new RequestHeader
                {
                    AdditionalHeader = UaExtensionObject.FromModel(new Argument { Name = new string('x', 8 * 1024 * 1024) })
                }
            }
            : new UaObservedEncodingRequest { Body = new byte[8 * 1024 * 1024] };
        var before = GC.GetAllocatedBytesForCurrentThread();
        var rejected = client.InvokeAsync(request, UaProtocolCodec.ReadGetEndpointsResponse, timeout.Token);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var failure = await Assert.ThrowsAsync<UaException>(async () => await rejected);
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(request.EncodingCalls, Is.EqualTo(1));
        Assert.That(allocated, Is.LessThan(128 * 1024), "The rejected large field must not first allocate its complete output.");
        var next = client.GetEndpointsAsync(new() { EndpointUrl = "after-large-reject" }, timeout.Token).AsTask();
        await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
        Assert.That((await next).Endpoints![0].EndpointUrl, Is.EqualTo("after-large-reject"));
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>正文正好用完显式预算后仍可完成零长度写入，成功响应后同一额度可再次使用。</summary>
    [Test]
    public async Task ExactBodyBudgetAcceptsEmptyTrailingWrite()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        var request = new UaObservedEncodingRequest { AppendEmptyWrite = true };
        var length = UaMessageEncoding.EncodeMessage(request).Length;
        await using var client = new UaClient { RequestLimits = Limits(requests: 1, bytes: length) };
        await peer.ConnectAsync(client, timeout.Token);
        for (var iteration = 0; iteration < 2; iteration++)
        {
            var response = client.InvokeAsync(request, UaProtocolCodec.ReadGetEndpointsResponse, timeout.Token).AsTask();
            var wire = await peer.ReadRequestAsync(timeout.Token);
            Assert.That(wire.BodyLength, Is.EqualTo(length));
            await peer.ReplyEndpointsAsync(wire, timeout.Token);
            Assert.That((await response).Endpoints![0].EndpointUrl, Is.EqualTo("observed-request"));
        }
        Assert.That(request.EncodingCalls, Is.EqualTo(3));
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>嵌套模型直接编码一次并回填长度，扩容后仍保留调用时快照和协议配额检查。</summary>
    [Test]
    public async Task NestedModelUsesReservedOutputAndPreservesSnapshot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        var text = new string('x', 4 * 1024);
        var model = new Argument
        {
            Name = text,
            DataType = UaNodeIds.String,
            ValueRank = UaValueRanks.OneDimension,
            ArrayDimensions = new uint[] { 3 },
            Description = new UaLocalizedText("参数", "zh-CN")
        };
        var request = new UaObservedEncodingRequest
        {
            RequestHeader = new RequestHeader { AdditionalHeader = UaExtensionObject.FromModel(model) }
        };
        var length = UaMessageEncoding.EncodeMessage(request).Length;
        await using var client = new UaClient { RequestLimits = Limits(requests: 1, bytes: length) };
        await peer.ConnectAsync(client, timeout.Token);
        var response = client.InvokeAsync(request, UaProtocolCodec.ReadGetEndpointsResponse, timeout.Token).AsTask();
        model.Name = "mutated";
        model.ArrayDimensions![0] = 7;
        var wire = await peer.ReadRequestAsync(timeout.Token);
        var nested = (Argument)UaMessageEncoding.DecodeExtension(wire.Request.RequestHeader.AdditionalHeader)!;
        Assert.That(nested.Name, Is.EqualTo(text));
        Assert.That(nested.ArrayDimensions, Is.EqualTo(new uint[] { 3 }));
        Assert.That(nested.Description, Is.EqualTo(new UaLocalizedText("参数", "zh-CN")));
        Assert.That(wire.BodyLength, Is.EqualTo(length));
        await peer.ReplyEndpointsAsync(wire, timeout.Token);
        Assert.That((await response).Endpoints![0].EndpointUrl, Is.EqualTo("observed-request"));
        Assert.That(request.EncodingCalls, Is.EqualTo(2));
        var next = client.GetEndpointsAsync(new() { EndpointUrl = "after-nested-model" }, timeout.Token).AsTask();
        await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
        Assert.That((await next).Endpoints![0].EndpointUrl, Is.EqualTo("after-nested-model"));
    }

    /// <summary>两层模型都经同一正文租约写入，大字段在任一中间临时缓冲扩容之前被拒绝。</summary>
    [Test]
    public async Task MultipleModelLevelsDoNotBypassBodyReservation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { RequestLimits = Limits(requests: 1, bytes: 4096) };
        await peer.ConnectAsync(client, timeout.Token);
        var inner = new UaObservedEncodingModel(new Argument { Name = new string('x', 8 * 1024 * 1024) });
        var outer = new UaObservedEncodingModel(new ReadRequest
        {
            RequestHeader = new RequestHeader { AdditionalHeader = UaExtensionObject.FromModel(inner) }
        });
        var request = new UaObservedEncodingRequest
        {
            RequestHeader = new RequestHeader { AdditionalHeader = UaExtensionObject.FromModel(outer) }
        };
        var before = GC.GetAllocatedBytesForCurrentThread();
        var rejected = client.InvokeAsync(request, UaProtocolCodec.ReadGetEndpointsResponse, timeout.Token);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var failure = await Assert.ThrowsAsync<UaException>(async () => await rejected);
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(request.EncodingCalls, Is.EqualTo(1));
        Assert.That(outer.EncodingCalls, Is.EqualTo(1));
        Assert.That(inner.EncodingCalls, Is.EqualTo(1));
        Assert.That(allocated, Is.LessThan(128 * 1024), "No intermediate model may allocate the rejected eight-MiB output.");
        var followUp = RequestWithBodyLength(4096, "after-multiple-models");
        var next = client.GetEndpointsAsync(followUp, timeout.Token).AsTask();
        await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
        Assert.That((await next).Endpoints![0].EndpointUrl, Is.EqualTo(followUp.EndpointUrl));
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>两层模型只各编码一次，多次扩容后的长度回填及调用时快照都保持正确。</summary>
    [Test]
    public async Task MultipleModelLevelsPreserveBackfillAndSnapshot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        var model = new Argument
        {
            Name = new string('x', 4096),
            DataType = UaNodeIds.UInt32,
            ValueRank = UaValueRanks.OneDimension,
            ArrayDimensions = new uint[] { 3 }
        };
        var expectedName = model.Name;
        var inner = new UaObservedEncodingModel(model);
        var outer = new UaObservedEncodingModel(new ReadRequest
        {
            RequestHeader = new RequestHeader { AdditionalHeader = UaExtensionObject.FromModel(inner) }
        });
        var request = new UaObservedEncodingRequest
        {
            RequestHeader = new RequestHeader { AdditionalHeader = UaExtensionObject.FromModel(outer) }
        };
        var length = UaMessageEncoding.EncodeMessage(request).Length;
        await using var client = new UaClient { RequestLimits = Limits(requests: 1, bytes: length) };
        await peer.ConnectAsync(client, timeout.Token);
        var response = client.InvokeAsync(request, UaProtocolCodec.ReadGetEndpointsResponse, timeout.Token).AsTask();
        model.Name = "changed-after-call";
        model.ArrayDimensions![0] = 7;
        var wire = await peer.ReadRequestAsync(timeout.Token);
        var outerBody = (ReadRequest)UaMessageEncoding.DecodeExtension(wire.Request.RequestHeader.AdditionalHeader)!;
        var innerBody = (Argument)UaMessageEncoding.DecodeExtension(outerBody.RequestHeader.AdditionalHeader)!;
        Assert.That(wire.BodyLength, Is.EqualTo(length));
        Assert.That(innerBody.Name, Is.EqualTo(expectedName));
        Assert.That(innerBody.ArrayDimensions, Is.EqualTo(new uint[] { 3 }));
        Assert.That(innerBody.DataType, Is.EqualTo(UaNodeIds.UInt32));
        Assert.That(outer.EncodingCalls, Is.EqualTo(2));
        Assert.That(inner.EncodingCalls, Is.EqualTo(2));
        await peer.ReplyEndpointsAsync(wire, timeout.Token);
        Assert.That((await response).Endpoints![0].EndpointUrl, Is.EqualTo("observed-request"));
    }

    /// <summary>内层模型已写部分正文后抛出的异常原样返回，两层预留均归还给后继满额请求。</summary>
    [Test]
    public async Task NestedModelFailureReturnsEntireReservation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { RequestLimits = Limits(requests: 1, bytes: 512) };
        await peer.ConnectAsync(client, timeout.Token);
        var expected = new InvalidOperationException("The inner model failed after its encoded prefix.");
        var inner = new UaObservedEncodingModel(new Argument { Name = new string('x', 64) })
        {
            FailureAfterEncode = expected
        };
        var outer = new UaObservedEncodingModel(new ReadRequest
        {
            RequestHeader = new RequestHeader { AdditionalHeader = UaExtensionObject.FromModel(inner) }
        });
        var request = new UaObservedEncodingRequest
        {
            RequestHeader = new RequestHeader { AdditionalHeader = UaExtensionObject.FromModel(outer) }
        };
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await client.InvokeAsync(request, UaProtocolCodec.ReadGetEndpointsResponse, timeout.Token));
        Assert.That(actual, Is.SameAs(expected));
        Assert.That(outer.EncodingCalls, Is.EqualTo(1));
        Assert.That(inner.EncodingCalls, Is.EqualTo(1));
        var followUp = RequestWithBodyLength(512, "after-model-failure");
        var next = client.GetEndpointsAsync(followUp, timeout.Token).AsTask();
        var wire = await peer.ReadRequestAsync(timeout.Token);
        Assert.That(wire.BodyLength, Is.EqualTo(512));
        await peer.ReplyEndpointsAsync(wire, timeout.Token);
        Assert.That((await next).Endpoints![0].EndpointUrl, Is.EqualTo(followUp.EndpointUrl));
    }

    /// <summary>嵌套字段及递归配额继续报告协议编码错误，失败清理后同一业务资格可再用。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task NestedProtocolQuotaFailureReleasesAdmission(bool cyclic)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient
        {
            RequestLimits = Limits(requests: 1, bytes: 1024),
            Limits = new UaEncodingLimits(maxByteStringLength: 256, maxDepth: 8)
        };
        await peer.ConnectAsync(client, timeout.Token);
        var recursive = new ReadRequest();
        var extension = cyclic ? UaExtensionObject.FromModel(recursive)
            : UaExtensionObject.FromModel(new Argument { Name = new string('x', 1024) });
        recursive.RequestHeader = new RequestHeader { AdditionalHeader = extension };
        var request = new UaObservedEncodingRequest
        {
            RequestHeader = new RequestHeader { AdditionalHeader = extension }
        };
        var error = await Assert.ThrowsAsync<UaException>(async () =>
            await client.InvokeAsync(request, UaProtocolCodec.ReadGetEndpointsResponse, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(request.EncodingCalls, Is.EqualTo(1));
        var next = client.GetEndpointsAsync(new() { EndpointUrl = "after-model-quota" }, timeout.Token).AsTask();
        await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
        Assert.That((await next).Endpoints![0].EndpointUrl, Is.EqualTo("after-model-quota"));
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>编码期间耗尽原请求期限后不发送旧正文，并释放完整预留供后继满额请求使用。</summary>
    [Test]
    public async Task EncodingDeadlineReturnsAdmissionBeforeFollowUp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient
        {
            OperationTimeout = 1000,
            RequestLimits = Limits(requests: 1, bytes: 4096)
        };
        await peer.ConnectAsync(client, timeout.Token);
        using var resumeEncoding = new ManualResetEventSlim();
        var request = new UaDeadlineEncodingRequest(resumeEncoding, timeout.Token);
        var followUp = RequestWithBodyLength(4096, "after-budget-encoding-deadline");
        var receiving = peer.ServeEndpointsUntilAsync(followUp.EndpointUrl!, timeout.Token);
        var pending = Task.Run(async () => await client.InvokeAsync(request, UaProtocolCodec.ReadGetEndpointsResponse, timeout.Token));
        try
        {
            await request.Entered.Task.WaitAsync(timeout.Token);
            await Task.Delay(client.OperationTimeout + 300, timeout.Token);
            Assert.That(pending.IsCompleted, Is.False);
        }
        finally { resumeEncoding.Set(); }
        await Assert.ThrowsAsync<TimeoutException>(async () => await pending.WaitAsync(timeout.Token));
        var response = await client.GetEndpointsAsync(followUp, timeout.Token);
        Assert.That(response.Endpoints![0].EndpointUrl, Is.EqualTo(followUp.EndpointUrl));
        var requests = await receiving;
        Assert.That(requests, Has.Count.EqualTo(1));
        Assert.That(requests[0].BodyLength, Is.EqualTo(4096));
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>一个业务响应尚未返回时控制请求可用自身资格，第二个控制请求仍受其单独有限上限限制。</summary>
    [Test]
    public async Task ControlRequestsUseIndependentFiniteCapacity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { RequestLimits = Limits(requests: 1) };
        await peer.ConnectAsync(client, timeout.Token);
        var first = client.GetEndpointsAsync(new() { EndpointUrl = "pending-business" }, timeout.Token).AsTask();
        var firstWire = await peer.ReadRequestAsync(timeout.Token);
        var cancel = client.CancelAsync(new() { RequestHandle = firstWire.Request.RequestHeader.RequestHandle }, timeout.Token).AsTask();
        var cancelWire = await peer.ReadRequestAsync(timeout.Token);
        Assert.That(cancelWire.Request, Is.TypeOf<CancelRequest>());
        var rejected = await Assert.ThrowsAsync<UaException>(async () =>
            await client.CancelAsync(new() { RequestHandle = firstWire.Request.RequestHeader.RequestHandle }, timeout.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyOperations));
        await peer.SendResponseAsync(UaTcpMessageType.Message, cancelWire.RequestId, new CancelResponse
        { ResponseHeader = new() { RequestHandle = cancelWire.Request.RequestHeader.RequestHandle }, CancelCount = 1 }, timeout.Token);
        Assert.That((await cancel).CancelCount, Is.EqualTo(1));
        await peer.ReplyEndpointsAsync(firstWire, timeout.Token);
        Assert.That((await first).Endpoints![0].EndpointUrl, Is.EqualTo("pending-business"));
    }

    /// <summary>外部请求声明控制编码编号仍使用业务额度，不能绕过已占满的业务请求数量。</summary>
    [TestCase(UaBinaryEncodingIds.OpenSecureChannelRequest)]
    [TestCase(UaBinaryEncodingIds.CancelRequest)]
    public async Task ExternalEncodingNumberCannotClaimControlCapacity(uint encodingId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { RequestLimits = Limits(requests: 1) };
        await peer.ConnectAsync(client, timeout.Token);
        var first = client.GetEndpointsAsync(new() { EndpointUrl = "real-business" }, timeout.Token).AsTask();
        var firstWire = await peer.ReadRequestAsync(timeout.Token);
        var external = new UaObservedEncodingRequest { EncodingId = encodingId };
        var error = await Assert.ThrowsAsync<UaException>(async () =>
            await client.InvokeAsync(external, UaProtocolCodec.ReadGetEndpointsResponse, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyOperations));
        Assert.That(external.EncodingCalls, Is.Zero);
        await peer.ReplyEndpointsAsync(firstWire, timeout.Token);
        Assert.That((await first).Endpoints![0].EndpointUrl, Is.EqualTo("real-business"));
        var next = client.GetEndpointsAsync(new() { EndpointUrl = "after-external-control" }, timeout.Token).AsTask();
        await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
        Assert.That((await next).Endpoints![0].EndpointUrl, Is.EqualTo("after-external-control"));
    }

    /// <summary>业务和排队正文共同占用一个逻辑预算，拒绝第三项后仍保持第二项调用时的完整快照。</summary>
    [Test]
    public async Task AggregateBodyBudgetPreservesQueuedSnapshotAndRecoversAfterSend()
    {
        const int bodyLength = 600;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { RequestLimits = Limits(bytes: bodyLength * 2) };
        await peer.ConnectAsync(client, timeout.Token);
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(1, false, CancellationToken.None, resumeChunk, timeout.Token);
        ((TcpClientChannel)client.Channel!).SetDataHandlingAdapter(adapter);
        var receiving = peer.ServeEndpointsUntilAsync("after-body-budget", timeout.Token);
        var firstRequest = RequestWithBodyLength(bodyLength);
        var first = Task.Run(async () => await client.GetEndpointsAsync(firstRequest, timeout.Token));
        Task<GetEndpointsResponse>? second = null;
        var request = RequestWithBodyLength(bodyLength, "original", "en-US", "original-audit");
        var expectedText = request.EndpointUrl;
        try
        {
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            second = client.GetEndpointsAsync(request, timeout.Token).AsTask();
            request.EndpointUrl = "mutated-body";
            request.LocaleIds![0] = "zh-CN";
            request.RequestHeader.AuditEntryId = "mutated-audit";
            var refused = await Assert.ThrowsAsync<UaException>(async () =>
                await client.GetEndpointsAsync(new() { EndpointUrl = "body-overflow" }, timeout.Token));
            Assert.That(refused!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        }
        finally { resumeChunk.Set(); }
        await first.WaitAsync(timeout.Token);
        Assert.That((await second!.WaitAsync(timeout.Token)).Endpoints![0].EndpointUrl, Is.EqualTo(expectedText));
        await client.GetEndpointsAsync(new() { EndpointUrl = "after-body-budget" }, timeout.Token);
        var requests = await receiving;
        Assert.That(requests, Has.Count.EqualTo(3));
        var queued = (GetEndpointsRequest)requests[1].Request;
        Assert.That(queued.EndpointUrl, Is.EqualTo(expectedText));
        Assert.That(queued.LocaleIds, Is.EqualTo(new[] { "en-US" }));
        Assert.That(queued.RequestHeader.AuditEntryId, Is.EqualTo("original-audit"));
        Assert.That(requests[0].BodyLength, Is.EqualTo(bodyLength));
        Assert.That(requests[1].BodyLength, Is.EqualTo(bodyLength));
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>额度已满时排队请求自己的取消归还数量和正文，后继请求在发送门仍被占用时获得资格。</summary>
    [Test]
    public async Task QueuedCancellationReturnsCountAndBodyBeforeSendGateRelease()
    {
        const int bodyLength = 600;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var operation = new CancellationTokenSource();
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { RequestLimits = Limits(requests: 2, bytes: bodyLength * 2) };
        await peer.ConnectAsync(client, timeout.Token);
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(1, false, CancellationToken.None, resumeChunk, timeout.Token);
        ((TcpClientChannel)client.Channel!).SetDataHandlingAdapter(adapter);
        var receiving = peer.ServeEndpointsUntilAsync("after-budget-cancel", timeout.Token);
        var first = Task.Run(async () => await client.GetEndpointsAsync(RequestWithBodyLength(bodyLength), timeout.Token));
        Task<GetEndpointsResponse>? replacement = null;
        try
        {
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            var queued = client.GetEndpointsAsync(RequestWithBodyLength(bodyLength, "canceled"), operation.Token).AsTask();
            Assert.That(queued.IsCompleted, Is.False);
            operation.Cancel();
            var canceled = await Assert.CatchAsync<OperationCanceledException>(async () => await queued.WaitAsync(timeout.Token));
            Assert.That(canceled!.CancellationToken, Is.EqualTo(operation.Token));
            replacement = client.GetEndpointsAsync(RequestWithBodyLength(bodyLength, "replacement"), timeout.Token).AsTask();
            Assert.That(replacement.IsCompleted, Is.False, "Both the count and body reservation must have been returned.");
        }
        finally { resumeChunk.Set(); }
        await first.WaitAsync(timeout.Token);
        Assert.That((await replacement!.WaitAsync(timeout.Token)).Endpoints![0].EndpointUrl, Does.StartWith("replacement"));
        await client.GetEndpointsAsync(new() { EndpointUrl = "after-budget-cancel" }, timeout.Token);
        var requests = await receiving;
        Assert.That(requests, Has.Count.EqualTo(3));
        Assert.That(((GetEndpointsRequest)requests[1].Request).EndpointUrl, Does.StartWith("replacement"));
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>额度已满时排队请求自己的超时立即归还正文，后继请求能在发送者尚未放行时取得空出的额度。</summary>
    [Test]
    public async Task QueuedTimeoutReturnsBodyBudgetBeforeSendGateRelease()
    {
        const int bodyLength = 600;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { OperationTimeout = 1200, RequestLimits = Limits(bytes: bodyLength * 2) };
        await peer.ConnectAsync(client, timeout.Token);
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(1, false, CancellationToken.None, resumeChunk, timeout.Token);
        ((TcpClientChannel)client.Channel!).SetDataHandlingAdapter(adapter);
        var receiving = peer.ServeEndpointsUntilAsync("after-budget-timeout", timeout.Token);
        var first = Task.Run(async () => await client.GetEndpointsAsync(RequestWithBodyLength(bodyLength), timeout.Token));
        Task<GetEndpointsResponse>? replacement = null;
        try
        {
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            var queued = client.GetEndpointsAsync(RequestWithBodyLength(bodyLength), timeout.Token).AsTask();
            await Assert.ThrowsAsync<TimeoutException>(async () => await queued.WaitAsync(timeout.Token));
            replacement = client.GetEndpointsAsync(RequestWithBodyLength(bodyLength, "replacement"), timeout.Token).AsTask();
            Assert.That(replacement.IsCompleted, Is.False, "The replacement must be queued with the released budget, not rejected.");
        }
        finally { resumeChunk.Set(); }
        await ObserveAsync(first, timeout.Token);
        Assert.That((await replacement!.WaitAsync(timeout.Token)).Endpoints, Has.Length.EqualTo(1));
        await client.GetEndpointsAsync(new() { EndpointUrl = "after-budget-timeout" }, timeout.Token);
        Assert.That(await receiving, Has.Count.EqualTo(3));
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>传输退出终止排队请求，后继调用仍按原入口报告已关闭的通道。</summary>
    [Test]
    public async Task TransportClosureReleasesQueuedAdmission()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { RequestLimits = Limits(requests: 2) };
        await peer.ConnectAsync(client, timeout.Token);
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(1, false, CancellationToken.None, resumeChunk, timeout.Token);
        ((TcpClientChannel)client.Channel!).SetDataHandlingAdapter(adapter);
        var first = Task.Run(async () => await client.GetEndpointsAsync(new() { EndpointUrl = "closing-blocker" }, timeout.Token));
        Task<GetEndpointsResponse>? queued = null;
        try
        {
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            queued = client.GetEndpointsAsync(new() { EndpointUrl = "closing-queued" }, timeout.Token).AsTask();
            peer.CloseConnection();
            var error = await Assert.ThrowsAsync<UaException>(async () => await queued.WaitAsync(timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
        }
        finally { resumeChunk.Set(); }
        await ObserveAsync(first, timeout.Token);
        var following = await Assert.ThrowsAsync<UaException>(async () =>
            await client.GetEndpointsAsync(new() { EndpointUrl = "after-close" }, timeout.Token));
        Assert.That(following!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
    }

    /// <summary>客户端继续存活时，断连排队请求的独占输入和嵌套模型可回收，不把通道错误当作资源释放证据。</summary>
    [Test]
    [NonParallelizable]
    public async Task ClosedQueuedRequestDoesNotRetainInputObjects()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { RequestLimits = Limits(requests: 2) };
        await peer.ConnectAsync(client, timeout.Token);
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(1, false, CancellationToken.None, resumeChunk, timeout.Token);
        ((TcpClientChannel)client.Channel!).SetDataHandlingAdapter(adapter);
        var first = Task.Run(async () => await client.GetEndpointsAsync(new() { EndpointUrl = "retention-blocker" }, timeout.Token));
        WeakReference[] references;
        try
        {
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            references = await CloseObservedQueuedRequestAsync(client, peer, timeout.Token);
        }
        finally { resumeChunk.Set(); }
        await ObserveAsync(first, timeout.Token);
        for (var attempt = 0; attempt < 10; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var alive = false;
            foreach (var reference in references) alive |= reference.IsAlive;
            if (!alive) break;
            await Task.Delay(10, timeout.Token);
        }
        foreach (var reference in references) Assert.That(reference.IsAlive, Is.False);
        GC.KeepAlive(client);
    }

    /// <summary>编码预算启用时，首帧或后续分块提交失败仍退役通道，不能将配额收尾当作发送成功。</summary>
    [TestCase(1)]
    [TestCase(2)]
    public async Task PartialSubmissionFailureStillRetiresChannel(int chunk)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { RequestLimits = Limits(requests: 1) };
        await peer.ConnectAsync(client, timeout.Token);
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(chunk, true, CancellationToken.None, resumeChunk, timeout.Token);
        ((TcpClientChannel)client.Channel!).SetDataHandlingAdapter(adapter);
        var request = RequestWithBodyLength(UaTcpTestServer.PayloadCapacity + 1);
        var sending = Task.Run(async () => await client.GetEndpointsAsync(request, timeout.Token));
        try { await adapter.Entered.Task.WaitAsync(timeout.Token); }
        finally { resumeChunk.Set(); }
        var error = await Assert.ThrowsAsync<UaException>(async () => await sending.WaitAsync(timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
        Assert.That(client.Channel!.Online, Is.False);
        Assert.That(adapter.ObservedChunks, Is.EqualTo(chunk));
    }

    /// <summary>完整提交模式在业务已占满时仍能发送标准Cancel，并保持后继订阅操作和显式重连预算。</summary>
    [Test]
    public async Task InternalCancelHasControlCapacityWhileBusinessIsFull()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var operation = new CancellationTokenSource();
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        var limits = Limits(requests: 1);
        await using var client = new UaClient { CompleteMessageOnCancellation = true, RequestLimits = limits };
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
        var removed = await client.DeleteSubscriptionsAsync(new() { SubscriptionIds = new[] { created.SubscriptionId } }, timeout.Token);
        Assert.That(removed.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        await using var reconnected = await client.ReconnectAsync(timeout.Token);
        Assert.That(reconnected.RequestLimits, Is.SameAs(limits));
        Assert.That(reconnected.AuthenticationToken, Is.EqualTo(client.AuthenticationToken));
    }

    /// <summary>显式Session和Sessionless视图共享原客户端的数量资格，不能通过另取一个视图绕过上限。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CapturedTransportSharesClientAdmission(bool sessionless)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { RequestLimits = Limits(requests: 1) };
        await peer.ConnectAsync(client, timeout.Token);
        var first = client.GetEndpointsAsync(new() { EndpointUrl = "shared-owner" }, timeout.Token).AsTask();
        var firstWire = await peer.ReadRequestAsync(timeout.Token);
        var transport = sessionless ? client.CreateSessionlessTransport() : client.CreateSessionTransport();
        var request = new ReadRequest { NodesToRead = Array.Empty<ReadValueId>() };
        var error = await Assert.ThrowsAsync<UaException>(async () =>
            await transport.InvokeAsync(request, UaProtocolCodec.ReadReadResponse, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyOperations));
        await peer.ReplyEndpointsAsync(firstWire, timeout.Token);
        await first;
        var next = transport.InvokeAsync(request, UaProtocolCodec.ReadReadResponse, timeout.Token).AsTask();
        var nextWire = await peer.ReadRequestAsync(timeout.Token);
        Assert.That(nextWire.Request, Is.TypeOf<ReadRequest>());
        await peer.SendResponseAsync(UaTcpMessageType.Message, nextWire.RequestId, new ReadResponse
        { ResponseHeader = new() { RequestHandle = nextWire.Request.RequestHeader.RequestHandle }, Results = Array.Empty<UaDataValue>() }, timeout.Token);
        Assert.That((await next).Results, Is.Empty);
    }

    /// <summary>未启用预算仍保留原并发调用能力，不能用新增默认限额改变已有宿主行为。</summary>
    [Test]
    public async Task UnconfiguredClientRetainsExistingConcurrentRequests()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var first = client.GetEndpointsAsync(new() { EndpointUrl = "unlimited-first" }, timeout.Token).AsTask();
        var firstWire = await peer.ReadRequestAsync(timeout.Token);
        var second = client.GetEndpointsAsync(new() { EndpointUrl = "unlimited-second" }, timeout.Token).AsTask();
        var secondWire = await peer.ReadRequestAsync(timeout.Token);
        await peer.ReplyEndpointsAsync(secondWire, timeout.Token);
        Assert.That((await second).Endpoints![0].EndpointUrl, Is.EqualTo("unlimited-second"));
        await peer.ReplyEndpointsAsync(firstWire, timeout.Token);
        Assert.That((await first).Endpoints![0].EndpointUrl, Is.EqualTo("unlimited-first"));
    }

    /// <summary>非法显式预算在建立物理连接前失败，不接收后再暗中修订或放宽用户输入。</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public async Task InvalidLimitsFailBeforeConnecting(int invalid)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var peer = new UaTcpTestServer();
        var limits = invalid switch
        {
            0 => Limits() with { MaximumPendingRequests = 0 },
            1 => Limits() with { MaximumPendingBodyBytes = 0 },
            2 => Limits() with { MaximumControlRequestsPerKind = 0 },
            _ => Limits() with { MaximumControlBodyBytesPerKind = 0 }
        };
        await using var client = new UaClient { RequestLimits = limits };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await client.ConnectAsync(peer.Endpoint, timeout.Token));
        Assert.That(peer.HasPendingConnection, Is.False);
    }

    /// <summary>取消已占自己的控制额度时，显式续期仍取得独立开通资格，避免取消与续期相互等待。</summary>
    [Test]
    public async Task CancelCapacityDoesNotBlockChannelRenewal()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { RequestLimits = Limits(requests: 1) };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(1, false, CancellationToken.None, resumeChunk, timeout.Token);
        ((TcpClientChannel)client.Channel!).SetDataHandlingAdapter(adapter);
        var cancel = Task.Run(async () => await client.CancelAsync(new() { RequestHandle = uint.MaxValue }, timeout.Token));
        Task? renewal = null;
        try
        {
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            renewal = client.RenewSecureChannelAsync(timeout.Token).AsTask();
            Assert.That(renewal.IsCompleted, Is.False, "The opening request must wait for transmission, not fail admission.");
        }
        finally { resumeChunk.Set(); }
        Assert.That((await cancel).CancelCount, Is.Zero);
        await renewal!.WaitAsync(timeout.Token);
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>真实取消和续期分别执行正文上限；一类满额排队时另一类仍可编码，超额失败归还既有预留。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ControlBodyBudgetsAreIndependentAndReleaseRejectedReservations(bool opening)
    {
        const int bodyBytes = 512;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        var limits = Limits() with { MaximumControlRequestsPerKind = 2, MaximumControlBodyBytesPerKind = bodyBytes };
        await using var client = new UaClient { RequestLimits = limits };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var rejected = ControlWithBodyLength(opening, bodyBytes + 1, client.AuthenticationToken);
        var error = await Assert.ThrowsAsync<UaException>(async () =>
            await InvokeControlAsync(client, rejected, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(1, false, CancellationToken.None, resumeChunk, timeout.Token);
        ((TcpClientChannel)client.Channel!).SetDataHandlingAdapter(adapter);
        var blocker = Task.Run(async () => await client.GetEndpointsAsync(new() { EndpointUrl = endpoint }, timeout.Token));
        Task<IUaServiceResponse>? selected = null;
        Task<IUaServiceResponse>? other = null;
        try
        {
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            selected = InvokeControlAsync(client, ControlWithBodyLength(opening, bodyBytes, client.AuthenticationToken), timeout.Token);
            Assert.That(selected.IsCompleted, Is.False);
            if (!opening)
            {
                var aggregate = await Assert.ThrowsAsync<UaException>(async () =>
                    await InvokeControlAsync(client, ControlWithBodyLength(false, 256, client.AuthenticationToken), timeout.Token));
                Assert.That(aggregate!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
            }
            other = InvokeControlAsync(client, ControlWithBodyLength(!opening, bodyBytes, client.AuthenticationToken), timeout.Token);
            Assert.That(other.IsCompleted, Is.False, "Each control kind owns its own full body reservation.");
        }
        finally { resumeChunk.Set(); }
        Assert.That((await blocker.WaitAsync(timeout.Token)).Endpoints, Is.Not.Null.And.Not.Empty);
        Assert.That((await selected!.WaitAsync(timeout.Token)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await other!.WaitAsync(timeout.Token)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var next = await InvokeControlAsync(client, ControlWithBodyLength(opening, bodyBytes, client.AuthenticationToken), timeout.Token);
        Assert.That(next.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>None通道的超额OPN正文在预留失败前不应复制大nonce，后续合法续期与调用方数组所有权保持有效。</summary>
    [Test]
    public async Task NoneChannelOpenNonceDoesNotAllocateSnapshotBeforeBodyBudgetRejects()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient
        {
            RequestLimits = Limits() with { MaximumControlBodyBytesPerKind = OpenNonceControlBodyBudgetBytes }
        };
        await peer.ConnectAsync(client, timeout.Token);

        var oversizedNonce = GC.AllocateUninitializedArray<byte>(OversizedOpenNonceLength);
        oversizedNonce.AsSpan().Fill(OversizedNonceMarker);
        var oversized = new OpenSecureChannelRequest
        {
            RequestType = SecurityTokenRequestType.Renew,
            SecurityMode = MessageSecurityMode.None,
            ClientNonce = oversizedNonce,
            RequestedLifetime = OpenChannelRenewalLifetimeMilliseconds
        };
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var rejected = client.OpenSecureChannelAsync(oversized, timeout.Token);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        var error = await Assert.ThrowsAsync<UaException>(async () => await rejected);
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(allocated, Is.LessThan(OversizedOpenNonceLength), "The rejected nonce must not be cloned before request-body admission.");
        Assert.That(oversizedNonce[0], Is.EqualTo(OversizedNonceMarker));
        Assert.That(oversizedNonce[^1], Is.EqualTo(OversizedNonceMarker));

        var validNonce = GC.AllocateUninitializedArray<byte>(ValidOpenNonceLength);
        validNonce.AsSpan().Fill(ValidNonceMarker);
        var renewal = client.OpenSecureChannelAsync(new OpenSecureChannelRequest
        {
            RequestType = SecurityTokenRequestType.Renew,
            SecurityMode = MessageSecurityMode.None,
            ClientNonce = validNonce,
            RequestedLifetime = OpenChannelRenewalLifetimeMilliseconds
        }, timeout.Token).AsTask();
        var wire = await peer.ReadRequestAsync(timeout.Token);
        Assert.That(wire.Request, Is.TypeOf<OpenSecureChannelRequest>());
        Assert.That(((OpenSecureChannelRequest)wire.Request).ClientNonce, Is.EqualTo(validNonce));
        await peer.ReplyOpenChannelAsync(wire, timeout.Token);
        await renewal.WaitAsync(timeout.Token);
        Assert.That(validNonce.AsSpan().IndexOfAnyExcept(ValidNonceMarker), Is.EqualTo(-1));
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>使用当前认证标识计算真实控制正文长度；ASCII审计字段只改变可计费字节而不改变控制语义。</summary>
    private static IUaServiceRequest ControlWithBodyLength(bool opening, int length, UaNodeId authenticationToken)
    {
        var header = new RequestHeader { AuthenticationToken = authenticationToken, AuditEntryId = string.Empty };
        IUaServiceRequest request = opening ? new OpenSecureChannelRequest
        {
            RequestHeader = header,
            RequestType = SecurityTokenRequestType.Renew,
            SecurityMode = MessageSecurityMode.None,
            RequestedLifetime = 60000
        } : new CancelRequest { RequestHeader = header, RequestHandle = uint.MaxValue };
        var overhead = UaMessageEncoding.EncodeMessage(request).Length;
        header.AuditEntryId = new string('x', length - overhead);
        return request;
    }

    /// <summary>两种控制请求均经原有公开入口，回归不直接调用租约或计量方法。</summary>
    private static async Task<IUaServiceResponse> InvokeControlAsync(UaClient client, IUaServiceRequest request, CancellationToken token)
    {
        if (request is OpenSecureChannelRequest opening) return await client.OpenSecureChannelAsync(opening, token);
        return await client.CancelAsync((CancelRequest)request, token);
    }

    /// <summary>独立异步栈帧只返回弱引用，等待失败被完整观察后不由回收断言自身持有请求。</summary>
    private static async Task<WeakReference[]> CloseObservedQueuedRequestAsync(UaClient client, UaTcpTestServer peer, CancellationToken token)
    {
        var (pending, references) = StartObservedQueuedRequest(client, token);
        Assert.That(pending.IsCompleted, Is.False);
        peer.CloseConnection();
        var error = await Assert.ThrowsAsync<UaException>(async () => await pending.WaitAsync(token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
        return references;
    }

    /// <summary>已编码但尚未发送的请求持有独占输入；测试观察请求、数组和模型，不把池中数组存活误判为泄漏。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (Task<GetEndpointsResponse> Pending, WeakReference[] References) StartObservedQueuedRequest(UaClient client, CancellationToken token)
    {
        var input = new byte[32 * 1024];
        var model = new UaObservedEncodingModel(new Argument { Name = new string('r', 4096) });
        var request = new UaObservedEncodingRequest
        {
            Body = input,
            RequestHeader = new RequestHeader { AdditionalHeader = UaExtensionObject.FromModel(model) }
        };
        var pending = client.InvokeAsync(request, UaProtocolCodec.ReadGetEndpointsResponse, token).AsTask();
        return (pending, new WeakReference[] { new(request), new(input), new(model) });
    }

    /// <summary>共享生成编码器计算测试正文长度，真实线上仍由独立TCP夹具核对长度与字段。</summary>
    private static GetEndpointsRequest RequestWithBodyLength(int length, string prefix = "body", string? locale = null, string? audit = null)
    {
        var request = new GetEndpointsRequest
        {
            EndpointUrl = string.Empty,
            LocaleIds = locale == null ? null : new[] { locale },
            RequestHeader = new RequestHeader { AuditEntryId = audit }
        };
        var overhead = UaMessageEncoding.EncodeMessage(request).Length;
        request.EndpointUrl = prefix + new string('x', length - overhead - prefix.Length);
        return request;
    }

    /// <summary>收取测试自有后台任务的完整结果，不让断言之后残留未观察的发送异常。</summary>
    private static async Task<Exception?> ObserveAsync<T>(Task<T> operation, CancellationToken token)
    {
        try { await operation.WaitAsync(token); return null; }
        catch (Exception error) { return error; }
    }
}
