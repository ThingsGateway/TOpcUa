using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>正式HTTPS业务入口验证无会话的认证、授权、游标及预算生命周期，不创建或伪装Session。</summary>
public sealed class SessionlessServerTests
{
    /// <summary>角色和会话受限节点使用独立业务身份，标准身份只从源生成常量目录取得。</summary>
    private static readonly UaNodeId Role = new("SessionlessOperator", 1), Restricted = new("SessionRequired", 1),
        Root = new("SessionlessRoot", 1), Method = new("SessionlessMethod", 1);

    /// <summary>匿名无会话只能显式启用，原有Session可继续创建和使用；SessionRequired不能被匿名或已认证无会话身份绕过。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task AnonymousOptInPreservesSessionsAndEnforcesSessionRequired(bool enabled)
    {
        await using var fixture = new HttpsServerFixture();
        fixture.Server.AddressSpace.AddNode(new(Restricted, NodeClass.Variable, new(1, "Restricted"), default, UaNodeIds.Int32,
            new(UaVariant.FromInt32(31)), options: new() { AccessRestrictions = AccessRestrictionType.SessionRequired }));
        await fixture.StartAsync(new() { Sessionless = new() { AllowAnonymous = enabled } });
        var noSession = await fixture.ExchangeAsync(HttpsServerFixture.ReadValue());
        Assert.That(noSession.ResponseHeader.ServiceResult, Is.EqualTo(enabled ? UaStatusCodes.Good : UaStatusCodes.BadIdentityTokenInvalid));
        if (enabled)
        {
            Assert.That(Value((ReadResponse)noSession), Is.EqualTo(10));
            var denied = (ReadResponse)await fixture.ExchangeAsync(Read(Restricted));
            Assert.That(denied.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
            Assert.That(denied.Results!.Single().Value, Is.Null);
        }
        var session = await fixture.OpenAsync();
        Assert.That(Value((ReadResponse)await fixture.ExchangeAsync(Read(Restricted), session)), Is.EqualTo(31));
        await fixture.ExchangeAsync(new CloseSessionRequest(), session);
        Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), session)).ResponseHeader.ServiceResult,
            Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
    }

    /// <summary>访问令牌只在零命名空间String NodeId接受；未知Session、空提供者、拒绝和过期不会回退为匿名。</summary>
    [TestCase("valid", UaStatusCodes.Good)]
    [TestCase("invalid", UaStatusCodes.BadIdentityTokenRejected)]
    [TestCase("expired", UaStatusCodes.BadIdentityTokenInvalid)]
    [TestCase("namespace", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("guid", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("missing-provider", UaStatusCodes.BadIdentityTokenRejected)]
    [TestCase("provider-error", UaStatusCodes.BadIdentityTokenRejected)]
    [TestCase("oversize", UaStatusCodes.BadIdentityTokenRejected)]
    public async Task AccessTokensCannotFallBackToAnonymous(string scenario, uint expected)
    {
        var calls = 0;
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new()
        {
            Sessionless = new()
            {
                AllowAnonymous = true,
                ValidateAccessToken = scenario == "missing-provider" ? null : (token, _) =>
                {
                    calls++;
                    if (scenario == "provider-error") throw new InvalidOperationException("The identity backend is unavailable.");
                    return ValueTask.FromResult(token == "invalid" ? null : new UaSessionlessIdentity(UserTokenType.IssuedToken,
                        "operator", scenario == "expired" ? DateTimeOffset.UtcNow.AddMinutes(-1) : DateTimeOffset.UtcNow.AddMinutes(1)));
                }
            }
        });
        var credential = scenario switch
        {
            "namespace" => new UaNodeId("access", 1),
            "guid" => new UaNodeId(Guid.NewGuid()),
            "oversize" => new UaNodeId(new string('x', UaSessionlessOptions.MaximumAccessTokenLength + 1)),
            _ => new UaNodeId(scenario)
        };
        var response = await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), credential);
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(expected));
        if (expected == UaStatusCodes.Good) Assert.That(Value((ReadResponse)response), Is.EqualTo(10));
        Assert.That(calls, Is.EqualTo(scenario is "namespace" or "guid" or "oversize" or "missing-provider" ? 0 : 1));
        Assert.That(Value((ReadResponse)await fixture.ExchangeAsync(HttpsServerFixture.ReadValue())), Is.EqualTo(10));
    }

    /// <summary>认证后的无会话主体经过原角色规则；写入与方法暴露准确主体，SessionRequired仍拒绝。</summary>
    [Test]
    public async Task ProvenIdentityUsesExistingRolesAndMethodContextWithoutASession()
    {
        UaAuthenticatedUser? observed = null;
        await using var fixture = new HttpsServerFixture(new()
        {
            Authorization = new()
            {
                ResolveRoles = user =>
        {
            observed = user;
            return user.Subject == "operator" ? new[] { Role } : Array.Empty<UaNodeId>();
        }
            }
        });
        fixture.Server.AddressSpace.AddNode(new(Restricted, NodeClass.Variable, new(1, "Restricted"), default, UaNodeIds.Int32,
            new(UaVariant.FromInt32(31)), options: new() { AccessRestrictions = AccessRestrictionType.SessionRequired }));
        fixture.Server.AddressSpace.AddNode(new(Root, NodeClass.Object, new(1, "Root"), default));
        UaMethodContext? methodContext = null;
        fixture.Server.AddressSpace.AddMethod(Root, new(Method, NodeClass.Method, new(1, "Method"), default, method: new(null, null, (context, _) =>
        {
            methodContext = context;
            return ValueTask.FromResult(new CallMethodResult());
        }), options: new() { RolePermissions = new[] { new RolePermissionType { RoleId = Role, Permissions = PermissionType.Call } } }));
        await fixture.StartAsync(new() { Sessionless = new() { AllowAnonymous = true } });
        var proof = new UaHttpsRequestContext("peer-a", _ => ValueTask.FromResult<UaSessionlessIdentity?>(Identity()));
        var read = (ReadResponse)await ExchangeAsync(fixture, Read(Restricted), proof);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        var written = (WriteResponse)await ExchangeAsync(fixture, new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
            { NodeId = HttpsServerFixture.ValueId, AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(77)) } }
        }, proof);
        Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(Value((ReadResponse)await ExchangeAsync(fixture, HttpsServerFixture.ReadValue(), proof)), Is.EqualTo(77));
        var call = new CallRequest { MethodsToCall = new[] { new CallMethodRequest { ObjectId = Root, MethodId = Method } } };
        Assert.That(((CallResponse)await fixture.ExchangeAsync(call)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(methodContext, Is.Null);
        Assert.That(((CallResponse)await ExchangeAsync(fixture, call, proof)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(observed, Is.Not.Null);
        Assert.That(observed!.Value.Subject, Is.EqualTo("operator"));
        Assert.That(observed.Value.SessionToken.IsNull, Is.True);
        Assert.That(observed.Value.ApplicationUri, Is.Null);
        Assert.That(methodContext!.Value.User, Is.EqualTo(observed));
        Assert.That(methodContext.Value.SessionId.IsNull, Is.True);
    }

    /// <summary>上游与正文分别验证且必须属于同一主体；错误上游证明不能被正文有效凭据覆盖。</summary>
    [TestCase("match", UaStatusCodes.Good)]
    [TestCase("mismatch", UaStatusCodes.BadIdentityChangeNotSupported)]
    [TestCase("expired", UaStatusCodes.BadIdentityTokenInvalid)]
    [TestCase("error", UaStatusCodes.BadIdentityTokenRejected)]
    public async Task UpstreamAndAccessTokenProofsMustAgree(string scenario, uint expected)
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new()
        {
            Sessionless = new()
            {
                AllowAnonymous = true,
                ValidateAccessToken = (_, _) => ValueTask.FromResult<UaSessionlessIdentity?>(Identity())
            }
        });
        var context = new UaHttpsRequestContext("upstream-peer", _ =>
        {
            if (scenario == "error") throw new InvalidOperationException("The upstream authentication failed.");
            return ValueTask.FromResult<UaSessionlessIdentity?>(new(UserTokenType.IssuedToken,
                scenario == "mismatch" ? "other" : "operator",
                scenario == "expired" ? DateTimeOffset.UtcNow.AddMinutes(-1) : DateTimeOffset.UtcNow.AddMinutes(1)));
        });
        var response = await ExchangeAsync(fixture, HttpsServerFixture.ReadValue(), context, new("body-token"));
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(expected));
        if (expected == UaStatusCodes.Good) Assert.That(Value((ReadResponse)response), Is.EqualTo(10));
    }

    /// <summary>浏览无法保留跨请求页，旧Session续点也不能被无会话调用消费；完整浏览与路径转换仍正常。</summary>
    [Test]
    public async Task BrowseDoesNotAllocateOrStealSessionContinuationPoints()
    {
        await using var fixture = new HttpsServerFixture();
        fixture.Server.AddressSpace.AddNode(new(Root, NodeClass.Object, new(1, "Root"), default));
        fixture.Server.AddressSpace.AddReference(Root, UaNodeIds.HasComponent, HttpsServerFixture.ValueId);
        fixture.Server.AddressSpace.AddNode(new(Restricted, NodeClass.Variable, new(1, "Other"), default, UaNodeIds.Int32));
        fixture.Server.AddressSpace.AddReference(Root, UaNodeIds.HasComponent, Restricted);
        await fixture.StartAsync(new() { Sessionless = new() { AllowAnonymous = true } });
        var browse = new BrowseRequest
        {
            RequestedMaxReferencesPerNode = 1,
            NodesToBrowse = new[] { new BrowseDescription
            { NodeId = Root, BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = UaNodeIds.HasComponent, ResultMask = (uint)BrowseResultMask.All } }
        };
        var page = (BrowseResponse)await fixture.ExchangeAsync(browse);
        Assert.That(page.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadNoContinuationPoints));
        Assert.That(page.Results!.Single().ContinuationPoint, Is.Null.Or.Empty);
        var session = await fixture.OpenAsync();
        var saved = ((BrowseResponse)await fixture.ExchangeAsync(browse, session)).Results!.Single();
        Assert.That(saved.ContinuationPoint, Has.Length.EqualTo(16));
        var next = new BrowseNextRequest { ContinuationPoints = new[] { saved.ContinuationPoint! } };
        Assert.That(((BrowseNextResponse)await fixture.ExchangeAsync(next)).Results!.Single().StatusCode,
            Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        Assert.That(((BrowseNextResponse)await fixture.ExchangeAsync(next, session)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        browse.RequestedMaxReferencesPerNode = 0;
        var all = ((BrowseResponse)await fixture.ExchangeAsync(browse)).Results!.Single();
        Assert.That(all.References!.Select(item => item.NodeId.NodeId), Is.EquivalentTo(new[] { HttpsServerFixture.ValueId, Restricted }));
        var translated = (TranslateBrowsePathsToNodeIdsResponse)await fixture.ExchangeAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[] { new BrowsePath { StartingNode = Root, RelativePath = new() { Elements = new[] { new RelativePathElement
            { ReferenceTypeId = UaNodeIds.HasComponent, TargetName = new(1, "Value") } } } } }
        });
        Assert.That(translated.Results!.Single().Targets!.Single().TargetId.NodeId, Is.EqualTo(HttpsServerFixture.ValueId));
    }

    /// <summary>无会话可以执行历史更新和完整读取，分页需求精确拒绝并释放provider快照，随后会话读取不受影响。</summary>
    [Test]
    public async Task HistoryRunsWithTheProvenAuthorAndNeverRetainsAStatelessCursor()
    {
        using var store = new UaMemoryHistoryStore();
        await using var fixture = new HttpsServerFixture(new() { HistoryStore = store, HistoryOptions = new() { PageSize = 1, MaximumContinuationPoints = 1 } });
        fixture.Server.AddressSpace.AddNode(new(HistoryStoreTests.NodeId, NodeClass.Variable, new(1, "History"), default, UaNodeIds.Int32,
            HistoryStoreTests.Value(0, 0), options: new() { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite, Historizing = true }));
        await fixture.StartAsync(new() { Sessionless = new() { AllowAnonymous = true } });
        var updated = (HistoryUpdateResponse)await ExchangeAsync(fixture, new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[]
            { UaMessageEncoding.EncodeExtension(new UpdateDataDetails { NodeId = HistoryStoreTests.NodeId, PerformInsertReplace = PerformUpdateType.Insert,
                UpdateValues = new[] { HistoryStoreTests.Value(1, 11), HistoryStoreTests.Value(2, 22) } }) }
        },
            new("history-peer", _ => ValueTask.FromResult<UaSessionlessIdentity?>(Identity())));
        Assert.That(updated.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var request = new HistoryReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            HistoryReadDetails = UaMessageEncoding.EncodeExtension(HistoryStoreTests.Range(0, 3)),
            NodesToRead = new[] { new HistoryReadValueId { NodeId = HistoryStoreTests.NodeId } }
        };
        var refused = ((HistoryReadResponse)await fixture.ExchangeAsync(request)).Results!.Single();
        Assert.That(refused.StatusCode, Is.EqualTo(UaStatusCodes.BadNoContinuationPoints));
        Assert.That(refused.ContinuationPoint, Is.Null.Or.Empty);
        var replaced = (HistoryUpdateResponse)await ExchangeAsync(fixture, new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[]
            { UaMessageEncoding.EncodeExtension(new UpdateDataDetails { NodeId = HistoryStoreTests.NodeId, PerformInsertReplace = PerformUpdateType.Replace,
                UpdateValues = new[] { HistoryStoreTests.Value(1, 111) } }) }
        },
            new("history-peer", _ => ValueTask.FromResult<UaSessionlessIdentity?>(Identity())));
        Assert.That(replaced.Results!.Single().OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        request.HistoryReadDetails = UaMessageEncoding.EncodeExtension(HistoryStoreTests.Range(0, 3, modified: true));
        var one = ((HistoryReadResponse)await fixture.ExchangeAsync(request)).Results!.Single();
        Assert.That(one.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var modified = (HistoryModifiedData)UaMessageEncoding.DecodeExtension(one.HistoryData)!;
        Assert.That(modified.DataValues!.Single().Value!.Value.GetInt32(), Is.EqualTo(11));
        Assert.That(modified.ModificationInfos!.Single().UserName, Is.EqualTo("operator"));
        var session = await fixture.OpenAsync();
        request.HistoryReadDetails = UaMessageEncoding.EncodeExtension(HistoryStoreTests.Range(0, 3));
        var retained = ((HistoryReadResponse)await fixture.ExchangeAsync(request, session)).Results!.Single();
        Assert.That(retained.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(retained.ContinuationPoint, Has.Length.EqualTo(16));
    }

    /// <summary>同地址及全局预算同时包围认证回调，拒绝不执行提供者；完成后准确释放，地址改变不能突破全局容量。</summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task IdentityValidationIsBoundedByGlobalAndPeerBudgets(bool samePeer)
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new()
        {
            Sessionless = new()
            {
                MaximumPendingRequests = samePeer ? 2 : 1,
                MaximumPendingRequestsPerPeer = 1
            }
        });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var pending = ExchangeAsync(fixture, HttpsServerFixture.ReadValue(), new("peer-a", async token =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return Identity();
        }));
        try
        {
            await entered.Task.WaitAsync(fixture.Budget.Token);
            var refused = await ExchangeAsync(fixture, HttpsServerFixture.ReadValue(), new(samePeer ? "peer-a" : "peer-b", _ =>
            { Interlocked.Increment(ref calls); return ValueTask.FromResult<UaSessionlessIdentity?>(Identity()); }));
            Assert.That(refused.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadServerTooBusy));
            Assert.That(calls, Is.EqualTo(1));
            if (samePeer)
            {
                var other = await ExchangeAsync(fixture, HttpsServerFixture.ReadValue(), new("peer-b", _ => ValueTask.FromResult<UaSessionlessIdentity?>(Identity())));
                Assert.That(Value((ReadResponse)other), Is.EqualTo(10));
            }
        }
        finally { release.TrySetResult(); }
        Assert.That(Value((ReadResponse)await pending), Is.EqualTo(10));
        var recovered = await ExchangeAsync(fixture, HttpsServerFixture.ReadValue(), new("peer-a", _ => ValueTask.FromResult<UaSessionlessIdentity?>(Identity())));
        Assert.That(Value((ReadResponse)recovered), Is.EqualTo(10));
    }

    /// <summary>无会话不能建立订阅、注册会话资源或调用Cancel；同一入口原Session仍能正常创建订阅。</summary>
    [Test]
    public async Task SessionServicesCannotUseStatelessAuthentication()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new() { Sessionless = new() { AllowAnonymous = true } });
        foreach (var request in new IUaServiceRequest[] { new CreateSubscriptionRequest(), new RegisterNodesRequest
            { NodesToRegister = new[] { HttpsServerFixture.ValueId } }, new CancelRequest() })
            Assert.That((await fixture.ExchangeAsync(request)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadServiceUnsupported));
        var session = await fixture.OpenAsync();
        var subscription = (CreateSubscriptionResponse)await fixture.ExchangeAsync(new CreateSubscriptionRequest
        { RequestedPublishingInterval = 100, RequestedLifetimeCount = 30, RequestedMaxKeepAliveCount = 10 }, session);
        Assert.That(subscription.SubscriptionId, Is.GreaterThan(0));
        Assert.That(subscription.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>发送失败必须归还无会话预算，后继请求验证真实业务而非仅检查内部计数。</summary>
    [Test]
    public async Task FailedResponseReleasesTheOriginalRequestBudget()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new() { Sessionless = new() { AllowAnonymous = true, MaximumPendingRequests = 1, MaximumPendingRequestsPerPeer = 1 } });
        var request = HttpsServerFixture.ReadValue();
        var bytes = UaMessageEncoding.EncodeMessage(request);
        using var input = new MemoryStream(bytes);
        await Assert.ThrowsAsync<IOException>(async () => await fixture.Transport.ProcessAsync(input, bytes.Length, null,
            (_, _) => throw new IOException("The response connection failed."), fixture.Budget.Token));
        Assert.That(Value((ReadResponse)await fixture.ExchangeAsync(HttpsServerFixture.ReadValue())), Is.EqualTo(10));
    }

    /// <summary>认证失败必须释放原地址预算，拒绝、异常及过期均不能阻塞后继的真实成功业务。</summary>
    [TestCase("reject")]
    [TestCase("error")]
    [TestCase("expired")]
    public async Task FailedIdentityValidationReleasesBothBudgets(string failure)
    {
        await using var fixture = new HttpsServerFixture();
        var failing = true;
        await fixture.StartAsync(new()
        {
            Sessionless = new()
            {
                MaximumPendingRequests = 1,
                MaximumPendingRequestsPerPeer = 1,
                ValidateAccessToken = (_, _) =>
                {
                    if (failing && failure == "error") throw new InvalidOperationException("The identity provider failed.");
                    return ValueTask.FromResult(failing && failure == "reject" ? null : new UaSessionlessIdentity(UserTokenType.IssuedToken,
                        "operator", failing ? DateTimeOffset.UtcNow.AddMinutes(-1) : DateTimeOffset.UtcNow.AddMinutes(1)));
                }
            }
        });
        var rejected = await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), new("credential"));
        Assert.That(rejected.ResponseHeader.ServiceResult, Is.EqualTo(failure == "expired"
            ? UaStatusCodes.BadIdentityTokenInvalid : UaStatusCodes.BadIdentityTokenRejected));
        failing = false;
        Assert.That(Value((ReadResponse)await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), new("credential"))), Is.EqualTo(10));
    }

    /// <summary>无会话入口仍验证实际TLS叶及其信任，不能因匿名或访问令牌模式省略显式mTLS的应用约束。</summary>
    [TestCase(MessageSecurityMode.Sign, "valid")]
    [TestCase(MessageSecurityMode.Sign, "missing")]
    [TestCase(MessageSecurityMode.Sign, "untrusted")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, "valid")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, "missing")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, "untrusted")]
    public async Task MutualTlsStillRequiresItsTrustedApplicationLeaf(MessageSecurityMode mode, string certificate)
    {
        using var pki = new SecurityHandshakeFixture();
        using var other = new CertificateFixture();
        await using var fixture = new HttpsServerFixture(new(SecurityHandshakeFixture.ServerUri, pki.Clock)
        {
            Security = new()
            {
                ApplicationCertificate = pki.ServerCertificate,
                SecurityMode = mode,
                CertificateValidator = new(new()
                {
                    TrustedCertificates = new[] { pki.Certificates.Root },
                    IssuerCertificates = new[] { pki.Certificates.Issuer, other.Issuer, other.Root },
                    CheckRevocation = false,
                    TimeProvider = pki.Clock
                })
            }
        })
        { TlsClientCertificate = certificate switch { "valid" => pki.ClientCertificate, "untrusted" => other.Application, _ => null } };
        await fixture.StartAsync(new() { RequireClientCertificate = true, Sessionless = new() { AllowAnonymous = true } }, HttpsEnhancedFixture.Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsTransport(HttpsEnhancedFixture.Endpoint, http,
            new() { SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256 });
        if (certificate == "valid") Assert.That(Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(certificate == "missing" ? UaStatusCodes.BadSecurityChecksFailed : UaStatusCodes.BadCertificateUntrusted));
        }
    }

    /// <summary>关闭入口会取消仍在认证的提供者并等待原请求真正退出，不留下身份回调或不可归还的预算。</summary>
    [Test]
    public async Task TransportStopCancelsAndDrainsIdentityValidation()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new() { Sessionless = new() { MaximumPendingRequests = 1 } });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = ExchangeAsync(fixture, HttpsServerFixture.ReadValue(), new("stopping-peer", async token =>
        {
            entered.TrySetResult();
            try { await blocked.Task.WaitAsync(token); return Identity(); }
            finally { exited.TrySetResult(); }
        }));
        await entered.Task.WaitAsync(fixture.Budget.Token);
        await fixture.Transport.DisposeAsync();
        Assert.That(exited.Task.IsCompleted, Is.True);
        var error = await Assert.ThrowsAsync<UaException>(async () => await pending);
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadConnectionClosed));
        var stopped = await Assert.ThrowsAsync<UaException>(async () => await fixture.ExchangeAsync(HttpsServerFixture.ReadValue()));
        Assert.That(stopped!.StatusCode, Is.EqualTo(UaStatusCodes.BadConnectionClosed));
    }

    /// <summary>完整业务完成时再次检查准确到期边界，凭据不能因异步方法已经开始而延长有效期。</summary>
    [Test]
    public async Task CredentialsExpiringInsideAnAsyncMethodCannotDeliverAResult()
    {
        var clock = new HandshakeClock();
        await using var fixture = new HttpsServerFixture(new(timeProvider: clock));
        fixture.Server.AddressSpace.AddNode(new(Root, NodeClass.Object, new(1, "Root"), default));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Server.AddressSpace.AddMethod(Root, new(Method, NodeClass.Method, new(1, "Method"), default, method: new(null, null, async (_, token) =>
        { entered.TrySetResult(); await release.Task.WaitAsync(token); return new CallMethodResult(); })));
        await fixture.StartAsync(new() { Sessionless = new() });
        var expires = clock.GetUtcNow().AddMinutes(1);
        var pending = ExchangeAsync(fixture, new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest
            { ObjectId = Root, MethodId = Method } }
        }, new("expiry-peer", _ => ValueTask.FromResult<UaSessionlessIdentity?>(
                new(UserTokenType.IssuedToken, "operator", expires))));
        try { await entered.Task.WaitAsync(fixture.Budget.Token); clock.Advance(TimeSpan.FromMinutes(1)); }
        finally { release.TrySetResult(); }
        var response = await pending;
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
    }

    /// <summary>固定有效主体用于证明授权行为；不同测试不共享凭据或过期状态。</summary>
    private static UaSessionlessIdentity Identity() => new(UserTokenType.IssuedToken, "operator", DateTimeOffset.UtcNow.AddMinutes(1));

    /// <summary>业务读请求使用生成属性常量，不提前读取被测节点状态。</summary>
    private static ReadRequest Read(UaNodeId id) => new() { NodesToRead = new[] { new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value } } };

    /// <summary>成功读回核对唯一结果和品质，拒绝响应不能被当作默认整数成功。</summary>
    private static int Value(ReadResponse response)
    {
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return response.Results!.Single().Value!.Value.GetInt32();
    }

    /// <summary>可信宿主上下文走正式Binary编解码和请求生命周期，不改写产品内部认证或预算状态。</summary>
    private static async Task<IUaServiceResponse> ExchangeAsync(HttpsServerFixture fixture, IUaServiceRequest request,
        UaHttpsRequestContext context, UaNodeId credential = default)
    {
        request.RequestHeader ??= new();
        request.RequestHeader.AuthenticationToken = credential;
        var bytes = UaMessageEncoding.EncodeMessage(request);
        using var input = new MemoryStream(bytes);
        byte[]? result = null;
        await fixture.Transport.ProcessAsync(input, bytes.Length, null,
            (body, _) => { result = body.ToArray(); return ValueTask.CompletedTask; }, ReadOnlyMemory<byte>.Empty,
            fixture.Budget.Token, requestContext: context);
        return HttpsServerFixture.Decode(result!);
    }
}
