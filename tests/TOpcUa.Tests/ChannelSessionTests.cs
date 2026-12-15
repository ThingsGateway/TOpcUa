using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>同一真实UASC承载多个Session时，身份、服务和关闭必须按原请求令牌隔离。</summary>
public sealed class ChannelSessionTests
{
    /// <summary>业务节点采用独立字符串身份，属性和协议状态均使用标准常量。</summary>
    private static readonly UaNodeId ValueId = new("channel-session-value", 1);

    /// <summary>异步方法通过独立对象身份与会话屏障验证响应配额和身份隔离。</summary>
    private static readonly UaNodeId MethodId = new("channel-session-method", 1);
    /// <summary>输入与输出元数据使用业务名称，不以裸数字代替标准类型身份。</summary>
    private static readonly UaNodeId InputId = new("channel-session-method.InputArguments", 1);
    /// <summary>输出允许标量Variant，按测试场景返回字节串或会话诊断值。</summary>
    private static readonly UaNodeId OutputId = new("channel-session-method.OutputArguments", 1);

    /// <summary>两个挂起调用持有各自响应预算，第三Session创建或关闭不能改变它们。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task PendingResponsesKeepTheirOriginalSessionLimits(bool closeInterloper)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var fixture = new SecurityHandshakeFixture();
        var entered = new[] { new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock);
        InstallMethod(server, async (context, token) =>
        {
            entered[context.InputArguments.Span[0].GetInt32()].TrySetResult();
            await release.Task.WaitAsync(token);
            return new() { OutputArguments = new[] { new UaVariant(UaBuiltInType.ByteString, new byte[10000]) } };
        });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { ApplicationUri = SecurityHandshakeFixture.ClientUri, TimeProvider = fixture.Clock };
        await client.ConnectAsync(endpoint, timeout.Token);
        var first = await Create(client, timeout.Token, 8192); var second = await Create(client, timeout.Token, 32768);
        var one = client.CreateSessionTransport(first.AuthenticationToken); var two = client.CreateSessionTransport(second.AuthenticationToken);
        await Activate(one, first, fixture, MessageSecurityMode.None, timeout.Token);
        await Activate(two, second, fixture, MessageSecurityMode.None, timeout.Token);
        var limited = one.CallAsync(Call(0), timeout.Token).AsTask(); var larger = two.CallAsync(Call(1), timeout.Token).AsTask();
        try
        {
            await Task.WhenAll(entered.Select(item => item.Task)).WaitAsync(timeout.Token);
            var third = await Create(client, timeout.Token, 8192);
            if (closeInterloper) await client.CreateSessionTransport(third.AuthenticationToken).CloseSessionAsync(new(), timeout.Token);
        }
        finally { release.TrySetResult(); }
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await limited))!.StatusCode, Is.EqualTo(UaStatusCodes.BadResponseTooLarge));
        var result = (await larger).Results!.Single();
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((byte[])result.OutputArguments!.Single().Value!, Has.Length.EqualTo(10000));
        await RequireValueFromMethod(two, timeout.Token);
    }

    /// <summary>浏览与历史续点归各自逻辑Session，另一个会话不能消费，关闭原会话不清除存活方。</summary>
    [Test]
    public async Task BrowseAndHistoryContinuationsRemainOwnedByEachSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new SecurityHandshakeFixture();
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(1, 10),
            HistoryStoreTests.Value(2, 20), HistoryStoreTests.Value(3, 30));
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            HistoryStore = store,
            HistoryOptions = new() { PageSize = 1, MaximumContinuationPoints = 1 }
        };
        server.AddressSpace.AddNode(new(HistoryStoreTests.NodeId, NodeClass.Variable, new(1, "History"), new("History"),
            UaNodeIds.Int32, HistoryStoreTests.Value(0, 0), options: new()
            {
                AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead,
                Historizing = true
            }));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { ApplicationUri = SecurityHandshakeFixture.ClientUri, TimeProvider = fixture.Clock };
        await client.ConnectAsync(endpoint, timeout.Token);
        var first = await Create(client, timeout.Token); var second = await Create(client, timeout.Token);
        var one = client.CreateSessionTransport(first.AuthenticationToken); var two = client.CreateSessionTransport(second.AuthenticationToken);
        await Activate(one, first, fixture, MessageSecurityMode.None, timeout.Token);
        await Activate(two, second, fixture, MessageSecurityMode.None, timeout.Token);
        var browseOne = (await one.BrowseAsync(Browse(), timeout.Token)).Results!.Single();
        var browseTwo = (await two.BrowseAsync(Browse(), timeout.Token)).Results!.Single();
        Assert.That(browseOne.StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(browseTwo.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(browseOne.ContinuationPoint, Has.Length.EqualTo(16)); Assert.That(browseTwo.ContinuationPoint, Has.Length.EqualTo(16));
        Assert.That((await one.BrowseNextAsync(new() { ContinuationPoints = new[] { browseTwo.ContinuationPoint! } }, timeout.Token)).Results!.Single().StatusCode,
            Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        Assert.That((await two.BrowseNextAsync(new() { ContinuationPoints = new[] { browseOne.ContinuationPoint! } }, timeout.Token)).Results!.Single().StatusCode,
            Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        var historyOne = (await one.HistoryReadAsync(History(), timeout.Token)).Results!.Single();
        var historyTwo = (await two.HistoryReadAsync(History(), timeout.Token)).Results!.Single();
        RequireHistoryValue(historyOne, 10); RequireHistoryValue(historyTwo, 10);
        Assert.That(historyOne.ContinuationPoint, Has.Length.EqualTo(16)); Assert.That(historyTwo.ContinuationPoint, Has.Length.EqualTo(16));
        Assert.That((await one.HistoryReadAsync(History(historyTwo.ContinuationPoint), timeout.Token)).Results!.Single().StatusCode,
            Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        Assert.That((await two.HistoryReadAsync(History(historyOne.ContinuationPoint), timeout.Token)).Results!.Single().StatusCode,
            Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        await one.CloseSessionAsync(new() { DeleteSubscriptions = true }, timeout.Token);
        var next = (await two.BrowseNextAsync(new() { ContinuationPoints = new[] { browseTwo.ContinuationPoint! } }, timeout.Token)).Results!.Single();
        Assert.That(next.StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(next.References, Has.Length.EqualTo(1));
        var secondPage = (await two.HistoryReadAsync(History(historyTwo.ContinuationPoint), timeout.Token)).Results!.Single();
        RequireHistoryValue(secondPage, 20);
        RequireHistoryValue((await two.HistoryReadAsync(History(secondPage.ContinuationPoint), timeout.Token)).Results!.Single(), 30);
    }

    /// <summary>全局Session上限按实际会话计数；关闭未激活者和回收到期者只归还各自名额。</summary>
    [Test]
    public async Task UnactivatedCloseAndExpirationReleaseOnlyTheirOwnCapacity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new SecurityHandshakeFixture();
        var clock = new HandshakeClock();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock) { MaximumSessions = 2 };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { ApplicationUri = SecurityHandshakeFixture.ClientUri, TimeProvider = clock };
        await client.ConnectAsync(endpoint, timeout.Token);
        var first = await Create(client, timeout.Token); var second = await Create(client, timeout.Token, sessionTimeout: 1000);
        var one = client.CreateSessionTransport(first.AuthenticationToken); var two = client.CreateSessionTransport(second.AuthenticationToken);
        await Activate(one, first, fixture, MessageSecurityMode.None, timeout.Token);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await Create(client, timeout.Token)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManySessions));
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await two.ReadAsync(Read(), timeout.Token)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionNotActivated));
        await two.CloseSessionAsync(new(), timeout.Token); await RequireValue(one, timeout.Token);
        var expiring = await Create(client, timeout.Token, sessionTimeout: 1000);
        Assert.That(expiring.AuthenticationToken, Is.Not.EqualTo(second.AuthenticationToken));
        clock.Advance(TimeSpan.FromMilliseconds(1000));
        var replacement = await Create(client, timeout.Token);
        var fresh = client.CreateSessionTransport(replacement.AuthenticationToken);
        await Activate(fresh, replacement, fixture, MessageSecurityMode.None, timeout.Token);
        await RequireValue(one, timeout.Token); await RequireValue(fresh, timeout.Token);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await client.CreateSessionTransport(expiring.AuthenticationToken).ReadAsync(Read(), timeout.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await Create(client, timeout.Token)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManySessions));
    }

    /// <summary>全局容量尚未耗尽时新建仍回收本通道到期者，另一存活Session及新Session都保留准确业务值。</summary>
    [Test]
    public async Task CreatingSessionReclaimsExpiredBindingsBeforeTheGlobalCapacityIsFull()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new SecurityHandshakeFixture();
        var clock = new HandshakeClock();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock) { MaximumSessions = 4 };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { ApplicationUri = SecurityHandshakeFixture.ClientUri, TimeProvider = clock };
        await client.ConnectAsync(endpoint, timeout.Token);
        var expired = await Create(client, timeout.Token, sessionTimeout: 1000); var survivor = await Create(client, timeout.Token);
        var old = client.CreateSessionTransport(expired.AuthenticationToken); var live = client.CreateSessionTransport(survivor.AuthenticationToken);
        await Activate(old, expired, fixture, MessageSecurityMode.None, timeout.Token);
        await Activate(live, survivor, fixture, MessageSecurityMode.None, timeout.Token);
        clock.Advance(TimeSpan.FromMilliseconds(1000));
        var replacement = await Create(client, timeout.Token); var fresh = client.CreateSessionTransport(replacement.AuthenticationToken);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await old.ReadAsync(Read(), timeout.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        await RequireValue(live, timeout.Token);
        await Activate(fresh, replacement, fixture, MessageSecurityMode.None, timeout.Token);
        await RequireValue(fresh, timeout.Token);
    }

    /// <summary>不同用户的异步方法固定各自SessionId、认证主体和授权代次，关闭或重认证只撤销目标请求。</summary>
    [TestCase("close-first")]
    [TestCase("close-second")]
    [TestCase("reactivate-first")]
    [TestCase("reactivate-second")]
    public async Task AwaitingMethodsKeepSessionIdentityAndIndependentAuthorization(string action)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new SecurityHandshakeFixture();
        const MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt;
        var entered = new[] { new TaskCompletionSource<UaMethodContext>(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource<UaMethodContext>(TaskCreationOptions.RunContinuationsAsynchronously) };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = fixture.ServerOptions(mode),
            UserNameValidator = (name, password) => name is "first" or "second" && password.SequenceEqual("channel-password"u8)
        };
        AddValue(server);
        InstallMethod(server, async (context, token) =>
        {
            entered[context.InputArguments.Span[0].GetInt32()].TrySetResult(context);
            await release.Task.WaitAsync(token);
            return new() { OutputArguments = new[] { new UaVariant(UaBuiltInType.String, context.User!.Value.Subject) } };
        });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { ApplicationUri = SecurityHandshakeFixture.ClientUri, TimeProvider = fixture.Clock, Security = fixture.ClientOptions(mode) };
        await client.ConnectAsync(endpoint, timeout.Token);
        var first = await Create(client, timeout.Token); var second = await Create(client, timeout.Token);
        var one = client.CreateSessionTransport(first.AuthenticationToken); var two = client.CreateSessionTransport(second.AuthenticationToken);
        var activatedOne = await ActivateUser(one, first, fixture, "first", timeout.Token);
        var activatedTwo = await ActivateUser(two, second, fixture, "second", timeout.Token);
        var pendingOne = one.CallAsync(Call(0), timeout.Token).AsTask(); var pendingTwo = two.CallAsync(Call(1), timeout.Token).AsTask();
        try
        {
            var contexts = await Task.WhenAll(entered.Select(item => item.Task)).WaitAsync(timeout.Token);
            Assert.That(contexts[0].SessionId, Is.EqualTo(first.SessionId)); Assert.That(contexts[1].SessionId, Is.EqualTo(second.SessionId));
            Assert.That(contexts[0].User!.Value.SessionToken, Is.EqualTo(first.AuthenticationToken));
            Assert.That(contexts[1].User!.Value.SessionToken, Is.EqualTo(second.AuthenticationToken));
            Assert.That(contexts[0].User!.Value.Subject, Is.EqualTo("first")); Assert.That(contexts[1].User!.Value.Subject, Is.EqualTo("second"));
            var target = action.EndsWith("first", StringComparison.Ordinal) ? one : two;
            if (action.StartsWith("close", StringComparison.Ordinal)) await target.CloseSessionAsync(new(), timeout.Token);
            else
            {
                var original = ReferenceEquals(target, one) ? first : second;
                var challenge = ReferenceEquals(target, one) ? activatedOne : activatedTwo;
                await ActivateUser(target, new() { ServerCertificate = original.ServerCertificate, ServerNonce = challenge.ServerNonce },
                    fixture, ReferenceEquals(target, one) ? "first" : "second", timeout.Token);
            }
        }
        finally { release.TrySetResult(); }
        var firstChanged = action.EndsWith("first", StringComparison.Ordinal);
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await (firstChanged ? pendingOne : pendingTwo));
        Assert.That(rejected!.StatusCode, Is.EqualTo(action.StartsWith("close", StringComparison.Ordinal)
            ? UaStatusCodes.BadSessionClosed : UaStatusCodes.BadSessionNotActivated));
        var survived = (await (firstChanged ? pendingTwo : pendingOne)).Results!.Single();
        Assert.That(survived.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(survived.OutputArguments!.Single().Value, Is.EqualTo(firstChanged ? "second" : "first"));
        await RequireValue(firstChanged ? two : one, timeout.Token);
    }

    /// <summary>同通道两个Session可使用相同RequestHandle，标准Cancel只取消匹配认证令牌的那个请求。</summary>
    [Test]
    public async Task CancelWithAnEqualHandleOnlyCancelsItsOwnSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var entered = new[] { new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var cancelled = new[] { new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new UaServer(); AddValue(server);
        InstallMethod(server, async (context, token) =>
        {
            var index = context.InputArguments.Span[0].GetInt32();
            using var registration = token.Register(() => cancelled[index].TrySetResult());
            entered[index].TrySetResult(); await release.Task.WaitAsync(timeout.Token);
            return new() { OutputArguments = new[] { UaVariant.FromInt32(index) } };
        });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer(); await peer.ConnectAsync(endpoint, timeout.Token); var first = peer.AuthenticationToken;
        var createId = await peer.SendAsync(new CreateSessionRequest
        {
            ClientDescription = new() { ApplicationUri = "urn:channel-cancel", ApplicationType = ApplicationType.Client },
            EndpointUrl = endpoint,
            RequestedSessionTimeout = 60000
        }, 10, timeout.Token);
        var created = await peer.ReadResponseAsync(timeout.Token); Assert.That(created.RequestId, Is.EqualTo(createId));
        var second = ((CreateSessionResponse)created.Response).AuthenticationToken; peer.AuthenticationToken = second;
        var activateId = await peer.SendAsync(new ActivateSessionRequest { UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" }) }, 11, timeout.Token);
        var activated = await peer.ReadResponseAsync(timeout.Token); Assert.That(activated.RequestId, Is.EqualTo(activateId));
        Assert.That(activated.Response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        const uint sharedHandle = 100;
        peer.AuthenticationToken = first; var firstId = await peer.SendAsync(Call(0), sharedHandle, timeout.Token);
        peer.AuthenticationToken = second; var secondId = await peer.SendAsync(Call(1), sharedHandle, timeout.Token);
        try
        {
            await Task.WhenAll(entered.Select(item => item.Task)).WaitAsync(timeout.Token);
            peer.AuthenticationToken = first;
            var cancelId = await peer.SendAsync(new CancelRequest { RequestHandle = sharedHandle }, 101, timeout.Token);
            var cancel = await peer.ReadResponseAsync(timeout.Token); Assert.That(cancel.RequestId, Is.EqualTo(cancelId));
            Assert.That(((CancelResponse)cancel.Response).CancelCount, Is.EqualTo(1));
            await cancelled[0].Task.WaitAsync(timeout.Token); Assert.That(cancelled[1].Task.IsCompleted, Is.False);
        }
        finally { release.TrySetResult(); }
        var a = await peer.ReadResponseAsync(timeout.Token); var b = await peer.ReadResponseAsync(timeout.Token);
        Assert.That(new[] { a.RequestId, b.RequestId }, Is.EquivalentTo(new[] { firstId, secondId }));
        var stopped = a.RequestId == firstId ? a.Response : b.Response;
        Assert.That(stopped, Is.TypeOf<ServiceFault>()); Assert.That(stopped.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadRequestCancelledByClient));
        var completed = (CallResponse)(a.RequestId == secondId ? a.Response : b.Response);
        Assert.That(completed.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(completed.Results!.Single().OutputArguments!.Single().GetInt32(), Is.EqualTo(1));
        foreach (var token in new[] { first, second })
        {
            peer.AuthenticationToken = token; var readId = await peer.SendAsync(Read(), 102, timeout.Token);
            var read = await peer.ReadResponseAsync(timeout.Token); Assert.That(read.RequestId, Is.EqualTo(readId));
            Assert.That(((ReadResponse)read.Response).Results!.Single().Value!.Value.GetInt32(), Is.EqualTo(42));
        }
    }

    /// <summary>公开独立Session传输在本地取消后发送原令牌Cancel，其它Session和默认会话继续完成业务。</summary>
    [Test]
    public async Task CancellingThePublicSessionTransportPreservesOtherSessions()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new SecurityHandshakeFixture();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new UaServer(); AddValue(server);
        InstallMethod(server, async (_, token) =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult()); entered.TrySetResult();
            await cancelled.Task.WaitAsync(timeout.Token); token.ThrowIfCancellationRequested(); return new();
        });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var originalDefault = client.AuthenticationToken;
        var created = await Create(client, timeout.Token); var session = client.CreateSessionTransport(created.AuthenticationToken);
        await Activate(session, created, fixture, MessageSecurityMode.None, timeout.Token);
        var pending = session.CallAsync(Call(0), cancellation.Token).AsTask(); await entered.Task.WaitAsync(timeout.Token);
        cancellation.Cancel();
        Assert.That(async () => await pending, Throws.InstanceOf<OperationCanceledException>());
        await cancelled.Task.WaitAsync(timeout.Token);
        Assert.That(client.AuthenticationToken, Is.EqualTo(originalDefault));
        await RequireValue(client, timeout.Token); await RequireValue(session, timeout.Token);
    }

    /// <summary>各Session的订阅、Publish与重传独立；已有默认会话的目标通道可接收多个迁移Session。</summary>
    [TestCase(MessageSecurityMode.None)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task SubscriptionsSurviveMigrationIntoAnOccupiedChannelAndOriginalDisconnection(MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new SecurityHandshakeFixture();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = mode == MessageSecurityMode.None ? null : fixture.ServerOptions(mode)
        }; AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var original = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = mode == MessageSecurityMode.None ? null : fixture.ClientOptions(mode)
        };
        await using var target = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = mode == MessageSecurityMode.None ? null : fixture.ClientOptions(mode)
        };
        await original.ConnectAsync(endpoint, timeout.Token); await target.ConnectAsync(endpoint, timeout.Token); await target.OpenSessionAsync(timeout.Token);
        var targetDefault = target.AuthenticationToken;
        var first = await Create(original, timeout.Token); var second = await Create(original, timeout.Token);
        var one = original.CreateSessionTransport(first.AuthenticationToken); var two = original.CreateSessionTransport(second.AuthenticationToken);
        var activatedOne = await Activate(one, first, fixture, mode, timeout.Token);
        var activatedTwo = await Activate(two, second, fixture, mode, timeout.Token);
        var firstSubscription = await Subscribe(one, 7, timeout.Token); var secondSubscription = await Subscribe(two, 9, timeout.Token);
        Assert.That(firstSubscription, Is.Not.EqualTo(secondSubscription));
        Assert.That((await two.SetPublishingModeAsync(new() { PublishingEnabled = false, SubscriptionIds = new[] { firstSubscription } }, timeout.Token)).Results,
            Is.EqualTo(new[] { UaStatusCodes.BadSubscriptionIdInvalid }));
        var firstMessage = await RequireNotification(one, firstSubscription, 7, timeout.Token);
        var secondMessage = await RequireNotification(two, secondSubscription, 9, timeout.Token);
        var movedOne = target.CreateSessionTransport(first.AuthenticationToken);
        await Activate(movedOne, new() { ServerCertificate = first.ServerCertificate, ServerNonce = activatedOne.ServerNonce }, fixture, mode, timeout.Token);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await one.ReadAsync(Read(), timeout.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSecureChannelIdInvalid));
        await RequireValue(two, timeout.Token); await RequireValue(movedOne, timeout.Token); await RequireValue(target, timeout.Token);
        RequireReplay(await movedOne.RepublishAsync(new()
        {
            SubscriptionId = firstSubscription,
            RetransmitSequenceNumber = firstMessage.NotificationMessage.SequenceNumber
        }, timeout.Token), firstMessage);
        await original.DisposeAsync();
        var movedTwo = target.CreateSessionTransport(second.AuthenticationToken);
        await Activate(movedTwo, new() { ServerCertificate = second.ServerCertificate, ServerNonce = activatedTwo.ServerNonce }, fixture, mode, timeout.Token);
        await RequireValue(movedOne, timeout.Token); await RequireValue(movedTwo, timeout.Token); await RequireValue(target, timeout.Token);
        RequireReplay(await movedTwo.RepublishAsync(new()
        {
            SubscriptionId = secondSubscription,
            RetransmitSequenceNumber = secondMessage.NotificationMessage.SequenceNumber
        }, timeout.Token), secondMessage);
        await movedOne.CloseSessionAsync(new() { DeleteSubscriptions = true }, timeout.Token);
        RequireReplay(await movedTwo.RepublishAsync(new()
        {
            SubscriptionId = secondSubscription,
            RetransmitSequenceNumber = secondMessage.NotificationMessage.SequenceNumber
        }, timeout.Token), secondMessage);
        await movedTwo.CloseSessionAsync(new() { DeleteSubscriptions = true }, timeout.Token);
        Assert.That(target.AuthenticationToken, Is.EqualTo(targetDefault)); await RequireValue(target, timeout.Token);
    }

    /// <summary>异步历史结果晚于原Session关闭或到期时归还游标，存活会话仍可读取自己的完整分页。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task LateHistoryCompletionCannotRetireAnotherSession(bool expire)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new SecurityHandshakeFixture();
        var clock = new HandshakeClock(); using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(1, 10), HistoryStoreTests.Value(2, 20));
        var probe = new HistoryProviderProbe(store, pauseFirstRead: true);
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock)
        {
            HistoryStore = probe,
            HistoryOptions = new() { PageSize = 1, MaximumContinuationPoints = 1 }
        };
        AddValue(server);
        server.AddressSpace.AddNode(new(HistoryStoreTests.NodeId, NodeClass.Variable, new(1, "History"), new("History"), UaNodeIds.Int32,
            options: new() { AccessLevel = AccessLevelType.HistoryRead, Historizing = true }));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { ApplicationUri = SecurityHandshakeFixture.ClientUri, TimeProvider = clock };
        await client.ConnectAsync(endpoint, timeout.Token);
        var first = await Create(client, timeout.Token, sessionTimeout: 1000); var second = await Create(client, timeout.Token);
        var one = client.CreateSessionTransport(first.AuthenticationToken); var two = client.CreateSessionTransport(second.AuthenticationToken);
        await Activate(one, first, fixture, MessageSecurityMode.None, timeout.Token); await Activate(two, second, fixture, MessageSecurityMode.None, timeout.Token);
        var pending = one.HistoryReadAsync(History(), timeout.Token).AsTask(); await probe.Entered.WaitAsync(timeout.Token);
        try
        {
            if (expire) clock.Advance(TimeSpan.FromMilliseconds(1000));
            else await one.CloseSessionAsync(new(), timeout.Token);
            await RequireValue(two, timeout.Token);
        }
        finally { probe.Resume(); }
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await pending))!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(probe.Released, Is.EqualTo(1));
        var page = (await two.HistoryReadAsync(History(), timeout.Token)).Results!.Single(); RequireHistoryValue(page, 10);
        RequireHistoryValue((await two.HistoryReadAsync(History(page.ContinuationPoint), timeout.Token)).Results!.Single(), 20);
        Assert.That(probe.Released, Is.EqualTo(2)); await RequireValue(two, timeout.Token);
    }

    /// <summary>真实读取确认接收链已经让出后阻塞响应发送，再变更会话；原请求返回故障且共享通道仍可用。</summary>
    [TestCase("close")]
    [TestCase("reactivate")]
    [TestCase("expire")]
    public async Task SessionChangeWhileItsResponseWaitsForSendPreservesTheChannel(string action)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new SecurityHandshakeFixture();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var afterClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock); AddValue(server);
        InstallMethod(server, async (context, token) =>
        {
            var index = context.InputArguments.Span[0].GetInt32();
            if (index == 0) { firstEntered.TrySetResult(); await resumeFirst.Task.WaitAsync(token); }
            else if (index == 1) secondEntered.TrySetResult();
            else afterClose.TrySetResult();
            return new() { OutputArguments = new[] { UaVariant.FromInt32(index) } };
        });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { TimeProvider = clock }; await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var created = await Create(client, timeout.Token, sessionTimeout: 1000); var other = client.CreateSessionTransport(created.AuthenticationToken);
        await Activate(other, created, fixture, MessageSecurityMode.None, timeout.Token);
        using var resumeChunk = new ManualResetEventSlim();
        var adapter = new UaSendBarrierAdapter(1, false, CancellationToken.None, resumeChunk, timeout.Token);
        var holding = client.CallAsync(Call(0), timeout.Token).AsTask();
        Task<CallResponse>? queued = null, sentinel = null; Task? change = null;
        try
        {
            await firstEntered.Task.WaitAsync(timeout.Token);
            await RequireValue(client, timeout.Token);
            ((TcpServiceChannel<TcpSessionClientChannel>)server.Channel!).Clients.Single().SetDataHandlingAdapter(adapter);
            resumeFirst.TrySetResult();
            await adapter.Entered.Task.WaitAsync(timeout.Token);
            queued = other.CallAsync(Call(1), timeout.Token).AsTask(); await secondEntered.Task.WaitAsync(timeout.Token);
            if (action == "close") change = other.CloseSessionAsync(new(), timeout.Token).AsTask();
            else if (action == "reactivate") change = Activate(other, created, fixture, MessageSecurityMode.None, timeout.Token).AsTask();
            else clock.Advance(TimeSpan.FromMilliseconds(1000));
            sentinel = client.CallAsync(Call(2), timeout.Token).AsTask();
            await afterClose.Task.WaitAsync(timeout.Token);
            if (action == "close") Assert.That(server.HasSession(created.AuthenticationToken), Is.False);
        }
        finally { resumeFirst.TrySetResult(); resumeChunk.Set(); }
        Assert.That((await holding).Results!.Single().OutputArguments!.Single().GetInt32(), Is.Zero);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await queued!))!.StatusCode,
            Is.EqualTo(action == "reactivate" ? UaStatusCodes.BadSessionNotActivated : UaStatusCodes.BadSessionClosed));
        if (change != null) await change;
        Assert.That((await sentinel!).Results!.Single().OutputArguments!.Single().GetInt32(), Is.EqualTo(2));
        await RequireValue(client, timeout.Token); Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>同通道共享文件的两个读句柄仍按Session隔离，关闭一个会话只归还它拥有的真实流。</summary>
    [Test]
    public async Task FileHandlesKeepSessionOwnershipWhenSharingAChannel()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var security = new SecurityHandshakeFixture();
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token,
            initialize: directory => File.WriteAllBytes(Path.Combine(directory, "shared.bin"), new byte[] { 4, 6, 8 }));
        var created = await Create(fixture.Client, timeout.Token); var other = fixture.Client.CreateSessionTransport(created.AuthenticationToken);
        await Activate(other, created, security, MessageSecurityMode.None, timeout.Token); var files = new UaFileSystemClient(other);
        var id = await fixture.Files.FindChildAsync(fixture.Mount.RootId, "shared.bin", timeout.Token);
        var normal = await fixture.Files.OpenFileAsync(id, UaFileOpenMode.Read, timeout.Token);
        var independent = await files.OpenFileAsync(id, UaFileOpenMode.Read, timeout.Token);
        Assert.That(fixture.Mount.OpenCount, Is.EqualTo(2));
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await files.ReadFileAsync(id, normal, 1, timeout.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await fixture.Files.CloseFileAsync(id, independent, timeout.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(await files.ReadFileAsync(id, independent, 2, timeout.Token), Is.EqualTo(new byte[] { 4, 6 }));
        await other.CloseSessionAsync(new() { DeleteSubscriptions = true }, timeout.Token);
        while (fixture.Mount.OpenCount != 1) await Task.Delay(10, timeout.Token);
        Assert.That(fixture.Mount.OpenCount, Is.EqualTo(1));
        Assert.That(await fixture.Files.ReadFileAsync(id, normal, 8, timeout.Token), Is.EqualTo(new byte[] { 4, 6, 8 }));
        await fixture.Files.CloseFileAsync(id, normal, timeout.Token); Assert.That(fixture.Mount.OpenCount, Is.Zero);
    }

    /// <summary>第二Session先激活不影响第一Session，关闭任意一个也不退休同通道默认客户端会话。</summary>
    [TestCase(MessageSecurityMode.None)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task SessionsCanActivateOutOfOrderAndCloseIndependentlyOnOneChannel(MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new SecurityHandshakeFixture();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = mode == MessageSecurityMode.None ? null : fixture.ServerOptions(mode)
        };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = mode == MessageSecurityMode.None ? null : fixture.ClientOptions(mode)
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        var first = await Create(client, timeout.Token); var second = await Create(client, timeout.Token);
        Assert.That(first.AuthenticationToken, Is.Not.EqualTo(second.AuthenticationToken));
        Assert.That(first.SessionId, Is.Not.EqualTo(second.SessionId));
        var one = client.CreateSessionTransport(first.AuthenticationToken); var two = client.CreateSessionTransport(second.AuthenticationToken);
        await Activate(two, second, fixture, mode, timeout.Token); await Activate(one, first, fixture, mode, timeout.Token);
        await client.OpenSessionAsync(timeout.Token); var normal = client.AuthenticationToken;
        await RequireValue(one, timeout.Token); await RequireValue(two, timeout.Token); await RequireValue(client, timeout.Token);
        await one.CloseSessionAsync(new() { DeleteSubscriptions = true }, timeout.Token);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await one.ReadAsync(Read(), timeout.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        await RequireValue(two, timeout.Token); await RequireValue(client, timeout.Token);
        Assert.That(client.AuthenticationToken, Is.EqualTo(normal));
        await two.CloseSessionAsync(new() { DeleteSubscriptions = true }, timeout.Token);
        await RequireValue(client, timeout.Token);
        await client.CloseSessionAsync(new() { DeleteSubscriptions = true }, timeout.Token);
    }

    /// <summary>创建经源生成服务发送独占应用证明输入，不暂时替换UaClient的默认Session。</summary>
    private static ValueTask<CreateSessionResponse> Create(UaClient client, CancellationToken token, uint maximumResponse = 0, double sessionTimeout = 60000)
        => client.CreateSessionTransport().CreateSessionAsync(new()
        {
            ClientDescription = new() { ApplicationUri = client.ApplicationUri, ApplicationName = new("channel sessions"), ApplicationType = ApplicationType.Client },
            EndpointUrl = client.Endpoint!.AbsoluteUri,
            ClientNonce = RandomNumberGenerator.GetBytes(UaBasic256Sha256Parameters.SessionNonceLength),
            ClientCertificate = client.Security?.ApplicationCertificateChain.ToArray(),
            RequestedSessionTimeout = sessionTimeout,
            MaxResponseMessageSize = maximumResponse
        }, token);

    /// <summary>经典安全策略的应用签名精确绑定该Session创建响应，第二Session不能复用第一挑战。</summary>
    private static ValueTask<ActivateSessionResponse> Activate(IUaServiceTransport transport, CreateSessionResponse created,
        SecurityHandshakeFixture fixture, MessageSecurityMode mode, CancellationToken token)
        => transport.ActivateSessionAsync(new()
        {
            ClientSignature = mode == MessageSecurityMode.None ? new() : UaRsaSecurityPolicies.Basic256Sha256.SignApplication(
                fixture.ClientCertificate, created.ServerCertificate, created.ServerNonce),
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" })
        }, token);

    /// <summary>真实用户名令牌加密并绑定各自Session挑战，发送完成后清除独占加密正文。</summary>
    private static async ValueTask<ActivateSessionResponse> ActivateUser(IUaServiceTransport transport, CreateSessionResponse created,
        SecurityHandshakeFixture fixture, string user, CancellationToken token)
    {
        var policy = UaRsaSecurityPolicies.Basic256Sha256;
        using var key = fixture.ServerCertificate.GetRSAPublicKey()!;
        var identity = UaUserNameToken.Encrypt(new UaUserNameIdentity { UserName = user, PasswordUtf8 = "channel-password"u8.ToArray() },
            new UserTokenPolicy { PolicyId = "username", SecurityPolicyUri = policy.Uri }, policy, key, created.ServerNonce!, MessageSecurityMode.SignAndEncrypt);
        try
        {
            return await transport.ActivateSessionAsync(new()
            {
                ClientSignature = policy.SignApplication(fixture.ClientCertificate, created.ServerCertificate, created.ServerNonce),
                UserIdentityToken = UaMessageEncoding.EncodeExtension(identity)
            }, token);
        }
        finally { identity.Password?.AsSpan().Clear(); }
    }

    /// <summary>所有会话读取同一个真实业务变量，不能用连接仍在线代替后继业务成功。</summary>
    private static ReadRequest Read() => new() { NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } } };
    /// <summary>逐项状态和准确值共同验证，服务头成功不能掩盖节点读取失败。</summary>
    private static async Task RequireValue(IUaServiceTransport transport, CancellationToken token)
    {
        var value = (await transport.ReadAsync(Read(), token)).Results!.Single();
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(value.Value!.Value.GetInt32(), Is.EqualTo(42));
    }

    /// <summary>固定业务值用于证明错误分支结束后同通道其它Session仍能完成实际服务。</summary>
    private static void AddValue(UaServer server) => server.AddressSpace.AddNode(new(ValueId, NodeClass.Variable,
        new(1, "Value"), new("Value"), UaNodeIds.Int32, value: new(UaVariant.FromInt32(42))));

    /// <summary>同一对象上的声明方法既可挂起也可返回配额边界值，执行仍经过真实Call分派。</summary>
    private static void InstallMethod(UaServer server, UaMethodHandler handler)
        => server.AddressSpace.AddMethod(UaNodeIds.ObjectsFolder, new(MethodId, NodeClass.Method, new(1, "Await"), new("Await"),
            method: new(new[] { new Argument { Name = "Index", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar } },
                new[] { new Argument { Name = "Result", DataType = UaNodeIds.BaseDataType, ValueRank = UaValueRanks.Scalar } }, handler)), InputId, OutputId);

    /// <summary>输入位置由测试屏障使用，源生成服务为每次调用创建独立请求头。</summary>
    private static CallRequest Call(int index) => new()
    {
        MethodsToCall = new[] { new CallMethodRequest {
        ObjectId = UaNodeIds.ObjectsFolder, MethodId = MethodId, InputArguments = new[] { UaVariant.FromInt32(index) } } }
    };

    /// <summary>超额故障后重新执行正常方法，排除通道关闭或两条请求一起失败产生的假通过。</summary>
    private static async Task RequireValueFromMethod(IUaServiceTransport transport, CancellationToken token)
    {
        var result = (await transport.CallAsync(Call(1), token)).Results!.Single();
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((byte[])result.OutputArguments!.Single().Value!, Has.Length.EqualTo(10000));
    }

    /// <summary>Root的既有标准引用足以形成多页，测试无需新增不可达业务对象。</summary>
    private static BrowseRequest Browse() => new()
    {
        RequestedMaxReferencesPerNode = 1,
        NodesToBrowse = new[] {
        new BrowseDescription { NodeId = UaNodeIds.RootFolder, BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = UaNodeIds.Organizes, ResultMask = UaBrowseResultMasks.All } }
    };

    /// <summary>每页只读一条历史记录，续点的所有权与数据内容分别断言。</summary>
    private static HistoryReadRequest History(byte[]? continuation = null) => new()
    {
        HistoryReadDetails = UaMessageEncoding.EncodeExtension(HistoryStoreTests.Range(0, 4)),
        TimestampsToReturn = TimestampsToReturn.Both,
        NodesToRead = new[] { new HistoryReadValueId {
            NodeId = HistoryStoreTests.NodeId, ContinuationPoint = continuation } }
    };

    /// <summary>错误状态和空正文不能伪装成合法历史页，精确核对该页唯一值。</summary>
    private static void RequireHistoryValue(HistoryReadResult result, int value)
    {
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var decoded = (HistoryData)UaMessageEncoding.DecodeExtension(result.HistoryData)!;
        Assert.That(decoded.DataValues!.Single().Value!.Value.GetInt32(), Is.EqualTo(value));
    }

    /// <summary>每个Session建立不同客户端句柄，通知解码可证明Publish没有偷取另一Session的待发数据。</summary>
    private static async Task<uint> Subscribe(IUaServiceTransport transport, uint handle, CancellationToken token)
    {
        var subscription = await transport.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 10,
            RequestedLifetimeCount = 1000,
            RequestedMaxKeepAliveCount = 10,
            PublishingEnabled = true
        }, token);
        var monitored = await transport.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = ValueId, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { ClientHandle = handle, SamplingInterval = 0, QueueSize = 4, DiscardOldest = true } } }
        }, token);
        Assert.That(monitored.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good)); return subscription.SubscriptionId;
    }

    /// <summary>响应必须属于指定订阅且包含准确客户端句柄和变量值，不能以空保活作为订阅成功。</summary>
    private static async Task<PublishResponse> RequireNotification(IUaServiceTransport transport, uint subscription, uint handle, CancellationToken token)
    {
        var published = await transport.PublishAsync(new(), token); Assert.That(published.SubscriptionId, Is.EqualTo(subscription));
        var notification = (DataChangeNotification)UaMessageEncoding.DecodeExtension(published.NotificationMessage.NotificationData!.Single())!;
        var item = notification.MonitoredItems!.Single(); Assert.That(item.ClientHandle, Is.EqualTo(handle));
        Assert.That(item.Value.StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(item.Value.Value!.Value.GetInt32(), Is.EqualTo(42)); return published;
    }

    /// <summary>跨通道后仍重传原通知序号及完全相同正文，不能用重新采样的新通知代替恢复。</summary>
    private static void RequireReplay(RepublishResponse replay, PublishResponse original)
    {
        Assert.That(replay.NotificationMessage.SequenceNumber, Is.EqualTo(original.NotificationMessage.SequenceNumber));
        Assert.That(replay.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(original.NotificationMessage.NotificationData!.Single().Body));
    }
}
