using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>标准配置文件专用审计通过真实订阅证明基类、准确版本、来源及身份关联。</summary>
public sealed class ConfigurationFileAuditTests
{
    /// <summary>成功应用与目标拒绝都报告真实旧新版本，文件正文不会进入AuditEventType字段。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ConfigurationAuditPreservesVersionsSourceAndIdentityForAppliedAndRejectedFiles(bool rejected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)); var provider = new ConfigurationFileProvider { RejectTarget = rejected };
        await using var fixture = new ConfigurationFileFixture(provider, auditing: true); await fixture.StartAsync(timeout.Token);
        var client = fixture.Client;
        var subscription = await client.CreateSubscriptionAsync(new() { RequestedPublishingInterval = 20, RequestedLifetimeCount = 300, RequestedMaxKeepAliveCount = 1, PublishingEnabled = true }, timeout.Token);
        var selected = new[] { Field(UaNodeIds.BaseEventType, "EventType"), Field(UaNodeIds.BaseEventType, "SourceNode"), Field(UaNodeIds.AuditEventType, "Status"),
            Field(UaNodeIds.AuditEventType, "ClientAuditEntryId"), Field(UaNodeIds.AuditEventType, "ClientUserId"), Field(UaNodeIds.ConfigurationUpdatedAuditEventType, "OldVersion"),
            Field(UaNodeIds.ConfigurationUpdatedAuditEventType, "NewVersion"), Field(UaNodeIds.AuditEventType, "ClientApplicationUri") };
        var monitored = await client.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new() { QueueSize = 32, ClientHandle = 1, DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(new EventFilter { SelectClauses = selected,
                    WhereClause = new() { Elements = new[] { new ContentFilterElement { FilterOperator = FilterOperator.OfType, FilterOperands = new[] {
                        UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new(UaBuiltInType.NodeId, UaNodeIds.ConfigurationUpdatedAuditEventType) }) } } } } }) } } }
        }, timeout.Token);
        Assert.That(monitored.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var handle = await fixture.Remote.Files.OpenFileAsync(fixture.Remote.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        await fixture.Remote.Files.WriteFileAsync(fixture.Remote.NodeId, handle, ConfigurationFileProvider.Encode(ConfigurationFileProvider.UpdatedVersion, "urn:configuration:audited"), timeout.Token);
        var called = await client.CallAsync(new()
        {
            RequestHeader = new() { AuditEntryId = "configuration-file-commit" },
            MethodsToCall = new[] { new CallMethodRequest {
            ObjectId = fixture.Remote.NodeId, MethodId = UaConfigurationFileIds.InstanceCloseAndUpdate, InputArguments = new[] {
                UaVariant.FromUInt32(handle), UaVariant.FromUInt32(ConfigurationFileProvider.InitialVersion),
                new(UaBuiltInType.ExtensionObject, ConfigurationFileFixture.Targets().Select(value => UaMessageEncoding.EncodeExtension(value)).ToArray(), true), new(UaBuiltInType.Double, 0d), new(UaBuiltInType.Double, 0d) } } }
        }, timeout.Token);
        Assert.That(called.Results!.Single().StatusCode, Is.EqualTo(rejected ? UaStatusCodes.Uncertain : UaStatusCodes.Good));
        UaEventFields? fields = null;
        while (fields == null)
        {
            var response = await client.PublishAsync(new(), timeout.Token);
            foreach (var extension in response.NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>())
                if (UaMessageEncoding.DecodeExtension(extension) is EventNotificationList events) fields = events.Events!.Single().EventFields!;
        }
        Assert.That(fields[0].Value, Is.EqualTo(UaNodeIds.ConfigurationUpdatedAuditEventType)); Assert.That(fields[1].Value, Is.EqualTo(fixture.Remote.NodeId));
        Assert.That(fields[2].GetBoolean(), Is.EqualTo(!rejected)); Assert.That(fields[3].Value, Is.EqualTo("configuration-file-commit")); Assert.That(fields[4].Value, Is.EqualTo("admin"));
        Assert.That(fields[5].GetUInt32(), Is.EqualTo(ConfigurationFileProvider.InitialVersion));
        Assert.That(fields[6].GetUInt32(), Is.EqualTo(rejected ? ConfigurationFileProvider.InitialVersion : ConfigurationFileProvider.UpdatedVersion));
        Assert.That(fields[7].Value, Is.EqualTo(fixture.Client.ApplicationUri));
        Assert.That(fixture.Server.AddressSpace.IsSubtypeOf(UaNodeIds.ConfigurationUpdatedAuditEventType, UaNodeIds.AuditEventType), Is.True);
        Assert.That(fixture.Server.AddressSpace.IsSubtypeOf(UaNodeIds.ConfigurationUpdatedAuditEventType, UaNodeIds.AuditUpdateMethodEventType), Is.False);
    }
    /// <summary>字段声明类型决定路径解析，不使用同名扩展字段猜测继承关系。</summary>
    private static SimpleAttributeOperand Field(UaNodeId owner, string name) => new() { TypeDefinitionId = owner, AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, name) } };
}
