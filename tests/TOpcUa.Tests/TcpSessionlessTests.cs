using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过真实加密TCP验证Part4无会话入口的认证、并发隔离、有限容量及原Session共存。</summary>
public sealed class TcpSessionlessTests
{
    /// <summary>显式匿名无需CreateSession；None端点也必须由宿主明确开启，不能自动取得业务会话。</summary>
    [TestCase(MessageSecurityMode.None)]
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task ExplicitAnonymousUsesTheRealChannelWithoutCreatingASession(MessageSecurityMode mode)
    {
        await using var fixture = new TcpSessionlessFixture(new() { AllowAnonymous = true }, mode);
        await fixture.StartAsync(); var client = await fixture.ConnectAsync();
        Assert.That(TcpSessionlessFixture.Value(await client.CreateSessionlessTransport().ReadAsync(TcpSessionlessFixture.Read(), fixture.Token)),
            Is.EqualTo(TcpSessionlessFixture.InitialValue));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        var summary = await client.CreateSessionlessTransport().ReadAsync(TcpSessionlessFixture.Read(UaNodeIds.ServerDiagnosticsSummary), fixture.Token);
        var value = (ServerDiagnosticsSummaryDataType)UaMessageEncoding.DecodeExtension((UaExtensionObject)summary.Results!.Single().Value!.Value.Value!)!;
        Assert.That(value.CurrentSessionCount, Is.Zero); Assert.That(value.CumulatedSessionCount, Is.Zero);
    }

    /// <summary>默认未启用以及只启用凭据入口都不能暗中降级为匿名，失败后仍可创建正常Session。</summary>
    [TestCase(false, UaStatusCodes.BadSessionIdInvalid)]
    [TestCase(true, UaStatusCodes.BadIdentityTokenInvalid)]
    public async Task AnonymousNeedsAnExplicitOptInAndDoesNotBreakNormalSessions(bool enabled, uint status)
    {
        await using var fixture = new TcpSessionlessFixture(enabled ? new() : null);
        await fixture.StartAsync(); var client = await fixture.ConnectAsync();
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.CreateSessionlessTransport().ReadAsync(TcpSessionlessFixture.Read(), fixture.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(status));
        await client.OpenSessionAsync(fixture.Token);
        Assert.That(TcpSessionlessFixture.Value(await client.ReadAsync(TcpSessionlessFixture.Read(), fixture.Token)), Is.EqualTo(TcpSessionlessFixture.InitialValue));
    }

    /// <summary>非空访问令牌在实际未加密通道上于认证后端之前拒绝，客户端也不能输出明文令牌。</summary>
    [TestCase(MessageSecurityMode.None)]
    [TestCase(MessageSecurityMode.Sign)]
    public async Task AccessTokensRequireEncryptionBeforeIdentityValidation(MessageSecurityMode mode)
    {
        var calls = 0;
        await using var fixture = new TcpSessionlessFixture(new()
        {
            AllowAnonymous = true,
            ValidateAccessToken = (_, _) =>
            { Interlocked.Increment(ref calls); return ValueTask.FromResult<UaSessionlessIdentity?>(null); }
        }, mode);
        await fixture.StartAsync(); var client = await fixture.ConnectAsync();
        var local = Assert.Throws<UaException>(() => client.CreateSessionlessTransport(new("secret")));
        Assert.That(local!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityModeInsufficient));
        var remote = await Assert.ThrowsAsync<UaException>(async () => await TcpSessionlessFixture.Wire(client, new("secret")).ReadAsync(TcpSessionlessFixture.Read(), fixture.Token));
        Assert.That(remote!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityModeInsufficient)); Assert.That(calls, Is.Zero);
        Assert.That(TcpSessionlessFixture.Value(await client.CreateSessionlessTransport().ReadAsync(TcpSessionlessFixture.Read(), fixture.Token)), Is.EqualTo(TcpSessionlessFixture.InitialValue));
    }

    /// <summary>三项已支持RSA策略均使用源生成读写和真实续期，固定令牌传输不因通道Token轮换失效。</summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256)]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep)]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss)]
    public async Task EncryptedTokensReadWriteAndSurviveSecureChannelRenewal(string policy)
    {
        await using var fixture = new TcpSessionlessFixture(new()
        {
            ValidateAccessToken = (value, _) => ValueTask.FromResult<UaSessionlessIdentity?>(
            new(UserTokenType.IssuedToken, value, CertificateFixture.Now.AddHours(1)))
        }, policy: policy);
        await fixture.StartAsync(); var client = await fixture.ConnectAsync(); var transport = client.CreateSessionlessTransport(new("operator"));
        var write = await transport.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue { NodeId = TcpSessionlessFixture.ValueId,
            AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(73)) } }
        }, fixture.Token);
        Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        await client.RenewSecureChannelAsync(fixture.Token);
        Assert.That(TcpSessionlessFixture.Value(await transport.ReadAsync(TcpSessionlessFixture.Read(), fixture.Token)), Is.EqualTo(73));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
    }

    /// <summary>未知Session形状绝不进入令牌后端；拒绝、异常、超长和过期在释放双层容量后允许真实后继业务。</summary>
    [TestCase("namespace", UaStatusCodes.BadSessionIdInvalid, 0)]
    [TestCase("numeric", UaStatusCodes.BadSessionIdInvalid, 0)]
    [TestCase("guid", UaStatusCodes.BadSessionIdInvalid, 0)]
    [TestCase("opaque", UaStatusCodes.BadSessionIdInvalid, 0)]
    [TestCase("oversize", UaStatusCodes.BadIdentityTokenRejected, 0)]
    [TestCase("reject", UaStatusCodes.BadIdentityTokenRejected, 1)]
    [TestCase("provider-error", UaStatusCodes.BadIdentityTokenRejected, 1)]
    [TestCase("expired", UaStatusCodes.BadIdentityTokenInvalid, 1)]
    public async Task InvalidCredentialsNeverDowngradeAndLeaveCapacityForASuccessor(string scenario, uint expected, int expectedCalls)
    {
        var calls = 0;
        await using var fixture = new TcpSessionlessFixture(new()
        {
            AllowAnonymous = true,
            MaximumPendingRequests = 1,
            MaximumPendingRequestsPerChannel = 1,
            ValidateAccessToken = (value, _) =>
            {
                Interlocked.Increment(ref calls);
                if (value == "provider-error") throw new InvalidOperationException("The identity provider is unavailable.");
                return ValueTask.FromResult(value == "reject" ? null : new UaSessionlessIdentity(UserTokenType.IssuedToken, "operator",
                    value == "expired" ? CertificateFixture.Now : CertificateFixture.Now.AddMinutes(1)));
            }
        });
        await fixture.StartAsync(); var client = await fixture.ConnectAsync();
        var credential = scenario switch
        {
            "namespace" => new UaNodeId("credential", 1),
            "numeric" => UaNodeIds.Server,
            "guid" => new UaNodeId(Guid.NewGuid()),
            "opaque" => new UaNodeId(new byte[] { 1, 2, 3 }),
            "oversize" => new UaNodeId(new string('x', UaSessionlessOptions.MaximumAccessTokenLength + 1)),
            _ => new UaNodeId(scenario)
        };
        var error = await Assert.ThrowsAsync<UaException>(async () => await TcpSessionlessFixture.Wire(client, credential).ReadAsync(TcpSessionlessFixture.Read(), fixture.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(expected)); Assert.That(calls, Is.EqualTo(expectedCalls));
        Assert.That(TcpSessionlessFixture.Value(await client.CreateSessionlessTransport(new("valid")).ReadAsync(TcpSessionlessFixture.Read(), fixture.Token)),
            Is.EqualTo(TcpSessionlessFixture.InitialValue));
        Assert.That(calls, Is.EqualTo(expectedCalls + 1));
    }

    /// <summary>普通Session及两个令牌主体在同通道真实交错，方法上下文和动态角色不能借用另一个请求的身份。</summary>
    [Test]
    public async Task ConcurrentUsersAndANormalSessionKeepIndependentAuthorization()
    {
        var enteredA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new TcpSessionlessFixture(new()
        {
            ValidateAccessToken = (value, _) => ValueTask.FromResult<UaSessionlessIdentity?>(
            new(UserTokenType.IssuedToken, value, CertificateFixture.Now.AddMinutes(1)))
        }, authorization: new()
        {
            ResolveRoles = user =>
                user.Subject is "alice" or "bob" ? new[] { TcpSessionlessFixture.RoleId } : Array.Empty<UaNodeId>()
        });
        fixture.Server.AddressSpace.AddMethod(TcpSessionlessFixture.RootId, new(TcpSessionlessFixture.MethodId, NodeClass.Method, new(1, "Identity"), default,
            method: new(null, new[] { new Argument { Name = "Subject", DataType = UaNodeIds.String, ValueRank = UaValueRanks.Scalar } }, async (context, token) =>
            {
                var user = context.User!.Value; var original = user.Subject;
                if (original == "alice") enteredA.TrySetResult();
                else if (original == "bob") enteredB.TrySetResult();
                else return new CallMethodResult { StatusCode = UaStatusCodes.BadUserAccessDenied };
                await release.Task.WaitAsync(token);
                Assert.That(context.User.Value.Subject, Is.EqualTo(original)); Assert.That(context.SessionId.IsNull, Is.True);
                Assert.That(context.User.Value.SessionToken.IsNull, Is.True); Assert.That(context.User.Value.ApplicationUri, Is.Null);
                return new CallMethodResult { OutputArguments = new[] { new UaVariant(UaBuiltInType.String, original) } };
            }), options: new() { RolePermissions = new[] { new RolePermissionType { RoleId = TcpSessionlessFixture.RoleId, Permissions = PermissionType.Call } } }),
            outputArgumentsId: new("Sessionless.Method.Output", 1));
        var restricted = new UaNodeId("Sessionless.SessionRequired", 1);
        fixture.Server.AddressSpace.AddNode(new(restricted, NodeClass.Variable, new(1, "SessionRequired"), default, UaNodeIds.Int32,
            new(UaVariant.FromInt32(9)), options: new() { AccessRestrictions = AccessRestrictionType.SessionRequired }));
        await fixture.StartAsync(); var client = await fixture.ConnectAsync(); await client.OpenSessionAsync(fixture.Token); var sessionToken = client.AuthenticationToken;
        var alice = client.CreateSessionlessTransport(new("alice")); var bob = client.CreateSessionlessTransport(new("bob"));
        var first = alice.CallAsync(TcpSessionlessFixture.Call(), fixture.Token).AsTask();
        var second = bob.CallAsync(TcpSessionlessFixture.Call(), fixture.Token).AsTask();
        try
        {
            await Task.WhenAll(enteredA.Task, enteredB.Task).WaitAsync(fixture.Token);
            Assert.That(TcpSessionlessFixture.Value(await client.ReadAsync(TcpSessionlessFixture.Read(restricted), fixture.Token)), Is.EqualTo(9));
            var denied = await alice.ReadAsync(TcpSessionlessFixture.Read(restricted), fixture.Token);
            Assert.That(denied.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
            Assert.That((await client.CallAsync(TcpSessionlessFixture.Call(), fixture.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        }
        finally { release.TrySetResult(); }
        Assert.That((await first).Results!.Single().OutputArguments!.Single().Value, Is.EqualTo("alice"));
        Assert.That((await second).Results!.Single().OutputArguments!.Single().Value, Is.EqualTo("bob"));
        Assert.That(client.AuthenticationToken, Is.EqualTo(sessionToken));
        Assert.That(TcpSessionlessFixture.Value(await client.ReadAsync(TcpSessionlessFixture.Read(), fixture.Token)), Is.EqualTo(TcpSessionlessFixture.InitialValue));
    }

    /// <summary>异步业务等待期间撤回角色会丢弃迟到结果，恢复角色后新请求仍可成功而不复用旧授权缓存。</summary>
    [Test]
    public async Task AsyncMethodRechecksTheOriginalUsersCurrentRoles()
    {
        var permitted = true; var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new TcpSessionlessFixture(new()
        {
            ValidateAccessToken = (_, _) => ValueTask.FromResult<UaSessionlessIdentity?>(
            new(UserTokenType.IssuedToken, "operator", CertificateFixture.Now.AddMinutes(1)))
        }, authorization: new()
        {
            ResolveRoles = _ => Volatile.Read(ref permitted) ? new[] { TcpSessionlessFixture.RoleId } : Array.Empty<UaNodeId>()
        });
        fixture.Server.AddressSpace.AddMethod(TcpSessionlessFixture.RootId, new(TcpSessionlessFixture.MethodId, NodeClass.Method, new(1, "Wait"), default,
            method: new(null, null, async (_, token) => { entered.TrySetResult(); await release.Task.WaitAsync(token); return new(); }),
            options: new() { RolePermissions = new[] { new RolePermissionType { RoleId = TcpSessionlessFixture.RoleId, Permissions = PermissionType.Call } } }));
        await fixture.StartAsync(); var client = await fixture.ConnectAsync(); var transport = client.CreateSessionlessTransport(new("operator"));
        var pending = transport.CallAsync(TcpSessionlessFixture.Call(), fixture.Token).AsTask();
        try { await entered.Task.WaitAsync(fixture.Token); Volatile.Write(ref permitted, false); }
        finally { release.TrySetResult(); }
        Assert.That((await pending).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Volatile.Write(ref permitted, true);
        Assert.That((await transport.CallAsync(TcpSessionlessFixture.Call(), fixture.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>到期采用精确闭区间拒绝，边界之前有效；真实时钟推进不依赖睡眠或系统改时。</summary>
    [TestCase(-1, false)]
    [TestCase(0, true)]
    [TestCase(1, true)]
    public async Task CredentialExpiryHasAnExactBoundary(int offsetTicks, bool expired)
    {
        var clock = new HandshakeClock(); var expires = clock.GetUtcNow().AddMinutes(1);
        await using var fixture = new TcpSessionlessFixture(new()
        {
            ValidateAccessToken = (_, _) => ValueTask.FromResult<UaSessionlessIdentity?>(
            new(UserTokenType.IssuedToken, "operator", expires))
        }, clock: clock);
        await fixture.StartAsync(); var client = await fixture.ConnectAsync(); clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromTicks(offsetTicks));
        var transport = client.CreateSessionlessTransport(new("operator"));
        if (expired)
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await transport.ReadAsync(TcpSessionlessFixture.Read(), fixture.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
        }
        else Assert.That(TcpSessionlessFixture.Value(await transport.ReadAsync(TcpSessionlessFixture.Read(), fixture.Token)), Is.EqualTo(TcpSessionlessFixture.InitialValue));
    }

    /// <summary>异步方法开始后凭据恰好到期也不能交付结果，拒绝不能退役同通道正常Session。</summary>
    [Test]
    public async Task ExpiryDuringAsyncBusinessRejectsTheResultAndPreservesTheSession()
    {
        var clock = new HandshakeClock(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var expires = clock.GetUtcNow().AddSeconds(1);
        await using var fixture = new TcpSessionlessFixture(new()
        {
            ValidateAccessToken = (_, _) => ValueTask.FromResult<UaSessionlessIdentity?>(
            new(UserTokenType.IssuedToken, "operator", expires))
        }, clock: clock);
        fixture.Server.AddressSpace.AddMethod(TcpSessionlessFixture.RootId, new(TcpSessionlessFixture.MethodId, NodeClass.Method, new(1, "Wait"), default,
            method: new(null, null, async (_, token) => { entered.TrySetResult(); await release.Task.WaitAsync(token); return new(); })));
        await fixture.StartAsync(); var client = await fixture.ConnectAsync(); await client.OpenSessionAsync(fixture.Token); var session = client.AuthenticationToken;
        var pending = client.CreateSessionlessTransport(new("operator")).CallAsync(TcpSessionlessFixture.Call(), fixture.Token).AsTask();
        try { await entered.Task.WaitAsync(fixture.Token); clock.Advance(TimeSpan.FromSeconds(1)); }
        finally { release.TrySetResult(); }
        var error = await Assert.ThrowsAsync<UaException>(async () => await pending);
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid)); Assert.That(client.AuthenticationToken, Is.EqualTo(session));
        Assert.That(TcpSessionlessFixture.Value(await client.ReadAsync(TcpSessionlessFixture.Read(), fixture.Token)), Is.EqualTo(TcpSessionlessFixture.InitialValue));
    }

    /// <summary>两层容量从认证前开始占用，超额不执行后端、不关闭通道、不错误归还其它请求的许可。</summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task AdmissionBoundsIdentityValidationAndReleasesOnlyAcquiredCapacity(bool sameChannel)
    {
        var calls = 0; var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new TcpSessionlessFixture(new()
        {
            MaximumPendingRequests = sameChannel ? 2 : 1,
            MaximumPendingRequestsPerChannel = 1,
            ValidateAccessToken = async (_, token) =>
            {
                Interlocked.Increment(ref calls); entered.TrySetResult(); await release.Task.WaitAsync(token);
                return new(UserTokenType.IssuedToken, "operator", CertificateFixture.Now.AddMinutes(1));
            }
        });
        await fixture.StartAsync(); var first = await fixture.ConnectAsync(); var second = sameChannel ? first : await fixture.ConnectAsync();
        var pending = first.CreateSessionlessTransport(new("operator")).ReadAsync(TcpSessionlessFixture.Read(), fixture.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(fixture.Token);
            var error = await Assert.ThrowsAsync<UaException>(async () => await second.CreateSessionlessTransport(new("operator")).ReadAsync(TcpSessionlessFixture.Read(), fixture.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadServerTooBusy)); Assert.That(calls, Is.EqualTo(1));
            Assert.That(second.Channel!.Online, Is.True);
        }
        finally { release.TrySetResult(); }
        Assert.That(TcpSessionlessFixture.Value(await pending), Is.EqualTo(TcpSessionlessFixture.InitialValue));
        Assert.That(TcpSessionlessFixture.Value(await second.CreateSessionlessTransport(new("operator")).ReadAsync(TcpSessionlessFixture.Read(), fixture.Token)), Is.EqualTo(TcpSessionlessFixture.InitialValue));
        Assert.That(calls, Is.EqualTo(2));
    }

    /// <summary>请求自身TimeoutHint取消仍在认证的提供者，完整退场后原通道预算可再次使用。</summary>
    [Test]
    public async Task AuthenticationDeadlineCancelsTheProviderAndReleasesCapacity()
    {
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new TcpSessionlessFixture(new()
        {
            MaximumPendingRequests = 1,
            MaximumPendingRequestsPerChannel = 1,
            ValidateAccessToken = async (value, token) =>
            {
                if (value == "blocked") try { await new TaskCompletionSource().Task.WaitAsync(token); }
                    finally { exited.TrySetResult(); }
                return new(UserTokenType.IssuedToken, "operator", CertificateFixture.Now.AddMinutes(1));
            }
        });
        await fixture.StartAsync(); var client = await fixture.ConnectAsync(); var request = TcpSessionlessFixture.Read(); request.RequestHeader = new() { TimeoutHint = 100 };
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.CreateSessionlessTransport(new("blocked")).ReadAsync(request, fixture.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadRequestCancelledByClient)); Assert.That(exited.Task.IsCompleted, Is.True);
        Assert.That(TcpSessionlessFixture.Value(await client.CreateSessionlessTransport(new("valid")).ReadAsync(TcpSessionlessFixture.Read(), fixture.Token)), Is.EqualTo(TcpSessionlessFixture.InitialValue));
    }

    /// <summary>停机先取消在途认证，再等待提供者的异步收尾，不能提早释放PKI或返回已停止。</summary>
    [Test]
    public async Task ServerStopCancelsAndTrulyDrainsTheIdentityProvider()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new TcpSessionlessFixture(new()
        {
            ValidateAccessToken = async (_, token) =>
        {
            entered.TrySetResult();
            try { await new TaskCompletionSource().Task.WaitAsync(token); return null; }
            finally { cancelled.TrySetResult(); await release.Task; exited.TrySetResult(); }
        }
        });
        await fixture.StartAsync(); var client = await fixture.ConnectAsync();
        var pending = client.CreateSessionlessTransport(new("operator")).ReadAsync(TcpSessionlessFixture.Read(), fixture.Token).AsTask();
        await entered.Task.WaitAsync(fixture.Token); var stopping = fixture.Server.DisposeAsync().AsTask();
        try { await cancelled.Task.WaitAsync(fixture.Token); Assert.That(stopping.IsCompleted, Is.False); Assert.That(exited.Task.IsCompleted, Is.False); }
        finally { release.TrySetResult(); }
        await stopping.WaitAsync(fixture.Token); Assert.That(exited.Task.IsCompleted, Is.True);
        Assert.That(await Assert.ThrowsAsync<UaException>(async () => await pending), Is.Not.Null);
    }

    /// <summary>本地无会话取消不能发送属于普通Session的Cancel，远端仍执行一次直到其原期限或业务正常退场。</summary>
    [Test]
    public async Task LocalCancellationDoesNotUseTheCoexistingSessionsRemoteCancel()
    {
        var calls = 0; var remoteCancelled = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new TcpSessionlessFixture(new() { AllowAnonymous = true });
        fixture.Server.AddressSpace.AddMethod(TcpSessionlessFixture.RootId, new(TcpSessionlessFixture.MethodId, NodeClass.Method, new(1, "Wait"), default,
            method: new(null, null, async (_, token) =>
            {
                Interlocked.Increment(ref calls); entered.TrySetResult();
                try { await release.Task.WaitAsync(token); return new(); }
                finally { remoteCancelled = token.IsCancellationRequested; exited.TrySetResult(); }
            })));
        await fixture.StartAsync(); var client = await fixture.ConnectAsync(); await client.OpenSessionAsync(fixture.Token); var session = client.AuthenticationToken;
        using var local = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
        var pending = client.CreateSessionlessTransport().CallAsync(TcpSessionlessFixture.Call(), local.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(fixture.Token); await local.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await pending);
            Assert.That(TcpSessionlessFixture.Value(await client.ReadAsync(TcpSessionlessFixture.Read(), fixture.Token)), Is.EqualTo(TcpSessionlessFixture.InitialValue));
            Assert.That(exited.Task.IsCompleted, Is.False);
        }
        finally { release.TrySetResult(); }
        await exited.Task.WaitAsync(fixture.Token); Assert.That(remoteCancelled, Is.False); Assert.That(calls, Is.EqualTo(1));
        Assert.That(client.AuthenticationToken, Is.EqualTo(session));
    }

    /// <summary>安全服务器的None发现通道不具备应用证明，即使显式允许无会话匿名也不能进入安全端点业务。</summary>
    [Test]
    public async Task AnonymousCannotDowngradeTheServersApplicationProofRequirement()
    {
        await using var fixture = new TcpSessionlessFixture(new() { AllowAnonymous = true }); await fixture.StartAsync();
        await using var unprotected = new UaClient(); await unprotected.ConnectAsync(fixture.Endpoint, fixture.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await unprotected.CreateSessionlessTransport().ReadAsync(TcpSessionlessFixture.Read(), fixture.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        var trusted = await fixture.ConnectAsync();
        Assert.That(TcpSessionlessFixture.Value(await trusted.CreateSessionlessTransport().ReadAsync(TcpSessionlessFixture.Read(), fixture.Token)), Is.EqualTo(TcpSessionlessFixture.InitialValue));
    }

    /// <summary>四种节点管理操作仍进入原地址空间并保留真实逐项状态，创建结果可以马上通过同一无会话入口使用。</summary>
    [Test]
    public async Task NodeManagementUsesTheSameAddressSpaceWithoutTemporarySessions()
    {
        await using var fixture = new TcpSessionlessFixture(new() { AllowAnonymous = true }); await fixture.StartAsync();
        var client = await fixture.ConnectAsync(); var transport = client.CreateSessionlessTransport(); var createdId = new UaNodeId("Sessionless.Created", 1);
        var created = await transport.AddNodesAsync(new()
        {
            NodesToAdd = new[] { NodeManagementTests.Node("Sessionless.Created", NodeClass.Variable,
            TcpSessionlessFixture.RootId, UaNodeIds.HasComponent, new VariableAttributes { SpecifiedAttributes = (uint)(NodeAttributesMask.Value | NodeAttributesMask.DataType
                | NodeAttributesMask.AccessLevel | NodeAttributesMask.ValueRank), Value = UaVariant.FromInt32(17), DataType = UaNodeIds.Int32,
                AccessLevel = (byte)AccessLevelType.CurrentRead, ValueRank = UaValueRanks.Scalar }) }
        }, fixture.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(created.Results!.Single().AddedNodeId, Is.EqualTo(createdId));
        Assert.That(TcpSessionlessFixture.Value(await transport.ReadAsync(TcpSessionlessFixture.Read(createdId), fixture.Token)), Is.EqualTo(17));
        var added = await transport.AddReferencesAsync(new()
        {
            ReferencesToAdd = new[] { new AddReferencesItem { SourceNodeId = UaNodeIds.ObjectsFolder,
            ReferenceTypeId = UaNodeIds.Organizes, IsForward = true, TargetNodeId = new(createdId), TargetNodeClass = NodeClass.Variable } }
        }, fixture.Token);
        Assert.That(added.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var removed = await transport.DeleteReferencesAsync(new()
        {
            ReferencesToDelete = new[] { new DeleteReferencesItem { SourceNodeId = UaNodeIds.ObjectsFolder,
            ReferenceTypeId = UaNodeIds.Organizes, IsForward = true, TargetNodeId = new(createdId), DeleteBidirectional = true } }
        }, fixture.Token);
        Assert.That(removed.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var deleted = await transport.DeleteNodesAsync(new() { NodesToDelete = new[] { new DeleteNodesItem { NodeId = createdId, DeleteTargetReferences = true } } }, fixture.Token);
        Assert.That(deleted.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That((await transport.ReadAsync(TcpSessionlessFixture.Read(createdId), fixture.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
    }

    /// <summary>浏览分页不能窃取同通道Session续点；无会话完整浏览和路径翻译仍成功。</summary>
    [Test]
    public async Task BrowseDoesNotBorrowOrReleaseTheCoexistingSessionsContinuationPoints()
    {
        await using var fixture = new TcpSessionlessFixture(new() { AllowAnonymous = true });
        var other = new UaNodeId("Sessionless.Other", 1);
        fixture.Server.AddressSpace.AddNode(new(other, NodeClass.Variable, new(1, "Other"), default, UaNodeIds.Int32, new(UaVariant.FromInt32(2))));
        fixture.Server.AddressSpace.AddReference(TcpSessionlessFixture.RootId, UaNodeIds.HasComponent, other);
        await fixture.StartAsync(); var client = await fixture.ConnectAsync(); await client.OpenSessionAsync(fixture.Token);
        var transport = client.CreateSessionlessTransport();
        var browse = new BrowseRequest
        {
            RequestedMaxReferencesPerNode = 1,
            NodesToBrowse = new[] { new BrowseDescription { NodeId = TcpSessionlessFixture.RootId,
            BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = UaNodeIds.HasComponent, ResultMask = (uint)BrowseResultMask.All } }
        };
        var retained = (await client.BrowseAsync(browse, fixture.Token)).Results!.Single(); Assert.That(retained.ContinuationPoint, Has.Length.EqualTo(16));
        var refused = (await transport.BrowseAsync(browse, fixture.Token)).Results!.Single();
        Assert.That(refused.StatusCode, Is.EqualTo(UaStatusCodes.BadNoContinuationPoints)); Assert.That(refused.ContinuationPoint, Is.Null.Or.Empty);
        foreach (var release in new[] { false, true })
        {
            var denied = await transport.BrowseNextAsync(new() { ReleaseContinuationPoints = release, ContinuationPoints = new[] { retained.ContinuationPoint! } }, fixture.Token);
            Assert.That(denied.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        }
        Assert.That((await client.BrowseNextAsync(new() { ContinuationPoints = new[] { retained.ContinuationPoint! } }, fixture.Token)).Results!.Single().References, Has.Length.EqualTo(1));
        browse.RequestedMaxReferencesPerNode = 0;
        Assert.That((await transport.BrowseAsync(browse, fixture.Token)).Results!.Single().References!.Select(item => item.NodeId.NodeId),
            Is.EquivalentTo(new[] { TcpSessionlessFixture.ValueId, other }));
        var translated = await transport.TranslateBrowsePathsToNodeIdsAsync(new()
        {
            BrowsePaths = new[] { new BrowsePath { StartingNode = TcpSessionlessFixture.RootId,
            RelativePath = new() { Elements = new[] { new RelativePathElement { ReferenceTypeId = UaNodeIds.HasComponent, TargetName = new(1, "Value") } } } } }
        }, fixture.Token);
        Assert.That(translated.Results!.Single().Targets!.Single().TargetId.NodeId, Is.EqualTo(TcpSessionlessFixture.ValueId));
    }

    /// <summary>历史更新使用原令牌作者；无会话不保留provider快照或借用Session的历史游标。</summary>
    [Test]
    public async Task HistoryKeepsTheProvenAuthorAndIndependentCursorOwnership()
    {
        using var store = new UaMemoryHistoryStore();
        await using var fixture = new TcpSessionlessFixture(new()
        {
            ValidateAccessToken = (value, _) => ValueTask.FromResult<UaSessionlessIdentity?>(
            new(UserTokenType.IssuedToken, value, CertificateFixture.Now.AddMinutes(1)))
        }, history: store, historyOptions: new() { PageSize = 1, MaximumContinuationPoints = 1 });
        fixture.Server.AddressSpace.AddNode(new(HistoryStoreTests.NodeId, NodeClass.Variable, new(1, "History"), default, UaNodeIds.Int32, HistoryStoreTests.Value(0, 0),
            options: new() { Historizing = true, AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite }));
        await fixture.StartAsync(); var client = await fixture.ConnectAsync(); await client.OpenSessionAsync(fixture.Token);
        var transport = client.CreateSessionlessTransport(new("historian"));
        var update = new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[] { UaMessageEncoding.EncodeExtension(new UpdateDataDetails { NodeId = HistoryStoreTests.NodeId,
            PerformInsertReplace = PerformUpdateType.Insert, UpdateValues = new[] { HistoryStoreTests.Value(1, 11), HistoryStoreTests.Value(2, 22) } }) }
        };
        Assert.That((await transport.HistoryUpdateAsync(update, fixture.Token)).Results!.Single().OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good }));
        var request = new HistoryReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            HistoryReadDetails = UaMessageEncoding.EncodeExtension(HistoryStoreTests.Range(0, 3)),
            NodesToRead = new[] { new HistoryReadValueId { NodeId = HistoryStoreTests.NodeId } }
        };
        var retained = (await client.HistoryReadAsync(request, fixture.Token)).Results!.Single(); Assert.That(retained.ContinuationPoint, Has.Length.EqualTo(16));
        var denied = (await transport.HistoryReadAsync(request, fixture.Token)).Results!.Single(); Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadNoContinuationPoints));
        request.NodesToRead[0].ContinuationPoint = retained.ContinuationPoint;
        Assert.That((await transport.HistoryReadAsync(request, fixture.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        Assert.That((await client.HistoryReadAsync(request, fixture.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        update.HistoryUpdateDetails = new[] { UaMessageEncoding.EncodeExtension(new UpdateDataDetails { NodeId = HistoryStoreTests.NodeId,
            PerformInsertReplace = PerformUpdateType.Replace, UpdateValues = new[] { HistoryStoreTests.Value(1, 111) } }) };
        Assert.That((await transport.HistoryUpdateAsync(update, fixture.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        request.NodesToRead[0].ContinuationPoint = null; request.HistoryReadDetails = UaMessageEncoding.EncodeExtension(HistoryStoreTests.Range(0, 3, modified: true));
        var modified = (await transport.HistoryReadAsync(request, fixture.Token)).Results!.Single(); Assert.That(modified.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var data = (HistoryModifiedData)UaMessageEncoding.DecodeExtension(modified.HistoryData)!;
        Assert.That(data.DataValues!.Single().Value!.Value.GetInt32(), Is.EqualTo(11)); Assert.That(data.ModificationInfos!.Single().UserName, Is.EqualTo("historian"));
    }

    /// <summary>依赖会话的服务在客户端及真实服务端都拒绝，不能因启用无会话入口创建悬空订阅。</summary>
    [Test]
    public async Task SessionServicesAreRejectedBeforeAuthenticationOrSideEffects()
    {
        var calls = 0;
        await using var fixture = new TcpSessionlessFixture(new()
        {
            AllowAnonymous = true,
            ValidateAccessToken = (_, _) =>
            { calls++; return ValueTask.FromResult<UaSessionlessIdentity?>(null); }
        });
        await fixture.StartAsync(); var client = await fixture.ConnectAsync(); var transport = client.CreateSessionlessTransport(new("operator"));
        var local = await Assert.ThrowsAsync<UaException>(async () => await transport.CreateSubscriptionAsync(new(), fixture.Token));
        Assert.That(local!.StatusCode, Is.EqualTo(UaStatusCodes.BadServiceUnsupported));
        var remote = await Assert.ThrowsAsync<UaException>(async () => await client.InvokeSessionlessAsync(new CreateSubscriptionRequest(), UaProtocolCodec.ReadCreateSubscriptionResponse,
            (IClientChannel)client.Channel!, new("operator"), fixture.Token));
        Assert.That(remote!.StatusCode, Is.EqualTo(UaStatusCodes.BadServiceUnsupported)); Assert.That(calls, Is.Zero);
        await client.OpenSessionAsync(fixture.Token);
        Assert.That((await client.CreateSubscriptionAsync(new() { RequestedPublishingInterval = 100, RequestedLifetimeCount = 30, RequestedMaxKeepAliveCount = 10 }, fixture.Token)).SubscriptionId, Is.Not.Zero);
    }

    /// <summary>捕获传输不能在所属通道关闭后沿用，非法NodeId也不能等到发包才被发现。</summary>
    [TestCase("namespace")]
    [TestCase("numeric")]
    [TestCase("guid")]
    [TestCase("opaque")]
    [TestCase("oversize")]
    public async Task ClientValidatesCredentialsAndKeepsTheOriginalChannelBinding(string scenario)
    {
        await using var fixture = new TcpSessionlessFixture(new() { AllowAnonymous = true }); await fixture.StartAsync(); var client = await fixture.ConnectAsync();
        var malformed = scenario switch
        {
            "namespace" => new UaNodeId("token", 1),
            "numeric" => UaNodeIds.Server,
            "guid" => new UaNodeId(Guid.NewGuid()),
            "opaque" => new UaNodeId(new byte[] { 1 }),
            _ => new UaNodeId(new string('x', UaSessionlessOptions.MaximumAccessTokenLength + 1))
        };
        Assert.Throws<ArgumentException>(() => client.CreateSessionlessTransport(malformed));
        var captured = client.CreateSessionlessTransport(); Assert.That(TcpSessionlessFixture.Value(await captured.ReadAsync(TcpSessionlessFixture.Read(), fixture.Token)), Is.EqualTo(TcpSessionlessFixture.InitialValue));
        await client.DisposeAsync();
        var error = await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(TcpSessionlessFixture.Read(), fixture.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
    }
}
