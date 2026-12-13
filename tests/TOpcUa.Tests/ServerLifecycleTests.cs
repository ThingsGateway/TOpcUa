using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过真实证书校验与 Foundation 监听验证启动、失败重试及停止的资源所有权。
/// </summary>
public sealed class ServerLifecycleTests
{
    /// <summary>DNS端点和IPv6字面量均绑定具体回环地址，发现广告保留原身份并完成真实Session业务。</summary>
    [TestCase("localhost")]
    [TestCase("::1")]
    public async Task ListenerResolvesDnsAndPreservesIpv6EndpointIdentity(string host)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var reservation = new TcpListener(host == "::1" ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0);
        reservation.Start(); var port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
        var endpoint = new UriBuilder("opc.tcp", host, port, "/identity").Uri.AbsoluteUri;
        await using var server = new UaServer(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token);
        var advertised = await client.GetEndpointsAsync(new(), timeout.Token);
        Assert.That(advertised.Endpoints!.Single().EndpointUrl, Is.EqualTo(endpoint));
        await client.OpenSessionAsync(timeout.Token);
        var read = await client.ReadAsync(new()
        {
            NodesToRead = new[] { new ReadValueId {
            NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        var value = read.Results!.Single();
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(value.Value!.Value.GetInt32(), Is.EqualTo((int)ServerState.Running));
        await client.CloseSessionAsync(new() { DeleteSubscriptions = true }, timeout.Token);
    }

    /// <summary>
    /// 停止须等待已进入校验的启动退场；排队启动不能在释放后创建新监听器或证书身份。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task DisposalWaitsForStartingListenerAndRejectsQueuedStarts(bool secure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var fixture = new SecurityHandshakeFixture();
        using var clock = new BlockingStartupClock();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        var secondEndpoint = SecurityHandshakeFixture.AllocateEndpoint();
        var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock)
        {
            Security = secure ? fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt) : null
        };
        Assert.That(clock.Entered.Task.IsCompleted, Is.False, "Construction must not evaluate the external startup clock.");
        Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Shutdown));
        var starting = Task.Run(async () => await server.StartAsync(endpoint, timeout.Token), timeout.Token);
        Task? queued = null;
        Task? stopping = null;
        try
        {
            await clock.Entered.Task.WaitAsync(timeout.Token);
            Assert.That(server.ServerStatus.StartTime, Is.EqualTo(DateTime.MinValue));
            Assert.That(server.ServerStatus.ServiceLevel, Is.Zero);
            queued = server.StartAsync(secondEndpoint, timeout.Token).AsTask();
            stopping = server.DisposeAsync().AsTask();
            Assert.That(stopping.IsCompleted, Is.False, "Disposal must drain the startup that still owns the identity initialization.");
            Assert.That(queued.IsCompleted, Is.False, "A second startup must not publish another listener while the first startup is in progress.");
            clock.Resume();
            var startupError = await CaptureAsync(starting);
            Assert.That(startupError, Is.InstanceOf<OperationCanceledException>());
            Assert.That(await CaptureAsync(queued), Is.InstanceOf<ObjectDisposedException>());
            await stopping.WaitAsync(timeout.Token);
            Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Shutdown));
            Assert.That(server.ServerStatus.StartTime, Is.EqualTo(DateTime.MinValue));
            Assert.That(server.Endpoint, Is.Null);
            Assert.That(server.Identity, Is.Null);
            using var listener = new TcpListener(IPAddress.Loopback, new Uri(endpoint).Port);
            listener.Start();
            using var other = new TcpListener(IPAddress.Loopback, new Uri(secondEndpoint).Port);
            other.Start();
            Assert.That(await CaptureAsync(server.StartAsync(endpoint, timeout.Token).AsTask()), Is.InstanceOf<ObjectDisposedException>());
        }
        finally
        {
            clock.Resume();
            await CaptureAsync(starting);
            if (queued != null)
                await CaptureAsync(queued);
            if (stopping != null)
                await stopping;
            await server.DisposeAsync();
        }
    }

    /// <summary>
    /// 监听端口失败必须释放当前通道配置，宿主可在解除占用后用同一服务器正常重试。
    /// </summary>
    [Test]
    public async Task FailedListenerStartCanBeRetriedWithoutLeakingItsEndpoint()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var endpoint = $"opc.tcp://127.0.0.1:{((IPEndPoint)blocker.LocalEndpoint).Port}/retry";
        await using var server = new UaServer();
        Assert.That(await CaptureAsync(server.StartAsync(endpoint, timeout.Token).AsTask()), Is.Not.Null);
        Assert.That(server.Endpoint, Is.Null);
        Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Shutdown));
        Assert.That(server.ServerStatus.StartTime, Is.EqualTo(DateTime.MinValue));
        blocker.Stop();
        await server.StartAsync(endpoint, timeout.Token);
        Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Running));
        Assert.That(server.ServerStatus.StartTime, Is.GreaterThan(DateTime.UnixEpoch));
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } },
            TimestampsToReturn = TimestampsToReturn.Neither
        }, timeout.Token);
        Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results[0].Value!.Value.GetInt32(), Is.Zero);
        Assert.That(await CaptureAsync(server.StartAsync(endpoint, timeout.Token).AsTask()), Is.InstanceOf<InvalidOperationException>());
    }

    /// <summary>
    /// 已取消的首次启动不能占用身份或监听资源，取消令牌不改变服务器后继启动能力。
    /// </summary>
    [Test]
    public async Task CancelledStartLeavesTheServerAvailableForANewAttempt()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await using var server = new UaServer();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        Assert.That(await CaptureAsync(server.StartAsync(endpoint, cancelled.Token).AsTask()), Is.InstanceOf<OperationCanceledException>());
        Assert.That(server.Endpoint, Is.Null);
        Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Shutdown));
        Assert.That(server.ServerStatus.StartTime, Is.EqualTo(DateTime.MinValue));
        await server.StartAsync(endpoint);
        Assert.That(server.Endpoint!.AbsoluteUri, Is.EqualTo(new Uri(endpoint).AbsoluteUri));
    }

    /// <summary>
    /// 捕获异步业务结果供检查精确异常类型，原调用仍被完整等待，不以异常吞没代替断言。
    /// </summary>
    private static async Task<Exception?> CaptureAsync(Task task)
    {
        try
        {
            await task;
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }
}
