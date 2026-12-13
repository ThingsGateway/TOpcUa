using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Https;
using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 持续目标及单次握手的真实取消、封顶退避、容量回收和停机排空验证。
/// </summary>
public sealed class ReverseConnectLifecycleTests
{
    /// <summary>服务器停止必须等待反向通道工厂退出，并回收停止期间才创建出来的真实通道。</summary>
    [Test]
    public async Task ServerStopDrainsPendingReverseChannelCreation()
    {
        using var resume = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new WebSocketFixture();
        await fixture.StartAsync();
        await using var listener = new WebSocketReverseFixture(fixture);
        await listener.StartAsync();
        UaWebSocketChannel? created = null;
        var connecting = Task.Run(async () => await fixture.Server.ConnectReverseAsync(listener.Endpoint.AbsoluteUri, owner =>
        {
            entered.TrySetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            created = new UaWebSocketChannel(listener.Endpoint, 30000, owner.ReceiveExternalFrameAsync,
                owner.ExternalChannelStoppedAsync, new UaWebSocketConnection(UaWebSocketProfiles.UacpSubProtocol,
                    new() { TrustedRoot = fixture.Root }), maximumChunkLength: fixture.Server.MaximumChunkLength);
            return created;
        }, 30000, fixture.Token), fixture.Token);
        Task? stopping = null;
        try
        {
            await entered.Task.WaitAsync(fixture.Token);
            stopping = fixture.Server.DisposeAsync().AsTask();
            Assert.That(stopping.IsCompleted, Is.False, "Server disposal must drain the reverse channel factory.");
            resume.Set();
            await Assert.CatchAsync<OperationCanceledException>(async () => await connecting.WaitAsync(fixture.Token));
            await stopping.WaitAsync(fixture.Token);
            Assert.That(created, Is.Not.Null);
            Assert.That(created!.DisposedValue, Is.True);
            Assert.That(created.Online, Is.False);
        }
        finally
        {
            resume.Set();
            try { await connecting.WaitAsync(fixture.Token); }
            catch (OperationCanceledException) { }
            if (stopping != null) await stopping.WaitAsync(fixture.Token);
            if (created is { DisposedValue: false })
            {
                await created.CloseAsync("Reverse channel creation test cleanup.", fixture.Token);
                created.Dispose();
            }
        }
    }

    /// <summary>服务器等待已接纳的检查点期间拒绝新 OPN，反向建立调用不能把未执行的握手报告为成功。</summary>
    [Test]
    public async Task StoppingServerRejectsPendingReverseOpening()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new ControlledDurableStore
        {
            BeforeSave = async (_, token) =>
        {
            saving.TrySetResult();
            await release.Task.WaitAsync(token);
        }
        };
        await using var server = new UaServer
        {
            DurableSubscriptions = new() { Store = store, CheckpointInterval = int.MaxValue }
        };
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var connecting = server.ConnectReverseAsync(
            $"opc.tcp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/reverse",
            cancellationToken: timeout.Token).AsTask();
        using var raw = await listener.AcceptTcpClientAsync(timeout.Token);
        Task? checkpoint = null;
        Task? stopping = null;
        UaReverseServerConnection? established = null;
        try
        {
            await RequireReverseHelloAsync(raw, server, timeout.Token);
            var endpoint = Encoding.UTF8.GetBytes(server.Endpoint!.AbsoluteUri);
            var hello = new byte[32 + endpoint.Length];
            new UaTcpHeader(UaTcpMessageType.Hello, (byte)'F', hello.Length).Write(hello);
            BinaryPrimitives.WriteUInt32LittleEndian(hello.AsSpan(12), UaTcpTestServer.ChunkLength);
            BinaryPrimitives.WriteUInt32LittleEndian(hello.AsSpan(16), UaTcpTestServer.ChunkLength);
            BinaryPrimitives.WriteInt32LittleEndian(hello.AsSpan(28), endpoint.Length);
            endpoint.CopyTo(hello, 32);
            await raw.GetStream().WriteAsync(hello, timeout.Token);
            var acknowledgement = new byte[28];
            await raw.GetStream().ReadExactlyAsync(acknowledgement, timeout.Token);
            Assert.That(UaTcpHeader.Read(acknowledgement, acknowledgement.Length).Type, Is.EqualTo(UaTcpMessageType.Acknowledge));

            var secure = new UaSecureConversation(UaEncodingLimits.Default);
            var body = UaMessageEncoding.EncodeMessage(new OpenSecureChannelRequest
            {
                RequestHeader = new() { RequestHandle = 1 },
                RequestType = SecurityTokenRequestType.Issue,
                SecurityMode = MessageSecurityMode.None,
                RequestedLifetime = 600000
            });
            var opening = secure.EncodeChunk(UaTcpMessageType.Open, (byte)'F', 1, body);
            secure.Clear();
            checkpoint = server.SaveSubscriptionCheckpointAsync(timeout.Token).AsTask();
            await saving.Task.WaitAsync(timeout.Token);
            stopping = server.DisposeAsync().AsTask();
            Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Shutdown));
            await raw.GetStream().WriteAsync(opening, timeout.Token);
            var failure = await Assert.ThrowsAsync<UaException>(async () =>
                established = await connecting.WaitAsync(timeout.Token));
            Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
        }
        finally
        {
            release.TrySetResult();
            raw.Dispose();
            if (checkpoint != null) await checkpoint.WaitAsync(timeout.Token);
            if (stopping != null) await stopping.WaitAsync(timeout.Token);
            if (established != null) await established.DisposeAsync();
        }
    }

    /// <summary>重复启动只拒绝本次调用，原监听和后续反向会话仍能完成真实服务。</summary>
    [Test]
    public async Task DuplicateStartPreservesTheActiveListener()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var listener = new UaReverseConnectListener();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await listener.StartAsync(endpoint, timeout.Token);
        var channel = listener.Channel;
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await listener.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token));
        Assert.That(listener.Endpoint?.AbsoluteUri, Is.EqualTo(new Uri(endpoint).AbsoluteUri));
        Assert.That(listener.Channel, Is.SameAs(channel));
        Assert.That(channel!.Online, Is.True);
        await using var server = new UaServer();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var client = new UaClient();
        var accepting = client.ConnectReverseAsync(listener, server.Endpoint!.AbsoluteUri, server.ApplicationUri, timeout.Token).AsTask();
        await using var connection = await server.ConnectReverseAsync(endpoint, cancellationToken: timeout.Token);
        await accepting;
        await client.OpenSessionAsync(timeout.Token);
        await RequireServerStateAsync(client, timeout.Token);
    }

    /// <summary>端口占用解除后，同一监听器可重新启动并完成反向握手和服务请求。</summary>
    [Test]
    public async Task FailedListenerStartCanRetryAfterThePortIsReleased()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Server.ExclusiveAddressUse = true;
        blocker.Start();
        var endpoint = $"opc.tcp://127.0.0.1:{((IPEndPoint)blocker.LocalEndpoint).Port}/retry";
        await using var listener = new UaReverseConnectListener();
        await Assert.ThrowsAsync<SocketException>(async () => await listener.StartAsync(endpoint, timeout.Token));
        blocker.Stop();
        await listener.StartAsync(endpoint, timeout.Token);
        await using var server = new UaServer();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var client = new UaClient();
        var accepting = client.ConnectReverseAsync(listener, server.Endpoint!.AbsoluteUri, server.ApplicationUri, timeout.Token).AsTask();
        await using var connection = await server.ConnectReverseAsync(endpoint, cancellationToken: timeout.Token);
        await accepting;
        await client.OpenSessionAsync(timeout.Token);
        await RequireServerStateAsync(client, timeout.Token);
    }

    /// <summary>端口占用导致启动失败后，异步作用域的释放必须保留原始绑定异常。</summary>
    [Test]
    public async Task FailedListenerStartPreservesTheBindErrorDuringDisposal()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Server.ExclusiveAddressUse = true;
        blocker.Start();
        var endpoint = $"opc.tcp://127.0.0.1:{((IPEndPoint)blocker.LocalEndpoint).Port}/reverse";
        SocketException? bindError = null;
        var observed = await Assert.ThrowsAsync<SocketException>(async () =>
        {
            await using var listener = new UaReverseConnectListener();
            try { await listener.StartAsync(endpoint, timeout.Token); }
            catch (SocketException error) { bindError = error; throw; }
        });
        Assert.That(bindError, Is.Not.Null);
        Assert.That(observed, Is.SameAs(bindError));
    }

    /// <summary>物理监听已释放时，重复关闭及所属设备释放都应成功，停止令牌仍可观察。</summary>
    [Test]
    public async Task DisposedListenerChannelCanBeClosedRepeatedly()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var listener = new UaReverseConnectListener();
        await listener.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        var channel = listener.Channel!;
        channel.Dispose();
        Assert.That(channel.ClosedToken.IsCancellationRequested, Is.True);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await channel.CloseAsync("The reverse listener has already stopped.", timeout.Token);
            Assert.That(result.IsSuccess, Is.True);
        }
        await listener.DisposeAsync().AsTask().WaitAsync(timeout.Token);
    }

    /// <summary>
    /// 持续目标在原客户端断线后实际创建新通道并恢复原Session，单独停止目标不停止普通服务。
    /// </summary>
    [Test]
    public async Task PersistentTargetReconnectsAndPreservesTheRecoverableSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new UaServer();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var listener = new UaReverseConnectListener();
        await listener.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var first = new UaClient();
        var accepting = first.ConnectReverseAsync(listener, server.Endpoint!.AbsoluteUri, server.ApplicationUri, timeout.Token).AsTask();
        await using var registration = server.AddReverseConnection(new UaReverseConnectOptions
        {
            ListenerUrl = listener.Endpoint!.AbsoluteUri,
            ReconnectInterval = 30,
            InitialRetryDelay = 30,
            MaximumRetryDelay = 60,
            OperationTimeout = 2000
        });
        await accepting;
        await WaitForStatusAsync(registration, status => status.IsConnected, timeout.Token);
        Assert.That(registration.Status.ConnectionAttempts, Is.EqualTo(1));
        await first.OpenSessionAsync(timeout.Token);
        var token = first.AuthenticationToken;
        using var recovery = first.CaptureSessionRecovery();
        await first.DisposeAsync();
        await using var second = new UaClient();
        await second.ConnectReverseAsync(listener, server.Endpoint.AbsoluteUri, server.ApplicationUri, timeout.Token);
        await second.RecoverSessionAsync(recovery, timeout.Token);
        Assert.That(second.AuthenticationToken, Is.EqualTo(token));
        await RequireServerStateAsync(second, timeout.Token);
        await WaitForStatusAsync(registration, status => status.IsConnected && status.ConnectionAttempts >= 2, timeout.Token);
        Assert.That(registration.Status.ConsecutiveFailures, Is.Zero);
        Assert.That(registration.Status.LastStatusCode, Is.EqualTo(UaStatusCodes.Good));
        await registration.DisposeAsync();
        Assert.That(registration.Status.IsStopped, Is.True);
        Assert.That(registration.Status.IsConnected, Is.False);
        await using var normal = new UaClient();
        await normal.ConnectAsync(server.Endpoint.AbsoluteUri, timeout.Token);
        await normal.OpenSessionAsync(timeout.Token);
        await RequireServerStateAsync(normal, timeout.Token);
    }

    /// <summary>
    /// 原始客户端三次明确拒绝，完整及拆分ERR均保留准确协议错误并按首次、二倍、封顶延迟重试。
    /// </summary>
    [TestCase(false, TestName = "RejectedTargetsRetainTheProtocolErrorAndCappedBackoff")]
    [TestCase(true, TestName = "ReverseReject_FragmentedErrorPreservesExactStatusAndBackoff")]
    public async Task RejectedTargetsRetainTheProtocolErrorAndCappedBackoff(bool fragmented)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var rawListener = new TcpListener(IPAddress.Loopback, 0);
        rawListener.Start();
        var target = $"opc.tcp://127.0.0.1:{((IPEndPoint)rawListener.LocalEndpoint).Port}/reverse";
        await using var server = new UaServer();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var registration = server.AddReverseConnection(new UaReverseConnectOptions
        {
            ListenerUrl = target,
            InitialRetryDelay = 100,
            MaximumRetryDelay = 250,
            ReconnectInterval = 100,
            OperationTimeout = 2000
        });
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            using var raw = await rawListener.AcceptTcpClientAsync(timeout.Token);
            await RequireReverseHelloAsync(raw, server, timeout.Token);
            var error = Error(UaStatusCodes.BadSecurityPolicyRejected);
            if (fragmented)
            {
                await raw.GetStream().WriteAsync(error.AsMemory(0, 9), timeout.Token);
                await raw.GetStream().WriteAsync(error.AsMemory(9), timeout.Token);
            }
            else await raw.GetStream().WriteAsync(error, timeout.Token);
            await WaitForStatusAsync(registration, status => status.ConsecutiveFailures == attempt, timeout.Token);
            Assert.That(registration.Status.LastStatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
            Assert.That(registration.Status.ConnectionAttempts, Is.EqualTo(attempt));
            Assert.That(registration.Status.NextAttemptDelay, Is.EqualTo(attempt == 1 ? 100 : attempt == 2 ? 200 : 250));
        }
        await registration.DisposeAsync();
        var stoppedAttempts = registration.Status.ConnectionAttempts;
        using var absence = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
        await Assert.CatchAsync<OperationCanceledException>(async () => { using var unexpected = await rawListener.AcceptTcpClientAsync(absence.Token); });
        Assert.That(registration.Status.ConnectionAttempts, Is.EqualTo(stoppedAttempts));
        Assert.That(registration.Status.IsStopped, Is.True);
    }

    /// <summary>
    /// 服务端在RHE已发出而HEL尚未到达时停止，必须取消真实在途握手并关闭其Socket后才完成释放。
    /// </summary>
    [Test]
    public async Task ServerStopDrainsTheOwnedReverseHandshake()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var rawListener = new TcpListener(IPAddress.Loopback, 0);
        rawListener.Start();
        await using var server = new UaServer();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var registration = server.AddReverseConnection(new UaReverseConnectOptions
        {
            ListenerUrl = $"opc.tcp://127.0.0.1:{((IPEndPoint)rawListener.LocalEndpoint).Port}/reverse",
            OperationTimeout = 30000
        });
        using var raw = await rawListener.AcceptTcpClientAsync(timeout.Token);
        await RequireReverseHelloAsync(raw, server, timeout.Token);
        await server.DisposeAsync().AsTask().WaitAsync(timeout.Token);
        Assert.That(registration.Status.IsStopped, Is.True);
        Assert.That(registration.Status.IsConnected, Is.False);
        Assert.That(await raw.GetStream().ReadAsync(new byte[1], timeout.Token), Is.Zero);
        Assert.That(() => server.AddReverseConnection(new UaReverseConnectOptions { ListenerUrl = "opc.tcp://localhost:4840/reverse" }),
            Throws.InstanceOf<ObjectDisposedException>());
    }

    /// <summary>
    /// 未收到HEL的单次尝试按总预算失败并释放容量，后继正确目标可使用同一台服务器成功建连。
    /// </summary>
    [Test]
    public async Task OneShotTimeoutReleasesTheServerConnectionQuota()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var rawListener = new TcpListener(IPAddress.Loopback, 0);
        rawListener.Start();
        await using var server = new UaServer { MaximumReverseConnections = 1 };
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        var opening = server.ConnectReverseAsync($"opc.tcp://127.0.0.1:{((IPEndPoint)rawListener.LocalEndpoint).Port}/reverse", 100, timeout.Token).AsTask();
        using var raw = await rawListener.AcceptTcpClientAsync(timeout.Token);
        await RequireReverseHelloAsync(raw, server, timeout.Token);
        var failure = await Assert.ThrowsAsync<UaException>(async () => await opening);
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadTimeout));
        Assert.That(await raw.GetStream().ReadAsync(new byte[1], timeout.Token), Is.Zero);
        await using var listener = new UaReverseConnectListener();
        await listener.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var client = new UaClient();
        var accepting = client.ConnectReverseAsync(listener, server.Endpoint!.AbsoluteUri, server.ApplicationUri, timeout.Token).AsTask();
        await using var connection = await server.ConnectReverseAsync(listener.Endpoint!.AbsoluteUri, cancellationToken: timeout.Token);
        await accepting;
        await client.OpenSessionAsync(timeout.Token);
        await RequireServerStateAsync(client, timeout.Token);
    }

    /// <summary>
    /// 等待容量错误与操作超时各自清理槽位，不能取消仍有效的其它等待者或遗留等待目录。
    /// </summary>
    [Test]
    public async Task WaitCapacityCancellationAndTimeoutLeaveTheListenerUsable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var server = new UaServer();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var listener = new UaReverseConnectListener { MaximumConnections = 1 };
        await listener.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using var first = new UaClient();
        var waiting = first.ConnectReverseAsync(listener, server.Endpoint!.AbsoluteUri, server.ApplicationUri, cancelled.Token).AsTask();
        await using var rejected = new UaClient();
        var full = await Assert.ThrowsAsync<UaException>(async () => await rejected.ConnectReverseAsync(listener, server.Endpoint.AbsoluteUri, server.ApplicationUri, timeout.Token));
        Assert.That(full!.StatusCode, Is.EqualTo(UaStatusCodes.BadTcpServerTooBusy));
        Assert.That(waiting.IsCompleted, Is.False);
        cancelled.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await waiting);
        await using var expiring = new UaClient { OperationTimeout = 40 };
        var expired = await Assert.ThrowsAsync<UaException>(async () => await expiring.ConnectReverseAsync(listener, server.Endpoint.AbsoluteUri, server.ApplicationUri, timeout.Token));
        Assert.That(expired!.StatusCode, Is.EqualTo(UaStatusCodes.BadTimeout));
        await using var next = new UaClient();
        var accepting = next.ConnectReverseAsync(listener, server.Endpoint.AbsoluteUri, server.ApplicationUri, timeout.Token).AsTask();
        await using var connection = await server.ConnectReverseAsync(listener.Endpoint!.AbsoluteUri, cancellationToken: timeout.Token);
        await accepting;
        await next.OpenSessionAsync(timeout.Token);
        await RequireServerStateAsync(next, timeout.Token);
    }

    /// <summary>
    /// 客户端释放本身必须取消尚未到达的RHE等待，后继等待者能立刻使用原有容量。
    /// </summary>
    [Test]
    public async Task DisposingAWaitingClientCancelsAndReclaimsItsSlot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var listener = new UaReverseConnectListener { MaximumConnections = 1 };
        await listener.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var first = new UaClient { OperationTimeout = 30000 };
        var waiting = first.ConnectReverseAsync(listener, "opc.tcp://localhost:4840/server", "urn:test:server", timeout.Token).AsTask();
        await first.DisposeAsync().AsTask().WaitAsync(timeout.Token);
        await Assert.CatchAsync<OperationCanceledException>(async () => await waiting);
        await using var next = new UaClient { OperationTimeout = 40 };
        var expired = await Assert.ThrowsAsync<UaException>(async () => await next.ConnectReverseAsync(listener,
            "opc.tcp://localhost:4840/server", "urn:test:server", timeout.Token));
        Assert.That(expired!.StatusCode, Is.EqualTo(UaStatusCodes.BadTimeout));
    }

    /// <summary>
    /// 释放反向监听器会关闭已交接通道并退休客户端认证，但不关闭独立服务器的普通监听。
    /// </summary>
    [Test]
    public async Task ListenerStopClosesHandedOffChannelsAndRetiresAuthentication()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var server = new UaServer();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var listener = new UaReverseConnectListener();
        await listener.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var client = new UaClient();
        var accepting = client.ConnectReverseAsync(listener, server.Endpoint!.AbsoluteUri, server.ApplicationUri, timeout.Token).AsTask();
        await using var connection = await server.ConnectReverseAsync(listener.Endpoint!.AbsoluteUri, cancellationToken: timeout.Token);
        await accepting;
        await client.OpenSessionAsync(timeout.Token);
        await listener.DisposeAsync().AsTask().WaitAsync(timeout.Token);
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        Assert.That(connection.IsConnected, Is.False);
        await using var normal = new UaClient();
        await normal.ConnectAsync(server.Endpoint.AbsoluteUri, timeout.Token);
        await normal.OpenSessionAsync(timeout.Token);
        await RequireServerStateAsync(normal, timeout.Token);
    }

    /// <summary>
    /// 用业务读取确认服务器真实可用，不能仅以空会话Token或在线Socket判定恢复成功。
    /// </summary>
    private static async Task RequireServerStateAsync(UaClient client, CancellationToken cancellationToken)
    {
        var response = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
        { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        Assert.That(response.Results, Has.Length.EqualTo(1));
        Assert.That(response.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results[0].Value!.Value.Type, Is.EqualTo(UaBuiltInType.Int32));
        Assert.That(response.Results[0].Value!.Value.GetInt32(), Is.EqualTo((int)ServerState.Running));
    }

    /// <summary>
    /// 等待指定的反向连接注册状态，调用方令牌控制等待期限。
    /// </summary>
    private static async Task WaitForStatusAsync(UaReverseConnectRegistration registration, Func<UaReverseConnectStatus, bool> condition,
        CancellationToken cancellationToken)
    {
        while (!condition(registration.Status)) await Task.Delay(5, cancellationToken);
    }

    /// <summary>
    /// 独立解码RHE字段顺序和UTF-8长度，核对实际公布的是业务端点而不是客户端监听地址。
    /// </summary>
    private static async Task RequireReverseHelloAsync(TcpClient raw, UaServer server, CancellationToken cancellationToken)
    {
        var header = new byte[8];
        await raw.GetStream().ReadExactlyAsync(header, cancellationToken);
        Assert.That(header.AsSpan(0, 4).SequenceEqual("RHEF"u8), Is.True);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        Assert.That(length, Is.InRange(16u, 8192u));
        var body = new byte[length - 8];
        await raw.GetStream().ReadExactlyAsync(body, cancellationToken);
        var serverLength = BinaryPrimitives.ReadInt32LittleEndian(body);
        Assert.That(Encoding.UTF8.GetString(body, 4, serverLength), Is.EqualTo(server.ApplicationUri));
        var endpointLength = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4 + serverLength));
        Assert.That(endpointLength, Is.EqualTo(body.Length - 8 - serverLength));
        Assert.That(Encoding.UTF8.GetString(body, 8 + serverLength, endpointLength), Is.EqualTo(server.Endpoint!.AbsoluteUri));
    }

    /// <summary>
    /// 原始对端用独立小端写入标准ERR，避免错误接收与发送同时复用生成器而掩盖线格式缺陷。
    /// </summary>
    private static byte[] Error(uint code)
    {
        var reason = "Reverse security was rejected."u8;
        var bytes = new byte[16 + reason.Length];
        "ERRF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)bytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), code);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), reason.Length);
        reason.CopyTo(bytes.AsSpan(16));
        return bytes;
    }
}
