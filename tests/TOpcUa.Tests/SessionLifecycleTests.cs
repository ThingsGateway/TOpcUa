using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过真实 TCP、可推进单调时钟与测试自有对端验证会话到期、关闭和迟到响应的代次隔离。
/// </summary>
public sealed class SessionLifecycleTests
{
    /// <summary>
    /// 使用业务字符串身份，标准类型与属性始终引用生成常量。
    /// </summary>
    private static readonly UaNodeId ValueId = new("SessionLifecycleValue", 1);

    /// <summary>
    /// 共享只读应用证书，所有测试连接和会话分别持有独立状态。
    /// </summary>
    private SecurityHandshakeFixture _fixture = null!;

    /// <summary>
    /// 创建当前测试类独占的双应用身份及离线信任材料。
    /// </summary>
    [OneTimeSetUp]
    public void CreateCertificates()
    {
        _fixture = new SecurityHandshakeFixture();
    }

    /// <summary>
    /// 全部异步连接已结束后回收本类证书句柄。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseCertificates()
    {
        _fixture.Dispose();
    }

    /// <summary>
    /// 未激活会话仍可显式关闭；错误认证不能代替关闭，旧认证失效后相同通道须能建立并读取新会话。
    /// </summary>
    [TestCase(TestName = "SessionClose_UnactivatedNone")]
    public async Task UnactivatedSessionCanBeClosedAndRecreated()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = CreateServer(clock);
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer();
        await peer.ConnectAsync(endpoint, timeout.Token);
        var previous = await RequestAsync(peer, new CloseSessionRequest(), timeout.Token);
        Assert.That(previous.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var created = (CreateSessionResponse)await RequestAsync(peer, new CreateSessionRequest(), timeout.Token);
        Assert.That(created.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(created.AuthenticationToken.IsNull, Is.False);
        peer.AuthenticationToken = created.AuthenticationToken;
        var inactive = await RequestAsync(peer, ReadValue(), timeout.Token);
        Assert.That(inactive.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionNotActivated));
        peer.AuthenticationToken = new UaNodeId("UnactivatedWrongToken", 1);
        var wrong = await RequestAsync(peer, new CloseSessionRequest(), timeout.Token);
        Assert.That(wrong.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        peer.AuthenticationToken = created.AuthenticationToken;
        var closed = await RequestAsync(peer, new CloseSessionRequest(), timeout.Token);
        Assert.That(closed.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var stale = await RequestAsync(peer, Activation(new SignatureData()), timeout.Token);
        Assert.That(stale.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        await CreateSessionAsync(peer, timeout.Token);
        Assert.That(peer.AuthenticationToken, Is.Not.EqualTo(created.AuthenticationToken));
        RequireValue(await RequestAsync(peer, ReadValue(), timeout.Token));
    }

    /// <summary>
    /// 两种保护模式都保留未激活关闭的认证约束，清除旧 nonce 后用新的真实应用签名激活合法后继。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign, TestName = "SessionClose_UnactivatedSign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, TestName = "SessionClose_UnactivatedEncrypt")]
    public async Task ProtectedUnactivatedSessionCanBeClosedAndRecreated(MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = CreateServer(_fixture.Clock, mode);
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaSecureTestPeer(_fixture, mode);
        await peer.ConnectAsync(endpoint, timeout.Token);
        var created = (CreateSessionResponse)await peer.RequestAsync(SecureCreate(mode), timeout.Token);
        Assert.That(created.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(created.AuthenticationToken.IsNull, Is.False);
        peer.AuthenticationToken = created.AuthenticationToken;
        var inactive = await peer.RequestAsync(ReadValue(), timeout.Token);
        Assert.That(inactive.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionNotActivated));
        peer.AuthenticationToken = new UaNodeId("UnactivatedWrongToken", 1);
        var wrong = await peer.RequestAsync(new CloseSessionRequest(), timeout.Token);
        Assert.That(wrong.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        peer.AuthenticationToken = created.AuthenticationToken;
        var closed = await peer.RequestAsync(new CloseSessionRequest(), timeout.Token);
        Assert.That(closed.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var stale = await peer.RequestAsync(Activation(Sign(created)), timeout.Token);
        Assert.That(stale.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        var fresh = (CreateSessionResponse)await peer.RequestAsync(SecureCreate(mode), timeout.Token);
        Assert.That(fresh.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(fresh.AuthenticationToken, Is.Not.EqualTo(created.AuthenticationToken));
        peer.AuthenticationToken = fresh.AuthenticationToken;
        var activated = await peer.RequestAsync(Activation(Sign(fresh)), timeout.Token);
        Assert.That(activated.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        RequireValue(await peer.RequestAsync(ReadValue(), timeout.Token));
    }

    /// <summary>
    /// 精确到期前一个刻度仍可读取，到期及之后必须回收旧认证并允许同通道新建会话。
    /// </summary>
    [TestCase(-1, TestName = "SessionExpiry_BeforeBoundary")]
    [TestCase(0, TestName = "SessionExpiry_AtBoundary")]
    [TestCase(1, TestName = "SessionExpiry_AfterBoundary")]
    public async Task ExpirationRetiresAuthenticationAtTheExactBoundary(long adjacentTicks)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = CreateServer(clock);
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer();
        await peer.ConnectAsync(endpoint, timeout.Token, sessionTimeout: 1000);
        var original = peer.AuthenticationToken;
        clock.Advance(TimeSpan.FromMilliseconds(1000).Add(TimeSpan.FromTicks(adjacentTicks)));
        var first = await RequestAsync(peer, ReadValue(), timeout.Token);
        if (adjacentTicks < 0)
        {
            RequireValue(first);
            clock.Advance(TimeSpan.FromMilliseconds(1000));
            first = await RequestAsync(peer, ReadValue(), timeout.Token);
        }
        Assert.That(first.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        var repeated = await RequestAsync(peer, ReadValue(), timeout.Token);
        Assert.That(repeated.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        await CreateSessionAsync(peer, timeout.Token);
        Assert.That(peer.AuthenticationToken, Is.Not.EqualTo(original));
        RequireValue(await RequestAsync(peer, ReadValue(), timeout.Token));
        var current = peer.AuthenticationToken;
        peer.AuthenticationToken = original;
        var stale = await RequestAsync(peer, ReadValue(), timeout.Token);
        Assert.That(stale.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        peer.AuthenticationToken = current;
        RequireValue(await RequestAsync(peer, ReadValue(), timeout.Token));
    }

    /// <summary>
    /// 无效身份不能延长真实会话期限或清除他人认证；新建动作本身也必须回收已到期的旧会话。
    /// </summary>
    [Test]
    public async Task InvalidAuthenticationCannotKeepAnIdleSessionAlive()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = CreateServer(clock);
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer();
        await peer.ConnectAsync(endpoint, timeout.Token, sessionTimeout: 1000);
        var original = peer.AuthenticationToken;
        clock.Advance(TimeSpan.FromMilliseconds(900));
        peer.AuthenticationToken = new UaNodeId("wrong-session", 1);
        var rejected = await RequestAsync(peer, ReadValue(), timeout.Token);
        Assert.That(rejected.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        peer.AuthenticationToken = original;
        await CreateSessionAsync(peer, timeout.Token);
        RequireValue(await RequestAsync(peer, ReadValue(), timeout.Token));
    }

    /// <summary>
    /// 未先触发服务故障的到期会话也应释放浏览续点和旧响应配额，新会话拥有新的业务预算。
    /// </summary>
    [Test]
    public async Task CreatingAfterExpirationReclaimsContinuationPointsAndResponseQuota()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = CreateServer(clock);
        var bytes = Enumerable.Range(0, 4096).Select(value => (byte)value).ToArray();
        var largeId = new UaNodeId("SessionLargeValue", 1);
        server.AddressSpace.AddNode(new UaNode(largeId, NodeClass.Variable, new UaQualifiedName(1, "Large"),
            new UaLocalizedText("Large"), UaNodeIds.ByteString, new UaDataValue(new UaVariant(UaBuiltInType.ByteString, bytes))));
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer();
        await peer.ConnectAsync(endpoint, timeout.Token, maximumResponse: 2048, sessionTimeout: 1000);
        var browsed = (BrowseResponse)await RequestAsync(peer, new BrowseRequest
        {
            RequestedMaxReferencesPerNode = 1,
            NodesToBrowse = new[] { new BrowseDescription { NodeId = UaNodeIds.RootFolder,
                BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = UaNodeIds.Organizes, ResultMask = UaBrowseResultMasks.All } }
        }, timeout.Token);
        Assert.That(browsed.Results!.Single().References, Has.Length.EqualTo(1));
        var continuation = browsed.Results!.Single().ContinuationPoint;
        Assert.That(continuation, Has.Length.EqualTo(16));
        var limited = await RequestAsync(peer, ReadValue(largeId), timeout.Token);
        Assert.That(limited.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadResponseTooLarge));
        clock.Advance(TimeSpan.FromMilliseconds(1000));
        await CreateSessionAsync(peer, timeout.Token);
        var stale = (BrowseNextResponse)await RequestAsync(peer, new BrowseNextRequest { ContinuationPoints = new[] { continuation! } }, timeout.Token);
        Assert.That(stale.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        var read = (ReadResponse)await RequestAsync(peer, ReadValue(largeId), timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results!.Single().Value!.Value.Value, Is.EqualTo(bytes));
    }

    /// <summary>
    /// 错误应用签名不能延长尚未激活会话的闲置期限；失败后可同通道建立并激活合法新会话。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign, TestName = "SessionExpiry_InvalidActivationSign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, TestName = "SessionExpiry_InvalidActivationEncrypt")]
    public async Task InvalidActivationSignaturesDoNotRefreshTheIdleDeadline(MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = CreateServer(clock, mode);
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaSecureTestPeer(_fixture, mode);
        await peer.ConnectAsync(endpoint, timeout.Token);
        var created = (CreateSessionResponse)await peer.RequestAsync(SecureCreate(mode), timeout.Token);
        peer.AuthenticationToken = created.AuthenticationToken;
        clock.Advance(TimeSpan.FromMilliseconds(900));
        var invalid = await peer.RequestAsync(Activation(new SignatureData()), timeout.Token);
        Assert.That(invalid.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var expired = await peer.RequestAsync(Activation(Sign(created)), timeout.Token);
        Assert.That(expired.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        var fresh = (CreateSessionResponse)await peer.RequestAsync(SecureCreate(mode), timeout.Token);
        Assert.That(fresh.AuthenticationToken, Is.Not.EqualTo(created.AuthenticationToken));
        peer.AuthenticationToken = fresh.AuthenticationToken;
        var activated = await peer.RequestAsync(Activation(Sign(fresh)), timeout.Token);
        Assert.That(activated.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        RequireValue(await peer.RequestAsync(ReadValue(), timeout.Token));
    }

    /// <summary>
    /// 重复打开只产生本地前置条件错误，不撤销当前认证；成功关闭后同通道可以再次打开并读取原业务值。
    /// </summary>
    [TestCase(MessageSecurityMode.None, TestName = "ClientSession_ReopenNone")]
    [TestCase(MessageSecurityMode.Sign, TestName = "ClientSession_ReopenSign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, TestName = "ClientSession_ReopenEncrypt")]
    public async Task ClientPreservesAnActiveSessionAndReopensAfterClose(MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = CreateServer(_fixture.Clock, mode);
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = _fixture.Clock,
            Security = mode == MessageSecurityMode.None ? null : _fixture.ClientOptions(mode)
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var original = client.AuthenticationToken;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await client.OpenSessionAsync(timeout.Token));
        Assert.That(client.AuthenticationToken, Is.EqualTo(original));
        RequireValue(await client.ReadAsync(ReadValue(), timeout.Token));
        var closed = await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, timeout.Token);
        Assert.That(closed.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        await client.OpenSessionAsync(timeout.Token);
        Assert.That(client.AuthenticationToken, Is.Not.EqualTo(original));
        RequireValue(await client.ReadAsync(ReadValue(), timeout.Token));
    }

    /// <summary>
    /// 明确到期故障会撤销请求所属认证，让客户端在仍有效的安全通道上重新建立会话。
    /// </summary>
    [Test]
    public async Task ClientClearsExpiredAuthenticationAndCanOpenAnotherSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = CreateServer(clock);
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var original = client.AuthenticationToken;
        clock.Advance(TimeSpan.FromMilliseconds(60000));
        var expired = await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync(ReadValue(), timeout.Token));
        Assert.That(expired!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        await client.OpenSessionAsync(timeout.Token);
        Assert.That(client.AuthenticationToken, Is.Not.EqualTo(original));
        RequireValue(await client.ReadAsync(ReadValue(), timeout.Token));
    }

    /// <summary>
    /// 迟到的旧代故障或关闭成功响应只能撤销原请求的认证，不能清除已经建立的新会话。
    /// </summary>
    [TestCase(UaStatusCodes.BadSessionIdInvalid, false, TestName = "ClientSession_LateInvalidId")]
    [TestCase(UaStatusCodes.BadSessionClosed, false, TestName = "ClientSession_LateExpired")]
    [TestCase(UaStatusCodes.Good, true, TestName = "ClientSession_LateCloseSuccess")]
    public async Task LateResponsesCannotRetireANewerSession(uint status, bool delayedClose)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        using var loader = new UaComplexTypeLoader(client);
        var first = new UaNodeId("first-session", 1);
        await OpenScriptedSessionAsync(peer, client, first, timeout.Token);
        var pending = delayedClose ? AwaitResponseAsync(client.CloseSessionAsync(new CloseSessionRequest(), timeout.Token))
            : AwaitResponseAsync(client.ReadAsync(ReadValue(), timeout.Token));
        var oldRequest = await peer.ReadRequestAsync(timeout.Token);
        Assert.That(oldRequest.Request.RequestHeader.AuthenticationToken, Is.EqualTo(first));
        var closing = client.CloseSessionAsync(new CloseSessionRequest(), timeout.Token).AsTask();
        var close = await peer.ReadRequestAsync(timeout.Token);
        await ReplyAsync(peer, close, new CloseSessionResponse(), timeout.Token);
        await closing;
        var second = new UaNodeId("second-session", 1);
        await OpenScriptedSessionAsync(peer, client, second, timeout.Token);
        var retainedModel = new UaTypeDescriptor(new UaNodeId("CurrentModel", 1), new UaNodeId("CurrentModel.Binary", 1),
            "CurrentModel", UaTypeKind.Structure, new[] { new UaFieldDescriptor("Number", UaNodeIds.UInt64) });
        loader.Registry.Register(new[] { retainedModel });
        await ReplyAsync(peer, oldRequest, delayedClose ? new CloseSessionResponse() : new ServiceFault
        {
            ResponseHeader = new ResponseHeader { ServiceResult = status }
        }, timeout.Token);
        if (delayedClose)
            Assert.That((await pending).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        else
        {
            var failure = await Assert.ThrowsAsync<UaException>(async () => await pending);
            Assert.That(failure!.StatusCode, Is.EqualTo(status));
        }
        Assert.That(client.AuthenticationToken, Is.EqualTo(second));
        Assert.That(loader.Registry.GetDescriptors().Single(), Is.SameAs(retainedModel));
        Assert.That(loader.Registry.Encode(new UaStructureValue(retainedModel) { ["Number"] = ulong.MaxValue }).Body,
            Is.EqualTo(new byte[] { 255, 255, 255, 255, 255, 255, 255, 255 }));
        var reading = client.ReadAsync(ReadValue(), timeout.Token).AsTask();
        var followup = await peer.ReadRequestAsync(timeout.Token);
        Assert.That(followup.Request.RequestHeader.AuthenticationToken, Is.EqualTo(second));
        await ReplyAsync(peer, followup, new ReadResponse { Results = new[] { new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue)) } }, timeout.Token);
        RequireValue(await reading);
    }

    /// <summary>已提交请求取消只向原逻辑会话发送Cancel；后继会话存在时拒绝转发，仍保持正常读响应。</summary>
    [TestCase(false, TestName = "CapturedSession_CancelUsesOriginalAuthentication")]
    [TestCase(true, TestName = "CapturedSession_CancelNeverUsesSuccessorAuthentication")]
    public async Task CapturedRequestCancellationPreservesOriginalSessionOwnership(bool successor)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var cancelled = new CancellationTokenSource();
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var original = new UaNodeId("cancel-original", 1);
        var replacement = new UaNodeId("cancel-successor", 1);
        await OpenScriptedSessionAsync(peer, client, original, timeout.Token);
        var captured = client.CaptureSession();
        var pending = captured.ReadAsync(ReadValue(), cancelled.Token).AsTask();
        var received = await peer.ReadRequestAsync(timeout.Token);
        Assert.That(received.Request.RequestHeader.AuthenticationToken, Is.EqualTo(original));
        if (successor)
        {
            var closing = client.CloseSessionAsync(new CloseSessionRequest(), timeout.Token).AsTask();
            await ReplyAsync(peer, await peer.ReadRequestAsync(timeout.Token), new CloseSessionResponse(), timeout.Token);
            await closing;
            await OpenScriptedSessionAsync(peer, client, replacement, timeout.Token);
        }
        cancelled.Cancel();
        if (!successor)
        {
            var cancel = await peer.ReadRequestAsync(timeout.Token);
            Assert.That(cancel.Request, Is.TypeOf<CancelRequest>());
            Assert.That(cancel.Request.RequestHeader.AuthenticationToken, Is.EqualTo(original));
            Assert.That(((CancelRequest)cancel.Request).RequestHandle, Is.EqualTo(received.Request.RequestHeader.RequestHandle));
            await ReplyAsync(peer, cancel, new CancelResponse { CancelCount = 1 }, timeout.Token);
        }
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await pending);
        var followup = client.ReadAsync(ReadValue(), timeout.Token).AsTask();
        var current = await peer.ReadRequestAsync(timeout.Token);
        Assert.That(current.Request, Is.TypeOf<ReadRequest>());
        Assert.That(current.Request.RequestHeader.AuthenticationToken, Is.EqualTo(successor ? replacement : original));
        await ReplyAsync(peer, current, new ReadResponse { Results = new[] { new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue)) } }, timeout.Token);
        RequireValue(await followup);
    }

    /// <summary>
    /// 保留异步调用的原始异常，统一接收两种不同响应模型而不通过阻塞或任务继续器转换。
    /// </summary>
    private static async Task<IUaServiceResponse> AwaitResponseAsync<T>(ValueTask<T> operation) where T : IUaServiceResponse
    {
        return await operation;
    }

    /// <summary>
    /// 按实际公开会话流返回两代固定身份，读取线上认证而非反射修改客户端状态。
    /// </summary>
    private static async Task OpenScriptedSessionAsync(UaTcpTestServer peer, UaClient client, UaNodeId token, CancellationToken cancellationToken)
    {
        var opening = client.OpenSessionAsync(cancellationToken).AsTask();
        var create = await peer.ReadRequestAsync(cancellationToken);
        Assert.That(create.Request, Is.TypeOf<CreateSessionRequest>());
        await ReplyAsync(peer, create, new CreateSessionResponse
        {
            SessionId = new UaNodeId(Guid.NewGuid(), 1),
            AuthenticationToken = token,
            RevisedSessionTimeout = 60000,
            ServerEndpoints = new[] { new EndpointDescription { SecurityMode = MessageSecurityMode.None, SecurityPolicyUri = UaSecurityPolicies.None,
                UserIdentityTokens = new[] { new UserTokenPolicy { PolicyId = "anonymous", TokenType = UserTokenType.Anonymous } } } }
        }, cancellationToken);
        var activate = await peer.ReadRequestAsync(cancellationToken);
        Assert.That(activate.Request, Is.TypeOf<ActivateSessionRequest>());
        Assert.That(activate.Request.RequestHeader.AuthenticationToken, Is.EqualTo(token));
        await ReplyAsync(peer, activate, new ActivateSessionResponse(), cancellationToken);
        await opening;
    }

    /// <summary>
    /// 保留响应本身的精确状态，只补齐原请求关联头并经真实 TCP 提交。
    /// </summary>
    private static Task ReplyAsync(UaTcpTestServer peer, UaTestRequest received, IUaServiceResponse response, CancellationToken cancellationToken)
    {
        response.ResponseHeader ??= new ResponseHeader();
        response.ResponseHeader.RequestHandle = received.Request.RequestHeader.RequestHandle;
        return peer.SendResponseAsync(UaTcpMessageType.Message, received.RequestId, response, cancellationToken);
    }

    /// <summary>
    /// 将测试原始对端显式会话切换到真实服务返回的新认证身份。
    /// </summary>
    private static async Task CreateSessionAsync(UaTcpTestPeer peer, CancellationToken cancellationToken)
    {
        var response = await RequestAsync(peer, new CreateSessionRequest { RequestedSessionTimeout = 1000 }, cancellationToken);
        Assert.That(response, Is.TypeOf<CreateSessionResponse>());
        peer.AuthenticationToken = ((CreateSessionResponse)response).AuthenticationToken;
        Assert.That(peer.AuthenticationToken.IsNull, Is.False);
        var activated = await RequestAsync(peer, Activation(new SignatureData()), cancellationToken);
        Assert.That(activated.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 返回当前测试明确收到且正确关联的完整服务响应，故障由用例逐项判断。
    /// </summary>
    private static async Task<IUaServiceResponse> RequestAsync(UaTcpTestPeer peer, IUaServiceRequest request, CancellationToken cancellationToken)
    {
        var id = await peer.SendAsync(request, 123, cancellationToken);
        var received = await peer.ReadResponseAsync(cancellationToken);
        Assert.That(received.RequestId, Is.EqualTo(id));
        return received.Response;
    }

    /// <summary>
    /// 每个服务实例使用自己的单调时钟和业务值，证书配置仅在需要保护时提供。
    /// </summary>
    private UaServer CreateServer(TimeProvider clock, MessageSecurityMode mode = MessageSecurityMode.None)
    {
        var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock)
        {
            Security = mode == MessageSecurityMode.None ? null : _fixture.ServerOptions(mode)
        };
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "SessionValue"),
            new UaLocalizedText("SessionValue"), UaNodeIds.UInt64, new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue))));
        return server;
    }

    /// <summary>
    /// 新挑战和应用描述保持真实，唯一缩短会话期限以确定性触发激活边界。
    /// </summary>
    private CreateSessionRequest SecureCreate(MessageSecurityMode mode)
    {
        return new CreateSessionRequest
        {
            ClientDescription = new ApplicationDescription { ApplicationUri = SecurityHandshakeFixture.ClientUri },
            ClientCertificate = _fixture.ClientOptions(mode).ApplicationCertificateChain.ToArray(),
            ClientNonce = RandomNumberGenerator.GetBytes(UaBasic256Sha256Parameters.SecureChannelNonceLength),
            RequestedSessionTimeout = 1000
        };
    }

    /// <summary>
    /// 独立 BCL 签署线上返回的证书和 nonce，错误签名不由被测实现生成。
    /// </summary>
    private SignatureData Sign(CreateSessionResponse created)
    {
        using var key = _fixture.ClientCertificate.GetRSAPrivateKey()!;
        return new SignatureData
        {
            Algorithm = UaBasic256Sha256Parameters.AsymmetricSignatureUri,
            Signature = key.SignData(created.ServerCertificate!.Concat(created.ServerNonce!).ToArray(), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
        };
    }

    /// <summary>
    /// 仅使用当前端点公布的匿名身份，身份错误与应用签名错误分别验证。
    /// </summary>
    private static ActivateSessionRequest Activation(SignatureData signature)
    {
        return new ActivateSessionRequest
        {
            ClientSignature = signature,
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" })
        };
    }

    /// <summary>
    /// 读取指定业务节点，省略参数时读取精确 UInt64 极值。
    /// </summary>
    private static ReadRequest ReadValue(UaNodeId? nodeId = null)
    {
        return new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = nodeId ?? ValueId, AttributeId = UaAttributeIds.Value } } };
    }

    /// <summary>
    /// 同时校验服务、逐项状态、线类型和精确值，防止假成功或浮点中转。
    /// </summary>
    private static void RequireValue(IUaServiceResponse response)
    {
        Assert.That(response, Is.TypeOf<ReadResponse>());
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var value = ((ReadResponse)response).Results!.Single();
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(value.Value!.Value.Type, Is.EqualTo(UaBuiltInType.UInt64));
        Assert.That(value.Value.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue));
    }
}
