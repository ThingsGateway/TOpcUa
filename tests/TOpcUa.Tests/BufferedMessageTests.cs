using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>完整消息借用入口与流入口共用解码、预算和退出，正文始终归调用方拥有。</summary>
public sealed class BufferedMessageTests
{
    /// <summary>成功响应不清空完整正文，调用方在服务退出后仍然拥有原数组。</summary>
    [Test]
    public async Task BodyRemainsOwnedByCallerAfterResponse()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new() { MessageEncoding = UaServiceMessageEncoding.Json });
        var bytes = Request(fixture);
        var expected = bytes.AsSpan().ToArray();
        var response = await Exchange(fixture, bytes, true);
        Assert.That(response, Is.TypeOf<GetEndpointsResponse>());
        Assert.That(response.ResponseHeader.RequestHandle, Is.EqualTo(53));
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(bytes, Is.EqualTo(expected));
    }

    /// <summary>空、截断和尾随正文在两种输入上返回相同故障及句柄，随后仍能处理有效请求。</summary>
    [TestCase("empty")]
    [TestCase("truncated")]
    [TestCase("trailing")]
    public async Task InvalidBodiesMatchStreamFailuresAndReleaseAdmission(string invalid)
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new() { MessageEncoding = UaServiceMessageEncoding.Json, MaximumPendingRequests = 1 });
        var valid = Request(fixture);
        var bytes = invalid == "empty" ? Array.Empty<byte>() : invalid == "truncated" ? valid.AsSpan(0, valid.Length / 2).ToArray()
            : new byte[valid.Length + 2];
        if (invalid == "trailing") { valid.CopyTo(bytes, 0); bytes[^2] = (byte)'{'; bytes[^1] = (byte)'}'; }
        var buffered = await Exchange(fixture, bytes, true);
        var streamed = await Exchange(fixture, bytes, false);
        Assert.That(buffered, Is.TypeOf<ServiceFault>());
        Assert.That(buffered.ResponseHeader.ServiceResult, Is.Not.EqualTo(UaStatusCodes.Good));
        Assert.That(buffered.ResponseHeader.ServiceResult, Is.EqualTo(streamed.ResponseHeader.ServiceResult));
        Assert.That(buffered.ResponseHeader.RequestHandle, Is.EqualTo(streamed.ResponseHeader.RequestHandle));
        Assert.That((await Exchange(fixture, valid, true)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>借用正文同样执行消息长度限额，拒绝后返还唯一请求名额。</summary>
    [Test]
    public async Task OversizedBodyReturnsFaultAndAllowsNextRequest()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new()
        {
            MessageEncoding = UaServiceMessageEncoding.Json,
            MaximumPendingRequests = 1,
            Limits = new UaEncodingLimits(maxMessageLength: 4096, maxByteStringLength: 4096)
        });
        var failure = await Exchange(fixture, new byte[4097], true);
        Assert.That(failure, Is.TypeOf<ServiceFault>());
        Assert.That(failure.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadRequestTooLarge));
        Assert.That(failure.ResponseHeader.RequestHandle, Is.Zero);
        Assert.That((await Exchange(fixture, Request(fixture), true)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>响应挂起仍占用请求额度，调用方取消或根停止都等待在途退出且保留正文所有权。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task PendingResponseRetainsAdmissionUntilCancellationOrStop(bool stop)
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new() { MessageEncoding = UaServiceMessageEncoding.Json, MaximumPendingRequests = 1 });
        var bytes = Request(fixture);
        var expected = bytes.AsSpan().ToArray();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(fixture.Budget.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = fixture.Transport.ProcessMessageAsync(bytes, async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        }, ReadOnlyMemory<byte>.Empty, caller.Token, default).AsTask();
        try
        {
            await entered.Task.WaitAsync(fixture.Budget.Token);
            var full = await Assert.ThrowsAsync<UaException>(async () =>
                await Exchange(fixture, Array.Empty<byte>(), true));
            Assert.That(full!.StatusCode, Is.EqualTo(UaStatusCodes.BadServerTooBusy));
            if (stop)
            {
                await fixture.Transport.DisposeAsync();
                var stopped = await Assert.ThrowsAsync<UaException>(async () => await pending);
                Assert.That(stopped!.StatusCode, Is.EqualTo(UaStatusCodes.BadConnectionClosed));
            }
            else
            {
                await caller.CancelAsync();
                var canceled = await Assert.CatchAsync<OperationCanceledException>(async () => await pending);
                Assert.That(canceled!.CancellationToken, Is.EqualTo(caller.Token));
                Assert.That((await Exchange(fixture, bytes, true)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
            }
            Assert.That(bytes, Is.EqualTo(expected));
        }
        finally { release.TrySetResult(); await caller.CancelAsync(); }
    }

    /// <summary>使用真实生成请求信封，保证所有权和错误用例进入正式解码边界。</summary>
    private static byte[] Request(HttpsServerFixture fixture)
        => UaJsonEncoding.EncodeMessage(new GetEndpointsRequest { RequestHeader = new() { RequestHandle = 53 } },
            fixture.Server.AddressSpace.TextEncodingContext);

    /// <summary>两种正文来源都进入同一真实服务，回调期间立即解码响应以遵守借用期限。</summary>
    private static async Task<IUaServiceResponse> Exchange(HttpsServerFixture fixture, byte[] bytes, bool buffered)
    {
        IUaServiceResponse? result = null;
        /// <summary>回调在响应借用期内完成解码，不持有随后被清零的响应数组。</summary>
        ValueTask Accept(ReadOnlyMemory<byte> body, CancellationToken token)
        {
            result = (IUaServiceResponse)UaJsonEncoding.DecodeMessage(body.Span, fixture.Server.AddressSpace.TextEncodingContext);
            return ValueTask.CompletedTask;
        }
        if (buffered)
            await fixture.Transport.ProcessMessageAsync(bytes, Accept, ReadOnlyMemory<byte>.Empty, fixture.Budget.Token, default);
        else
        {
            using var stream = new MemoryStream(bytes, false);
            await fixture.Transport.ProcessAsync(stream, bytes.Length, null, Accept, fixture.Budget.Token);
        }
        return result ?? throw new InvalidOperationException("The response callback did not run.");
    }
}
