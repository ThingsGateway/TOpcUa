using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>指标的标准方法、名义类型和审计通过真实Foundation TCP核对，动态读取还须脱离条件写入锁。</summary>
public sealed class AlarmMetricsProtocolTests
{
    /// <summary>标准声明及实例Reset均严格拒绝多余输入，成功后重建基线并报告准确的请求身份；源生成客户端也走同一线上合同。</summary>
    [TestCase(false, TestName = "AlarmMetricsReset_Standard")]
    [TestCase(true, TestName = "AlarmMetricsReset_Instance")]
    public async Task ResetReadAndAuditPreserveTheActualWireContract(bool instance)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new AlarmRateClock();
        await using var server = new UaServer(timeProvider: clock) { Auditing = true };
        var metrics = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("tcp-metrics", 1), Name = "tcp-metrics", Rate = 2 });
        var alarm = server.Conditions.Create(new UaConditionOptions { NodeId = new("tcp-alarm", 1), Name = "tcp-alarm" });
        alarm.SetActive(true);
        clock.Advance(TimeSpan.FromSeconds(7));
        var method = instance ? AlarmTypeTestModel.Resolve(server, metrics.NodeId, "Reset") : UaNodeIds.AlarmMetricsTypeReset;
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { TimeProvider = clock };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var countId = AlarmTypeTestModel.Resolve(server, metrics.NodeId, "AlarmCount");
        var activeId = AlarmTypeTestModel.Resolve(server, metrics.NodeId, "MaximumActiveState");
        var startId = AlarmTypeTestModel.Resolve(server, metrics.NodeId, "StartTime");
        var rateId = AlarmTypeTestModel.Resolve(server, metrics.NodeId, "CurrentAlarmRate", "Rate");
        var initial = await Read(client, timeout.Token, (countId, UaAttributeIds.Value), (activeId, UaAttributeIds.Value),
            (startId, UaAttributeIds.Value), (rateId, UaAttributeIds.Value), (activeId, UaAttributeIds.DataType), (startId, UaAttributeIds.DataType));
        Assert.That(initial[0].GetUInt32(), Is.EqualTo(1));
        Assert.That(initial[1].GetDouble(), Is.EqualTo(7000));
        Assert.That(initial[2].Value, Is.EqualTo(metrics.Current.StartTime));
        Assert.That(initial[3].GetUInt16(), Is.EqualTo(2));
        Assert.That(initial[4].Value, Is.EqualTo(UaNodeIds.Duration));
        Assert.That(initial[5].Value, Is.EqualTo(UaNodeIds.UtcTime));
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
                FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new UaVariant(UaBuiltInType.NodeId, UaNodeIds.AuditUpdateMethodEventType) }) } } }
            }
        };
        var monitored = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = 73, QueueSize = 8, DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(filter) }
            } }
        }, timeout.Token);
        Assert.That(monitored.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Call(client, metrics.NodeId, method, "metrics-bad", new[] { UaVariant.FromInt32(1) }, timeout.Token)).StatusCode,
            Is.EqualTo(UaStatusCodes.BadTooManyArguments));
        Assert.That((await Read(client, timeout.Token, (countId, UaAttributeIds.Value)))[0].GetUInt32(), Is.EqualTo(1));
        Assert.That((await Call(client, UaNodeIds.Server, method, "wrong-object", Array.Empty<UaVariant>(), timeout.Token)).StatusCode,
            Is.EqualTo(UaStatusCodes.BadMethodInvalid));
        Assert.That(metrics.Current.AlarmCount, Is.EqualTo(1));
        Assert.That((await Call(client, metrics.NodeId, method, "metrics-ok", Array.Empty<UaVariant>(), timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var reset = await Read(client, timeout.Token, (countId, UaAttributeIds.Value), (activeId, UaAttributeIds.Value), (startId, UaAttributeIds.Value));
        Assert.That(reset[0].GetUInt32(), Is.Zero);
        Assert.That(reset[1].GetDouble(), Is.Zero);
        Assert.That(reset[2].Value, Is.EqualTo(clock.GetUtcNow().UtcDateTime));
        Assert.That(alarm.Current.Active && !alarm.Current.Acked, Is.True);
        alarm.SetActive(false);
        alarm.SetActive(true);
        await new UaConditionClient(client).ResetMetricsAsync(metrics.NodeId, timeout.Token);
        Assert.That((await Read(client, timeout.Token, (countId, UaAttributeIds.Value)))[0].GetUInt32(), Is.Zero);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var events = new List<EventFieldList>();
        while (events.Count < 3)
        {
            var published = await client.PublishAsync(new PublishRequest(), timeout.Token);
            foreach (var extension in published.NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>())
                if (UaMessageEncoding.DecodeExtension(extension) is EventNotificationList notification) events.AddRange(notification.Events!);
        }
        Assert.That(events, Has.Count.EqualTo(3));
        Assert.That(events.Select(value => value.EventFields![0].Value), Is.All.EqualTo(UaNodeIds.AuditUpdateMethodEventType));
        Assert.That(events.Select(value => value.EventFields![1].Value), Is.EqualTo(new[] { method, method, UaNodeIds.AlarmMetricsTypeReset }));
        Assert.That(events.Select(value => value.EventFields![2].GetStatusCode()), Is.EqualTo(new[] { UaStatusCodes.BadTooManyArguments, UaStatusCodes.Good, UaStatusCodes.Good }));
        Assert.That(events.Take(2).Select(value => value.EventFields![3].Value), Is.EqualTo(new[] { "metrics-bad", "metrics-ok" }));
        Assert.That(events.Select(value => value.EventFields![4].Value), Is.All.EqualTo(client.ApplicationUri));
    }

    /// <summary>真实角色禁止Call但保留Read，拒绝后计数不变；本地预取消不调业务，后继有权限客户端仍可成功复位。</summary>
    [Test]
    public async Task PermissionAndCancellationFailuresLeaveMetricsIntactAndAllowAValidRetry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var readerRole = new UaNodeId("metrics-reader", 1);
        var writerRole = new UaNodeId("metrics-writer", 1);
        await using var server = new UaServer
        {
            Authorization = new UaAuthorizationOptions
            {
                ResolveRoles = principal => new[] { principal.ApplicationUri == "urn:metrics:writer" ? writerRole : readerRole }
            }
        };
        var metrics = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions
        {
            NodeId = new("protected-metrics", 1),
            Name = "protected-metrics",
            NodeOptions = new UaNodeOptions
            {
                RolePermissions = new[]
            {
                new RolePermissionType { RoleId = readerRole, Permissions = PermissionType.Read | PermissionType.Browse },
                new RolePermissionType { RoleId = writerRole, Permissions = PermissionType.Read | PermissionType.Browse | PermissionType.Call }
            }
            }
        });
        server.Conditions.Create(new UaConditionOptions { NodeId = new("protected-alarm", 1), Name = "protected-alarm" }).SetActive(true);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var reader = new UaClient();
        await reader.ConnectAsync(endpoint, timeout.Token);
        await reader.OpenSessionAsync(timeout.Token);
        Assert.That((await Call(reader, metrics.NodeId, UaNodeIds.AlarmMetricsTypeReset, "denied", Array.Empty<UaVariant>(), timeout.Token)).StatusCode,
            Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var count = AlarmTypeTestModel.Resolve(server, metrics.NodeId, "AlarmCount");
        Assert.That((await Read(reader, timeout.Token, (count, UaAttributeIds.Value)))[0].GetUInt32(), Is.EqualTo(1));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThatAsync(async () => await server.AddressSpace.CallAsync(new CallMethodRequest
        {
            ObjectId = metrics.NodeId,
            MethodId = UaNodeIds.AlarmMetricsTypeReset
        }, canceled.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(metrics.Current.AlarmCount, Is.EqualTo(1));
        await using var writer = new UaClient { ApplicationUri = "urn:metrics:writer" };
        await writer.ConnectAsync(endpoint, timeout.Token);
        await writer.OpenSessionAsync(timeout.Token);
        await new UaConditionClient(writer).ResetMetricsAsync(metrics.NodeId, timeout.Token);
        Assert.That((await Read(reader, timeout.Token, (count, UaAttributeIds.Value)))[0].GetUInt32(), Is.Zero);
    }

    /// <summary>条件审批实际占用写入目录时另一个TCP读取仍完成；审批随后安装组并正常提交，不能用整体业务卡住伪造无副作用。</summary>
    [Test]
    public async Task DynamicTcpReadCompletesWhileAConditionApprovalOwnsTheDirectory()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        await using var server = new UaServer();
        var metrics = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("busy-metrics", 1), Name = "busy-metrics" });
        var alarm = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("busy-alarm", 1),
            Name = "busy-alarm",
            OperationHandler = (_, token) =>
            {
                entered.Set();
                release.Wait(token);
                server.Conditions.CreateGroup(new UaAlarmGroupOptions { NodeId = new("approval-group", 1), Name = "approval-group" });
                return UaStatusCodes.Good;
            }
        });
        alarm.SetActive(true);
        var count = AlarmTypeTestModel.Resolve(server, metrics.NodeId, "AlarmCount");
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var approval = Task.Run(async () => await server.AddressSpace.CallAsync(new CallMethodRequest
        {
            ObjectId = alarm.NodeId,
            MethodId = UaNodeIds.AlarmConditionTypeSuppress
        }, timeout.Token), timeout.Token);
        try
        {
            Assert.That(entered.Wait(TimeSpan.FromSeconds(5), timeout.Token), Is.True);
            var read = await Read(client, timeout.Token, (count, UaAttributeIds.Value));
            Assert.That(read[0].GetUInt32(), Is.EqualTo(1));
            Assert.That(approval.IsCompleted, Is.False);
        }
        finally { release.Set(); }
        Assert.That((await approval.WaitAsync(timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(alarm.Current.Suppressed, Is.True);
        Assert.That(server.AddressSpace.TryGetNode(new UaNodeId("approval-group", 1), out _), Is.True);
        await new UaConditionClient(client).ResetMetricsAsync(metrics.NodeId, timeout.Token);
        Assert.That(metrics.Current.AlarmCount, Is.Zero);
    }

    /// <summary>读取保留服务和逐项状态校验，缺失正文不能被零值当作成功。</summary>
    private static async Task<UaVariant[]> Read(UaClient client, CancellationToken token, params (UaNodeId Node, uint Attribute)[] fields)
    {
        var response = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = fields.Select(field => new ReadValueId
            { NodeId = field.Node, AttributeId = field.Attribute }).ToArray()
        }, token);
        Assert.That(response.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results, Has.Length.EqualTo(fields.Length));
        var values = response.Results!;
        Assert.That(values.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(values.Select(value => value.Value), Is.All.Not.Null);
        return values.Select(value => value.Value!.Value).ToArray();
    }

    /// <summary>实际RequestHeader传递审计关联身份，标准与实例调用保留客户端请求的MethodId。</summary>
    private static async Task<CallMethodResult> Call(UaClient client, UaNodeId target, UaNodeId method, string auditId, UaVariant[] inputs, CancellationToken token)
    {
        var response = await client.CallAsync(new CallRequest
        {
            RequestHeader = new RequestHeader { AuditEntryId = auditId },
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = target, MethodId = method, InputArguments = inputs } }
        }, token);
        Assert.That(response.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        return response.Results!.Single();
    }

    /// <summary>事件字段使用源生成标准声明和浏览名解析，审计类型筛选沿真实继承图执行。</summary>
    private static SimpleAttributeOperand Field(UaNodeId owner, string name)
        => new() { TypeDefinitionId = owner, AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, name) } };
}
