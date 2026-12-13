using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>层级状态机通过真实TCP检验子机Call、跨层事件来源和后代品质采样。</summary>
public sealed class HierarchicalStateMachineProtocolTests
{
    /// <summary>子机本地边沿报告子机SourceNode，返回父状态的边沿报告父机来源及子状态规范Id，后代采样随后停用。</summary>
    [Test]
    public async Task TcpCallsAndNotificationsPreserveCrossLevelSourcesAndInactiveQuality()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var model = new HierarchicalStateMachineTestModel(server);
        var root = model.Create(); root.Activate(); root.Transition(model.Outer.StartId);
        var left = root.GetSubmachine(HierarchicalStateMachineTestModel.LeftName);
        var stateId = StateMachineTestModel.Resolve(server, left.NodeId, new UaQualifiedName(0, "CurrentState"), new UaQualifiedName(0, "Id")).NodeId;
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { TimeProvider = clock };
        await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 10,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, timeout.Token);
        Assert.That(subscription.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var filter = new EventFilter { SelectClauses = new[] { Field("SourceNode"), Field("Transition", "Id"), Field("FromState", "Id"), Field("ToState", "Id") } };
        var monitored = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] {
                new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                    MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters { ClientHandle = 71, QueueSize = 16,
                        DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(filter) } },
                new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = stateId, AttributeId = UaAttributeIds.Value },
                    MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters { ClientHandle = 83, SamplingInterval = 0,
                        QueueSize = 16, DiscardOldest = true } } }
        }, timeout.Token);
        Assert.That(monitored.Results!.Select(item => item.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        var result = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = left.NodeId,
            MethodId = model.Left.MethodId } }
        }, timeout.Token);
        Assert.That(result.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var first = await client.PublishAsync(new PublishRequest(), timeout.Token);
        var firstEvents = Events(first);
        Assert.That(firstEvents, Has.Length.EqualTo(2));
        foreach (var item in firstEvents)
            Assert.That(item.EventFields!.Select(field => field.Value), Is.EqualTo(new object[] { left.NodeId, model.Left.StartId, model.Left.InitialId, model.Left.ReadyId }));
        var read = await client.ReadAsync(new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = stateId, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
        Assert.That(read.Results!.Single().Value!.Value.Value, Is.EqualTo(model.Left.ReadyId));
        var returned = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = root.NodeId,
            MethodId = model.JumpId } }
        }, timeout.Token);
        Assert.That(returned.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var second = await client.PublishAsync(new PublishRequest(), timeout.Token);
        var secondEvents = Events(second);
        Assert.That(secondEvents, Has.Length.EqualTo(1));
        Assert.That(secondEvents[0].EventFields!.Select(field => field.Value),
            Is.EqualTo(new object[] { root.NodeId, model.LeaveId, model.Left.ReadyId, model.Outer.InitialId }));
        var values = second.NotificationMessage.NotificationData!.Select(value => UaMessageEncoding.DecodeExtension(value)).OfType<DataChangeNotification>()
            .SelectMany(notification => notification.MonitoredItems!).Where(item => item.ClientHandle == 83).ToArray();
        Assert.That(values.Select(item => item.Value.StatusCode), Does.Contain(UaStatusCodes.BadStateNotActive));
        var inactive = await client.ReadAsync(new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = stateId, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
        Assert.That(inactive.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadStateNotActive));
        var refused = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = left.NodeId,
            MethodId = model.Left.MethodId } }
        }, timeout.Token);
        Assert.That(refused.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadNotExecutable));
        root.Transition(model.Outer.StartId);
        var recovered = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = left.NodeId,
            MethodId = model.Left.MethodId } }
        }, timeout.Token);
        Assert.That(recovered.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(left.Current.StateId, Is.EqualTo(model.Left.ReadyId));
    }

    /// <summary>只从真实Publish正文解码事件，避免以内存事件回调冒充线上互通证据。</summary>
    private static EventFieldList[] Events(PublishResponse response)
    {
        Assert.That(response.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        return response.NotificationMessage.NotificationData!.Select(value => UaMessageEncoding.DecodeExtension(value)).OfType<EventNotificationList>()
            .SelectMany(notification => notification.Events!).ToArray();
    }

    /// <summary>标准状态机事件字段的每段BrowseName都属于命名空间零。</summary>
    private static SimpleAttributeOperand Field(params string[] path) => new()
    {
        TypeDefinitionId = UaNodeIds.TransitionEventType,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = path.Select(name => new UaQualifiedName(0, name)).ToArray()
    };
}
