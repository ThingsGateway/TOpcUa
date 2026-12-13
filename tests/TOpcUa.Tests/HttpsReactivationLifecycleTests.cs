using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过真实Binary和服务入口控制重新激活的等待、取消、提交后丢包及释放，不用时间休眠或运行时反射。</summary>
public sealed class HttpsReactivationLifecycleTests
{
    /// <summary>应用证书SAN与固定服务端点一致，TLS连接证书来源另由真实网络验收证明。</summary>
    private static readonly Uri Endpoint = new UriBuilder(HttpsServerFixture.EndpointUrl) { Host = CertificateFixture.HostName }.Uri;

    /// <summary>生命周期等待计入全局容量；取消等待者不得发送身份或退休正在使用的原会话。</summary>
    [Test]
    public async Task QueuedCancellationReleasesCapacityWithoutSendingOrRetiringTheSession()
    {
        using var pki = new SecurityHandshakeFixture();
        await using var fixture = Fixture(pki);
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = false;
        var probe = new HttpsSessionProbe(fixture)
        {
            Before = async (request, token) =>
        {
            if (hold && request is ActivateSessionRequest) { entered.TrySetResult(); await release.Task.WaitAsync(token); }
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http, Options(pki, maximumPending: 2));
        await client.OpenSessionAsync(fixture.Budget.Token);
        var original = client.AuthenticationToken; var captured = client.CaptureSession();
        hold = true;
        var first = client.ReactivateSessionAsync(fixture.Budget.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(fixture.Budget.Token);
            using var cancellation = new CancellationTokenSource();
            var waiting = client.ReactivateSessionAsync(cancellation.Token).AsTask();
            Assert.That(waiting.IsCompleted, Is.False);
            var full = await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token));
            Assert.That(full!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyOperations));
            cancellation.Cancel();
            var canceled = await Assert.ThrowsAsync<OperationCanceledException>(async () => await waiting);
            Assert.That(canceled!.CancellationToken, Is.EqualTo(cancellation.Token));
            Assert.That(probe.Requests.OfType<ActivateSessionRequest>().Count(), Is.EqualTo(2));
            Assert.That(client.AuthenticationToken, Is.EqualTo(original));
            Assert.That(HttpsClientTests.Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        }
        finally { release.TrySetResult(); }
        await first;
        hold = false;
        await client.ReactivateSessionAsync(fixture.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.EqualTo(original));
        Assert.That(probe.Requests.OfType<CreateSessionRequest>().Count(), Is.EqualTo(1));
        Assert.That(probe.Requests.OfType<ActivateSessionRequest>().Count(), Is.EqualTo(3));
    }

    /// <summary>显式密码在生命周期等待前复制，调用方修改原数组不会改变待发送身份，独占线上正文在完成后清零。</summary>
    [Test]
    public async Task QueuedReplacementPasswordUsesItsOwnedSnapshot()
    {
        await using var fixture = new HttpsServerFixture(new()
        {
            UserNameValidator = (name, secret) => name == "operator"
            && (secret.SequenceEqual("initial-password"u8) || secret.SequenceEqual("next-password"u8))
        });
        await fixture.StartAsync(new() { AllowAnonymous = false });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = false;
        var probe = new HttpsSessionProbe(fixture)
        {
            Before = async (request, token) =>
        {
            if (hold && request is ActivateSessionRequest) { entered.TrySetResult(); await release.Task.WaitAsync(token); }
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(new(HttpsServerFixture.EndpointUrl), http, new()
        {
            UserIdentity = new() { UserName = "operator", PasswordUtf8 = "initial-password"u8.ToArray() }
        });
        await client.OpenSessionAsync(fixture.Budget.Token);
        var original = client.AuthenticationToken;
        hold = true;
        var first = client.ReactivateSessionAsync(fixture.Budget.Token).AsTask();
        Task<ActivateSessionResponse>? next = null;
        var password = "next-password"u8.ToArray();
        try
        {
            await entered.Task.WaitAsync(fixture.Budget.Token);
            next = client.ReactivateSessionAsync(new() { UserName = "operator", PasswordUtf8 = password }, fixture.Budget.Token).AsTask();
            Assert.That(next.IsCompleted, Is.False);
            password.AsSpan().Fill((byte)'x');
            Assert.That(probe.Requests.OfType<ActivateSessionRequest>().Count(), Is.EqualTo(2));
        }
        finally { hold = false; release.TrySetResult(); }
        await first; await next!;
        var identities = probe.Requests.OfType<ActivateSessionRequest>()
            .Select(request => (UserNameIdentityToken)UaMessageEncoding.DecodeExtension(request.UserIdentityToken)!);
        Assert.That(identities.Select(identity => identity.Password), Is.EqualTo(new[] {
            "initial-password"u8.ToArray(), "initial-password"u8.ToArray(), "next-password"u8.ToArray() }));
        Assert.That(password, Is.All.EqualTo((byte)'x'));
        Assert.That(probe.Bodies.All(body => body.Span.IndexOfAnyExcept((byte)0) < 0), Is.True);
        Assert.That(client.AuthenticationToken, Is.EqualTo(original));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>服务器已提交激活后取消或丢失成功响应，不能沿用不确定认证或自动重放；后继先清理已知旧Token。</summary>
    [TestCase(false, TestName = "HttpsReactivation_CommittedResponseLost")]
    [TestCase(true, TestName = "HttpsReactivation_CommittedResponseCanceled")]
    public async Task LostSuccessfulActivationRetiresTheSessionAndCleansBeforeRecovery(bool cancel)
    {
        using var pki = new SecurityHandshakeFixture();
        await using var fixture = Fixture(pki);
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        using var cancellation = new CancellationTokenSource();
        var lose = false; uint? committed = null;
        var probe = new HttpsSessionProbe(fixture)
        {
            Rewrite = (_, response) =>
        {
            if (!lose || response is not ActivateSessionResponse active) return response;
            committed = active.ResponseHeader.ServiceResult;
            if (cancel) { cancellation.Cancel(); throw new OperationCanceledException(cancellation.Token); }
            throw new HttpRequestException(HttpRequestError.ConnectionError, "The committed activation response was lost.");
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http, Options(pki));
        await client.OpenSessionAsync(fixture.Budget.Token);
        var original = client.AuthenticationToken; var captured = client.CaptureSession();
        lose = true;
        if (cancel)
        {
            var error = await Assert.ThrowsAsync<OperationCanceledException>(async () => await client.ReactivateSessionAsync(cancellation.Token));
            Assert.That(error!.CancellationToken, Is.EqualTo(cancellation.Token));
        }
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await client.ReactivateSessionAsync(fixture.Budget.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadCommunicationError));
        }
        Assert.That(committed, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        Assert.That(probe.Requests.OfType<ActivateSessionRequest>().Count(), Is.EqualTo(2));
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSessionClosed));
        lose = false;
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.Not.EqualTo(original));
        Assert.That(probe.Requests.OfType<CloseSessionRequest>().Select(request => request.RequestHeader.AuthenticationToken), Is.EqualTo(new[] { original }));
        Assert.That(probe.Requests.OfType<CreateSessionRequest>().Count(), Is.EqualTo(2));
        Assert.That(probe.Requests.OfType<ActivateSessionRequest>().Count(), Is.EqualTo(3));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>停止取消在途激活但真正等待其退出，两次释放共享排空；旧Token只清理一次且宿主HTTP仍可用。</summary>
    [Test]
    public async Task DisposalWaitsForTheInFlightActivationAndClosesItsTokenOnce()
    {
        using var pki = new SecurityHandshakeFixture();
        await using var fixture = Fixture(pki);
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = false;
        var probe = new HttpsSessionProbe(fixture)
        {
            Before = async (request, token) =>
        {
            if (!hold || request is not ActivateSessionRequest) return;
            entered.TrySetResult();
            using var registration = token.Register(() => cancellationSeen.TrySetResult());
            await release.Task.WaitAsync(fixture.Budget.Token);
            token.ThrowIfCancellationRequested();
        }
        };
        using var handler = new HttpsBinaryHandler(probe.SendAsync);
        using var http = new HttpsTestClient(handler);
        var client = new UaHttpsClient(Endpoint, http, Options(pki));
        Task? stop = null; Task? repeat = null;
        try
        {
            await client.OpenSessionAsync(fixture.Budget.Token);
            var original = client.AuthenticationToken;
            hold = true;
            var active = client.ReactivateSessionAsync(fixture.Budget.Token).AsTask();
            try
            {
                await entered.Task.WaitAsync(fixture.Budget.Token);
                stop = client.DisposeAsync().AsTask(); repeat = client.DisposeAsync().AsTask();
                await cancellationSeen.Task.WaitAsync(fixture.Budget.Token);
                Assert.That(stop.IsCompleted, Is.False); Assert.That(repeat.IsCompleted, Is.False);
                Assert.That(active.IsCompleted, Is.False); Assert.That(client.AuthenticationToken.IsNull, Is.True);
                await Assert.ThrowsAsync<ObjectDisposedException>(async () => await client.ReactivateSessionAsync(fixture.Budget.Token));
            }
            finally { release.TrySetResult(); }
            var error = await Assert.ThrowsAsync<UaException>(async () => await active);
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadConnectionClosed));
            await stop!; await repeat!;
            Assert.That(probe.Requests.OfType<CloseSessionRequest>().Select(request => request.RequestHeader.AuthenticationToken), Is.EqualTo(new[] { original }));
            Assert.That(probe.Requests.OfType<ActivateSessionRequest>().Count(), Is.EqualTo(2));
            Assert.That(handler.Disposed, Is.False);
            await using var borrowed = new UaHttpsTransport(Endpoint, http, new() { SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256 });
            Assert.That((await borrowed.GetEndpointsAsync(new(), fixture.Budget.Token)).Endpoints, Has.Length.EqualTo(1));
        }
        finally { release.TrySetResult(); await client.DisposeAsync(); }
    }

    /// <summary>关闭等待先到的激活退出，后继新建后旧句柄再激活必须本地拒绝，不能发送或清除新身份。</summary>
    [Test]
    public async Task CloseWaitsForActivationAndOldHandleCannotActivateTheSuccessor()
    {
        using var pki = new SecurityHandshakeFixture();
        await using var fixture = Fixture(pki);
        await fixture.StartAsync(new() { RequireClientCertificate = true }, Endpoint.AbsoluteUri);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = false;
        var probe = new HttpsSessionProbe(fixture)
        {
            Before = async (request, token) =>
        {
            if (hold && request is ActivateSessionRequest) { entered.TrySetResult(); await release.Task.WaitAsync(token); }
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http, Options(pki));
        await client.OpenSessionAsync(fixture.Budget.Token);
        var captured = client.CaptureSession(); var original = client.AuthenticationToken;
        hold = true;
        var active = client.ReactivateSessionAsync(fixture.Budget.Token).AsTask();
        Task? close = null;
        try
        {
            await entered.Task.WaitAsync(fixture.Budget.Token);
            close = client.CloseSessionAsync(fixture.Budget.Token).AsTask();
            Assert.That(close.IsCompleted, Is.False);
            Assert.That(probe.Requests.OfType<CloseSessionRequest>(), Is.Empty);
            Assert.That(client.AuthenticationToken, Is.EqualTo(original));
        }
        finally { release.TrySetResult(); }
        await active; await close!;
        hold = false;
        await client.OpenSessionAsync(fixture.Budget.Token);
        var successor = client.AuthenticationToken;
        var sent = probe.Requests.OfType<ActivateSessionRequest>().Count();
        var stale = await Assert.ThrowsAsync<UaException>(async () => await captured.ActivateSessionAsync(new(), fixture.Budget.Token));
        Assert.That(stale!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(probe.Requests.OfType<ActivateSessionRequest>().Count(), Is.EqualTo(sent));
        Assert.That(client.AuthenticationToken, Is.EqualTo(successor)); Assert.That(successor, Is.Not.EqualTo(original));
        await client.ReactivateSessionAsync(fixture.Budget.Token);
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>单会话容量使遗失激活后的未清理Token可从正常后继创建直接观察。</summary>
    private static HttpsServerFixture Fixture(SecurityHandshakeFixture pki) => new(new(SecurityHandshakeFixture.ServerUri, pki.Clock)
    {
        MaximumSessions = 1,
        Security = pki.ServerOptions(MessageSecurityMode.SignAndEncrypt)
    })
    { TlsClientCertificate = pki.ClientCertificate };

    /// <summary>固定应用链和URI，每例独占传输容量，避免发现广告成为新的信任来源。</summary>
    private static UaHttpsClientOptions Options(SecurityHandshakeFixture pki, int maximumPending = 32) => new()
    {
        ApplicationUri = SecurityHandshakeFixture.ClientUri,
        Security = pki.ClientOptions(MessageSecurityMode.SignAndEncrypt),
        Transport = new() { TimeProvider = pki.Clock, MaximumPendingRequests = maximumPending }
    };
}
