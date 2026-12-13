using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>在真实加密连接订阅配置专用审计，展示暂存、取消及组合提交的准确事件与生效关联。</summary>
internal static class SampleConfigurationAudit
{
    /// <summary>审计由宿主显式启用，示例账号和证书均只属于本次实例，事件正文不输出密钥材料。</summary>
    internal static async Task RunAsync(string endpoint, SampleSecurity clientSecurity, SampleSecurity serverSecurity, CancellationToken token)
    {
        using var administrator = new SampleUserName();
        await using var server = serverSecurity.CreateServer(SampleUserName.Validate, auditing: true);
        var configuration = server.EnableServerConfiguration();
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, new() { CriteriaType = IdentityCriteriaType.UserName, Criteria = administrator.ClientIdentity.UserName });
        await server.StartAsync(endpoint, token);
        await using var client = clientSecurity.CreateClient(administrator.ClientIdentity); await client.ConnectAsync(endpoint, token); await client.OpenSessionAsync(token);
        await Subscribe(client, token);
        var remote = new UaServerConfigurationClient(client); var trust = new UaTrustListClient(client);
        var original = await remote.GetCertificatesAsync(default, token); var type = original.CertificateTypeIds.Single();
        await trust.AddCertificateAsync(original.Certificates.Single(), true, token);
        await remote.UpdateCertificateAsync(default, type, original.Certificates.Single(), null, null, null, token);
        await Call(client, UaServerConfigurationIds.GetCertificatesInstanceId, new[] { new UaVariant(UaBuiltInType.NodeId, default(UaNodeId)) }, "staged", token);
        var staged = await ReadThrough(client, "staged", token);
        if (staged.Count(row => Is(row, UaNodeIds.CertificateUpdateRequestedAuditEventType)) != 1
            || staged.Count(row => Is(row, UaNodeIds.TrustListUpdateRequestedAuditEventType)) != 1
            || staged.Any(row => Is(row, UaNodeIds.CertificateUpdatedAuditEventType) || Is(row, UaNodeIds.TrustListUpdatedAuditEventType)))
            throw new InvalidOperationException("The staged configuration audit did not distinguish requests from completion.");
        var request = staged.Single(row => Is(row, UaNodeIds.CertificateUpdateRequestedAuditEventType));
        if (((UaVariant[])request[3].Value!)[5].Type != UaBuiltInType.Null)
            throw new InvalidOperationException("A private key argument was not redacted from the audit event.");
        await remote.CancelChangesAsync(token);
        await remote.DeleteCertificateAsync(default, type, token);
        var host = new Uri(endpoint).Host; var address = IPAddress.TryParse(host, out _);
        var encoded = await remote.CreateSelfSignedCertificateAsync(default, type, null, address ? null : new[] { host }, address ? new[] { host } : null, 7, 0, token);
        using var certificate = X509CertificateLoader.LoadCertificate(encoded);
        await trust.AddCertificateAsync(original.Certificates.Single(), true, token);
        await Call(client, UaServerConfigurationIds.ApplyChangesInstanceId, Array.Empty<UaVariant>(), "committed", token);
        var completed = await ReadThrough(client, "committed", token);
        var changed = completed.Where(row => Is(row, UaNodeIds.CertificateUpdatedAuditEventType) || Is(row, UaNodeIds.TrustListUpdatedAuditEventType)).ToArray();
        if (changed.Length != 2 || changed.Any(row => (string?)row[2].Value != "committed"
            || row[1].Value is not UaNodeId method || method != UaServerConfigurationIds.ApplyChangesInstanceId
            || row[7].Value is not UaNodeId source || source != UaServerConfigurationIds.InstanceId
            || row[8].GetStatusCode() != UaStatusCodes.Good || (string?)row[9].Value != administrator.ClientIdentity.UserName))
            throw new InvalidOperationException("The completed audit did not preserve its actual applying identity and method.");
        var certificateEvent = changed.Single(row => Is(row, UaNodeIds.CertificateUpdatedAuditEventType));
        var trustEvent = changed.Single(row => Is(row, UaNodeIds.TrustListUpdatedAuditEventType));
        if (certificateEvent[4].Value is not UaNodeId group || group != UaServerConfigurationIds.DefaultApplicationGroup
            || certificateEvent[5].Value is not UaNodeId certificateType || certificateType != type
            || trustEvent[6].Value is not UaNodeId directory || directory != UaTrustListIds.Instance
            || !configuration.GetCertificates().Certificates.Single().AsSpan().SequenceEqual(encoded))
            throw new InvalidOperationException("An applied configuration event identified the wrong certificate group or trust list.");
        var security = client.Security!;
        await using var successor = new UaClient
        {
            ApplicationUri = SampleSecurity.ClientApplicationUri,
            UserIdentity = administrator.ClientIdentity,
            Security = new()
            {
                SecurityMode = security.SecurityMode,
                SecurityPolicyUri = security.SecurityPolicyUri,
                ApplicationCertificate = security.ApplicationCertificate,
                ApplicationCertificateChain = security.ApplicationCertificateChain,
                ServerCertificate = encoded,
                ServerApplicationUri = SampleSecurity.ServerApplicationUri,
                CertificateValidator = new(new() { TrustedCertificates = new[] { certificate } })
            }
        };
        await successor.ConnectAsync(endpoint, token); await successor.OpenSessionAsync(token);
        if (!(await new UaServerConfigurationClient(successor).GetCertificatesAsync(default, token)).Certificates.Single().AsSpan().SequenceEqual(encoded))
            throw new InvalidOperationException("The applied certificate did not establish a usable successor session.");
        Console.WriteLine("PASS: four dedicated configuration audit types, redacted requests, cancellation, exact applying identity and successor secure session.");
    }

    /// <summary>专用字段必须以各自声明类型选择，Server事件路由同时包含配置根及真实TrustList来源。</summary>
    private static async Task Subscribe(UaClient client, CancellationToken token)
    {
        var subscription = (await client.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, token)).SubscriptionId;
        var selected = new[] { Field(UaNodeIds.BaseEventType, "EventType"), Field(UaNodeIds.AuditUpdateMethodEventType, "MethodId"),
            Field(UaNodeIds.AuditEventType, "ClientAuditEntryId"), Field(UaNodeIds.AuditUpdateMethodEventType, "InputArguments"),
            Field(UaNodeIds.CertificateUpdatedAuditEventType, "CertificateGroup"), Field(UaNodeIds.CertificateUpdatedAuditEventType, "CertificateType"),
            Field(UaNodeIds.TrustListUpdatedAuditEventType, "TrustListId"), Field(UaNodeIds.BaseEventType, "SourceNode"),
            Field(UaNodeIds.AuditUpdateMethodEventType, "StatusCodeId"), Field(UaNodeIds.AuditEventType, "ClientUserId") };
        var created = await client.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { QueueSize = 32, ClientHandle = 1, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(new EventFilter { SelectClauses = selected, WhereClause = new() { Elements = new[] {
                        new ContentFilterElement { FilterOperator = FilterOperator.OfType, FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new LiteralOperand {
                            Value = new(UaBuiltInType.NodeId, UaNodeIds.AuditUpdateMethodEventType) }) } } } } }) } } }
        }, token);
        if (created.Results?.Single().StatusCode != UaStatusCodes.Good) throw new InvalidOperationException("The configuration audit subscription was rejected.");
    }

    /// <summary>标准Call头的AuditEntryId只关联这次真实调用，不把暂存方法的关联冒充生效关联。</summary>
    private static async Task Call(UaClient client, UaNodeId method, UaVariant[] inputs, string entry, CancellationToken token)
    {
        var response = await client.CallAsync(new()
        {
            RequestHeader = new() { AuditEntryId = entry },
            MethodsToCall = new[] {
            new CallMethodRequest { ObjectId = UaServerConfigurationIds.InstanceId, MethodId = method, InputArguments = inputs } }
        }, token);
        if (response.Results?.Single().StatusCode != UaStatusCodes.Good) throw new InvalidOperationException("The correlated configuration method failed.");
    }

    /// <summary>保活不是完成信号，直到真实屏障事件到达才核对之前同一队列中的请求与提交。</summary>
    private static async Task<List<UaEventFields>> ReadThrough(UaClient client, string entry, CancellationToken token)
    {
        var rows = new List<UaEventFields>();
        while (true)
        {
            var response = await client.PublishAsync(new(), token);
            foreach (var extension in response.NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>())
                if (UaMessageEncoding.DecodeExtension(extension) is EventNotificationList notification)
                    foreach (var item in notification.Events!) rows.Add(item.EventFields!);
            if (rows.Any(row => (string?)row[2].Value == entry)) return rows;
        }
    }

    /// <summary>只有明确事件身份才参与分类，普通方法成功不能替代专用生效事件。</summary>
    private static bool Is(UaEventFields row, UaNodeId type) => row[0].Value is UaNodeId actual && actual == type;
    /// <summary>字段路径由标准限定名构建，不依赖专用事件字段的数字NodeId。</summary>
    private static SimpleAttributeOperand Field(UaNodeId owner, string name) => new()
    {
        TypeDefinitionId = owner,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = new[] { new UaQualifiedName(0, name) }
    };
}
