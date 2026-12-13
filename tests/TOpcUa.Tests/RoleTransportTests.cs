using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实Foundation TCP会话验证角色管理、标准签名、当前规则撤权、通道限制及真实审计事件。</summary>
public sealed class RoleTransportTests
{
    /// <summary>受限数值拥有稳定应用身份，删除角色后仍需保持正常的独立业务对象。</summary>
    private static readonly UaNodeId Value = new("role-transport-value", 1);

    /// <summary>八个源生成方法、两个布尔写属性和结构数组均经加密会话执行，失败后同一连接继续正常业务。</summary>
    [Test]
    public async Task AllEightMethodsAndFlagsRoundTripAndImmediatelyChangeExistingUserAccess()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); using var fixture = new SecurityHandshakeFixture();
        await using var server = Server(fixture); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = Client(fixture, "admin"); await Open(admin, endpoint, timeout.Token); var roles = new UaRoleClient(admin);
        await using var reader = Client(fixture, "reader"); await Open(reader, endpoint, timeout.Token);
        var role = await roles.AddRoleAsync("ProductionReader", server.ApplicationUri, timeout.Token);
        var node = new UaNode(Value, NodeClass.Variable, new(1, "Restricted"), new("Restricted"), UaNodeIds.Int32, new(UaVariant.FromInt32(42)), writable: true,
            options: new() { RolePermissions = new[] { new RolePermissionType { RoleId = role, Permissions = PermissionType.Read | PermissionType.Browse } } });
        server.AddressSpace.AddNode(node); Assert.That((await Read(reader, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var rule = RoleManagementTests.Rule("reader"); await roles.AddIdentityAsync(role, rule, timeout.Token);
        Assert.That((await Read(reader, timeout.Token)).Value!.Value.GetInt32(), Is.EqualTo(42));
        Assert.That((await roles.ReadAsync(role, timeout.Token)).Identities.Single().Criteria, Is.EqualTo("reader"));
        await Failure(async () => await roles.AddIdentityAsync(role, rule, timeout.Token), UaStatusCodes.BadAlreadyExists);
        await Failure(async () => await roles.AddRoleAsync("ProductionReader", null, timeout.Token), UaStatusCodes.BadAlreadyExists);
        await Failure(async () => await new UaRoleClient(reader).AddRoleAsync("Unauthorized", null, timeout.Token), UaStatusCodes.BadUserAccessDenied);
        await roles.AddApplicationAsync(role, SecurityHandshakeFixture.ClientUri, timeout.Token);
        Assert.That((await Read(reader, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        await roles.SetApplicationsExcludeAsync(role, false, timeout.Token);
        Assert.That((await Read(reader, timeout.Token)).Value!.Value.GetInt32(), Is.EqualTo(42));
        var endpointRule = new EndpointType { SecurityMode = MessageSecurityMode.SignAndEncrypt };
        await roles.AddEndpointAsync(role, endpointRule, timeout.Token);
        Assert.That((await Read(reader, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        await roles.SetEndpointsExcludeAsync(role, false, timeout.Token); Assert.That((await Read(reader, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var snapshot = await roles.ReadAsync(role, timeout.Token); Assert.That(snapshot.Applications, Is.EqualTo(new[] { SecurityHandshakeFixture.ClientUri }));
        Assert.That(snapshot.Endpoints.Single().SecurityMode, Is.EqualTo(MessageSecurityMode.SignAndEncrypt)); Assert.That(snapshot.ApplicationsExclude, Is.False);
        await roles.RemoveEndpointAsync(role, endpointRule, timeout.Token); await roles.RemoveApplicationAsync(role, SecurityHandshakeFixture.ClientUri, timeout.Token);
        await roles.RemoveIdentityAsync(role, rule, timeout.Token); Assert.That((await Read(reader, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        await Failure(async () => await roles.RemoveIdentityAsync(role, rule, timeout.Token), UaStatusCodes.BadNotFound);
        await roles.AddIdentityAsync(role, rule, timeout.Token); Assert.That((await Read(reader, timeout.Token)).Value!.Value.GetInt32(), Is.EqualTo(42));
        await Failure(async () => await roles.AddIdentityAsync(UaRoleIds.Anonymous, rule, timeout.Token), UaStatusCodes.BadRequestNotAllowed);
        await Failure(async () => await roles.RemoveRoleAsync(UaRoleIds.Observer, timeout.Token), UaStatusCodes.BadNoDeleteRights);
        await roles.RemoveRoleAsync(role, timeout.Token); Assert.That(server.Roles.TryGet(role, out _), Is.False);
        Assert.That(server.AddressSpace.TryGetNode(role, out _), Is.False); Assert.That(server.AddressSpace.TryGetNode(UaRoleIds.RoleType, out _), Is.True);
        Assert.That((await Read(reader, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var next = await roles.AddRoleAsync("Recovered", null, timeout.Token); await roles.AddIdentityAsync(next, rule, timeout.Token);
        Assert.That((await roles.ReadAsync(next, timeout.Token)).Identities.Single().Criteria, Is.EqualTo("reader"));
    }

    /// <summary>类型上的两组可选RoleSet声明和方法参数准确可浏览，Sign仅允许RoleSet增删，映射和属性仍要求加密。</summary>
    [TestCase(MessageSecurityMode.None)]
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task CapabilityDeclarationsAndManagementSecurityModesRemainIndependent(MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25)); using var fixture = new SecurityHandshakeFixture();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = mode == MessageSecurityMode.None ? null : fixture.ServerOptions(mode),
            Authorization = new() { ResolveRoles = _ => new[] { UaRoleIds.SecurityAdmin } }
        };
        var role = server.Roles.AddRole("BeforeStart"); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = mode == MessageSecurityMode.None ? null : fixture.ClientOptions(mode)
        };
        await Open(client, endpoint, timeout.Token); var roles = new UaRoleClient(client);
        foreach (var item in new[] { (UaRoleIds.ServerTypeServerCapabilities, UaRoleIds.ServerTypeRoleSet), (UaNodeIds.ServerCapabilitiesType, UaRoleIds.ServerCapabilitiesTypeRoleSet),
            (UaNodeIds.ServerCapabilities, UaRoleIds.RoleSet) })
        {
            var browse = await client.BrowseAsync(new()
            {
                NodesToBrowse = new[] { new BrowseDescription { NodeId = item.Item1,
                ReferenceTypeId = UaNodeIds.HasComponent, BrowseDirection = BrowseDirection.Forward, ResultMask = UaBrowseResultMasks.All } }
            }, timeout.Token);
            Assert.That(browse.Results!.Single().References!.Any(value => value.NodeId.NodeId == item.Item2 && value.TypeDefinition.NodeId == UaRoleIds.RoleSetType), Is.True);
        }
        foreach (var method in UaRoleDeclarations.Methods.Where(item => item.RoleSet))
            foreach (var ids in new[] { method.ServerDeclarationIds, method.CapabilitiesDeclarationIds })
            {
                var read = await client.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = ids[1], AttributeId = UaAttributeIds.Value } } }, timeout.Token);
                var arguments = ((UaExtensionObject[])read.Results!.Single().Value!.Value.Value!).Select(item => (Argument)UaMessageEncoding.DecodeExtension(item)!).ToArray();
                Assert.That(arguments.Select(item => (item.Name, item.DataType, item.ValueRank)), Is.EqualTo(method.Inputs.Select(item => (item.Name, item.DataType, item.ValueRank))));
            }
        if (mode == MessageSecurityMode.None) await Failure(async () => await roles.AddRoleAsync("NotSigned", null, timeout.Token), UaStatusCodes.BadSecurityModeInsufficient);
        else { var added = await roles.AddRoleAsync("Signed", null, timeout.Token); await roles.RemoveRoleAsync(added, timeout.Token); }
        if (mode != MessageSecurityMode.SignAndEncrypt)
        {
            await Failure(async () => await roles.AddIdentityAsync(role, RoleManagementTests.Rule("reader"), timeout.Token), UaStatusCodes.BadSecurityModeInsufficient);
            await Failure(async () => await roles.ReadAsync(role, timeout.Token), UaStatusCodes.BadSecurityModeInsufficient);
            await Failure(async () => await roles.SetApplicationsExcludeAsync(role, false, timeout.Token), UaStatusCodes.BadSecurityModeInsufficient);
            Assert.That(server.Roles.TryGet(role, out var current), Is.True); Assert.That(current!.Configuration.Identities, Is.Empty);
        }
        else { await roles.AddIdentityAsync(role, RoleManagementTests.Rule("reader"), timeout.Token); Assert.That((await roles.ReadAsync(role, timeout.Token)).Identities, Has.Length.EqualTo(1)); }
    }

    /// <summary>同一真实订阅在角色撤销后不能继续发布秘密值，恢复时交付当前新值，连接和监控项保持可用。</summary>
    [Test]
    public async Task ExistingSubscriptionRevokesQueuedDataAndRecoversWithoutANewSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); using var fixture = new SecurityHandshakeFixture();
        await using var server = Server(fixture); var role = server.Roles.AddRole("Subscriber"); server.Roles.AddIdentity(role, RoleManagementTests.Rule("reader"));
        var node = new UaNode(Value, NodeClass.Variable, new(1, "Secret"), default, UaNodeIds.Int32, new(UaVariant.FromInt32(42)),
            options: new() { RolePermissions = new[] { new RolePermissionType { RoleId = role, Permissions = PermissionType.Read | PermissionType.Browse } } });
        server.AddressSpace.AddNode(node); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = Client(fixture, "admin"); await Open(admin, endpoint, timeout.Token); var roles = new UaRoleClient(admin);
        await using var reader = Client(fixture, "reader"); await Open(reader, endpoint, timeout.Token);
        var subscription = (await reader.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, timeout.Token)).SubscriptionId;
        var created = await reader.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = Value, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { ClientHandle = 21, SamplingInterval = 10, QueueSize = 8, DiscardOldest = true } } }
        }, timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await NextData(reader, timeout.Token)).Value!.Value.GetInt32(), Is.EqualTo(42));
        node.UpdateValue(new(UaVariant.FromInt32(77))); await roles.RemoveIdentityAsync(role, RoleManagementTests.Rule("reader"), timeout.Token);
        var denied = await NextData(reader, timeout.Token); Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied)); Assert.That(denied.Value, Is.Null);
        node.UpdateValue(new(UaVariant.FromInt32(99))); await roles.AddIdentityAsync(role, RoleManagementTests.Rule("reader"), timeout.Token);
        Assert.That((await NextData(reader, timeout.Token)).Value!.Value.GetInt32(), Is.EqualTo(99));
        Assert.That((await Read(reader, timeout.Token)).Value!.Value.GetInt32(), Is.EqualTo(99));
    }

    /// <summary>用户证书激活向角色解析提供真正验证链的叶、签发者及根；附带证明资料不得取代实际用户令牌。</summary>
    [TestCase("leaf")]
    [TestCase("issuer")]
    [TestCase("root")]
    public async Task CertificateRolesUseTheActualValidatedChainAcrossTcp(string criterion)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25)); using var fixture = new SecurityHandshakeFixture();
        using var certificate = fixture.Certificates.CreateApplication(uri: null, host: null, usage: X509KeyUsageFlags.DigitalSignature, server: false);
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt),
            UserCertificateAuthentication = new()
            {
                CertificateValidator = new(new()
                {
                    TrustedCertificates = new[] { fixture.Certificates.Root },
                    IssuerCertificates = new[] { fixture.Certificates.Issuer },
                    RevocationLists = new ReadOnlyMemory<byte>[] { CertificateFixture.CreateCrl(fixture.Certificates.Root),
                    CertificateFixture.CreateCrl(fixture.Certificates.Issuer) },
                    TimeProvider = fixture.Clock
                }),
                Validator = value => value.RawDataMemory.Span.SequenceEqual(certificate.RawDataMemory.Span)
            }
        };
        var role = server.Roles.AddRole("CertificateReader");
        var selected = criterion == "leaf" ? certificate : criterion == "issuer" ? fixture.Certificates.Issuer : fixture.Certificates.Root;
        var rule = new IdentityMappingRuleType { CriteriaType = IdentityCriteriaType.Thumbprint, Criteria = selected.Thumbprint };
        server.Roles.AddIdentity(role, rule);
        server.AddressSpace.AddNode(new(Value, NodeClass.Variable, new(1, "CertificateValue"), default, UaNodeIds.Int32, new(UaVariant.FromInt32(42)),
            options: new() { RolePermissions = new[] { new RolePermissionType { RoleId = role, Permissions = PermissionType.Read } } }));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = fixture.ClientOptions(MessageSecurityMode.SignAndEncrypt),
            CertificateIdentity = new() { Certificate = certificate }
        };
        await Open(client, endpoint, timeout.Token); var initial = await Read(client, timeout.Token);
        Assert.That(initial.StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(initial.Value!.Value.GetInt32(), Is.EqualTo(42));
        server.Roles.RemoveIdentity(role, rule); Assert.That((await Read(client, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        server.Roles.AddIdentity(role, rule); Assert.That((await Read(client, timeout.Token)).Value!.Value.GetInt32(), Is.EqualTo(42));
    }

    /// <summary>审计开关控制真实发布队列，成功、重复及参数缺失保持原方法身份、认证主体和准确状态。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task RoleMappingAuditReportsActualSuccessFailureIdentityAndCorrelation(bool auditing)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); using var fixture = new SecurityHandshakeFixture();
        await using var server = Server(fixture, auditing); var role = server.Roles.AddRole("Audited");
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = Client(fixture, "admin"); await Open(admin, endpoint, timeout.Token);
        var subscription = (await admin.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, timeout.Token)).SubscriptionId;
        var selected = new[] { Field(UaNodeIds.BaseEventType, "EventType"), Field(UaNodeIds.AuditUpdateMethodEventType, "MethodId"),
            Field(UaNodeIds.AuditEventType, "Status"), Field(UaNodeIds.AuditUpdateMethodEventType, "StatusCodeId"), Field(UaNodeIds.AuditEventType, "ClientAuditEntryId"),
            Field(UaNodeIds.AuditEventType, "ClientUserId"), Field(UaNodeIds.AuditUpdateMethodEventType, "InputArguments"), Field(UaNodeIds.AuditEventType, "ClientApplicationUri") };
        var created = await admin.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { QueueSize = 16, ClientHandle = 31, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(new EventFilter { SelectClauses = selected, WhereClause = new() { Elements = new[] {
                        new ContentFilterElement { FilterOperator = FilterOperator.OfType, FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new LiteralOperand {
                            Value = new(UaBuiltInType.NodeId, UaRoleIds.AuditType) }) } } } } }) } } }
        }, timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var inputs = new[] { new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(RoleManagementTests.Rule("reader"))) };
        foreach (var entry in new[] { "ok", "duplicate", "missing" })
        {
            var called = await admin.CallAsync(new()
            {
                RequestHeader = new() { AuditEntryId = entry },
                MethodsToCall = new[] { new CallMethodRequest {
                ObjectId = role, MethodId = UaRoleIds.RoleTypeAddIdentity, InputArguments = entry == "missing" ? Array.Empty<UaVariant>() : inputs } }
            }, timeout.Token);
            Assert.That(called.Results!.Single().StatusCode, Is.EqualTo(entry == "ok" ? UaStatusCodes.Good : entry == "duplicate" ? UaStatusCodes.BadAlreadyExists : UaStatusCodes.BadArgumentsMissing));
        }
        var events = new List<EventFieldList>();
        do
        {
            var response = await admin.PublishAsync(new(), timeout.Token);
            foreach (var extension in response.NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>())
                if (UaMessageEncoding.DecodeExtension(extension) is EventNotificationList notification) events.AddRange(notification.Events!);
        } while (auditing && events.Count < 3);
        Assert.That(events, Has.Count.EqualTo(auditing ? 3 : 0)); if (!auditing) return;
        Assert.That(events.Select(item => item.EventFields![0].Value), Is.All.EqualTo(UaRoleIds.AuditType));
        Assert.That(events.Select(item => item.EventFields![1].Value), Is.All.EqualTo(UaRoleIds.RoleTypeAddIdentity));
        Assert.That(events.Select(item => item.EventFields![2].GetBoolean()), Is.EqualTo(new[] { true, false, false }));
        Assert.That(events.Select(item => item.EventFields![3].GetStatusCode()), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadAlreadyExists, UaStatusCodes.BadArgumentsMissing }));
        Assert.That(events.Select(item => item.EventFields![4].Value), Is.EqualTo(new[] { "ok", "duplicate", "missing" }));
        Assert.That(events.Select(item => item.EventFields![5].Value), Is.All.EqualTo("admin"));
        Assert.That(events.Select(item => ((UaVariant[])item.EventFields![6].Value!).Length), Is.EqualTo(new[] { 1, 1, 0 }));
        Assert.That(events.Select(item => item.EventFields![7].Value), Is.All.EqualTo(SecurityHandshakeFixture.ClientUri));
    }

    /// <summary>服务器以自身RoleSet规则授予管理员，用户名验证和加密通道均为真实激活入口。</summary>
    private static UaServer Server(SecurityHandshakeFixture fixture, bool auditing = false)
    {
        var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt),
            Auditing = auditing,
            UserNameValidator = (name, secret) => name is "admin" or "reader" && secret.SequenceEqual("password"u8)
        };
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin")); return server;
    }
    /// <summary>每个客户端有独立会话并借用夹具证书，密码不会进入角色配置或审计正文。</summary>
    private static UaClient Client(SecurityHandshakeFixture fixture, string user) => new()
    {
        ApplicationUri = SecurityHandshakeFixture.ClientUri,
        TimeProvider = fixture.Clock,
        Security = fixture.ClientOptions(MessageSecurityMode.SignAndEncrypt),
        UserIdentity = new() { UserName = user, PasswordUtf8 = "password"u8.ToArray() }
    };
    /// <summary>连接和激活分开等待，后续断言只能基于真正已认证的会话。</summary>
    private static async Task Open(UaClient client, string endpoint, CancellationToken token) { await client.ConnectAsync(endpoint, token); await client.OpenSessionAsync(token); }
    /// <summary>只读取受限值的准确逐项结果，避免服务头Good掩盖权限错误。</summary>
    private static async Task<UaDataValue> Read(UaClient client, CancellationToken token) => (await client.ReadAsync(new()
    {
        NodesToRead = new[] {
        new ReadValueId { NodeId = Value, AttributeId = UaAttributeIds.Value } }
    }, token)).Results!.Single();
    /// <summary>真实发布可能先返回保活；只等待目标数据通知并始终受整例取消预算约束。</summary>
    private static async Task<UaDataValue> NextData(UaClient client, CancellationToken token)
    {
        while (true)
        {
            var response = await client.PublishAsync(new(), token);
            foreach (var extension in response.NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>())
                if (UaMessageEncoding.DecodeExtension(extension) is DataChangeNotification notification)
                    return notification.MonitoredItems!.Single(item => item.ClientHandle == 21).Value;
        }
    }
    /// <summary>远端拒绝必须是期望协议状态，不能用任意网络异常冒充权限或业务错误。</summary>
    private static async Task Failure(Func<Task> operation, uint status) => Assert.That((await Assert.ThrowsAsync<UaException>(async () => await operation()))!.StatusCode, Is.EqualTo(status));
    /// <summary>审计字段使用正式类型声明约束，额外正文中恰好同名的字符串不能通过。</summary>
    private static SimpleAttributeOperand Field(UaNodeId owner, string name) => new() { TypeDefinitionId = owner, AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, name) } };
}
