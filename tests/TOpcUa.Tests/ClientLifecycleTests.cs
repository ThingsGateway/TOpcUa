using System;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Https;
using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实连接初始化与客户端释放交错时，关闭准入并排空本实例拥有的操作。</summary>
public sealed class ClientLifecycleTests
{
    /// <summary>会话请求已经进入服务器但尚未响应时，释放先关闭传输并结束等待，再排空会话建立操作。</summary>
    [Test]
    public async Task DisposalInterruptsPendingSessionEstablishment()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new UaServer();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var client = new UaClient { OperationTimeout = 30000 };
        await client.ConnectAsync(server.Endpoint!.AbsoluteUri, timeout.Token);
        using var observation = server.Channel!.ChannelReceived.Subscribe(async (_, args, _) =>
        {
            if (args.RequestInfo is UaTcpMessage { Header.Type: UaTcpMessageType.Message })
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(timeout.Token);
            }
        }, prepend: true);
        var opening = client.OpenSessionAsync(timeout.Token).AsTask();
        Task? stopping = null;
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            stopping = client.DisposeAsync().AsTask();
            await stopping.WaitAsync(TimeSpan.FromSeconds(3), timeout.Token);
            Assert.That(await CaptureAsync(opening, timeout.Token), Is.Not.Null);
            Assert.That(client.Channel!.Online, Is.False);
            Assert.That(client.AuthenticationToken.IsNull, Is.True);
        }
        finally
        {
            release.TrySetResult();
            await CaptureAsync(opening, timeout.Token);
            if (stopping != null) await stopping.WaitAsync(timeout.Token);
        }
    }

    /// <summary>本地身份校验暂停时，TCP 拨号与反向接纳均须等待初始化退出并拒绝排队连接。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task DisposalDrainsTcpOrReverseInitialization(bool reverse)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var security = new SecurityHandshakeFixture();
        using var clock = new BlockingStartupClock();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, security.Clock)
        { Security = security.ServerOptions(MessageSecurityMode.SignAndEncrypt) };
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var listener = new UaReverseConnectListener();
        if (reverse) await listener.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            Security = security.ClientOptions(MessageSecurityMode.SignAndEncrypt),
            TimeProvider = clock
        };
        await RequireDrainedInitializationAsync(client, clock, () => reverse
            ? client.ConnectReverseAsync(listener, server.Endpoint!.AbsoluteUri, server.ApplicationUri, timeout.Token).AsTask()
            : client.ConnectAsync(server.Endpoint!.AbsoluteUri, timeout.Token).AsTask(), timeout.Token);
    }

    /// <summary>WSS 初始化尚未交接通道时，释放仍等待其退场，不能在释放完成后建立新的加密连接。</summary>
    [Test]
    public async Task DisposalDrainsWebSocketInitialization()
    {
        using var clock = new BlockingStartupClock();
        await using var fixture = new WebSocketFixture(MessageSecurityMode.SignAndEncrypt);
        await fixture.StartAsync();
        var client = fixture.CreateClient(clock);
        await RequireDrainedInitializationAsync(client, clock, () => client.ConnectWebSocketAsync(
            fixture.Endpoint.AbsoluteUri, new() { TrustedRoot = fixture.Root }, fixture.Token).AsTask(), fixture.Token);
    }

    /// <summary>以真实证书校验作为屏障，验证释放等待在途初始化、取消原调用并拒绝排队者。</summary>
    private static async Task RequireDrainedInitializationAsync(UaClient client, BlockingStartupClock clock,
        Func<Task> connect, CancellationToken cancellationToken)
    {
        var starting = Task.Run(connect, cancellationToken);
        Task? queued = null;
        Task? stopping = null;
        try
        {
            await clock.Entered.Task.WaitAsync(cancellationToken);
            queued = connect();
            stopping = client.DisposeAsync().AsTask();
            Assert.That(stopping.IsCompleted, Is.False, "Disposal must drain the connection initialization.");
            Assert.That(queued.IsCompleted, Is.False, "Queued connection must wait for the active initialization.");
            clock.Resume();
            Assert.That(await CaptureAsync(starting, cancellationToken), Is.InstanceOf<OperationCanceledException>());
            Assert.That(await CaptureAsync(queued, cancellationToken), Is.InstanceOf<ObjectDisposedException>());
            await stopping.WaitAsync(cancellationToken);
            Assert.That(client.Channel, Is.Null);
        }
        finally
        {
            clock.Resume();
            await CaptureAsync(starting, cancellationToken);
            if (queued != null) await CaptureAsync(queued, cancellationToken);
            if (stopping != null) await stopping.WaitAsync(cancellationToken);
            if (client.Channel is { } channel)
            {
                await channel.CloseAsync("Client initialization test cleanup.", cancellationToken);
                channel.Dispose();
            }
            await client.DisposeAsync();
        }
    }

    /// <summary>保留原调用的异常类型，同时限制测试等待时间并完整观察任务完成。</summary>
    private static async Task<Exception?> CaptureAsync(Task task, CancellationToken cancellationToken)
    {
        try { await task.WaitAsync(cancellationToken); return null; }
        catch (Exception exception) { return exception; }
    }
}
