using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>JSON复用真实Session准入、方法取消和服务响应预算，协议失败不泄漏容量或影响另一会话。</summary>
public sealed class HttpsJsonLifecycleTests
{
    /// <summary>真实方法屏障对应独立业务节点，所有取消仍从标准Cancel服务进入。</summary>
    private static readonly UaNodeId HoldId = new("HttpsJsonHold", 1);

    /// <summary>相同请求句柄在两个JSON Session中保持隔离，取消只影响原认证且释放后两会话继续读取。</summary>
    [Test]
    public async Task CancelKeepsMatchingHandlesIsolatedByTheOriginalJsonSession()
    {
        await using var fixture = new HttpsServerFixture();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        UaNodeId firstToken = default;
        fixture.Server.AddressSpace.AddMethod(UaNodeIds.Server, new(HoldId, NodeClass.Method, new(1, "JsonHold"), default,
            method: new(Array.Empty<Argument>(), Array.Empty<Argument>(), async (context, token) =>
            {
                if (context.User!.Value.SessionToken == firstToken)
                {
                    firstEntered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                else { secondEntered.TrySetResult(); await release.Task.WaitAsync(token); }
                return new();
            })));
        await fixture.StartAsync(new() { MessageEncoding = UaServiceMessageEncoding.Json });
        var handles = new ConcurrentDictionary<UaNodeId, uint>();
        using var handler = new HttpsBinaryHandler(async (message, token) =>
        {
            var decoded = UaJsonEncoding.DecodeMessage(await message.Content!.ReadAsByteArrayAsync(token), fixture.Server.AddressSpace.TextEncodingContext);
            if (decoded is CallRequest call) handles[call.RequestHeader.AuthenticationToken] = call.RequestHeader.RequestHandle;
            return await fixture.SendAsync(message, token);
        });
        using var http = new HttpClient(handler);
        await using var first = new UaHttpsClient(new(HttpsServerFixture.EndpointUrl), http, HttpsJsonServerTests.Options(fixture));
        await using var second = new UaHttpsClient(new(HttpsServerFixture.EndpointUrl), http, HttpsJsonServerTests.Options(fixture));
        await first.OpenSessionAsync(fixture.Budget.Token); firstToken = first.AuthenticationToken;
        await second.OpenSessionAsync(fixture.Budget.Token);
        var firstCall = first.CallAsync(Call(), fixture.Budget.Token).AsTask();
        var secondCall = second.CallAsync(Call(), fixture.Budget.Token).AsTask();
        try
        {
            await Task.WhenAll(firstEntered.Task, secondEntered.Task).WaitAsync(fixture.Budget.Token);
            Assert.That(handles[firstToken], Is.EqualTo(handles[second.AuthenticationToken]));
            var canceled = await first.CancelAsync(new() { RequestHandle = handles[firstToken] }, fixture.Budget.Token);
            Assert.That(canceled.CancelCount, Is.EqualTo(1));
            Assert.That((await Assert.ThrowsAsync<UaException>(async () => await firstCall))!.StatusCode, Is.EqualTo(UaStatusCodes.BadRequestCancelledByClient));
            Assert.That(secondCall.IsCompleted, Is.False);
            Assert.That((await first.CancelAsync(new() { RequestHandle = handles[firstToken] }, fixture.Budget.Token)).CancelCount, Is.Zero);
            release.TrySetResult();
            Assert.That((await secondCall).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(HttpsClientTests.Value(await first.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
            Assert.That(HttpsClientTests.Value(await second.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        }
        finally { release.TrySetResult(); }
    }

    /// <summary>JSON正文尚未完成也占准入名额，取消保留原令牌且释放容量，随后合法发现真实成功。</summary>
    [Test]
    public async Task CanceledJsonBodyReadingReleasesTheServerAdmission()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new() { MessageEncoding = UaServiceMessageEncoding.Json, MaximumPendingRequests = 1 });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var bytes = UaJsonEncoding.EncodeMessage(new GetEndpointsRequest());
        using var stream = new HttpsBinaryStream(bytes, beforeRead: async token =>
            { entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); });
        var pending = fixture.Transport.ProcessAsync(stream, null, null, (_, _) => ValueTask.CompletedTask, cancel.Token).AsTask();
        await entered.Task.WaitAsync(fixture.Budget.Token);
        using var rejected = new MemoryStream(bytes);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await fixture.Transport.ProcessAsync(rejected, bytes.Length, null,
            (_, _) => ValueTask.CompletedTask, fixture.Budget.Token)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadServerTooBusy));
        await cancel.CancelAsync();
        Assert.That((await Assert.CatchAsync<OperationCanceledException>(async () => await pending))!.CancellationToken, Is.EqualTo(cancel.Token));
        Assert.That(stream.Targets.All(memory => memory.Span.IndexOfAnyExcept((byte)0) < 0), Is.True);
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(new(HttpsServerFixture.EndpointUrl), http, HttpsJsonServerTests.Options(fixture));
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>响应编码超额通过同一JSON ServiceFault准确返回，原会话和普通读写不因大值退休。</summary>
    [Test]
    public async Task OversizedJsonResponseReturnsARealFaultAndPreservesTheSession()
    {
        await using var fixture = new HttpsServerFixture();
        var largeId = new UaNodeId("JsonLargeValue", 1);
        fixture.Server.AddressSpace.AddNode(new(largeId, NodeClass.Variable, new(1, "Large"), default, UaNodeIds.String,
            new(new UaVariant(UaBuiltInType.String, new string('x', 5000)))));
        await fixture.StartAsync(new() { MessageEncoding = UaServiceMessageEncoding.Json, Limits = new(4096, 4096) });
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(new(HttpsServerFixture.EndpointUrl), http, HttpsJsonServerTests.Options(fixture));
        await client.OpenSessionAsync(fixture.Budget.Token);
        var original = client.AuthenticationToken;
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync(new()
            { NodesToRead = new[] { new ReadValueId { NodeId = largeId, AttributeId = UaAttributeIds.Value } } }, fixture.Budget.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadResponseTooLarge));
        Assert.That(client.AuthenticationToken, Is.EqualTo(original));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>JSON显式应用安全在HTTP前拒绝，已有可信HttpClient仍可供正确None配置建立会话。</summary>
    [Test]
    public async Task JsonCannotSilentlyDowngradeAnExplicitApplicationIdentity()
    {
        using var pki = new SecurityHandshakeFixture();
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new() { MessageEncoding = UaServiceMessageEncoding.Json });
        using var handler = new HttpsBinaryHandler(fixture.SendAsync);
        using var http = new HttpClient(handler);
        Assert.That(Assert.Throws<UaException>(() => new UaHttpsClient(new(HttpsServerFixture.EndpointUrl), http,
            HttpsJsonServerTests.Options(fixture) with { Security = pki.ClientOptions(MessageSecurityMode.Sign) }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        Assert.That(handler.Calls, Is.Zero); Assert.That(handler.Disposed, Is.False);
        await using var client = new UaHttpsClient(new(HttpsServerFixture.EndpointUrl), http, HttpsJsonServerTests.Options(fixture));
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>方法请求只包含真实节点身份，关联头由被测传输独占生成。</summary>
    private static CallRequest Call() => new()
    {
        MethodsToCall = new[] { new CallMethodRequest { ObjectId = UaNodeIds.Server, MethodId = HoldId } }
    };
}
