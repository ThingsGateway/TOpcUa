using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>条件审计使用实际TCP的Call结果、请求关联和认证应用，参数失败不能伪报成功或改变原业务错误。</summary>
public sealed class ConditionAuditTransportTests
{
    /// <summary>审计开关与标准变量一致；成功、重复及参数缺失各产生准确独立审计，关闭时不额外排队。</summary>
    [TestCase(false, TestName = "ConditionAudit_Disabled")]
    [TestCase(true, TestName = "ConditionAudit_SuccessAndFailure")]
    public async Task ActualCallResultsAndAuditCorrelationArePreserved(bool auditing)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer { Auditing = auditing };
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("audited-alarm", 1), Name = "audited-alarm" });
        var active = condition.SetActive(true);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
            { NodeId = UaNodeIds.ServerAuditing, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results![0].Value!.Value.GetBoolean(), Is.EqualTo(auditing));
        var subscription = (await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, timeout.Token)).SubscriptionId;
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters { QueueSize = 16, ClientHandle = 91, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(new EventFilter { SelectClauses = new[]
                    {
                        Field(UaNodeIds.BaseEventType, "EventType"), Field(UaNodeIds.AuditUpdateMethodEventType, "MethodId"),
                        Field(UaNodeIds.AuditEventType, "Status"), Field(UaNodeIds.AuditUpdateMethodEventType, "StatusCodeId"),
                        Field(UaNodeIds.AuditEventType, "ClientAuditEntryId"), Field(UaNodeIds.AuditConditionAcknowledgeEventType, "ConditionEventId"),
                        Field(UaNodeIds.AuditConditionAcknowledgeEventType, "Comment"), Field(UaNodeIds.AuditUpdateMethodEventType, "InputArguments"),
                        Field(UaNodeIds.AuditEventType, "ClientApplicationUri")
                    }, WhereClause = new ContentFilter { Elements = new[] { new ContentFilterElement { FilterOperator = FilterOperator.OfType,
                        FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new UaVariant(UaBuiltInType.NodeId, UaNodeIds.AuditConditionEventType) }) } } } } }) }
            } }
        }, timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var inputs = new[] { new UaVariant(UaBuiltInType.ByteString, active.EventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("checked")) };
        Assert.That((await Call(client, condition.NodeId, "ok", inputs, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Call(client, condition.NodeId, "again", inputs, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadConditionBranchAlreadyAcked));
        Assert.That((await Call(client, condition.NodeId, "missing", Array.Empty<UaVariant>(), timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadArgumentsMissing));
        Assert.That(condition.Current.Comment.Text, Is.EqualTo("checked"));
        var events = new List<EventFieldList>();
        do
        {
            var response = await client.PublishAsync(new PublishRequest(), timeout.Token);
            foreach (var extension in response.NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>())
                if (UaMessageEncoding.DecodeExtension(extension) is EventNotificationList notification) events.AddRange(notification.Events!);
        } while (auditing && events.Count < 3);
        Assert.That(events, Has.Count.EqualTo(auditing ? 3 : 0));
        if (!auditing) return;
        Assert.That(events.Select(value => value.ClientHandle), Is.All.EqualTo(91));
        Assert.That(events.Select(value => value.EventFields![0].Value), Is.All.EqualTo(UaNodeIds.AuditConditionAcknowledgeEventType));
        Assert.That(events.Select(value => value.EventFields![1].Value), Is.All.EqualTo(UaNodeIds.AcknowledgeableConditionTypeAcknowledge));
        Assert.That(events.Select(value => value.EventFields![2].GetBoolean()), Is.EqualTo(new[] { true, false, false }));
        Assert.That(events.Select(value => value.EventFields![3].GetStatusCode()),
            Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadConditionBranchAlreadyAcked, UaStatusCodes.BadArgumentsMissing }));
        Assert.That(events.Select(value => value.EventFields![4].Value), Is.EqualTo(new[] { "ok", "again", "missing" }));
        Assert.That(events[0].EventFields![5].Value, Is.EqualTo(active.EventId.ToArray()));
        Assert.That(events[0].EventFields![6].Value, Is.EqualTo(new UaLocalizedText("checked")));
        Assert.That(events.Select(value => ((UaVariant[])value.EventFields![7].Value!).Length), Is.EqualTo(new[] { 2, 2, 0 }));
        Assert.That(events.Select(value => value.EventFields![8].Value), Is.All.EqualTo(client.ApplicationUri));
    }

    /// <summary>审计关联文本位于真实RequestHeader，错误参数仍走正式服务及标准方法验证。</summary>
    private static async Task<CallMethodResult> Call(UaClient client, UaNodeId condition, string auditEntryId, UaVariant[] inputs, CancellationToken token)
    {
        var response = await client.CallAsync(new CallRequest
        {
            RequestHeader = new RequestHeader { AuditEntryId = auditEntryId },
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = condition, MethodId = UaNodeIds.AcknowledgeableConditionTypeAcknowledge, InputArguments = inputs } }
        }, token);
        return response.Results!.Single();
    }
    /// <summary>字段必须属于已安装标准审计类型，不允许仅靠额外正文中的同名字符串通过。</summary>
    private static SimpleAttributeOperand Field(UaNodeId type, string name) => new()
    { TypeDefinitionId = type, AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, name) } };
}
