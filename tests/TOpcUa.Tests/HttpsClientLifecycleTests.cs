using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>验证 HTTPS 客户端的并发请求上限、取消、关闭时的请求排空和会话认证顺序。</summary>
public sealed class HttpsClientLifecycleTests
{
    /// <summary>使用实际HTTPS入口地址，不用请求体中的替代地址重新连接。</summary>
    private static readonly Uri Endpoint = new(HttpsServerFixture.EndpointUrl);

    /// <summary>生命周期门等待也占用容量并响应自身取消或期限，不能在等待后重新获得完整预算。</summary>
    [TestCase(false, TestName = "HttpsManagedQueue_CallerCancellation")]
    [TestCase(true, TestName = "HttpsManagedQueue_TotalDeadline")]
    public async Task LifecycleWaitersShareCapacityAndTheirOwnTotalDeadline(bool deadline)
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = true;
        var probe = new HttpsSessionProbe(fixture)
        {
            Before = async (request, _) =>
        {
            if (request is GetEndpointsRequest && first)
            {
                first = false;
                entered.TrySetResult();
                await release.Task.WaitAsync(fixture.Budget.Token);
            }
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http, new()
        {
            Transport = new()
            {
                MaximumPendingRequests = 2,
                OperationTimeout = deadline ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(10)
            }
        });
        using var caller = new CancellationTokenSource();
        var opening = client.OpenSessionAsync(fixture.Budget.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(fixture.Budget.Token);
            var waiting = client.OpenSessionAsync(caller.Token).AsTask();
            var capacity = await Assert.ThrowsAsync<UaException>(async () => await client.GetEndpointsAsync(new(), fixture.Budget.Token));
            Assert.That(capacity!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyOperations));
            Assert.That(probe.Requests.OfType<GetEndpointsRequest>().Count(), Is.EqualTo(1));
            if (deadline)
            {
                var error = await Assert.ThrowsAsync<UaException>(async () => await waiting.WaitAsync(fixture.Budget.Token));
                Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadRequestTimeout));
            }
            else
            {
                caller.Cancel();
                var error = await Assert.CatchAsync<OperationCanceledException>(async () => await waiting.WaitAsync(fixture.Budget.Token));
                Assert.That(error!.CancellationToken, Is.EqualTo(caller.Token));
            }
            Assert.That(opening.IsCompleted, Is.False, "The original HTTP operation must still own its admission until it exits.");
            release.TrySetResult();
            if (deadline)
            {
                var error = await Assert.ThrowsAsync<UaException>(async () => await opening.WaitAsync(fixture.Budget.Token));
                Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadRequestTimeout));
                await client.OpenSessionAsync(fixture.Budget.Token);
            }
            else await opening.WaitAsync(fixture.Budget.Token);
            Assert.That(probe.Requests.OfType<CreateSessionRequest>().Count(), Is.EqualTo(1));
            Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        }
        finally { release.TrySetResult(); }
    }

    /// <summary>停止取消在途业务但不伪造已排空，两个释放等待同一真实退出，之后宿主HttpClient仍可使用。</summary>
    [Test]
    public async Task DisposalWaitsForActualRequestExitAndDoesNotDisposeBorrowedHttp()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new HttpsSessionProbe(fixture)
        {
            Before = async (request, token) =>
        {
            if (request is not ReadRequest) return;
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { canceled.TrySetResult(); await release.Task.WaitAsync(fixture.Budget.Token); throw; }
        }
        };
        using var handler = new HttpsBinaryHandler(probe.SendAsync);
        using var http = new HttpsTestClient(handler);
        await using var client = new UaHttpsClient(Endpoint, http);
        await client.OpenSessionAsync(fixture.Budget.Token);
        var original = client.AuthenticationToken;
        var pending = client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(fixture.Budget.Token);
            var stop = client.DisposeAsync().AsTask();
            var duplicate = client.DisposeAsync().AsTask();
            await canceled.Task.WaitAsync(fixture.Budget.Token);
            Assert.That(client.AuthenticationToken.IsNull, Is.True);
            Assert.That(stop.IsCompleted, Is.False);
            Assert.That(duplicate.IsCompleted, Is.False);
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await client.GetEndpointsAsync(new(), fixture.Budget.Token));
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await client.OpenSessionAsync(fixture.Budget.Token));
            release.TrySetResult();
            var error = await Assert.ThrowsAsync<UaException>(async () => await pending.WaitAsync(fixture.Budget.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadConnectionClosed));
            await Task.WhenAll(stop, duplicate).WaitAsync(fixture.Budget.Token);
            Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), original)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
            Assert.That(handler.Disposed, Is.False);
            await using var transport = new UaHttpsTransport(Endpoint, http);
            Assert.That((await transport.GetEndpointsAsync(new(), fixture.Budget.Token)).Endpoints, Has.Length.EqualTo(1));
        }
        finally { release.TrySetResult(); }
    }

    /// <summary>显式关闭先退休旧会话并等待真实业务退出，排队建立的后继不能被旧捕获句柄关闭。</summary>
    [Test]
    public async Task CloseDrainsTheOriginalSessionBeforePublishingItsSuccessor()
    {
        await using var fixture = new HttpsServerFixture(new() { MaximumSessions = 1 });
        await fixture.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new HttpsSessionProbe(fixture)
        {
            Before = async (request, token) =>
        {
            if (request is not ReadRequest || request.RequestHeader.AuditEntryId != "original") return;
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { canceled.TrySetResult(); await release.Task.WaitAsync(fixture.Budget.Token); throw; }
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http);
        await client.OpenSessionAsync(fixture.Budget.Token);
        var original = client.CaptureSession();
        var request = HttpsServerFixture.ReadValue();
        request.RequestHeader.AuditEntryId = "original";
        var pending = client.ReadAsync(request, fixture.Budget.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(fixture.Budget.Token);
            var close = client.CloseSessionAsync(fixture.Budget.Token).AsTask();
            await canceled.Task.WaitAsync(fixture.Budget.Token);
            var successor = client.OpenSessionAsync(fixture.Budget.Token).AsTask();
            Assert.That(close.IsCompleted, Is.False);
            Assert.That(successor.IsCompleted, Is.False);
            Assert.That(client.AuthenticationToken.IsNull, Is.True);
            release.TrySetResult();
            var error = await Assert.ThrowsAsync<UaException>(async () => await pending);
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadConnectionClosed));
            await Task.WhenAll(close, successor).WaitAsync(fixture.Budget.Token);
            var retired = await Assert.ThrowsAsync<UaException>(async () => await original.CloseSessionAsync(new(), fixture.Budget.Token));
            Assert.That(retired!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
            Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
            Assert.That(probe.Requests.OfType<CloseSessionRequest>().Count(), Is.EqualTo(1));
        }
        finally { release.TrySetResult(); }
    }

    /// <summary>旧失效请求等待同代排空期间允许创建后继；其迟到收尾不能清除新认证或使旧句柄恢复。</summary>
    [TestCase(UaStatusCodes.BadSessionIdInvalid, TestName = "HttpsManagedRetirement_InvalidSession")]
    [TestCase(UaStatusCodes.BadSessionClosed, TestName = "HttpsManagedRetirement_ClosedSession")]
    public async Task LateFailureCannotRetireASuccessor(uint status)
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new HttpsSessionProbe(fixture)
        {
            Before = async (request, token) =>
        {
            if (request is ReadRequest && request.RequestHeader.AuditEntryId == "blocked")
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) { await release.Task.WaitAsync(fixture.Budget.Token); throw; }
            }
        },
            Rewrite = (request, response) => request is ReadRequest && request.RequestHeader.AuditEntryId == "invalid"
            ? new ServiceFault { ResponseHeader = new() { RequestHandle = request.RequestHeader.RequestHandle, ServiceResult = status } } : response
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http);
        await client.OpenSessionAsync(fixture.Budget.Token);
        var oldToken = client.AuthenticationToken;
        var original = client.CaptureSession();
        ((IUaSessionSource)client).SessionContextChanged += () => { if (client.AuthenticationToken.IsNull) retired.TrySetResult(); };
        var blockedRequest = HttpsServerFixture.ReadValue();
        blockedRequest.RequestHeader.AuditEntryId = "blocked";
        var blocked = client.ReadAsync(blockedRequest, fixture.Budget.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(fixture.Budget.Token);
            var failingRequest = HttpsServerFixture.ReadValue();
            failingRequest.RequestHeader.AuditEntryId = "invalid";
            var failing = client.ReadAsync(failingRequest, fixture.Budget.Token).AsTask();
            await retired.Task.WaitAsync(fixture.Budget.Token);
            Assert.That(failing.IsCompleted, Is.False);
            await client.OpenSessionAsync(fixture.Budget.Token);
            var successor = client.AuthenticationToken;
            Assert.That(successor, Is.Not.EqualTo(oldToken));
            release.TrySetResult();
            var oldFailure = await Assert.ThrowsAsync<UaException>(async () => await failing);
            Assert.That(oldFailure!.StatusCode, Is.EqualTo(status));
            var canceled = await Assert.ThrowsAsync<UaException>(async () => await blocked);
            Assert.That(canceled!.StatusCode, Is.EqualTo(UaStatusCodes.BadConnectionClosed));
            Assert.That(client.AuthenticationToken, Is.EqualTo(successor));
            var oldHandle = await Assert.ThrowsAsync<UaException>(async () => await original.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token));
            Assert.That(oldHandle!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
            Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        }
        finally { release.TrySetResult(); }
    }

    /// <summary>激活取消保留一个待清理Token，后继创建或停止负责清理，服务器单Session容量不泄漏。</summary>
    [TestCase(false, TestName = "HttpsManagedCleanup_CanceledActivationThenReopen")]
    [TestCase(true, TestName = "HttpsManagedCleanup_CanceledActivationThenDispose")]
    public async Task CanceledActivationIsCleanedBeforeReopenOrDisposal(bool dispose)
    {
        await using var fixture = new HttpsServerFixture(new() { MaximumSessions = 1 });
        await fixture.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new HttpsSessionProbe(fixture)
        {
            Before = async (request, token) =>
        {
            if (request is not ActivateSessionRequest) return;
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http);
        using var cancellation = new CancellationTokenSource();
        var opening = client.OpenSessionAsync(cancellation.Token).AsTask();
        await entered.Task.WaitAsync(fixture.Budget.Token);
        var original = probe.Requests.OfType<ActivateSessionRequest>().Single().RequestHeader.AuthenticationToken;
        cancellation.Cancel();
        var canceled = await Assert.CatchAsync<OperationCanceledException>(async () => await opening.WaitAsync(fixture.Budget.Token));
        Assert.That(canceled!.CancellationToken, Is.EqualTo(cancellation.Token));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), original)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionNotActivated));
        probe.Before = null;
        if (dispose) await client.DisposeAsync();
        else
        {
            await client.OpenSessionAsync(fixture.Budget.Token);
            Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        }
        Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), original)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        Assert.That(probe.Requests.OfType<CloseSessionRequest>().First().RequestHeader.AuthenticationToken, Is.EqualTo(original));
    }

    /// <summary>清理暂时失败时阻止连续创建泄漏远端会话，通道恢复后先清理原Token再创建。</summary>
    [Test]
    public async Task FailedCleanupCannotAccumulateUnactivatedSessions()
    {
        var accept = false;
        var failCleanup = true;
        await using var fixture = new HttpsServerFixture(new() { MaximumSessions = 1, UserNameValidator = (_, _) => accept });
        await fixture.StartAsync(new() { AllowAnonymous = false });
        var probe = new HttpsSessionProbe(fixture)
        {
            Before = (request, _) =>
        {
            if (request is CloseSessionRequest && failCleanup) throw new HttpRequestException(HttpRequestError.ConnectionError, "Injected cleanup failure.");
            return Task.CompletedTask;
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http, new() { UserIdentity = new() { UserName = "operator", PasswordUtf8 = "secret"u8.ToArray() } });
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(fixture.Budget.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        accept = true;
        var cleanup = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(fixture.Budget.Token));
        Assert.That(cleanup!.StatusCode, Is.EqualTo(UaStatusCodes.BadCommunicationError));
        Assert.That(probe.Requests.OfType<CreateSessionRequest>().Count(), Is.EqualTo(1));
        failCleanup = false;
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(probe.Requests.OfType<CreateSessionRequest>().Count(), Is.EqualTo(2));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>共享宿主HttpClient的两个托管客户端各自注入认证，同一请求复用也不串Session。</summary>
    [Test]
    public async Task TwoClientsUsingOneHttpClientKeepTheirSessionsIndependent()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        var probe = new HttpsSessionProbe(fixture);
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var first = new UaHttpsClient(Endpoint, http);
        await using var second = new UaHttpsClient(Endpoint, http);
        await Task.WhenAll(first.OpenSessionAsync(fixture.Budget.Token).AsTask(), second.OpenSessionAsync(fixture.Budget.Token).AsTask());
        Assert.That(first.AuthenticationToken, Is.Not.EqualTo(second.AuthenticationToken));
        var request = HttpsServerFixture.ReadValue();
        var reads = await Task.WhenAll(first.ReadAsync(request, fixture.Budget.Token).AsTask(), second.ReadAsync(request, fixture.Budget.Token).AsTask());
        Assert.That(reads.Select(HttpsClientTests.Value), Is.All.EqualTo(10));
        Assert.That(probe.Requests.OfType<ReadRequest>().Select(item => item.RequestHeader.AuthenticationToken).Distinct().Count(), Is.EqualTo(2));
        await first.DisposeAsync();
        Assert.That(HttpsClientTests.Value(await second.ReadAsync(request, fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>创建尚未完成时停止也等待真实退出，已知的未激活Token在排空后清理，不发布迟到Session。</summary>
    [TestCase(false, TestName = "HttpsManagedDispose_DuringDiscovery")]
    [TestCase(true, TestName = "HttpsManagedDispose_DuringActivation")]
    public async Task DisposalDuringOpeningDrainsAndCleansKnownRemoteState(bool activation)
    {
        await using var fixture = new HttpsServerFixture(new() { MaximumSessions = 1 });
        await fixture.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new HttpsSessionProbe(fixture)
        {
            Before = async (request, token) =>
        {
            if (!(activation ? request is ActivateSessionRequest : request is GetEndpointsRequest)) return;
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { canceled.TrySetResult(); await release.Task.WaitAsync(fixture.Budget.Token); throw; }
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http);
        var opening = client.OpenSessionAsync(fixture.Budget.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(fixture.Budget.Token);
            var stopping = client.DisposeAsync().AsTask();
            await canceled.Task.WaitAsync(fixture.Budget.Token);
            Assert.That(stopping.IsCompleted, Is.False);
            Assert.That(client.AuthenticationToken.IsNull, Is.True);
            release.TrySetResult();
            var error = await Assert.ThrowsAsync<UaException>(async () => await opening.WaitAsync(fixture.Budget.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadConnectionClosed));
            await stopping.WaitAsync(fixture.Budget.Token);
            Assert.That(client.AuthenticationToken.IsNull, Is.True);
            Assert.That(probe.Requests.OfType<CloseSessionRequest>().Count(), Is.EqualTo(activation ? 1 : 0));
            if (activation)
            {
                var original = probe.Requests.OfType<ActivateSessionRequest>().Single().RequestHeader.AuthenticationToken;
                Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), original)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
            }
            probe.Before = null;
            await using var successor = new UaHttpsClient(Endpoint, http);
            await successor.OpenSessionAsync(fixture.Budget.Token);
            Assert.That(HttpsClientTests.Value(await successor.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        }
        finally { release.TrySetResult(); }
    }

    /// <summary>关闭请求取消后本地不会恢复旧认证，后继创建先清理未确认关闭的Token，单Session配额仍可复用。</summary>
    [Test]
    public async Task CanceledRemoteCloseRemainsRetiredAndIsCleanedBeforeCreatingASuccessor()
    {
        await using var fixture = new HttpsServerFixture(new() { MaximumSessions = 1 });
        await fixture.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new HttpsSessionProbe(fixture)
        {
            Before = async (request, token) =>
        {
            if (request is not CloseSessionRequest) return;
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http);
        await client.OpenSessionAsync(fixture.Budget.Token);
        var original = client.AuthenticationToken;
        using var cancellation = new CancellationTokenSource();
        var closing = client.CloseSessionAsync(cancellation.Token).AsTask();
        await entered.Task.WaitAsync(fixture.Budget.Token);
        cancellation.Cancel();
        var error = await Assert.CatchAsync<OperationCanceledException>(async () => await closing.WaitAsync(fixture.Budget.Token));
        Assert.That(error!.CancellationToken, Is.EqualTo(cancellation.Token));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), original)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        probe.Before = null;
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.Not.EqualTo(original));
        Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), original)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        Assert.That(probe.Requests.OfType<CloseSessionRequest>().Select(item => item.RequestHeader.AuthenticationToken), Is.All.EqualTo(original));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>单次业务取消或较短TimeoutHint只结束该请求，保留逻辑Session且后继读取不需要重新激活。</summary>
    [TestCase(false, TestName = "HttpsManagedRequest_CallerCancellation")]
    [TestCase(true, TestName = "HttpsManagedRequest_ShorterTimeoutHint")]
    public async Task CanceledBusinessRequestsKeepTheLogicalSession(bool timeout)
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new HttpsSessionProbe(fixture)
        {
            Before = async (request, token) =>
        {
            if (request is not ReadRequest) return;
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http);
        await client.OpenSessionAsync(fixture.Budget.Token);
        var session = client.AuthenticationToken;
        var request = HttpsServerFixture.ReadValue();
        if (timeout) request.RequestHeader.TimeoutHint = 500;
        using var cancellation = new CancellationTokenSource();
        var pending = client.ReadAsync(request, cancellation.Token).AsTask();
        await entered.Task.WaitAsync(fixture.Budget.Token);
        if (timeout)
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await pending.WaitAsync(fixture.Budget.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadRequestTimeout));
        }
        else
        {
            cancellation.Cancel();
            var error = await Assert.CatchAsync<OperationCanceledException>(async () => await pending.WaitAsync(fixture.Budget.Token));
            Assert.That(error!.CancellationToken, Is.EqualTo(cancellation.Token));
        }
        Assert.That(client.AuthenticationToken, Is.EqualTo(session));
        probe.Before = null;
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        Assert.That(probe.Requests.OfType<CreateSessionRequest>().Count(), Is.EqualTo(1));
        Assert.That(probe.Requests.OfType<ReadRequest>().Count(), Is.EqualTo(2));
    }
}
