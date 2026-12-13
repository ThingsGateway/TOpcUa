using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>托管HTTPS会话的协议、身份、原会话句柄及内建消费者，所有业务经过正式Binary服务。</summary>
public sealed class HttpsClientTests
{
    /// <summary>端点路径和查询与正式服务夹具一致，测试不重写发现地址。</summary>
    private static readonly Uri Endpoint = new(HttpsServerFixture.EndpointUrl);

    /// <summary>None/TLS必须在真实宿主验证后发送固定客户端叶，恢复原会话仍使用同一证书绑定。</summary>
    [Test]
    public async Task TlsOnlySessionSendsVerifiedClientLeafAndRetainsRecoveryIdentity()
    {
        using var certificates = new SecurityHandshakeFixture();
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        var probe = new HttpsSessionProbe(fixture);
        using var handler = new HttpsBinaryHandler(probe.SendAsync);
        using var http = new HttpsTestClient(handler);
        var binding = new UaHttpsTlsBinding(Endpoint, certificates.ServerCertificate, certificates.ClientCertificate);
        await using var client = new UaHttpsClient(Endpoint, http, new() { TlsBinding = binding });
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(fixture.Budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        Assert.That(probe.Requests.OfType<CreateSessionRequest>(), Is.Empty);
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        Assert.That(binding.ValidateServerCertificate(request, certificates.ServerCertificate, null, System.Net.Security.SslPolicyErrors.None), Is.True);
        await client.OpenSessionAsync(fixture.Budget.Token);
        var created = probe.Requests.OfType<CreateSessionRequest>().Single();
        Assert.That(created.ClientCertificate, Is.EqualTo(certificates.ClientCertificate.RawData));
        var token = client.AuthenticationToken;
        await client.ReactivateSessionAsync(fixture.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.EqualTo(token));
        Assert.That(Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>尚未建Session也明确拒绝HTTPS不存在的UASC服务，拒绝后合法发现仍可用且没有握手请求发出。</summary>
    [TestCase(true, TestName = "HttpsManagedUasc_OpenRejectedBeforeHttp")]
    [TestCase(false, TestName = "HttpsManagedUasc_CloseRejectedBeforeHttp")]
    public async Task UascServicesAreRejectedWithoutHttpOrSession(bool open)
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        var probe = new HttpsSessionProbe(fixture);
        using var handler = new HttpsBinaryHandler(probe.SendAsync);
        using var http = new HttpsTestClient(handler);
        await using var client = new UaHttpsClient(Endpoint, http);
        var error = await Assert.ThrowsAsync<UaException>(async () =>
        {
            if (open) await client.OpenSecureChannelAsync(new(), fixture.Budget.Token);
            else await client.CloseSecureChannelAsync(new(), fixture.Budget.Token);
        });
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadServiceUnsupported));
        Assert.That(handler.Calls, Is.Zero);
        Assert.That((await client.GetEndpointsAsync(new(), fixture.Budget.Token)).Endpoints, Has.Length.EqualTo(1));
        Assert.That(handler.Calls, Is.EqualTo(1));
        Assert.That(probe.Requests.OfType<OpenSecureChannelRequest>(), Is.Empty);
        Assert.That(probe.Requests.OfType<CloseSecureChannelRequest>(), Is.Empty);
    }

    /// <summary>同一个请求可并发复用，托管认证和关联头不污染外部对象，旧句柄不能跟随新会话。</summary>
    [Test]
    public async Task AnonymousSessionOwnsHeadersAndRetiresCapturedHandles()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        var probe = new HttpsSessionProbe(fixture);
        using var handler = new HttpsBinaryHandler(probe.SendAsync);
        using var http = new HttpsTestClient(handler);
        await using var client = new UaHttpsClient(Endpoint, http, new() { SessionName = "managed-https", RequestedSessionTimeout = 12000 });
        var external = new UaNodeId("external-token", 1);
        await client.GetEndpointsAsync(new GetEndpointsRequest { RequestHeader = new() { AuthenticationToken = external } }, fixture.Budget.Token);
        Assert.That(probe.Requests.OfType<GetEndpointsRequest>().Single().RequestHeader.AuthenticationToken.IsNull, Is.True);
        var missing = await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync(HttpsServerFixture.ReadValue()));
        Assert.That(missing!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        await client.OpenSessionAsync(fixture.Budget.Token);
        var originalToken = client.AuthenticationToken;
        var captured = client.CaptureSession();
        Assert.That(originalToken.IsNull, Is.False);
        Assert.That(client.SessionId.IsNull, Is.False);
        Assert.That(client.RevisedSessionTimeout, Is.EqualTo(12000));
        Assert.That(client.SessionActivationStatus, Is.EqualTo(UaStatusCodes.Good));
        var created = probe.Requests.OfType<CreateSessionRequest>().Single();
        Assert.That(created.SessionName, Is.EqualTo("managed-https"));
        Assert.That(created.EndpointUrl, Is.EqualTo(Endpoint.AbsoluteUri));
        var request = HttpsServerFixture.ReadValue();
        var header = new RequestHeader { AuthenticationToken = external, RequestHandle = uint.MaxValue, AuditEntryId = "original-audit" };
        request.RequestHeader = header;
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.ReadAsync(request, fixture.Budget.Token).AsTask()));
        Assert.That(responses.Select(Value), Is.All.EqualTo(10));
        Assert.That(request.RequestHeader, Is.SameAs(header));
        Assert.That(header.AuthenticationToken, Is.EqualTo(external));
        Assert.That(header.RequestHandle, Is.EqualTo(uint.MaxValue));
        Assert.That(probe.Requests.OfType<ReadRequest>().Select(item => item.RequestHeader.AuthenticationToken), Is.All.EqualTo(originalToken));
        Assert.That(probe.Requests.OfType<ReadRequest>().Select(item => item.RequestHeader.RequestHandle).Distinct().Count(), Is.EqualTo(8));
        var write = await captured.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] {
            new WriteValue { NodeId = HttpsServerFixture.ValueId, AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(27)) } }
        }, fixture.Budget.Token);
        Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        await client.CloseSessionAsync(fixture.Budget.Token);
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        Assert.That(client.SessionActivationStatus, Is.EqualTo(UaStatusCodes.BadSessionNotActivated));
        Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), originalToken)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        var closedCalls = handler.Calls;
        await client.CloseSessionAsync(fixture.Budget.Token);
        Assert.That(handler.Calls, Is.EqualTo(closedCalls));
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.Not.EqualTo(originalToken));
        var retired = await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(request, fixture.Budget.Token));
        Assert.That(retired!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(Value(await client.ReadAsync(request, fixture.Budget.Token)), Is.EqualTo(27));
    }

    /// <summary>构造时复制密码和语言，激活只发送该快照；释放清理独占正文并保留宿主HTTP资源。</summary>
    [Test]
    public async Task UsernameAndLocalesAreOwnedSnapshotsAndBorrowedHttpSurvivesDisposal()
    {
        await using var fixture = new HttpsServerFixture(new() { UserNameValidator = (name, password) => name == "operator" && password.SequenceEqual("correct"u8) });
        await fixture.StartAsync(new() { AllowAnonymous = false });
        var probe = new HttpsSessionProbe(fixture);
        using var handler = new HttpsBinaryHandler(probe.SendAsync);
        using var http = new HttpsTestClient(handler);
        var password = "correct"u8.ToArray();
        var locales = new[] { "zh-CN" };
        var client = new UaHttpsClient(Endpoint, http, new()
        {
            PreferredLocales = locales,
            UserIdentity = new() { UserName = "operator", PasswordUtf8 = password }
        });
        password.AsSpan().Fill((byte)'x');
        locales[0] = "en-US";
        try
        {
            await client.OpenSessionAsync(fixture.Budget.Token);
            Assert.That(Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
            var activation = probe.Requests.OfType<ActivateSessionRequest>().Single();
            Assert.That(activation.LocaleIds, Is.EqualTo(new[] { "zh-CN" }));
            var identity = (UserNameIdentityToken)UaMessageEncoding.DecodeExtension(activation.UserIdentityToken)!;
            Assert.That(identity.PolicyId, Is.EqualTo("username"));
            Assert.That(identity.Password, Is.EqualTo("correct"u8.ToArray()));
            Assert.That(identity.EncryptionAlgorithm, Is.Null.Or.Empty);
            var active = client.AuthenticationToken;
            await client.DisposeAsync();
            await client.DisposeAsync();
            Assert.That(handler.Disposed, Is.False);
            Assert.That(password, Is.EqualTo(Enumerable.Repeat((byte)'x', password.Length)));
            Assert.That(probe.Bodies.All(body => body.Span.IndexOfAnyExcept((byte)0) < 0), Is.True);
            Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), active)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
            await using var borrowed = new UaHttpsTransport(Endpoint, http);
            Assert.That((await borrowed.GetEndpointsAsync(new(), fixture.Budget.Token)).Endpoints, Has.Length.EqualTo(1));
        }
        finally { await client.DisposeAsync(); }
    }

    /// <summary>失败激活清理已创建会话并归还服务器容量，同一客户端后继可正常建立。</summary>
    [Test]
    public async Task FailedActivationClosesTheCreatedSessionAndAllowsASuccessor()
    {
        var allow = false;
        await using var fixture = new HttpsServerFixture(new()
        {
            MaximumSessions = 1,
            UserNameValidator = (_, password) => allow && password.SequenceEqual("correct"u8)
        });
        await fixture.StartAsync(new() { AllowAnonymous = false });
        var probe = new HttpsSessionProbe(fixture);
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http, new() { UserIdentity = new() { UserName = "operator", PasswordUtf8 = "correct"u8.ToArray() } });
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(fixture.Budget.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        var cleanup = probe.Requests.OfType<CloseSessionRequest>().Single();
        Assert.That(cleanup.DeleteSubscriptions, Is.True);
        Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), cleanup.RequestHeader.AuthenticationToken)).ResponseHeader.ServiceResult,
            Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        allow = true;
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>坏会话标识及修订期限不发布本地状态；已知Token清理，未知Token不猜测，其余由远端期限管理。</summary>
    [TestCase("session", TestName = "HttpsManagedCreate_MissingSessionId")]
    [TestCase("token", TestName = "HttpsManagedCreate_MissingAuthenticationToken")]
    [TestCase("zero", TestName = "HttpsManagedCreate_ZeroRevisedTimeout")]
    [TestCase("nan", TestName = "HttpsManagedCreate_NonfiniteRevisedTimeout")]
    public async Task InvalidCreateResponseCannotPublishOrInventAnAuthenticationToken(string fault)
    {
        await using var fixture = new HttpsServerFixture(new() { MaximumSessions = 1 });
        await fixture.StartAsync();
        var corrupt = true;
        UaNodeId actualToken = default;
        var probe = new HttpsSessionProbe(fixture)
        {
            Rewrite = (_, response) =>
        {
            if (!corrupt || response is not CreateSessionResponse created) return response;
            actualToken = created.AuthenticationToken;
            return new CreateSessionResponse
            {
                ResponseHeader = created.ResponseHeader,
                ServerEndpoints = created.ServerEndpoints,
                SessionId = fault == "session" ? default : created.SessionId,
                AuthenticationToken = fault == "token" ? default : created.AuthenticationToken,
                RevisedSessionTimeout = fault == "zero" ? 0 : fault == "nan" ? double.NaN : created.RevisedSessionTimeout
            };
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http);
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(fixture.Budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        Assert.That(client.SessionId.IsNull, Is.True);
        Assert.That(probe.Requests.OfType<ActivateSessionRequest>(), Is.Empty);
        Assert.That(probe.Requests.OfType<CloseSessionRequest>().Count(), Is.EqualTo(fault == "token" ? 0 : 1));
        Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), actualToken)).ResponseHeader.ServiceResult,
            Is.EqualTo(fault == "token" ? UaStatusCodes.BadSessionNotActivated : UaStatusCodes.BadSessionIdInvalid));
        if (fault == "token")
            Assert.That((await fixture.ExchangeAsync(new CloseSessionRequest { DeleteSubscriptions = true }, actualToken)).ResponseHeader.ServiceResult,
                Is.EqualTo(UaStatusCodes.Good));
        corrupt = false;
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>发现和创建必须指向同一已实现端点及用户策略，错误广告不触发凭据发送或后继URL拨号。</summary>
    [TestCase("discovery-url", TestName = "HttpsManagedPolicy_DiscoveryUrl")]
    [TestCase("discovery-profile", TestName = "HttpsManagedPolicy_DiscoveryProfile")]
    [TestCase("discovery-security", TestName = "HttpsManagedPolicy_DiscoverySecurity")]
    [TestCase("token-security", TestName = "HttpsManagedPolicy_UserSecurity")]
    [TestCase("created-policy", TestName = "HttpsManagedPolicy_CreatePolicyMismatch")]
    [TestCase("created-application", TestName = "HttpsManagedPolicy_CreateApplicationMismatch")]
    public async Task EndpointAndIdentityPolicyChangesAreRejectedBeforeActivation(string fault)
    {
        await using var fixture = new HttpsServerFixture(new() { MaximumSessions = 1 });
        await fixture.StartAsync();
        var corrupt = true;
        var probe = new HttpsSessionProbe(fixture)
        {
            Rewrite = (_, response) =>
        {
            if (!corrupt) return response;
            var endpoint = response is GetEndpointsResponse discovered ? discovered.Endpoints!.Single()
                : response is CreateSessionResponse created ? created.ServerEndpoints!.Single() : null;
            if (endpoint == null) return response;
            if (response is GetEndpointsResponse)
            {
                if (fault == "discovery-url") endpoint.EndpointUrl = "https://other.example.test/ua/binary";
                if (fault == "discovery-profile") endpoint.TransportProfileUri = UaEndpointSelector.TcpBinaryTransportProfile;
                if (fault == "discovery-security") endpoint.SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256;
                if (fault == "token-security") endpoint.UserIdentityTokens!.Single().SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256;
            }
            else
            {
                if (fault == "created-policy") endpoint.UserIdentityTokens!.Single().PolicyId = "changed";
                if (fault == "created-application") endpoint.Server!.ApplicationUri = "urn:unexpected:server";
            }
            return response is GetEndpointsResponse
                ? new GetEndpointsResponse { ResponseHeader = response.ResponseHeader, Endpoints = new[] { endpoint } }
                : new CreateSessionResponse
                {
                    ResponseHeader = response.ResponseHeader,
                    SessionId = ((CreateSessionResponse)response).SessionId,
                    AuthenticationToken = ((CreateSessionResponse)response).AuthenticationToken,
                    RevisedSessionTimeout = ((CreateSessionResponse)response).RevisedSessionTimeout,
                    ServerEndpoints = new[] { endpoint }
                };
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http);
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(fixture.Budget.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        Assert.That(probe.Requests.OfType<ActivateSessionRequest>(), Is.Empty);
        Assert.That(probe.Requests.OfType<CloseSessionRequest>().Count(), Is.EqualTo(fault.StartsWith("created-", StringComparison.Ordinal) ? 1 : 0));
        corrupt = false;
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>通信错误不自动重放有副作用服务，也不改变仍有效的逻辑会话和类型缓存。</summary>
    [Test]
    public async Task CommunicationFailureDoesNotReplayWriteOrRetireLogicalSession()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        var fail = true;
        var probe = new HttpsSessionProbe(fixture)
        {
            Before = (request, _) =>
        {
            if (request is WriteRequest && fail) throw new HttpRequestException(HttpRequestError.ConnectionError, "Injected connection loss.");
            return Task.CompletedTask;
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http);
        await client.OpenSessionAsync(fixture.Budget.Token);
        var session = client.AuthenticationToken;
        using var loader = new UaComplexTypeLoader(client);
        var descriptor = new UaTypeDescriptor(new("HttpsCachedType", 1), new("HttpsCachedEncoding", 1), "HttpsCached", UaTypeKind.Structure);
        loader.Registry.Register(new[] { descriptor });
        var write = new WriteRequest
        {
            NodesToWrite = new[] {
            new WriteValue { NodeId = HttpsServerFixture.ValueId, AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(29)) } }
        };
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.WriteAsync(write, fixture.Budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadCommunicationError));
        Assert.That(probe.Requests.OfType<WriteRequest>().Count(), Is.EqualTo(1));
        Assert.That(client.AuthenticationToken, Is.EqualTo(session));
        Assert.That(loader.Registry.TryGet(descriptor.DataTypeId, out _), Is.True);
        Assert.That(Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        fail = false;
        Assert.That((await client.WriteAsync(write, fixture.Budget.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(29));
        await client.CloseSessionAsync(fixture.Budget.Token);
        Assert.That(loader.Registry.TryGet(descriptor.DataTypeId, out _), Is.False);
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(29));
    }

    /// <summary>泛型激活保留同一原会话句柄；泛型关闭仍执行本地退休，不能产生远端已关闭的伪活动状态。</summary>
    [Test]
    public async Task GeneratedActivationAndCloseKeepManagedStateConsistent()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(Endpoint, http);
        await client.OpenSessionAsync(fixture.Budget.Token);
        var token = client.AuthenticationToken;
        var captured = client.CaptureSession();
        await captured.ActivateSessionAsync(new() { UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" }) }, fixture.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.EqualTo(token));
        Assert.That(Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        await captured.CloseSessionAsync(new() { DeleteSubscriptions = true }, fixture.Budget.Token);
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await client.CreateSessionAsync(new(), fixture.Budget.Token));
        await client.OpenSessionAsync(fixture.Budget.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await captured.CloseSessionAsync(new(), fixture.Budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>真实类型发现结果跨HTTP请求保留，重新建立Session后丢弃旧布局并重新读取运行时地址空间。</summary>
    [Test]
    public async Task ComplexTypeDiscoveryInvalidatesOnlyOnLogicalSessionChange()
    {
        await using var fixture = new HttpsServerFixture();
        var typeId = new UaNodeId("HttpsModel", 1);
        var encodingId = new UaNodeId("HttpsModel.Binary", 1);
        fixture.Server.AddressSpace.AddNode(new UaNode(typeId, NodeClass.DataType, new(1, "HttpsModel"), default,
            dataTypeDefinition: new StructureDefinition
            {
                DefaultEncodingId = encodingId,
                BaseDataType = UaNodeIds.Structure,
                StructureType = StructureType.Structure,
                Fields = new[] { new StructureField { Name = "Number", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar } }
            }));
        fixture.Server.AddressSpace.AddNode(new UaNode(encodingId, NodeClass.Object, new(0, "Default Binary"), default));
        fixture.Server.AddressSpace.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, typeId);
        fixture.Server.AddressSpace.AddReference(typeId, UaNodeIds.HasEncoding, encodingId);
        await fixture.StartAsync();
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(Endpoint, http);
        using var loader = new UaComplexTypeLoader(client);
        await client.OpenSessionAsync(fixture.Budget.Token);
        var first = await loader.LoadAsync(typeId, fixture.Budget.Token);
        Assert.That(first.Fields.Single().DataTypeId, Is.EqualTo(UaNodeIds.Int32));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await client.OpenSessionAsync(fixture.Budget.Token));
        Assert.That(await loader.LoadAsync(typeId, fixture.Budget.Token), Is.SameAs(first));
        await client.CloseSessionAsync(fixture.Budget.Token);
        Assert.That(loader.Registry.GetDescriptors(), Is.Empty);
        Assert.That(fixture.Server.AddressSpace.DeleteNode(new() { NodeId = typeId, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        fixture.Server.AddressSpace.AddNode(new UaNode(typeId, NodeClass.DataType, new(1, "HttpsModel"), default,
            dataTypeDefinition: new StructureDefinition
            {
                DefaultEncodingId = encodingId,
                BaseDataType = UaNodeIds.Structure,
                StructureType = StructureType.Structure,
                Fields = new[] { new StructureField { Name = "Number", DataType = UaNodeIds.Int64, ValueRank = UaValueRanks.Scalar } }
            }));
        fixture.Server.AddressSpace.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, typeId);
        fixture.Server.AddressSpace.AddReference(typeId, UaNodeIds.HasEncoding, encodingId);
        await client.OpenSessionAsync(fixture.Budget.Token);
        var successor = await loader.LoadAsync(typeId, fixture.Budget.Token);
        Assert.That(successor, Is.Not.SameAs(first));
        Assert.That(successor.Fields.Single().DataTypeId, Is.EqualTo(UaNodeIds.Int64));
        Assert.Throws<UaException>(() => loader.Registry.Encode(new UaStructureValue(first) { ["Number"] = 10 }));
    }

    /// <summary>通知在yield后发生会话切换时拒绝推进旧游标和发送旧确认，新的Session仍可正常读取。</summary>
    [Test]
    public async Task PublishStreamCannotAcknowledgeOldNotificationsOnANewSession()
    {
        var clock = new HandshakeClock();
        await using var fixture = new HttpsServerFixture(new(timeProvider: clock));
        await fixture.StartAsync();
        var probe = new HttpsSessionProbe(fixture);
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http);
        await client.OpenSessionAsync(fixture.Budget.Token);
        var subscription = await client.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 10000,
            RequestedMaxKeepAliveCount = 1000,
            PublishingEnabled = true
        }, fixture.Budget.Token);
        var monitored = await client.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] {
            new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = HttpsServerFixture.ValueId, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { ClientHandle = 1, SamplingInterval = 0, QueueSize = 10, DiscardOldest = true } } }
        }, fixture.Budget.Token);
        Assert.That(monitored.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        fixture.Server.Subscriptions.ProcessDueWork();
        var stream = new UaPublishStream(client);
        stream.Track(subscription.SubscriptionId);
        await using var reader = stream.ReadAllAsync(fixture.Budget.Token).GetAsyncEnumerator();
        Assert.That(await reader.MoveNextAsync(), Is.True);
        Assert.That(reader.Current.SubscriptionId, Is.EqualTo(subscription.SubscriptionId));
        Assert.That(reader.Current.Message.SequenceNumber, Is.EqualTo(1));
        await client.CloseSessionAsync(fixture.Budget.Token);
        await client.OpenSessionAsync(fixture.Budget.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await reader.MoveNextAsync());
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        Assert.That(stream.GetNextSequence(subscription.SubscriptionId), Is.EqualTo(1));
        Assert.That(probe.Requests.OfType<PublishRequest>().Count(), Is.EqualTo(1));
        Assert.That(probe.Requests.OfType<PublishRequest>().Single().SubscriptionAcknowledgements, Is.Empty);
        Assert.That(Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>标准受限用户提示保留Good细分状态，改密后显式重新激活同一Session更新授权和状态。</summary>
    [Test]
    public async Task PasswordChangeStatusAndReactivationPreserveTheOriginalSessionHandle()
    {
        await using var fixture = new HttpsServerFixture();
        fixture.Server.EnableUserManagement(UserManagementTests.Options()).AddUser("operator", UserManagementTests.InitialPassword, UserConfigurationMask.MustChangePassword);
        fixture.Server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("operator"));
        await fixture.StartAsync(new() { AllowAnonymous = false });
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(Endpoint, http, new()
        {
            UserIdentity = new()
            {
                UserName = "operator",
                PasswordUtf8 = Encoding.UTF8.GetBytes(UserManagementTests.InitialPassword)
            }
        });
        await client.OpenSessionAsync(fixture.Budget.Token);
        var session = client.AuthenticationToken;
        var captured = client.CaptureSession();
        Assert.That(client.SessionActivationStatus, Is.EqualTo(UaStatusCodes.GoodPasswordChangeRequired));
        var users = new UaUserManagementClient(client);
        Assert.That((await users.ReadPasswordPolicyAsync(fixture.Budget.Token)).MinimumLength, Is.EqualTo(8));
        await users.ChangePasswordAsync(UserManagementTests.InitialPassword, UserManagementTests.NextPassword, fixture.Budget.Token);
        var encoded = UaMessageEncoding.EncodeExtension(new UserNameIdentityToken
        {
            PolicyId = "username",
            UserName = "operator",
            Password = Encoding.UTF8.GetBytes(UserManagementTests.NextPassword)
        });
        await captured.ActivateSessionAsync(new() { UserIdentityToken = encoded }, fixture.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.EqualTo(session));
        Assert.That(client.SessionActivationStatus, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        Assert.That((await users.ReadAsync(fixture.Budget.Token)).Users.Single().UserConfiguration, Is.EqualTo(default(UserConfigurationMask)));
    }

    /// <summary>临时文件便利API自动捕获HTTPS原会话，退休后的读写和清理不向新Session发送旧句柄。</summary>
    [Test]
    public async Task TemporaryFileClientCapturesHttpsSessionForAllChunksAndCleanup()
    {
        await using var fixture = new HttpsServerFixture();
        var provider = new TemporaryFileProvider();
        var transfer = fixture.Server.CreateTemporaryFileTransfer(provider);
        await fixture.StartAsync();
        var probe = new HttpsSessionProbe(fixture);
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(Endpoint, http);
        await client.OpenSessionAsync(fixture.Budget.Token);
        var files = new UaTemporaryFileTransferClient(client, transfer.RootId, new() { BlockSize = 3 });
        using var downloaded = new MemoryStream();
        await files.DownloadAsync(downloaded, 5, cancellationToken: fixture.Budget.Token);
        Assert.That(downloaded.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3, 4, 5 }));
        var original = await files.GenerateForReadAsync(cancellationToken: fixture.Budget.Token);
        Assert.That(await original.ReadAsync(3, fixture.Budget.Token), Is.EqualTo(new byte[] { 1, 2, 3 }));
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.BeforeDispose = async () => { disposing.TrySetResult(); await release.Task.WaitAsync(fixture.Budget.Token); };
        try
        {
            await client.CloseSessionAsync(fixture.Budget.Token);
            await disposing.Task.WaitAsync(fixture.Budget.Token);
            Assert.That(transfer.OpenCount, Is.EqualTo(1));
            Assert.That(provider.Closed, Is.EqualTo(1));
            await client.OpenSessionAsync(fixture.Budget.Token);
            var calls = probe.Requests.OfType<CallRequest>().Count();
            var oldRead = await Assert.ThrowsAsync<UaException>(async () => await original.ReadAsync(3, fixture.Budget.Token));
            Assert.That(oldRead!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
            var cleanup = await Assert.ThrowsAsync<UaException>(async () => await original.DisposeAsync());
            Assert.That(cleanup!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
            Assert.That(probe.Requests.OfType<CallRequest>().Count(), Is.EqualTo(calls));
        }
        finally { release.TrySetResult(); provider.BeforeDispose = null; }
        while (transfer.OpenCount != 0) await Task.Delay(1, fixture.Budget.Token);
        Assert.That(transfer.OpenCount, Is.Zero);
        Assert.That(provider.Closed, Is.EqualTo(2));
        using var successor = new MemoryStream();
        await files.DownloadAsync(successor, 5, cancellationToken: fixture.Budget.Token);
        Assert.That(successor.ToArray(), Is.EqualTo(downloaded.ToArray()));
        Assert.That(provider.Reads, Is.EqualTo(3));
        Assert.That(transfer.OpenCount, Is.Zero);
    }

    /// <summary>业务值断言同时验证精确结果数量和逐项状态，HTTP成功不等于业务读取通过。</summary>
    internal static int Value(ReadResponse response)
    {
        Assert.That(response.Results, Has.Length.EqualTo(1));
        Assert.That(response.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return response.Results[0].Value!.Value.GetInt32();
    }
}
