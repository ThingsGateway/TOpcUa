using System;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Https;
using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>OpenAPI 升级身份、到期、在途限额和根停机的真实协议边界。</summary>
public sealed class WebSocketJsonSecurityTests
{
    /// <summary>仅用于当前夹具的真实业务屏障，不靠日志或私有字段观察进入。</summary>
    private static readonly UaNodeId HoldId = new("WebSocket.OpenApiHold", 1);

    /// <summary>独立连接使用固定请求句柄，坏连接退场后不能把旧响应关联给后继服务。</summary>
    private const uint HeldHandle = 81, NextHandle = 82;

    /// <summary>RFC 6455 临时资源不足的准确线上关闭状态。</summary>
    private const WebSocketCloseStatus TryAgainLater = (WebSocketCloseStatus)1013;

    /// <summary>bearer 必须在 101 之前验证，缺失验证器、拒绝、到期和验证器异常都不授予业务身份。</summary>
    [TestCase("missing")]
    [TestCase("rejected")]
    [TestCase("expired")]
    [TestCase("throwing")]
    public async Task InvalidBearerUpgradeIsRejectedBeforeWebSocketAndAllowsAValidSuccessor(string invalid)
    {
        await using var fixture = new WebSocketFixture(timeProvider: TimeProvider.System);
        await fixture.StartJsonAsync(options: new()
        {
            SubProtocol = UaWebSocketProfiles.OpenApiSubProtocol,
            BearerValidator = invalid == "missing" ? null : (_, _) => invalid switch
            {
                "rejected" => ValueTask.FromResult<UaSessionlessIdentity?>(null),
                "expired" => ValueTask.FromResult<UaSessionlessIdentity?>(new(UserTokenType.IssuedToken, "operator", DateTimeOffset.UtcNow.AddSeconds(-1))),
                _ => throw new InvalidOperationException("The configured identity provider failed.")
            }
        });
        await using (var wire = new HttpsWireConnection())
        {
            await wire.ConnectAsync(fixture.Endpoint, fixture.TlsCertificate, fixture.Token);
            await wire.SendAsync($"GET {fixture.Endpoint.PathAndQuery} HTTP/1.1\r\nHost: {fixture.Endpoint.Authority}\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: MDEyMzQ1Njc4OWFiY2RlZg==\r\nSec-WebSocket-Protocol: {UaWebSocketProfiles.OpenApiBearerPrefix}invalid-token\r\n\r\n", fixture.Token);
            var response = await wire.ReadResponseAsync(fixture.Token);
            Assert.That(response.Header, Does.StartWith(invalid == "throwing" ? "HTTP/1.1 500 " : "HTTP/1.1 401 "));
            Assert.That(response.Body, Is.Empty);
        }
        var next = fixture.CreateJsonClient(); await next.OpenSessionAsync(fixture.Token);
        Assert.That(WebSocketFixture.Value(await next.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>并行拒绝的完整响应必须越过真实TLS管线后才能关闭，认证异常不消耗后继连接容量。</summary>
    [Test]
    public async Task ConcurrentProviderFailuresDeliverCompleteHttpRejectionsBeforeClosing()
    {
        await using var fixture = new WebSocketFixture(timeProvider: TimeProvider.System);
        var calls = 0; const int requests = 16;
        await fixture.StartJsonAsync(options: new()
        {
            SubProtocol = UaWebSocketProfiles.OpenApiSubProtocol,
            BearerValidator = (_, _) => { Interlocked.Increment(ref calls); throw new InvalidOperationException("The identity provider failed."); }
        });
        await Task.WhenAll(Enumerable.Range(0, requests).Select(async _ =>
        {
            await using var wire = new HttpsWireConnection();
            await wire.ConnectAsync(fixture.Endpoint, fixture.TlsCertificate, fixture.Token);
            await wire.SendAsync($"GET {fixture.Endpoint.PathAndQuery} HTTP/1.1\r\nHost: {fixture.Endpoint.Authority}\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: MDEyMzQ1Njc4OWFiY2RlZg==\r\nSec-WebSocket-Protocol: {UaWebSocketProfiles.OpenApiBearerPrefix}invalid-token\r\n\r\n", fixture.Token);
            var rejected = await wire.ReadResponseAsync(fixture.Token);
            Assert.That(rejected.Header, Does.StartWith("HTTP/1.1 500 "));
            Assert.That(rejected.Body, Is.Empty);
        }));
        Assert.That(calls, Is.EqualTo(requests));
        var next = fixture.CreateJsonClient(); await next.OpenSessionAsync(fixture.Token);
        Assert.That(WebSocketFixture.Value(await next.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>已验证升级主体贯穿无会话方法及原审计上下文，不能被请求正文中另一访问令牌替换。</summary>
    [Test]
    public async Task ValidBearerCreatesTheRealSessionlessSubjectAndRejectsIdentitySubstitution()
    {
        await using var fixture = new WebSocketFixture(timeProvider: TimeProvider.System);
        UaAuthenticatedUser? observed = null;
        fixture.Server.AddressSpace.AddMethod(UaNodeIds.Server, new(HoldId, NodeClass.Method, new(1, "Identity"), default,
            method: new(Array.Empty<Argument>(), Array.Empty<Argument>(), (context, _) => { observed = context.User; return ValueTask.FromResult(new CallMethodResult()); })));
        await fixture.StartJsonAsync(options: new()
        {
            SubProtocol = UaWebSocketProfiles.OpenApiSubProtocol,
            BearerValidator = (token, _) => ValueTask.FromResult<UaSessionlessIdentity?>(token == "trusted-token"
                ? new(UserTokenType.IssuedToken, "operator", DateTimeOffset.MaxValue) : null),
            Transport = new()
            {
                MessageEncoding = UaServiceMessageEncoding.Json,
                Sessionless = new()
                { ValidateAccessToken = (_, _) => ValueTask.FromResult<UaSessionlessIdentity?>(new(UserTokenType.IssuedToken, "intruder", DateTimeOffset.MaxValue)) }
            }
        });
        await using var transport = new UaWebSocketJsonTransport(fixture.Endpoint.AbsoluteUri, fixture.JsonOptions,
            new() { TrustedRoot = fixture.Root }, UaWebSocketProfiles.OpenApiSubProtocol, "trusted-token");
        Assert.That((await transport.CallAsync(new()
        {
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = UaNodeIds.Server,
            MethodId = HoldId } }
        }, fixture.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(observed!.Value.TokenType, Is.EqualTo(UserTokenType.IssuedToken));
        Assert.That(observed.Value.Subject, Is.EqualTo("operator")); Assert.That(observed.Value.SessionToken.IsNull, Is.True);
        await using var substitute = new UaWebSocketJsonTransport(fixture.Endpoint.AbsoluteUri,
            fixture.JsonOptions with { AuthenticationToken = new("other-access-token") }, new() { TrustedRoot = fixture.Root },
            UaWebSocketProfiles.OpenApiSubProtocol, "trusted-token");
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await substitute.ReadAsync(WebSocketFixture.Read(), fixture.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadIdentityChangeNotSupported));
        Assert.That(WebSocketFixture.Value(await transport.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>真实升级凭据到期会取消已进入方法并终止原连接，新凭据仍能在同一服务器执行业务。</summary>
    [Test]
    public async Task CredentialExpiryCancelsEnteredBusinessAndPermitsFreshCredentials()
    {
        await using var fixture = new WebSocketFixture(timeProvider: TimeProvider.System);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        InstallHold(fixture, entered, exited);
        var expires = DateTimeOffset.MaxValue;
        await fixture.StartJsonAsync(options: new()
        {
            SubProtocol = UaWebSocketProfiles.OpenApiSubProtocol,
            BearerValidator = (token, _) =>
            {
                var expiry = token == "short-lived" ? DateTimeOffset.UtcNow.AddMilliseconds(700) : DateTimeOffset.MaxValue;
                if (token == "short-lived") expires = expiry;
                return ValueTask.FromResult<UaSessionlessIdentity?>(new(UserTokenType.IssuedToken, "operator", expiry));
            },
            Transport = new() { MessageEncoding = UaServiceMessageEncoding.Json, Sessionless = new() }
        });
        await using var original = new UaWebSocketJsonTransport(fixture.Endpoint.AbsoluteUri, fixture.JsonOptions,
            new() { TrustedRoot = fixture.Root }, UaWebSocketProfiles.OpenApiSubProtocol, "short-lived");
        var pending = original.CallAsync(Call(), fixture.Token).AsTask();
        await entered.Task.WaitAsync(fixture.Token);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await pending))!.StatusCode, Is.EqualTo(UaStatusCodes.BadConnectionClosed));
        await exited.Task.WaitAsync(fixture.Token);
        Assert.That(DateTimeOffset.UtcNow, Is.GreaterThanOrEqualTo(expires));
        await using var successor = new UaWebSocketJsonTransport(fixture.Endpoint.AbsoluteUri, fixture.JsonOptions,
            new() { TrustedRoot = fixture.Root }, UaWebSocketProfiles.OpenApiSubProtocol, "fresh-token");
        Assert.That(WebSocketFixture.Value(await successor.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>OpenAPI 满额不积累队列；关闭只取消原物理连接的方法，释放后原逻辑 Session 可以继续正常读取。</summary>
    [Test]
    public async Task PendingMessageLimitCancelsOnlyTheOverloadedConnection()
    {
        await using var fixture = new WebSocketFixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        InstallHold(fixture, entered, exited);
        await fixture.StartJsonAsync(options: new() { SubProtocol = UaWebSocketProfiles.OpenApiSubProtocol, MaximumPendingMessages = 1 });
        var client = fixture.CreateJsonClient(); await client.OpenSessionAsync(fixture.Token);
        using var socket = await fixture.ConnectIndependentAsync(UaWebSocketProfiles.OpenApiSubProtocol);
        var call = Call(); call.RequestHeader = new() { AuthenticationToken = client.AuthenticationToken, RequestHandle = HeldHandle };
        await SendAsync(socket, call, fixture); await entered.Task.WaitAsync(fixture.Token);
        var read = WebSocketFixture.Read(); read.RequestHeader = new() { AuthenticationToken = client.AuthenticationToken, RequestHandle = NextHandle };
        await SendAsync(socket, read, fixture);
        var response = await socket.ReceiveAsync(new byte[256].AsMemory(), fixture.Token);
        Assert.That(response.MessageType, Is.EqualTo(WebSocketMessageType.Close));
        Assert.That(socket.CloseStatus, Is.EqualTo(TryAgainLater));
        await exited.Task.WaitAsync(fixture.Token);
        Assert.That(WebSocketFixture.Value(await client.ReadAsync(WebSocketFixture.Read(), fixture.Token)), Is.EqualTo(WebSocketFixture.InitialValue));
    }

    /// <summary>单条请求和响应各自合法但同时存活超额时关闭本连接；小请求可在新连接读取同一未损坏值。</summary>
    [TestCase(UaWebSocketProfiles.UaJsonSubProtocol)]
    [TestCase(UaWebSocketProfiles.OpenApiSubProtocol)]
    public async Task RetainedBudgetIncludesTheRequestAndItsPendingResponse(string protocol)
    {
        const int retainedLimit = 4096;
        var nodeId = new UaNodeId("WebSocket.ResponseBudget", 1);
        var text = new string('v', 1500);
        await using var fixture = new WebSocketFixture();
        fixture.Server.AddressSpace.AddNode(new(nodeId, NodeClass.Variable, new(1, "ResponseBudget"), default, UaNodeIds.String,
            new(new(UaBuiltInType.String, text))));
        var limits = new UaEncodingLimits(retainedLimit, retainedLimit);
        await fixture.StartJsonAsync(options: new()
        {
            SubProtocol = protocol,
            MaximumRetainedMessageBytes = retainedLimit,
            Transport = new() { MessageEncoding = UaServiceMessageEncoding.Json, Limits = limits }
        });
        var client = fixture.CreateJsonClient(); await client.OpenSessionAsync(fixture.Token);
        using (var socket = await fixture.ConnectIndependentAsync(protocol))
        {
            var request = WebSocketFixture.Read(nodeId);
            request.RequestHeader = new() { AuthenticationToken = client.AuthenticationToken, RequestHandle = NextHandle };
            var encoded = UaJsonEncoding.EncodeMessage(request, fixture.Server.AddressSpace.TextEncodingContext);
            var body = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(encoded.AsSpan(0, encoded.Length - 1))
                + ",\"Padding\":\"" + new string('a', 2800) + "\"}");
            Assert.That(body.Length, Is.LessThanOrEqualTo(retainedLimit));
            Assert.That(body.Length + text.Length, Is.GreaterThan(retainedLimit));
            await socket.SendAsync(body.AsMemory(), WebSocketMessageType.Text, true, fixture.Token);
            Assert.That((await socket.ReceiveAsync(new byte[256].AsMemory(), fixture.Token)).MessageType, Is.EqualTo(WebSocketMessageType.Close));
            Assert.That(socket.CloseStatus, Is.EqualTo(TryAgainLater));
        }
        Assert.That((await client.ReadAsync(WebSocketFixture.Read(nodeId), fixture.Token)).Results!.Single().Value!.Value.Value, Is.EqualTo(text));
    }

    /// <summary>根服务器释放同时排空原消息入口和尚未发送请求的 WSS；返回后已进入业务完成取消。</summary>
    [Test]
    public async Task RootServerStopDrainsTheMessageCoreAndIdleUpgrade()
    {
        await using var fixture = new WebSocketFixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        InstallHold(fixture, entered, exited);
        await fixture.StartJsonAsync(options: new() { SubProtocol = UaWebSocketProfiles.OpenApiSubProtocol });
        using var idle = await fixture.ConnectIndependentAsync(UaWebSocketProfiles.OpenApiSubProtocol);
        var client = fixture.CreateJsonClient(); await client.OpenSessionAsync(fixture.Token);
        var pending = client.CallAsync(Call(), fixture.Token).AsTask(); await entered.Task.WaitAsync(fixture.Token);
        await fixture.Server.DisposeAsync();
        Assert.That(exited.Task.IsCompletedSuccessfully, Is.True);
        Assert.That(await Assert.CatchAsync(async () => await pending), Is.Not.Null);
        Assert.That((await idle.ReceiveAsync(new byte[256].AsMemory(), fixture.Token)).MessageType, Is.EqualTo(WebSocketMessageType.Close));
        Assert.That(await Assert.ThrowsAsync<WebSocketException>(async () => { using var rejected = await fixture.ConnectIndependentAsync(UaWebSocketProfiles.OpenApiSubProtocol); }), Is.Not.Null);
    }

    /// <summary>安装可挂起的服务端方法，通过进入和退出信号观察调用取消。</summary>
    private static void InstallHold(WebSocketFixture fixture, TaskCompletionSource entered, TaskCompletionSource exited)
        => fixture.Server.AddressSpace.AddMethod(UaNodeIds.Server, new(HoldId, NodeClass.Method, new(1, "Hold"), default,
            method: new(Array.Empty<Argument>(), Array.Empty<Argument>(), async (_, token) =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); return new(); }
                finally { exited.TrySetResult(); }
            })));

    /// <summary>标准方法请求只指定真实对象和方法，普通客户端独占其认证及关联头。</summary>
    private static CallRequest Call() => new() { MethodsToCall = new[] { new CallMethodRequest { ObjectId = UaNodeIds.Server, MethodId = HoldId } } };

    /// <summary>独立连接发送完整现代 JSON 标准请求，发送完成后清零借用正文。</summary>
    private static async Task SendAsync(ClientWebSocket socket, IUaServiceRequest request, WebSocketFixture fixture)
    {
        var bytes = UaJsonEncoding.EncodeMessage(request, fixture.Server.AddressSpace.TextEncodingContext);
        try { await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, fixture.Token); }
        finally { bytes.AsSpan().Clear(); }
    }
}
