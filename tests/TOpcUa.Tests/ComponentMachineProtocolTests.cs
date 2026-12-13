using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>组件内的机器通过真实TCP独立授权、调用、发布及读取，协议结果不借用内存转换作为预期。</summary>
public sealed class ComponentMachineProtocolTests
{
    /// <summary>真实类型方法只推进实际ObjectId来源，省略可选输入、Guard写入、事件来源及兄弟坏品质均逐项核对。</summary>
    [Test]
    public async Task ComponentMachineMethodsAndEventsUseTheirActualInstanceOverTcp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock); var outer = new StateMachineMemberTestModel(server);
        var inner = new StateMachineTestModel(server, "component-protocol", expression: true, optional: true, unbound: true);
        ComponentMachineTests.AddController(server, outer.BaseType, inner.TypeId);
        var root = ComponentMachineTests.Create(outer); var first = root.GetComponentMachine(StateMachineMemberTestModel.First, ComponentMachineTests.ControllerName);
        first.Activate();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { TimeProvider = clock };
        await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 10,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, timeout.Token);
        Assert.That(subscription.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var filter = new EventFilter
        {
            SelectClauses = new[] { Field("SourceNode"), Field("Transition", "Id"),
            Field("FromState", "Id"), Field("ToState", "Id") }
        };
        var monitor = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server,
                AttributeId = UaAttributeIds.EventNotifier }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = EventHandle, QueueSize = 8, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(filter) } } }
        }, timeout.Token);
        Assert.That(monitor.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(monitor.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var refused = await Call(client, first.NodeId, inner.MethodId, timeout.Token);
        Assert.That(refused.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        var input = StateMachineTestModel.Resolve(server, first.NodeId, StateMachineTestModel.InputName);
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = input.NodeId,
            AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromBoolean(true)) } }
        }, timeout.Token);
        Assert.That(written.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var called = await Call(client, first.NodeId, inner.MethodId, timeout.Token);
        Assert.That(called.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var second = root.GetComponentMachine(StateMachineMemberTestModel.Second, ComponentMachineTests.ControllerName);
        var rootState = StateMachineTestModel.Resolve(server, root.NodeId, new UaQualifiedName(0, "CurrentState"));
        var secondState = StateMachineTestModel.Resolve(server, second.NodeId, new UaQualifiedName(0, "CurrentState"));
        var firstState = StateMachineTestModel.Resolve(server, first.NodeId, new UaQualifiedName(0, "CurrentState"), new UaQualifiedName(0, "Id"));
        var response = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { rootState, secondState, firstState }
            .Select(node => new ReadValueId { NodeId = node.NodeId, AttributeId = UaAttributeIds.Value }).ToArray()
        }, timeout.Token);
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results!.Select(value => value.StatusCode), Is.EqualTo(new[] { UaStatusCodes.BadStateNotActive,
            UaStatusCodes.BadStateNotActive, UaStatusCodes.Good }));
        Assert.That(response.Results![2].Value!.Value.Value, Is.EqualTo(inner.ReadyId));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var published = await client.PublishAsync(new PublishRequest(), timeout.Token);
        Assert.That(published.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var events = published.NotificationMessage.NotificationData!.Select(value => UaMessageEncoding.DecodeExtension(value))
            .OfType<EventNotificationList>().SelectMany(value => value.Events!).ToArray();
        Assert.That(events, Has.Length.EqualTo(1)); Assert.That(events[0].ClientHandle, Is.EqualTo(EventHandle));
        Assert.That(events[0].EventFields!.Select(value => value.Value), Is.EqualTo(new object[] {
            first.NodeId, inner.StartId, inner.InitialId, inner.ReadyId }));
        var wrong = await Call(client, second.NodeId, StateMachineTestModel.Resolve(server, first.NodeId, StateMachineTestModel.ProceedName).NodeId, timeout.Token);
        Assert.That(wrong.StatusCode, Is.EqualTo(UaStatusCodes.BadMethodInvalid));
        first.Transition(inner.BackId);
        Assert.That((await Call(client, first.NodeId, inner.MethodId, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>事件句柄只标识测试客户端订阅，不与任何标准数值身份混用。</summary>
    private const uint EventHandle = 157;

    /// <summary>类型方法调用使用真实标准服务，并检查服务结果后才消费逐项结果。</summary>
    private static async Task<CallMethodResult> Call(UaClient client, UaNodeId owner, UaNodeId method, CancellationToken token)
    {
        var response = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest {
            ObjectId = owner, MethodId = method } }
        }, token);
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results, Has.Length.EqualTo(1)); return response.Results![0];
    }

    /// <summary>事件字段路径按标准TransitionEventType定义，来源必须为真正内嵌机器实例。</summary>
    private static SimpleAttributeOperand Field(params string[] path) => new()
    {
        TypeDefinitionId = UaNodeIds.TransitionEventType,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = path.Select(name => new UaQualifiedName(0, name)).ToArray()
    };
}
