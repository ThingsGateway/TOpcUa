using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过真实Foundation加密TCP验证标准用户方法、首次改密、账户撤销和审计密码清除。</summary>
public sealed class UserManagementTransportTests
{
    /// <summary>业务变量要求实际SecurityAdmin角色，不能仅凭成功认证读取。</summary>
    private static readonly UaNodeId Value = new("UserManagement.Value", 1);

    /// <summary>三种RSA策略执行完整四方法及首次改密流程，客户端公开准确成功细分状态。</summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256)]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep)]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss)]
    public async Task AllFourMethodsAndExplicitPasswordChangeRestrictionRoundTripOverEncryptedTcp(string policy)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)); using var fixture = new SecurityHandshakeFixture();
        await using var server = Server(fixture, policy: policy); server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("operator"));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = Client(fixture, "admin", policy: policy); await Open(admin, endpoint, timeout.Token);
        Assert.That(admin.SessionActivationStatus, Is.EqualTo(UaStatusCodes.Good)); var users = new UaUserManagementClient(admin);
        await users.AddUserAsync("operator", UserManagementTests.InitialPassword, UserConfigurationMask.MustChangePassword, "initial", timeout.Token);
        var configuration = await users.ReadAsync(timeout.Token); Assert.That(configuration.Users.Single(item => item.UserName == "operator").Description, Is.EqualTo("initial"));
        await using var restricted = Client(fixture, "operator", policy: policy); await Open(restricted, endpoint, timeout.Token);
        Assert.That(restricted.SessionActivationStatus, Is.EqualTo(UaStatusCodes.GoodPasswordChangeRequired));
        Assert.That((await Read(restricted, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var self = new UaUserManagementClient(restricted); Assert.That((await self.ReadPasswordPolicyAsync(timeout.Token)).MinimumLength, Is.EqualTo(8));
        await Failure(async () => await self.AddUserAsync("unauthorized", UserManagementTests.InitialPassword, default, null, timeout.Token), UaStatusCodes.BadUserAccessDenied);
        await Failure(async () => await self.ChangePasswordAsync("incorrect", UserManagementTests.NextPassword, timeout.Token), UaStatusCodes.BadIdentityTokenInvalid);
        await self.ChangePasswordAsync(UserManagementTests.InitialPassword, UserManagementTests.NextPassword, timeout.Token);
        Assert.That((await Read(restricted, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        await using var reactivated = Client(fixture, "operator", UserManagementTests.NextPassword, policy: policy); await Open(reactivated, endpoint, timeout.Token);
        Assert.That(reactivated.SessionActivationStatus, Is.EqualTo(UaStatusCodes.Good)); Assert.That((await Read(reactivated, timeout.Token)).Value!.Value.GetInt32(), Is.EqualTo(42));
        await users.ModifyUserAsync("operator", false, "ignored", false, (UserConfigurationMask)uint.MaxValue, true, "updated", timeout.Token);
        Assert.That((await users.ReadAsync(timeout.Token)).Users.Single(item => item.UserName == "operator").Description, Is.EqualTo("updated"));
        await Failure(async () => await users.RemoveUserAsync("admin", timeout.Token), UaStatusCodes.BadInvalidSelfReference);
        await users.RemoveUserAsync("operator", timeout.Token);
        Assert.That((await users.ReadAsync(timeout.Token)).Users.Select(item => item.UserName), Is.EqualTo(new[] { "admin" }));
        Assert.That((await Read(admin, timeout.Token)).Value!.Value.GetInt32(), Is.EqualTo(42));
        await admin.CloseSessionAsync(new() { DeleteSubscriptions = true }, timeout.Token);
        Assert.That(admin.SessionActivationStatus, Is.EqualTo(UaStatusCodes.BadSessionNotActivated));
    }

    /// <summary>删除及禁用都会关闭多个活动会话并回收保留订阅，同名重建或重新启用后旧会话不能复活。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task AccountRevocationClosesEverySessionAndDetachedSubscriptionWithoutAffectingTheSuccessor(bool disable)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)); using var fixture = new SecurityHandshakeFixture();
        await using var server = Server(fixture); var users = server.UserManagement!; users.AddUser("operator", UserManagementTests.InitialPassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("operator"));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = Client(fixture, "admin"); await Open(admin, endpoint, timeout.Token);
        await using var first = Client(fixture, "operator"); await Open(first, endpoint, timeout.Token); var firstToken = first.AuthenticationToken;
        await using var second = Client(fixture, "operator"); await Open(second, endpoint, timeout.Token); var secondToken = second.AuthenticationToken;
        await using var detached = Client(fixture, "operator"); await Open(detached, endpoint, timeout.Token);
        var firstSubscription = await Subscribe(first, timeout.Token); await Subscribe(second, timeout.Token); var detachedSubscription = await Subscribe(detached, timeout.Token);
        Assert.That((await Read(first, timeout.Token)).Value!.Value.GetInt32(), Is.EqualTo(42));
        await detached.CloseSessionAsync(new() { DeleteSubscriptions = false }, timeout.Token);
        Assert.That(server.ExistingSubscriptions!.CaptureSummary().Current, Is.EqualTo(3)); Assert.That(server.HasSession(firstToken), Is.True); Assert.That(server.HasSession(secondToken), Is.True);
        var remote = new UaUserManagementClient(admin);
        if (disable) await remote.ModifyUserAsync("operator", false, null, true, UserConfigurationMask.Disabled, false, null, timeout.Token);
        else await remote.RemoveUserAsync("operator", timeout.Token);
        Assert.That(server.HasSession(firstToken), Is.False); Assert.That(server.HasSession(secondToken), Is.False); Assert.That(server.ExistingSubscriptions.CaptureSummary().Current, Is.Zero);
        await Failure(async () => await Read(first, timeout.Token), UaStatusCodes.BadSessionClosed);
        await Failure(async () => await Read(second, timeout.Token), UaStatusCodes.BadSessionClosed);
        if (disable) await remote.ModifyUserAsync("operator", false, null, true, default, false, null, timeout.Token);
        else await remote.AddUserAsync("operator", UserManagementTests.InitialPassword, default, null, timeout.Token);
        await using var successor = Client(fixture, "operator"); await Open(successor, endpoint, timeout.Token);
        Assert.That((await Read(successor, timeout.Token)).Value!.Value.GetInt32(), Is.EqualTo(42));
        var transferred = await successor.TransferSubscriptionsAsync(new() { SubscriptionIds = new[] { firstSubscription, detachedSubscription } }, timeout.Token);
        Assert.That(transferred.Results!.Select(item => item.StatusCode), Is.EqualTo(new[] { UaStatusCodes.BadSubscriptionIdInvalid, UaStatusCodes.BadSubscriptionIdInvalid }));
        Assert.That((await Read(admin, timeout.Token)).Value!.Value.GetInt32(), Is.EqualTo(42));
    }

    /// <summary>真实无关会话持有业务锁时仍能撤销目标及其订阅，释放后无关会话继续正常读值。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task AccountRevocationDoesNotWaitForAnUnrelatedSessionGate(bool disable)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); using var fixture = new SecurityHandshakeFixture();
        await using var server = Server(fixture); var users = server.UserManagement!;
        users.AddUser("victim", UserManagementTests.InitialPassword); var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var unrelated = Client(fixture, "admin"); await Open(unrelated, endpoint, timeout.Token);
        await using var victim = Client(fixture, "victim"); await Open(victim, endpoint, timeout.Token);
        await Subscribe(victim, timeout.Token); var victimToken = victim.AuthenticationToken;
        var subscriptions = server.ExistingSubscriptions ?? throw new InvalidOperationException("The target subscription was not installed.");
        var session = server.FindSession(unrelated.AuthenticationToken);
        using var release = new ManualResetEventSlim(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = Task.Run(() =>
        {
            lock (session.Gate)
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("The unrelated session barrier was not released.");
            }
        }, timeout.Token);
        Task? revoking = null;
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            revoking = Task.Run(() =>
            {
                if (disable) users.ModifyUser("victim", false, null, true, UserConfigurationMask.Disabled, false, null);
                else users.RemoveUser("victim");
            }, timeout.Token);
            await revoking.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
            Assert.That(subscriptions.CaptureSummary().Current, Is.Zero);
            UserManagementTests.Failure(() => server.FindSession(victimToken), UaStatusCodes.BadSessionIdInvalid);
        }
        finally
        {
            release.Set(); await holder.WaitAsync(timeout.Token);
            if (revoking != null) await revoking.WaitAsync(timeout.Token);
        }
        Assert.That((await Read(unrelated, timeout.Token)).Value!.Value.GetInt32(), Is.EqualTo(42));
        Assert.That(UserManagementTests.Proof(users, "admin").Check(), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>管理和Users读取都要求加密，None及仅签名通道仍能读取公开密码策略且不会发生副作用。</summary>
    [TestCase(MessageSecurityMode.None)]
    [TestCase(MessageSecurityMode.Sign)]
    public async Task UnencryptedChannelsCannotReadUsersOrMutateAccountsAndRemainUsable(MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25)); using var fixture = new SecurityHandshakeFixture();
        await using var server = Server(fixture, mode); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = Client(fixture, mode == MessageSecurityMode.None ? null : "admin", mode: mode); await Open(client, endpoint, timeout.Token);
        var remote = new UaUserManagementClient(client);
        await Failure(async () => await remote.AddUserAsync("forbidden", UserManagementTests.InitialPassword, default, null, timeout.Token), UaStatusCodes.BadSecurityModeInsufficient);
        var read = await client.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = UaUserManagementIds.UsersInstanceId, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityModeInsufficient));
        Assert.That(server.UserManagement!.GetUsers().Single().UserName, Is.EqualTo("admin")); Assert.That((await remote.ReadPasswordPolicyAsync(timeout.Token)).MaximumLength, Is.EqualTo(256));
    }

    /// <summary>成功、参数缺失和额外参数错误均发布真实结果；所有密码位置和未知额外输入在审计事件中为空。</summary>
    [Test]
    public async Task MethodAuditPreservesActualStatusesAndNeverPublishesPasswordArguments()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); using var fixture = new SecurityHandshakeFixture();
        await using var server = Server(fixture, auditing: true); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = Client(fixture, "admin"); await Open(admin, endpoint, timeout.Token);
        var subscription = await Subscribe(admin, timeout.Token);
        var selected = new[] { Field("MethodId"), Field("InputArguments"), Field("StatusCodeId") };
        var monitored = await admin.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new() { QueueSize = 16, ClientHandle = 41, DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(new EventFilter {
                    SelectClauses = selected, WhereClause = new() { Elements = new[] { new ContentFilterElement { FilterOperator = FilterOperator.OfType,
                        FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new(UaBuiltInType.NodeId, UaNodeIds.AuditUpdateMethodEventType) }) } } } } }) } } }
        }, timeout.Token);
        Assert.That(monitored.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        await new UaUserManagementClient(admin).AddUserAsync("created", UserManagementTests.InitialPassword, default, null, timeout.Token);
        await new UaUserManagementClient(admin).ModifyUserAsync("created", true, UserManagementTests.NextPassword, false, default, true, "changed", timeout.Token);
        await new UaUserManagementClient(admin).ChangePasswordAsync(UserManagementTests.InitialPassword, UserManagementTests.NextPassword, timeout.Token);
        var malformed = await admin.CallAsync(new()
        {
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = UaUserManagementIds.InstanceId,
            MethodId = UaUserManagementIds.ChangePasswordInstanceId, InputArguments = new[] { UserManagementTests.S("secret-old"), UserManagementTests.S("secret-new"), UserManagementTests.S("secret-extra") } } }
        }, timeout.Token);
        Assert.That(malformed.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyArguments));
        var events = new List<EventFieldList>();
        while (events.Count < 4)
            foreach (var extension in (await admin.PublishAsync(new(), timeout.Token)).NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>())
                if (UaMessageEncoding.DecodeExtension(extension) is EventNotificationList notification) events.AddRange(notification.Events!);
        Assert.That(events, Has.Count.EqualTo(4));
        Assert.That(events.Select(item => item.EventFields![2].GetStatusCode()), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.BadTooManyArguments }));
        var arguments = events.Select(item => (UaVariant[])item.EventFields![1].Value!).ToArray();
        Assert.That(arguments[0][0].Value, Is.EqualTo("created")); Assert.That(arguments[0][1].Type, Is.EqualTo(UaBuiltInType.Null));
        Assert.That(arguments[1][2].Type, Is.EqualTo(UaBuiltInType.Null)); Assert.That(arguments[1][6].Value, Is.EqualTo("changed"));
        Assert.That(arguments[2].Select(item => item.Type), Is.All.EqualTo(UaBuiltInType.Null)); Assert.That(arguments[3].Select(item => item.Type), Is.All.EqualTo(UaBuiltInType.Null));
    }

    /// <summary>服务器不配置默认用户名验证器，账户目录显式初始化，管理员角色另行明确授予。</summary>
    private static UaServer Server(SecurityHandshakeFixture fixture, MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt,
        string policy = UaSecurityPolicies.Basic256Sha256, bool auditing = false)
    {
        var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock) { Security = mode == MessageSecurityMode.None ? null : fixture.ServerOptions(mode, policyUri: policy), Auditing = auditing };
        server.EnableUserManagement(UserManagementTests.Options()).AddUser("admin", UserManagementTests.InitialPassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        server.AddressSpace.AddNode(new(Value, NodeClass.Variable, new(1, "RestrictedValue"), default, UaNodeIds.Int32, new(UaVariant.FromInt32(42)),
            options: new() { RolePermissions = new[] { new RolePermissionType { RoleId = UaRoleIds.SecurityAdmin, Permissions = PermissionType.Browse | PermissionType.Read } } }));
        return server;
    }
    /// <summary>密码UTF8缓冲仅作为本例调用方拥有的输入，不进入配置或审计事件。</summary>
    private static UaClient Client(SecurityHandshakeFixture fixture, string? name, string password = UserManagementTests.InitialPassword,
        MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt, string policy = UaSecurityPolicies.Basic256Sha256)
        => new()
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = mode == MessageSecurityMode.None ? null : fixture.ClientOptions(mode, policy),
            UserIdentity = name == null ? null : new() { UserName = name, PasswordUtf8 = UaUserCredential.Utf8.GetBytes(password) }
        };
    /// <summary>每个判断建立在真实成功激活后，不以TCP连接代替会话认证。</summary>
    private static async Task Open(UaClient client, string endpoint, CancellationToken token) { await client.ConnectAsync(endpoint, token); await client.OpenSessionAsync(token); }
    /// <summary>只读取业务值逐项结果，坏状态不能借服务头成功隐藏。</summary>
    private static async Task<UaDataValue> Read(UaClient client, CancellationToken token) => (await client.ReadAsync(new()
    {
        NodesToRead = new[] {
        new ReadValueId { NodeId = Value, AttributeId = UaAttributeIds.Value } }
    }, token)).Results!.Single();
    /// <summary>订阅生命周期足以覆盖整例，脱离会话后仍占容量，必须由实际账户撤销回收。</summary>
    private static async Task<uint> Subscribe(UaClient client, CancellationToken token) => (await client.CreateSubscriptionAsync(new()
    {
        RequestedPublishingInterval = 20,
        RequestedLifetimeCount = 3000,
        RequestedMaxKeepAliveCount = 1,
        PublishingEnabled = true
    }, token)).SubscriptionId;
    /// <summary>状态检查拒绝任意网络异常或超时作为账户管理成功的证据。</summary>
    private static async Task Failure(Func<Task> operation, uint status) => Assert.That((await Assert.ThrowsAsync<UaException>(async () => await operation()))!.StatusCode, Is.EqualTo(status));
    /// <summary>审计字段以标准声明限定，普通同名数据不会被选为证明。</summary>
    private static SimpleAttributeOperand Field(string name) => new()
    {
        TypeDefinitionId = UaNodeIds.AuditUpdateMethodEventType,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = new[] { new UaQualifiedName(0, name) }
    };
}
