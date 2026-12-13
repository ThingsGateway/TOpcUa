using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>标准运行控制必须产生各自声明的专用审计，客户端按实际类型筛选时仍能关联成功和失败调用。</summary>
public sealed class ConditionControlAuditTests
{
    /// <summary>每个标准重载独立证明事件类型及签名验证后的失败审计，不依赖显示名称猜测类型。</summary>
    public static IEnumerable<TestCaseData> Methods()
    {
        yield return new TestCaseData(UaNodeIds.AlarmConditionTypeSilence, UaNodeIds.AuditConditionSilenceEventType, false).SetName("ControlAudit_Silence");
        yield return new TestCaseData(UaNodeIds.AlarmConditionTypeSuppress, UaNodeIds.AuditConditionSuppressionEventType, false).SetName("ControlAudit_Suppress");
        yield return new TestCaseData(UaNodeIds.AlarmConditionTypeSuppress2, UaNodeIds.AuditConditionSuppressionEventType, true).SetName("ControlAudit_SuppressWithComment");
        yield return new TestCaseData(UaNodeIds.AlarmConditionTypeUnsuppress, UaNodeIds.AuditConditionSuppressionEventType, false).SetName("ControlAudit_Unsuppress");
        yield return new TestCaseData(UaNodeIds.AlarmConditionTypeUnsuppress2, UaNodeIds.AuditConditionSuppressionEventType, true).SetName("ControlAudit_UnsuppressWithComment");
        yield return new TestCaseData(UaNodeIds.AlarmConditionTypeReset, UaNodeIds.AuditConditionResetEventType, false).SetName("ControlAudit_Reset");
        yield return new TestCaseData(UaNodeIds.AlarmConditionTypeReset2, UaNodeIds.AuditConditionResetEventType, true).SetName("ControlAudit_ResetWithComment");
        yield return new TestCaseData(UaNodeIds.AlarmConditionTypeRemoveFromService, UaNodeIds.AuditConditionOutOfServiceEventType, false).SetName("ControlAudit_RemoveFromService");
        yield return new TestCaseData(UaNodeIds.AlarmConditionTypeRemoveFromService2, UaNodeIds.AuditConditionOutOfServiceEventType, true).SetName("ControlAudit_RemoveFromServiceWithComment");
        yield return new TestCaseData(UaNodeIds.AlarmConditionTypePlaceInService, UaNodeIds.AuditConditionOutOfServiceEventType, false).SetName("ControlAudit_PlaceInService");
        yield return new TestCaseData(UaNodeIds.AlarmConditionTypePlaceInService2, UaNodeIds.AuditConditionOutOfServiceEventType, true).SetName("ControlAudit_PlaceInServiceWithComment");
    }

    /// <summary>同一真实TCP会话的成功/参数错误结果精确进入专用类型，失败不能改原注释或状态。</summary>
    [TestCaseSource(nameof(Methods))]
    public async Task EveryControlOverloadPublishesItsSpecificAuditType(UaNodeId method, UaNodeId expectedType, bool comment)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new UaServer { Auditing = true };
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("control-audit", 1), Name = "control-audit", Latching = true });
        var active = condition.SetActive(true);
        condition.SetActive(false);
        Assert.That((await server.AddressSpace.CallAsync(new CallMethodRequest
        {
            ObjectId = condition.NodeId,
            MethodId = UaNodeIds.AcknowledgeableConditionTypeAcknowledge,
            InputArguments = new[]
            {
                new UaVariant(UaBuiltInType.ByteString, active.EventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("prepared"))
            }
        })).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, timeout.Token);
        var filter = new EventFilter
        {
            SelectClauses = new[] { Field(UaNodeIds.BaseEventType, "EventType"),
            Field(UaNodeIds.AuditUpdateMethodEventType, "MethodId"), Field(UaNodeIds.AuditUpdateMethodEventType, "StatusCodeId"),
            Field(UaNodeIds.AuditEventType, "ClientAuditEntryId"), Field(UaNodeIds.AuditEventType, "ClientApplicationUri") },
            WhereClause = new ContentFilter
            {
                Elements = new[] { new ContentFilterElement { FilterOperator = FilterOperator.OfType,
                FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new UaVariant(UaBuiltInType.NodeId, UaNodeIds.AuditConditionEventType) }) } } }
            }
        };
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = 101, QueueSize = 8, DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(filter) }
            } }
        }, timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var inputs = comment ? new[] { new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("checked control")) } : Array.Empty<UaVariant>();
        var good = await Call(client, condition.NodeId, method, "control-ok", inputs, timeout.Token);
        Assert.That(good.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var before = condition.Current;
        var invalid = comment ? Array.Empty<UaVariant>() : new[] { UaVariant.FromInt32(1) };
        var bad = await Call(client, condition.NodeId, method, "control-bad", invalid, timeout.Token);
        var expectedBad = comment ? UaStatusCodes.BadArgumentsMissing : UaStatusCodes.BadTooManyArguments;
        Assert.That(bad.StatusCode, Is.EqualTo(expectedBad));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(condition.Current.Comment, Is.EqualTo(before.Comment));
        var events = new List<EventFieldList>();
        while (events.Count < 2)
        {
            var published = await client.PublishAsync(new PublishRequest(), timeout.Token);
            foreach (var extension in published.NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>())
                if (UaMessageEncoding.DecodeExtension(extension) is EventNotificationList notification) events.AddRange(notification.Events!);
        }
        Assert.That(events, Has.Count.EqualTo(2));
        Assert.That(events.Select(value => value.EventFields![0].Value), Is.All.EqualTo(expectedType));
        Assert.That(events.Select(value => value.EventFields![1].Value), Is.All.EqualTo(method));
        Assert.That(events.Select(value => value.EventFields![2].GetStatusCode()), Is.EqualTo(new[] { UaStatusCodes.Good, expectedBad }));
        Assert.That(events.Select(value => value.EventFields![3].Value), Is.EqualTo(new[] { "control-ok", "control-bad" }));
        Assert.That(events.Select(value => value.EventFields![4].Value), Is.All.EqualTo(client.ApplicationUri));
    }

    /// <summary>关联身份由实际RequestHeader传入，不能用直接调用审计帮助函数代替线上Call。</summary>
    private static async Task<CallMethodResult> Call(UaClient client, UaNodeId conditionId, UaNodeId method, string auditId, UaVariant[] inputs, CancellationToken token)
    {
        var response = await client.CallAsync(new CallRequest
        {
            RequestHeader = new RequestHeader { AuditEntryId = auditId },
            MethodsToCall = new[]
            { new CallMethodRequest { ObjectId = conditionId, MethodId = method, InputArguments = inputs } }
        }, token);
        return response.Results!.Single();
    }

    /// <summary>选取真实安装的标准审计字段，协议筛选与读取共用相同声明身份。</summary>
    private static SimpleAttributeOperand Field(UaNodeId owner, string name)
        => new() { TypeDefinitionId = owner, AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, name) } };
}
