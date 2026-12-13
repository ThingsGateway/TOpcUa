using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过业务方法屏障和原始HTTP正文流验证HTTPS并发、请求取消、原认证代次及停止排空。</summary>
public sealed class HttpsServerLifecycleTests
{
    /// <summary>Server 对象下用于挂起请求的测试方法标识。</summary>
    private static readonly UaNodeId HoldId = new("HttpsHold", 1);

    /// <summary>HTTPS启动同样冻结仅允许监听前安装的管理模型，拒绝后端点广告和原服务仍然可用。</summary>
    [Test]
    public async Task HttpsStartupFreezesManagementInstallation()
    {
        using var certificates = new SecurityHandshakeFixture();
        using var application = certificates.Certificates.CreateApplication(SecurityHandshakeFixture.ServerUri, host: "localhost");
        await using var fixture = new HttpsServerFixture(new(SecurityHandshakeFixture.ServerUri, certificates.Clock)
        {
            Security = new()
            {
                ApplicationCertificate = application,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(application, certificates.Certificates.Issuer),
                CertificateValidator = certificates.Validator,
                SecurityMode = MessageSecurityMode.SignAndEncrypt,
                SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256
            }
        });
        await fixture.StartAsync();
        Assert.Throws<InvalidOperationException>(() => fixture.Server.EnableServerConfiguration());
        Assert.Throws<InvalidOperationException>(() => fixture.Server.EnableUserManagement());
        Assert.That(fixture.Server.Configuration, Is.Null);
        Assert.That(fixture.Server.UserManagement, Is.Null);
        var endpoint = ((GetEndpointsResponse)await fixture.ExchangeAsync(new GetEndpointsRequest())).Endpoints!.Single();
        Assert.That(endpoint.UserIdentityTokens!.Select(policy => policy.TokenType), Is.EqualTo(new[] { UserTokenType.Anonymous }));
        var session = await fixture.OpenAsync();
        Assert.That(((ReadResponse)await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), session)).Results!.Single().Value!.Value.GetInt32(), Is.EqualTo(10));
    }

    /// <summary>正常关闭和入口停止都撤销Session目录并释放逻辑绑定，不让仍被异步业务引用的旧会话保留宿主。</summary>
    [TestCase(false, TestName = "HttpsServer_CloseReleasesTransportBinding")]
    [TestCase(true, TestName = "HttpsServer_StopReleasesTransportBinding")]
    public async Task RetiredSessionReleasesItsHttpsBinding(bool stop)
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        var token = await fixture.OpenAsync();
        var session = fixture.Server.FindSession(token);
        Assert.That(session.HttpsTransport, Is.SameAs(fixture.Transport));
        if (stop) await fixture.Transport.DisposeAsync();
        else Assert.That((await fixture.ExchangeAsync(new CloseSessionRequest { DeleteSubscriptions = true }, token)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(session.Retired, Is.True);
        Assert.That(session.HttpsTransport, Is.Null);
        var missing = Assert.Throws<UaException>(() => fixture.Server.FindSession(token));
        Assert.That(missing!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        if (!stop)
        {
            var successor = await fixture.OpenAsync();
            Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), successor)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        }
    }

    /// <summary>相同目标句柄在不同Session中保持独立，取消一个Session不阻塞或终止另一个Session。</summary>
    [Test]
    public async Task CancelOnlyTargetsTheSameSessionAndRequestHandle()
    {
        await using var fixture = new HttpsServerFixture();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        UaNodeId first = default;
        Install(fixture.Server, async (context, token) =>
        {
            if (context.User!.Value.SessionToken == first)
            {
                firstEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            else { secondEntered.TrySetResult(); await release.Task.WaitAsync(token); }
            return new();
        });
        await fixture.StartAsync();
        first = await fixture.OpenAsync();
        var second = await fixture.OpenAsync();
        var firstCall = fixture.ExchangeAsync(Call(77), first);
        var secondCall = fixture.ExchangeAsync(Call(77), second);
        try
        {
            await Task.WhenAll(firstEntered.Task, secondEntered.Task).WaitAsync(fixture.Budget.Token);
            var cancel = (CancelResponse)await fixture.ExchangeAsync(new CancelRequest { RequestHandle = 77 }, first);
            Assert.That(cancel.CancelCount, Is.EqualTo(1));
            Assert.That((await firstCall).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadRequestCancelledByClient));
            Assert.That(secondCall.IsCompleted, Is.False);
            Assert.That(((CancelResponse)await fixture.ExchangeAsync(new CancelRequest { RequestHandle = 77 }, first)).CancelCount, Is.Zero);
            release.TrySetResult();
            Assert.That(((CallResponse)await secondCall).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), second)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        }
        finally { release.TrySetResult(); }
    }

    /// <summary>挂起Publish与读取和后续通知并行，通知仍由原订阅引擎采样和重传。</summary>
    [Test]
    public async Task PendingPublishUsesTheSharedSubscriptionRuntime()
    {
        var clock = new HandshakeClock();
        await using var fixture = new HttpsServerFixture(new(timeProvider: clock));
        await fixture.StartAsync();
        var session = await fixture.OpenAsync();
        var subscription = (CreateSubscriptionResponse)await fixture.ExchangeAsync(new CreateSubscriptionRequest
        { RequestedPublishingInterval = 20, RequestedMaxKeepAliveCount = 100, RequestedLifetimeCount = 300, PublishingEnabled = true }, session);
        var monitored = (CreateMonitoredItemsResponse)await fixture.ExchangeAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new() { NodeId = HttpsServerFixture.ValueId, AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new() { ClientHandle = 15, SamplingInterval = 10, QueueSize = 2, DiscardOldest = true }
            } }
        }, session);
        Assert.That(monitored.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var publish = fixture.ExchangeAsync(new PublishRequest(), session);
        Assert.That(publish.IsCompleted, Is.False);
        Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), session)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        fixture.Server.Subscriptions.ProcessDueWork();
        var delivered = (PublishResponse)await publish.WaitAsync(fixture.Budget.Token);
        var change = (DataChangeNotification)UaMessageEncoding.DecodeExtension(delivered.NotificationMessage.NotificationData!.Single())!;
        Assert.That(change.MonitoredItems!.Single().ClientHandle, Is.EqualTo(15));
        Assert.That(change.MonitoredItems!.Single().Value.Value!.Value.GetInt32(), Is.EqualTo(10));
        var replay = (RepublishResponse)await fixture.ExchangeAsync(new RepublishRequest
        { SubscriptionId = subscription.SubscriptionId, RetransmitSequenceNumber = delivered.NotificationMessage.SequenceNumber }, session);
        Assert.That(replay.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(delivered.NotificationMessage.NotificationData!.Single().Body));
    }

    /// <summary>同一个Token重新激活仍退休旧授权代次，先前异步方法不能将结果冒充新身份返回。</summary>
    [Test]
    public async Task ReactivationRejectsALateResponseFromThePreviousIdentity()
    {
        await using var fixture = new HttpsServerFixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Install(fixture.Server, async (_, token) => { entered.TrySetResult(); await release.Task.WaitAsync(token); return new(); });
        await fixture.StartAsync();
        var session = await fixture.OpenAsync();
        var pending = fixture.ExchangeAsync(Call(), session);
        try
        {
            await entered.Task.WaitAsync(fixture.Budget.Token);
            var activated = await fixture.ExchangeAsync(new ActivateSessionRequest
            { UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" }) }, session);
            Assert.That(activated.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
            release.TrySetResult();
            var late = await pending;
            Assert.That(late.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionNotActivated));
            Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), session)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        }
        finally { release.TrySetResult(); }
    }

    /// <summary>准入包括慢正文；满额拒绝不会触碰第二个流，调用方取消保留原令牌并释放容量供合法后继使用。</summary>
    [Test]
    public async Task AdmissionIncludesBodyReadingAndCallerCancellationReleasesCapacity()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new() { MaximumPendingRequests = 1 });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        using var slow = new HttpsBinaryStream(Array.Empty<byte>(), beforeRead: async token =>
        { entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); });
        var pending = fixture.Transport.ProcessAsync(slow, null, null, (_, _) => ValueTask.CompletedTask, cancel.Token).AsTask();
        await entered.Task.WaitAsync(fixture.Budget.Token);
        using var other = new HttpsBinaryStream(Array.Empty<byte>());
        var busy = await Assert.ThrowsAsync<UaException>(async () => await fixture.Transport.ProcessAsync(other, null, null, (_, _) => ValueTask.CompletedTask, fixture.Budget.Token));
        Assert.That(busy!.StatusCode, Is.EqualTo(UaStatusCodes.BadServerTooBusy));
        Assert.That(other.Reads, Is.Zero);
        await cancel.CancelAsync();
        var cancelled = await Assert.CatchAsync<OperationCanceledException>(async () => await pending);
        Assert.That(cancelled!.CancellationToken, Is.EqualTo(cancel.Token));
        Assert.That(slow.Disposed, Is.False);
        Assert.That(await fixture.ExchangeAsync(new GetEndpointsRequest()), Is.TypeOf<GetEndpointsResponse>());
    }

    /// <summary>总期限覆盖真正挂起的上传，超时只释放本次请求而不关闭宿主流或阻止合法后继。</summary>
    [Test]
    public async Task OperationDeadlineCancelsTheBodyReadAndAllowsASuccessor()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new() { OperationTimeout = TimeSpan.FromMilliseconds(100), MaximumPendingRequests = 1 });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var slow = new HttpsBinaryStream(Array.Empty<byte>(), beforeRead: async token =>
        { entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); });
        var pending = fixture.Transport.ProcessAsync(slow, null, null, (_, _) => ValueTask.CompletedTask, fixture.Budget.Token).AsTask();
        await entered.Task.WaitAsync(fixture.Budget.Token);
        var timeout = await Assert.ThrowsAsync<UaException>(async () => await pending);
        Assert.That(timeout!.StatusCode, Is.EqualTo(UaStatusCodes.BadRequestTimeout));
        Assert.That(slow.Disposed, Is.False);
        Assert.That(await fixture.ExchangeAsync(new GetEndpointsRequest()), Is.TypeOf<GetEndpointsResponse>());
    }

    /// <summary>停止必须等忽略取消的业务真正退出，重复Dispose共用同一任务，后继准入在读取前被拒绝。</summary>
    [TestCase(false, TestName = "HttpsServer_TransportStopDrainsService")]
    [TestCase(true, TestName = "HttpsServer_ServerStopDrainsService")]
    public async Task StopWaitsForTheRealServiceToLeave(bool serverStop)
    {
        await using var fixture = new HttpsServerFixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Install(fixture.Server, async (_, _) => { entered.TrySetResult(); await release.Task; return new(); });
        await fixture.StartAsync();
        var session = await fixture.OpenAsync();
        var pending = fixture.ExchangeAsync(Call(), session);
        await entered.Task.WaitAsync(fixture.Budget.Token);
        var stop = serverStop ? fixture.Server.DisposeAsync().AsTask() : fixture.Transport.DisposeAsync().AsTask();
        try
        {
            Assert.That(stop.IsCompleted, Is.False);
            var repeated = fixture.Transport.DisposeAsync().AsTask();
            if (!serverStop) Assert.That(repeated, Is.SameAs(stop));
            using var rejected = new HttpsBinaryStream(Array.Empty<byte>());
            var closed = await Assert.ThrowsAsync<UaException>(async () => await fixture.Transport.ProcessAsync(rejected, null, null, (_, _) => ValueTask.CompletedTask));
            Assert.That(closed!.StatusCode, Is.EqualTo(UaStatusCodes.BadConnectionClosed));
            Assert.That(rejected.Reads, Is.Zero);
            release.TrySetResult();
            var ended = await Assert.ThrowsAsync<UaException>(async () => await pending);
            Assert.That(ended!.StatusCode, Is.EqualTo(UaStatusCodes.BadConnectionClosed));
            await Task.WhenAll(stop, repeated).WaitAsync(fixture.Budget.Token);
        }
        finally { release.TrySetResult(); }
    }

    /// <summary>流写入后抛错必须清理可能写入的全部租约，宿主流仍归宿主且后继服务正常。</summary>
    [Test]
    public async Task BodyReadFailureClearsBorrowedMemoryAndDoesNotPoisonTheServer()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        using var broken = new HttpsBinaryStream(UaMessageEncoding.EncodeMessage(new GetEndpointsRequest()), failAfterWrite: true);
        await Assert.ThrowsAsync<IOException>(async () => await fixture.Transport.ProcessAsync(broken, null, null, (_, _) => ValueTask.CompletedTask));
        Assert.That(broken.Targets.Single().ToArray(), Is.All.Zero);
        Assert.That(broken.Disposed, Is.False);
        Assert.That(await fixture.ExchangeAsync(new GetEndpointsRequest()), Is.TypeOf<GetEndpointsResponse>());
    }

    /// <summary>响应发送抛错只尝试一次并清零借用正文，不能重放已经执行的服务。</summary>
    [TestCase(false, TestName = "HttpsServer_ResponseIoFailure")]
    [TestCase(true, TestName = "HttpsServer_FaultResponseFailure")]
    public async Task ResponseFailureClearsMemoryWithoutRetrying(bool malformed)
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        var bytes = UaMessageEncoding.EncodeMessage(new GetEndpointsRequest());
        if (malformed) bytes = bytes.Concat(new byte[] { 1 }).ToArray();
        using var input = new MemoryStream(bytes);
        ReadOnlyMemory<byte> borrowed = default;
        var attempts = 0;
        await Assert.ThrowsAsync<UaException>(async () => await fixture.Transport.ProcessAsync(input, bytes.Length, null, (body, _) =>
        {
            borrowed = body;
            attempts++;
            throw new UaException(UaStatusCodes.BadCommunicationError, "The test response writer failed.");
        }));
        Assert.That(attempts, Is.EqualTo(1));
        Assert.That(borrowed.Length, Is.GreaterThan(0));
        Assert.That(borrowed.ToArray(), Is.All.Zero);
        Assert.That(await fixture.ExchangeAsync(new GetEndpointsRequest()), Is.TypeOf<GetEndpointsResponse>());
    }

    /// <summary>业务屏障安装在真实方法节点上，处理器的取消和结果均经过原服务流水线。</summary>
    private static void Install(UaServer server, UaMethodHandler handler)
        => server.AddressSpace.AddMethod(UaNodeIds.Server, new(HoldId, NodeClass.Method, new(1, "Hold"), default,
            method: new(Array.Empty<Argument>(), Array.Empty<Argument>(), handler)));

    /// <summary>方法请求句柄可以显式重复，以验证相同句柄的跨Session隔离。</summary>
    private static CallRequest Call(uint handle = 0) => new()
    {
        RequestHeader = new() { RequestHandle = handle },
        MethodsToCall = new[] { new CallMethodRequest { ObjectId = UaNodeIds.Server, MethodId = HoldId } }
    };
}
