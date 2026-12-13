using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>转换效果经真实Foundation TCP检查状态变量、事件投递、Retain清理及原确认事件身份。</summary>
public sealed class AlarmTransitionProtocolTests
{
    /// <summary>真实客户端收到启禁及抑制边沿，禁用带Retain=false，启用保留活动输入并允许用原EventId确认。</summary>
    [Test]
    public async Task AlarmEffectsPublishActualControlEdgesAndPreserveTheOriginalAcknowledgement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var alarm = AlarmTransitionTestModel.Alarm(server, "tcp-effect-alarm");
        var controls = new[] { UaNodeIds.HasEffectDisable, UaNodeIds.HasEffectEnable, UaNodeIds.HasEffectSuppressed, UaNodeIds.HasEffectUnsuppressed };
        var machines = controls.Select((effect, index) =>
        {
            var pair = AlarmTransitionTestModel.Machine(server, "tcp-machine-" + index);
            AlarmTransitionTestModel.Link(server, pair.Transition.NodeId, effect, alarm.NodeId);
            return pair;
        }).ToArray();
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
        var filter = new EventFilter
        {
            SelectClauses = new[] { Field("EnabledState", "Id"), Field("ActiveState", "Id"),
            Field("SuppressedState", "Id"), Field("Retain"), Field("EventId") }
        };
        var monitored = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[]
        { new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
            MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters { ClientHandle = 1, QueueSize = 16,
                DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(filter) } } }
        }, timeout.Token);
        Assert.That(monitored.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var original = alarm.SetActive(true);
        foreach (var pair in machines)
        {
            clock.Advance(TimeSpan.FromMilliseconds(10));
            Assert.That(server.Conditions.ApplyTransitionEffects(pair.Machine.NodeId, pair.Transition.NodeId), Is.EqualTo(1));
            var state = await client.ReadAsync(new ReadRequest
            {
                NodesToRead = new[] { new ReadValueId
                { NodeId = AlarmTypeTestModel.Resolve(server, alarm.NodeId, "EnabledState", "Id"), AttributeId = UaAttributeIds.Value },
                new ReadValueId { NodeId = AlarmTypeTestModel.Resolve(server, alarm.NodeId, "SuppressedState", "Id"), AttributeId = UaAttributeIds.Value } }
            }, timeout.Token);
            Assert.That(state.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(state.Results!.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
            Assert.That(state.Results![0].Value!.Value.GetBoolean(), Is.EqualTo(alarm.Current.Enabled));
            Assert.That(state.Results![1].Value!.Value.GetBoolean(), Is.EqualTo(alarm.Current.Suppressed));
        }
        await new UaConditionClient(client).AcknowledgeAsync(alarm.NodeId, original.EventId.ToArray(), default, timeout.Token);
        Assert.That(alarm.Current.Active && alarm.Current.Acked && alarm.Current.Retain, Is.True);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var publish = await client.PublishAsync(new PublishRequest(), timeout.Token);
        Assert.That(publish.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var events = publish.NotificationMessage.NotificationData!.Select(value => UaMessageEncoding.DecodeExtension(value))
            .OfType<EventNotificationList>().SelectMany(value => value.Events!).Select(value => value.EventFields!).ToArray();
        Assert.That(events, Has.Length.EqualTo(6));
        Assert.That(events.Select(value => value[0].GetBoolean()), Is.EqualTo(new[] { true, false, true, true, true, true }));
        Assert.That(events.Select(value => value[1].GetBoolean()), Is.All.True);
        Assert.That(events.Select(value => value[2].GetBoolean()), Is.EqualTo(new[] { false, false, false, true, false, false }));
        Assert.That(events.Select(value => value[3].GetBoolean()), Is.EqualTo(new[] { true, false, true, true, true, true }));
        Assert.That(events.Select(value => Convert.ToHexString((byte[])value[4].Value!)).Distinct().Count(), Is.EqualTo(6));
        Assert.That((byte[])events[0][4].Value!, Is.EqualTo(original.EventId.ToArray()));
    }

    /// <summary>基础条件声明提供继承字段，标准限定名不会与业务命名空间中的同名字段混淆。</summary>
    private static SimpleAttributeOperand Field(params string[] path) => new()
    { TypeDefinitionId = UaNodeIds.AlarmConditionType, AttributeId = UaAttributeIds.Value, BrowsePath = path.Select(name => new UaQualifiedName(0, name)).ToArray() };
}
