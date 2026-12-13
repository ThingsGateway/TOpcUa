using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>独立有限状态机通过真实Foundation TCP验证写入、类型方法解析、标准动态字段、采样和转换事件。</summary>
public sealed class StateMachineProtocolTests
{
    /// <summary>客户端写入实例Guard输入后调用类型方法，事件和数据通知保留真实机器来源及首次声明状态、转换身份。</summary>
    [Test]
    public async Task RealTcpCallsAndNotificationsUseTheStandardStateMachineContract()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var model = new StateMachineTestModel(server, "tcp-machine", expression: true, optional: true);
        var machine = model.Create();
        machine.Activate();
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
        Assert.That(subscription.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var stateId = StateMachineTestModel.Resolve(server, machine.NodeId, new UaQualifiedName(0, "CurrentState"), new UaQualifiedName(0, "Id")).NodeId;
        var filter = new EventFilter
        {
            SelectClauses = new[] { Field("SourceNode"),
            Field("FromState"), Field("FromState", "Id"), Field("FromState", "Name"), Field("FromState", "Number"), Field("FromState", "EffectiveDisplayName"),
            Field("ToState"), Field("ToState", "Id"), Field("ToState", "Name"), Field("ToState", "Number"), Field("ToState", "EffectiveDisplayName"),
            Field("Transition"), Field("Transition", "Id"), Field("Transition", "Name"), Field("Transition", "Number"),
            Field("Transition", "TransitionTime"), Field("Transition", "EffectiveTransitionTime") }
        };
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
        Assert.That(monitored.Results!.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        var refused = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = machine.NodeId,
            MethodId = model.MethodId } }
        }, timeout.Token);
        Assert.That(refused.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        var input = StateMachineTestModel.Resolve(server, machine.NodeId, StateMachineTestModel.InputName);
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = input.NodeId,
            AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromBoolean(true)) } }
        }, timeout.Token);
        Assert.That(written.Results!.Single(), Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromMilliseconds(25));
        var called = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = machine.NodeId,
            MethodId = model.MethodId, InputArguments = new[] { UaVariant.FromUInt32(5) } } }
        }, timeout.Token);
        Assert.That(called.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[] {
            new ReadValueId { NodeId = stateId, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = StateMachineTestModel.Resolve(server, machine.NodeId, new UaQualifiedName(0, "LastTransition"),
                new UaQualifiedName(0, "Number")).NodeId, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(read.Results!.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results![0].Value!.Value.Value, Is.EqualTo(model.ReadyId));
        Assert.That(read.Results![0].SourceTimestamp, Is.EqualTo(clock.GetUtcNow().UtcDateTime));
        Assert.That(read.Results![1].Value!.Value.GetUInt32(), Is.EqualTo(StateMachineTestModel.StartNumber));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var publish = await client.PublishAsync(new PublishRequest(), timeout.Token);
        Assert.That(publish.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var bodies = publish.NotificationMessage.NotificationData!.Select(value => UaMessageEncoding.DecodeExtension(value)).ToArray();
        var events = bodies.OfType<EventNotificationList>().SelectMany(value => value.Events!).ToArray();
        Assert.That(events, Has.Length.EqualTo(1));
        Assert.That(events[0].ClientHandle, Is.EqualTo(71u));
        var fields = events[0].EventFields!;
        Assert.That(fields.Select(static value => value.Value), Is.EqualTo(new object[] { machine.NodeId,
            new UaLocalizedText("Initial"), model.InitialId, StateMachineTestModel.InitialName, StateMachineTestModel.InitialNumber, new UaLocalizedText("Initial"),
            new UaLocalizedText("Ready"), model.ReadyId, StateMachineTestModel.ReadyName, StateMachineTestModel.ReadyNumber, new UaLocalizedText("Ready"),
            new UaLocalizedText("Start"), model.StartId, StateMachineTestModel.StartName, StateMachineTestModel.StartNumber,
            machine.Current.TransitionTime, machine.Current.TransitionTime }));
        var data = bodies.OfType<DataChangeNotification>().SelectMany(value => value.MonitoredItems!).ToArray();
        Assert.That(data.Select(value => value.ClientHandle), Is.All.EqualTo(83u));
        Assert.That(data.Select(value => value.Value.Value?.Value), Does.Contain(model.ReadyId));
        var stopped = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = machine.NodeId,
            MethodId = model.MethodId } }
        }, timeout.Token);
        Assert.That(stopped.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadNotExecutable));
    }

    /// <summary>标准TransitionEventType声明包含基础事件与状态机字段，限定名不依赖业务命名空间。</summary>
    private static SimpleAttributeOperand Field(params string[] path) => new()
    {
        TypeDefinitionId = UaNodeIds.TransitionEventType,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = path.Select(name => new UaQualifiedName(0, name)).ToArray()
    };
}
