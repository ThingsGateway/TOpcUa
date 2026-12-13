using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>宿主在设备状态真实转换后应用标准告警效果，客户端经TCP读取启禁与抑制并确认原事件。</summary>
internal static class SampleAlarmEffects
{
    /// <summary>模型、状态提交及读回使用同一独立服务器，不使用Gateway或测试专用入口。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:example:alarm-effects");
        var machine = new UaNode(new UaNodeId("EquipmentState", 1), NodeClass.Object, new UaQualifiedName(1, "EquipmentState"),
            new UaLocalizedText("EquipmentState"), typeDefinition: UaNodeIds.StateMachineType);
        var offline = Transition("TakenOffline");
        var online = Transition("ReturnedOnline");
        var alarm = server.Conditions.Create(new UaConditionOptions { NodeId = new("EquipmentAlarm", 1), Name = "EquipmentAlarm" });
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { machine, offline, online }, addedReferences: new[]
        {
            new UaModelReference(UaNodeIds.Server, UaNodeIds.HasComponent, machine.NodeId),
            new UaModelReference(machine.NodeId, UaNodeIds.HasComponent, offline.NodeId),
            new UaModelReference(machine.NodeId, UaNodeIds.HasComponent, online.NodeId),
            new UaModelReference(offline.NodeId, UaNodeIds.HasEffectDisable, alarm.NodeId),
            new UaModelReference(offline.NodeId, UaNodeIds.HasEffectSuppressed, alarm.NodeId),
            new UaModelReference(online.NodeId, UaNodeIds.HasEffectEnable, alarm.NodeId),
            new UaModelReference(online.NodeId, UaNodeIds.HasEffectUnsuppressed, alarm.NodeId)
        }));
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        var active = alarm.SetActive(true);
        if (server.Conditions.ApplyTransitionEffects(machine.NodeId, offline.NodeId) != 1)
            throw new InvalidOperationException("Taking the equipment offline did not change its alarm.");
        await VerifyAsync(client, alarm, false, true, cancellationToken);
        if (server.Conditions.ApplyTransitionEffects(machine.NodeId, online.NodeId) != 1)
            throw new InvalidOperationException("Returning the equipment online did not restore its alarm.");
        await VerifyAsync(client, alarm, true, false, cancellationToken);
        await new UaConditionClient(client).AcknowledgeAsync(alarm.NodeId, active.EventId.ToArray(), default, cancellationToken);
        if (!alarm.Current.Active || !alarm.Current.Acked)
            throw new InvalidOperationException("The transition effects invalidated the original acknowledgement.");
        Console.WriteLine("PASS: transition alarm effects, TCP state reads and original acknowledgement.");
    }

    /// <summary>业务转换拥有真实标准TransitionType类型，效果来源不使用普通设备Object代替。</summary>
    private static UaNode Transition(string name) => new(new UaNodeId(name, 1), NodeClass.Object, new UaQualifiedName(1, name),
        new UaLocalizedText(name), typeDefinition: UaNodeIds.TransitionType);

    /// <summary>完整标准路径经客户端解析，验证启禁、抑制和Retain而不读取服务端私有状态。</summary>
    private static async Task VerifyAsync(UaClient client, UaCondition alarm, bool enabled, bool suppressed, CancellationToken cancellationToken)
    {
        var paths = new[] { new[] { "EnabledState", "Id" }, new[] { "SuppressedState", "Id" }, new[] { "Retain" } };
        var ids = new UaNodeId[paths.Length];
        for (var index = 0; index < paths.Length; index++)
        {
            var id = alarm.NodeId;
            foreach (var name in paths[index])
            {
                var browse = await client.BrowseAsync(new BrowseRequest
                {
                    NodesToBrowse = new[] { new BrowseDescription
                    { NodeId = id, BrowseDirection = BrowseDirection.Forward, ResultMask = UaBrowseResultMasks.All } }
                }, cancellationToken);
                id = browse.Results!.Single().References!.Single(value => value.BrowseName == new UaQualifiedName(0, name)).NodeId.NodeId;
            }
            ids[index] = id;
        }
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = ids.Select(id => new ReadValueId
            { NodeId = id, AttributeId = UaAttributeIds.Value }).ToArray()
        }, cancellationToken);
        var expected = new[] { enabled, suppressed, enabled };
        if (read.ResponseHeader!.ServiceResult != UaStatusCodes.Good || read.Results!.Length != expected.Length
            || read.Results.Where((value, index) => value.StatusCode != UaStatusCodes.Good || value.Value!.Value.GetBoolean() != expected[index]).Any())
            throw new InvalidOperationException("The transition alarm state did not round trip over TCP.");
    }
}
