using System;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Https;
using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>JSON 两种连接映射的取消、迟到响应及认证期间根停机，均通过真实 TLS 和业务回调观察。</summary>
public sealed class WebSocketJsonLifecycleTests
{
    /// <summary>当前夹具的真实方法身份，取消后以同一逻辑 Session 校验后继读取。</summary>
    private static readonly UaNodeId HoldId = new("WebSocket.JsonLifecycleHold", 1);

    /// <summary>UAJSON 关闭独占请求连接、OpenAPI 发送标准 Cancel，二者都结束已进入方法且不废弃原 Session。</summary>
    [TestCase(UaWebSocketProfiles.UaJsonSubProtocol)]
    [TestCase(UaWebSocketProfiles.OpenApiSubProtocol)]
    public async Task CallerCancellationEndsEnteredBusinessAndPreservesTheSession(string protocol)
    {
        await using var fixture = new WebSocketFixture(timeProvider: TimeProvider.System);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Server.AddressSpace.AddMethod(UaNodeIds.Server, new(HoldId, NodeClass.Method, new(1, "Hold"), default,
            method: new(Array.Empty<Argument>(), Array.Empty<Argument>(), async (_, token) =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); return new(); }
                finally { exited.TrySetResult(); }
            })));
        await fixture.StartJsonAsync(options: new() { SubProtocol = protocol });
        var client = fixture.CreateJsonClient(); await client.OpenSessionAsync(fixture.Token);
        var original = client.AuthenticationToken;
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
        var pending = client.CallAsync(Call(), canceled.Token).AsTask();
        await entered.Task.WaitAsync(fixture.Token); await canceled.CancelAsync();
        var error = await Assert.CatchAsync<OperationCanceledException>(async () => await pending);
        Assert.That(error!.CancellationToken, Is.EqualTo(canceled.Token));
        await exited.Task.WaitAsync(fixture.Token);
        Assert.That(client.AuthenticationToken, Is.EqualTo(original));
        Assert.That(WebSocketFixture.Value(await client.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>业务忽略 Cancel 后的成功响应只属于退休句柄，后继 Read 既不串包也不重新升级。</summary>
    [Test]
    public async Task LateResponseCannotTakeOverTheNextRequestOnTheSameOpenApiSocket()
    {
        await using var fixture = new WebSocketFixture(timeProvider: TimeProvider.System);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Server.AddressSpace.AddMethod(UaNodeIds.Server, new(HoldId, NodeClass.Method, new(1, "Hold"), default,
            method: new(Array.Empty<Argument>(), Array.Empty<Argument>(), async (_, _) =>
            {
                entered.TrySetResult();
                try { await release.Task.WaitAsync(fixture.Token); return new(); }
                finally { exited.TrySetResult(); }
            })));
        await fixture.StartJsonAsync(options: new() { SubProtocol = UaWebSocketProfiles.OpenApiSubProtocol, MaximumConnections = 1 });
        var upgrades = 0;
        fixture.Host.Run(async (session, context) =>
        {
            Interlocked.Increment(ref upgrades); await fixture.JsonEntry!.OnHttpRequest(session, new(context));
        });
        var client = fixture.CreateJsonClient(); await client.OpenSessionAsync(fixture.Token);
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
        var pending = client.CallAsync(Call(), canceled.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(fixture.Token); await canceled.CancelAsync();
            Assert.That(await Assert.CatchAsync<OperationCanceledException>(async () => await pending), Is.Not.Null);
            Assert.That(WebSocketFixture.Value(await client.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
            release.TrySetResult(); await exited.Task.WaitAsync(fixture.Token);
            Assert.That(WebSocketFixture.Value(await client.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
            Assert.That(upgrades, Is.EqualTo(1));
        }
        finally { release.TrySetResult(); }
    }

    /// <summary>根停机取消已进入的 bearer 验证并等待完整回调退场，不遗留握手或掩盖为对象释放错误。</summary>
    [Test]
    public async Task RootStopCancelsAndDrainsAnEnteredUpgradeValidator()
    {
        await using var fixture = new WebSocketFixture(timeProvider: TimeProvider.System);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await fixture.StartJsonAsync(options: new()
        {
            SubProtocol = UaWebSocketProfiles.OpenApiSubProtocol,
            BearerValidator = async (_, token) =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); return null; }
                finally { exited.TrySetResult(); }
            }
        });
        await using var transport = new UaWebSocketJsonTransport(fixture.Endpoint.AbsoluteUri, fixture.JsonOptions,
            new() { TrustedRoot = fixture.Root }, UaWebSocketProfiles.OpenApiSubProtocol, "pending-token");
        var pending = transport.GetEndpointsAsync(new(), fixture.Token).AsTask();
        await entered.Task.WaitAsync(fixture.Token); await fixture.Server.DisposeAsync();
        Assert.That(exited.Task.IsCompletedSuccessfully, Is.True);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await pending))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadCommunicationError));
    }

    /// <summary>标准 Call 指向当前业务方法，关联和认证头仍由正式客户端独占生成。</summary>
    private static CallRequest Call() => new() { MethodsToCall = new[] { new CallMethodRequest { ObjectId = UaNodeIds.Server, MethodId = HoldId } } };
}
