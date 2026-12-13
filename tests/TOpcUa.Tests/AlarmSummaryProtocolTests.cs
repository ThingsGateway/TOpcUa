using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>告警汇总通过真实Foundation TCP验证标准浏览、名义类型、只读权限、动态采样及写入占用期间的读取。</summary>
public sealed class AlarmSummaryProtocolTests
{
    /// <summary>客户端可浏览六个标准属性，读取名义数据类型，并订阅动态掩码和数量；远端写入不能覆盖宿主统计。</summary>
    [Test]
    public async Task StandardBrowseReadAndDataChangesPreserveNominalTypesAndReadOnlyState()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var summary = server.Conditions.CreateSummary(new UaAlarmSummaryOptions { NodeId = new("tcp-summary", 1), Name = "tcp-summary" });
        var alarm = server.Conditions.Create(new UaConditionOptions { NodeId = new("tcp-alarm", 1), Name = "tcp-alarm" });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { TimeProvider = clock };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var browse = await client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[] { new BrowseDescription
        {
            NodeId = summary.NodeId, BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = UaNodeIds.HasProperty,
            IncludeSubtypes = true, ResultMask = UaBrowseResultMasks.All
        } }
        }, timeout.Token);
        Assert.That(browse.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(browse.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var properties = browse.Results![0].References!;
        Assert.That(properties.Select(item => item.BrowseName.Name), Is.EquivalentTo(new[]
            { "HighestActiveSeverity", "HighestUnackSeverity", "ActiveCount", "UnacknowledgedCount", "UnconfirmedCount", "Filter" }));
        Assert.That(properties.Select(item => item.ReferenceTypeId), Is.All.EqualTo(UaNodeIds.HasProperty));
        var count = properties.Single(item => item.BrowseName.Name == "ActiveCount").NodeId.NodeId;
        var filter = properties.Single(item => item.BrowseName.Name == "Filter").NodeId.NodeId;
        var initial = await Read(client, timeout.Token, (summary.NodeId, UaAttributeIds.Value), (summary.NodeId, UaAttributeIds.DataType),
            (filter, UaAttributeIds.DataType), (filter, UaAttributeIds.Value), (count, UaAttributeIds.DataType));
        Assert.That(initial[0].GetUInt16(), Is.Zero);
        Assert.That(initial[1].Value, Is.EqualTo(UaNodeIds.AlarmMask));
        Assert.That(initial[2].Value, Is.EqualTo(UaNodeIds.ContentFilter));
        Assert.That(initial[3].Value, Is.EqualTo(default(UaExtensionObject)));
        Assert.That(initial[4].Value, Is.EqualTo(UaNodeIds.UInt32));
        var parent = await client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[] { new BrowseDescription
            { NodeId = summary.NodeId, BrowseDirection = BrowseDirection.Inverse, ReferenceTypeId = UaNodeIds.HasComponent, ResultMask = UaBrowseResultMasks.All } }
        }, timeout.Token);
        Assert.That(parent.Results!.Single().References!.Single().NodeId.NodeId, Is.EqualTo(UaNodeIds.Server));
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 10,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, timeout.Token);
        Assert.That(subscription.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var monitored = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[]
            {
                Monitored(summary.NodeId, 1), Monitored(count, 2)
            }
        }, timeout.Token);
        Assert.That(monitored.Results!.Select(item => item.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        server.Subscriptions.ProcessDueWork();
        var first = await Changes(client, timeout.Token);
        Assert.That(first.Single(item => item.ClientHandle == 1).Value.Value!.Value.GetUInt16(), Is.Zero);
        Assert.That(first.Single(item => item.ClientHandle == 2).Value.Value!.Value.GetUInt32(), Is.Zero);
        alarm.SetActive(true, severity: 700);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        server.Subscriptions.ProcessDueWork();
        var changed = await Changes(client, timeout.Token);
        Assert.That(changed.Single(item => item.ClientHandle == 1).Value.Value!.Value.GetUInt16(), Is.EqualTo((ushort)(AlarmMask.Active | AlarmMask.Unacknowledged)));
        Assert.That(changed.Single(item => item.ClientHandle == 2).Value.Value!.Value.GetUInt32(), Is.EqualTo(1));
        Assert.That(changed.Select(item => item.Value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        var writes = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
        {
            new WriteValue { NodeId = summary.NodeId, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromUInt16(0)) },
            new WriteValue { NodeId = count, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromUInt32(99)) },
            new WriteValue { NodeId = filter, AttributeId = UaAttributeIds.Value,
                Value = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(new ContentFilter()))) }
        }
        }, timeout.Token);
        Assert.That(writes.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(writes.Results, Is.All.EqualTo(UaStatusCodes.BadNotWritable));
        Assert.That((await Read(client, timeout.Token, (count, UaAttributeIds.Value)))[0].GetUInt32(), Is.EqualTo(1));
        await new UaConditionClient(client).AcknowledgeAsync(alarm.NodeId, alarm.Current.EventId.ToArray(), default, timeout.Token);
        alarm.SetActive(false);
        Assert.That((await Read(client, timeout.Token, (summary.NodeId, UaAttributeIds.Value)))[0].GetUInt16(), Is.Zero);
        alarm.SetActive(true);
        Assert.That((await Read(client, timeout.Token, (count, UaAttributeIds.Value)))[0].GetUInt32(), Is.EqualTo(1));
    }

    /// <summary>汇总和属性继承同一角色边界，拒绝读与监控后有权限客户端仍可读取宿主的真实后继状态。</summary>
    [Test]
    public async Task RoleRestrictionsProtectTheRootAndPropertiesWithoutChangingStatistics()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var role = new UaNodeId("summary-reader", 1);
        await using var server = new UaServer
        {
            Authorization = new UaAuthorizationOptions
            { ResolveRoles = principal => principal.ApplicationUri == "urn:summary:reader" ? new[] { role } : Array.Empty<UaNodeId>() }
        };
        var summary = server.Conditions.CreateSummary(new UaAlarmSummaryOptions
        {
            NodeId = new("protected-summary", 1),
            Name = "protected-summary",
            NodeOptions = new UaNodeOptions { RolePermissions = new[] { new RolePermissionType { RoleId = role, Permissions = PermissionType.Browse | PermissionType.Read } } }
        });
        var count = AlarmTypeTestModel.Resolve(server, summary.NodeId, "ActiveCount");
        var alarm = server.Conditions.Create(new UaConditionOptions { NodeId = new("protected-source", 1), Name = "protected-source" });
        alarm.SetActive(true);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var denied = new UaClient();
        await denied.ConnectAsync(endpoint, timeout.Token);
        await denied.OpenSessionAsync(timeout.Token);
        var read = await denied.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = summary.NodeId, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = count, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(read.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results!.Select(item => item.StatusCode), Is.All.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var subscription = await denied.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 10,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, timeout.Token);
        var monitored = await denied.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { Monitored(summary.NodeId, 1), Monitored(count, 2) }
        }, timeout.Token);
        Assert.That(monitored.Results!.Select(item => item.StatusCode), Is.All.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(summary.Current.ActiveCount, Is.EqualTo(1));
        await using var reader = new UaClient { ApplicationUri = "urn:summary:reader" };
        await reader.ConnectAsync(endpoint, timeout.Token);
        await reader.OpenSessionAsync(timeout.Token);
        Assert.That((await Read(reader, timeout.Token, (count, UaAttributeIds.Value)))[0].GetUInt32(), Is.EqualTo(1));
        alarm.SetActive(false);
        Assert.That((await Read(reader, timeout.Token, (count, UaAttributeIds.Value)))[0].GetUInt32(), Is.Zero);
    }

    /// <summary>审批实际占用告警写入协调锁时，TCP读取和动态采样仍能结束；释放审批后模型更新与后继状态都须正常。</summary>
    [Test]
    public async Task DynamicTcpReadAndSamplingCompleteWhileAnApprovalOwnsTheWriteCoordinator()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var summary = server.Conditions.CreateSummary(new UaAlarmSummaryOptions { NodeId = new("busy-summary", 1), Name = "busy-summary" });
        var alarm = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("busy-source", 1),
            Name = "busy-source",
            OperationHandler = (_, token) =>
        {
            entered.Set();
            release.Wait(token);
            server.Conditions.CreateGroup(new UaAlarmGroupOptions { NodeId = new("summary-approval-group", 1), Name = "summary-approval-group" });
            return UaStatusCodes.Good;
        }
        });
        alarm.SetActive(true);
        var count = AlarmTypeTestModel.Resolve(server, summary.NodeId, "ActiveCount");
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { TimeProvider = clock };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 10,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, timeout.Token);
        var monitored = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { Monitored(count, 1) }
        }, timeout.Token);
        Assert.That(monitored.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var approval = Task.Run(async () => await server.AddressSpace.CallAsync(new CallMethodRequest
        {
            ObjectId = alarm.NodeId,
            MethodId = UaNodeIds.AlarmConditionTypeSuppress
        }, timeout.Token), timeout.Token);
        try
        {
            Assert.That(entered.Wait(TimeSpan.FromSeconds(5), timeout.Token), Is.True);
            Assert.That((await Read(client, timeout.Token, (count, UaAttributeIds.Value)))[0].GetUInt32(), Is.EqualTo(1));
            clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Run(() => server.Subscriptions.ProcessDueWork(), timeout.Token).WaitAsync(timeout.Token);
            Assert.That((await Changes(client, timeout.Token)).Single().Value.Value!.Value.GetUInt32(), Is.EqualTo(1));
            Assert.That(approval.IsCompleted, Is.False);
        }
        finally { release.Set(); }
        Assert.That((await approval.WaitAsync(timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(alarm.Current.Suppressed, Is.True);
        Assert.That(server.AddressSpace.TryGetNode(new UaNodeId("summary-approval-group", 1), out _), Is.True);
        alarm.SetActive(false);
        Assert.That((await Read(client, timeout.Token, (count, UaAttributeIds.Value)))[0].GetUInt32(), Is.Zero);
    }

    /// <summary>监控只采样真实动态变量，足够队列保存初值和本例全部边沿。</summary>
    private static MonitoredItemCreateRequest Monitored(UaNodeId node, uint handle) => new()
    {
        ItemToMonitor = new ReadValueId { NodeId = node, AttributeId = UaAttributeIds.Value },
        MonitoringMode = MonitoringMode.Reporting,
        RequestedParameters = new MonitoringParameters { ClientHandle = handle, SamplingInterval = 10, QueueSize = 8, DiscardOldest = true }
    };

    /// <summary>每次Publish须有真实数据通知和Good服务状态，不能用保活或空数组代替采样成功。</summary>
    private static async Task<MonitoredItemNotification[]> Changes(UaClient client, CancellationToken token)
    {
        while (true)
        {
            var published = await client.PublishAsync(new PublishRequest(), token);
            Assert.That(published.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
            var values = (published.NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>())
                .Select(item => UaMessageEncoding.DecodeExtension(item)).OfType<DataChangeNotification>()
                .SelectMany(item => item.MonitoredItems ?? Array.Empty<MonitoredItemNotification>()).ToArray();
            if (values.Length != 0) return values;
        }
    }

    /// <summary>逐项核对协议结果和正文，不把缺失字段或访问失败当作空汇总。</summary>
    private static async Task<UaVariant[]> Read(UaClient client, CancellationToken token, params (UaNodeId Node, uint Attribute)[] fields)
    {
        var response = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = fields.Select(field => new ReadValueId
            { NodeId = field.Node, AttributeId = field.Attribute }).ToArray()
        }, token);
        Assert.That(response.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results, Has.Length.EqualTo(fields.Length));
        Assert.That(response.Results!.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results!.Select(value => value.Value), Is.All.Not.Null);
        return response.Results!.Select(value => value.Value!.Value).ToArray();
    }
}
