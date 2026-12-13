using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实安全TCP验证配置组事件路由、角色权限、标准实例方法和刷新，不用本地快照代替线上交付。</summary>
public sealed class CertificateGroupAlarmProtocolTests
{
    /// <summary>普通用户不能改窗口，管理员在Server订阅收到真实告警；标准实例方法和Refresh共享同一EventId。</summary>
    [Test]
    public async Task AuthorizedStandardWritesDeliverEventsRefreshAndAcknowledgementOverSecureTcp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); using var fixture = new SecurityHandshakeFixture();
        var clock = new HandshakeClock();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock) { Security = fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt) };
        var configuration = server.EnableServerConfiguration();
        var users = server.EnableUserManagement(UserManagementTests.Options());
        users.AddUser("admin", UserManagementTests.InitialPassword); users.AddUser("reader", UserManagementTests.InitialPassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token);
        await using var reader = ServerConfigurationTests.Client(fixture, name: "reader"); await ServerConfigurationTests.Open(reader, endpoint, timeout.Token);
        var window = UaCertificateGroupAlarmIds.ApplicationCertificateExpiredExpirationLimit;
        var denied = await reader.WriteAsync(Write(window, double.MaxValue), timeout.Token);
        Assert.That(denied.Results, Is.EqualTo(new[] { UaStatusCodes.BadUserAccessDenied }));
        var deniedRead = await reader.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = window, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
        Assert.That(deniedRead.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var subscription = (await admin.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, timeout.Token)).SubscriptionId;
        var created = await admin.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters { ClientHandle = 17, QueueSize = 16, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(UaConditionCache.CreateFilter()) } } }
        }, timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await admin.WriteAsync(Write(window, double.MaxValue), timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var active = UaConditionEvent.Decode((await Events(admin, server, clock, timeout.Token)).Single());
        Assert.That(active.ConditionId, Is.EqualTo(UaCertificateGroupAlarmIds.ApplicationCertificateExpired));
        Assert.That(active.SourceNode, Is.EqualTo(UaServerConfigurationIds.DefaultApplicationGroup));
        Assert.That(active.EventType, Is.EqualTo(UaNodeIds.CertificateExpirationAlarmType));
        Assert.That(active.Active, Is.True); Assert.That(active.Acked, Is.False);
        Assert.That(active.Severity, Is.EqualTo(UaCertificateGroupAlarmMonitor.WarningSeverity));
        configuration.Alarms.Evaluate();
        Assert.That(server.Conditions.TryGet(active.ConditionId, out var condition), Is.True);
        Assert.That(condition!.Current.EventId.ToArray(), Is.EqualTo(active.EventId.ToArray()));
        var methods = new UaConditionClient(admin);
        await methods.ConditionRefresh2Async(subscription, created.Results![0].MonitoredItemId, timeout.Token);
        var refreshed = await Events(admin, server, clock, timeout.Token);
        Assert.That(refreshed.Select(item => item.EventFields![UaConditionEventLayout.EventType].Value),
            Is.EqualTo(new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.CertificateExpirationAlarmType, UaNodeIds.RefreshEndEventType }));
        Assert.That(UaConditionEvent.Decode(refreshed[1]).EventId.ToArray(), Is.EqualTo(active.EventId.ToArray()));
        var acknowledgement = await admin.CallAsync(new()
        {
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = active.ConditionId,
            MethodId = UaCertificateGroupAlarmIds.ApplicationCertificateExpiredAcknowledge,
            InputArguments = new[] { new UaVariant(UaBuiltInType.ByteString, active.EventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("observed")) } } }
        }, timeout.Token);
        Assert.That(acknowledgement.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(UaConditionEvent.Decode((await Events(admin, server, clock, timeout.Token)).Single()).Acked, Is.True);
        await methods.TimedShelveAsync(UaCertificateGroupAlarmIds.ApplicationCertificateExpiredShelvingState, 1000, timeout.Token);
        Assert.That(condition.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeTimedShelved));
        Assert.That(configuration.Alarms.FailureCount, Is.Zero);
    }

    /// <summary>只有ApplyChanges成功后才轮换告警正文和期限，旧事件快照继续持有旧证书。</summary>
    [Test]
    public async Task CertificateRotationRefreshesMetadataAndClearsTheActiveStateOnlyAfterCommit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25)); using var fixture = new SecurityHandshakeFixture();
        await using var server = ServerConfigurationTests.Server(fixture); var configuration = server.EnableServerConfiguration();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        configuration.Alarms.Evaluate(); Assert.That(server.Conditions.TryGet(UaCertificateGroupAlarmIds.ApplicationCertificateExpired, out var condition), Is.True);
        var original = condition!.Current; Assert.That(original.Active, Is.True);
        configuration.DeleteCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType);
        configuration.CreateSelfSignedCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, dnsNames: new[] { "localhost" },
            ipAddresses: new[] { "127.0.0.1" }, lifetimeInDays: 30, cancellationToken: timeout.Token);
        configuration.Alarms.Evaluate();
        Assert.That(AlarmTypeTestModel.EventValue(condition.Current, "Certificate").Value, Is.EqualTo(fixture.ServerCertificate.RawData));
        configuration.CancelChanges(); Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(original.EventId.ToArray()));
        configuration.DeleteCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType);
        var next = configuration.CreateSelfSignedCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, dnsNames: new[] { "localhost" },
            ipAddresses: new[] { "127.0.0.1" }, lifetimeInDays: 30, cancellationToken: timeout.Token);
        configuration.ApplyChanges(timeout.Token);
        Assert.That(condition.Current.Active, Is.False); Assert.That(condition.Current.Severity, Is.EqualTo(UaEvent.MinimumSeverity));
        Assert.That(condition.Current.Acked, Is.False); Assert.That(condition.Current.Retain, Is.True);
        Assert.That(AlarmTypeTestModel.EventValue(condition.Current, "Certificate").Value, Is.EqualTo(next));
        Assert.That(AlarmTypeTestModel.EventValue(original, "Certificate").Value, Is.EqualTo(fixture.ServerCertificate.RawData));
        Assert.That(configuration.Alarms.FailureCount, Is.Zero);
    }

    /// <summary>三组的窗口及目录频率互不覆盖；用户组没有服务器证书，极大窗口也不能把空槽位误报到期。</summary>
    [Test]
    public async Task ApplicationHttpsAndUserGroupsKeepIndependentInputsAndNoUserServerCertificate()
    {
        using var fixture = new HttpsCertificateGroupFixture(); await using var server = fixture.CreateServer(users: true);
        var configuration = server.EnableServerConfiguration(fixture.Options() with { EnableUserTokenGroup = true });
        foreach (var layout in UaCertificateGroupAlarms.Layouts.Where(layout => layout.Instance))
        {
            var certificate = layout.EventType == UaNodeIds.CertificateExpirationAlarmType;
            server.AddressSpace.TryGetNode(layout.Members[certificate ? "ExpirationLimit" : "UpdateFrequency"], out var duration);
            Assert.That(duration!.Write(new(UaVariant.FromDouble(certificate ? double.MaxValue : 1)), server.TimeProvider.GetUtcNow().UtcDateTime), Is.EqualTo(UaStatusCodes.Good));
            Assert.That(server.Conditions.TryGet(layout.NodeId, out var condition), Is.True);
            Assert.That(condition!.Current.Active, Is.EqualTo(!certificate || layout.Owner != UaServerConfigurationIds.DefaultUserTokenGroup));
            if (!certificate) Assert.That(AlarmTypeTestModel.EventValue(condition.Current, "TrustListId").Value, Is.EqualTo(layout.Owner == UaServerConfigurationIds.DefaultHttpsGroup
                ? UaTrustListIds.HttpsInstance : layout.Owner == UaServerConfigurationIds.DefaultUserTokenGroup ? UaTrustListIds.UserInstance : UaTrustListIds.Instance));
        }
        configuration.Alarms.Evaluate(); Assert.That(configuration.Alarms.FailureCount, Is.Zero);
    }

    /// <summary>写入请求使用标准Value属性和Double标量，权限与类型错误由真实服务处理。</summary>
    private static WriteRequest Write(UaNodeId id, double duration) => new()
    {
        NodesToWrite = new[] { new WriteValue {
        NodeId = id, AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromDouble(duration)) } }
    };
    /// <summary>推进真实生产订阅时间并解码线上事件包，不从本地条件读取代替网络通知。</summary>
    private static async Task<EventFieldList[]> Events(UaClient client, UaServer server, HandshakeClock clock, CancellationToken token)
    {
        clock.Advance(TimeSpan.FromMilliseconds(20)); server.Subscriptions.ProcessDueWork();
        var response = await client.PublishAsync(new PublishRequest(), token);
        return ((EventNotificationList)UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData!.Single())!).Events!;
    }
}
