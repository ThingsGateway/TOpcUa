using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>转换效果夹具仅通过正式模型事务建立实例和引用，状态改变仍由真实条件目录执行。</summary>
internal static class AlarmTransitionTestModel
{
    /// <summary>业务对象可具有标准类型和事件能力，不直接写入任何条件内部状态。</summary>
    internal static UaNode Object(UaServer server, string name, UaNodeId type = default)
    {
        var node = new UaNode(new UaNodeId(name, 1), NodeClass.Object, new UaQualifiedName(1, name), new UaLocalizedText(name),
            typeDefinition: type.IsNull ? UaNodeIds.BaseObjectType : type, eventNotifier: EventNotifierType.SubscribeToEvents);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { node }));
        return node;
    }

    /// <summary>每个转换具有真实HasComponent归属，避免用仅仅存在的Transition节点冒充指定状态机的转换。</summary>
    internal static (UaNode Machine, UaNode Transition) Machine(UaServer server, string name = "effect-machine", UaNodeId parent = default)
    {
        var machine = Object(server, name, UaNodeIds.StateMachineType);
        var transition = Object(server, name + "/transition", UaNodeIds.TransitionType);
        Link(server, machine.NodeId, UaNodeIds.HasComponent, transition.NodeId);
        if (!parent.IsNull) Link(server, parent, UaNodeIds.HasComponent, machine.NodeId);
        return (machine, transition);
    }

    /// <summary>引用更新经过完整事务校验与模型代次发布，运行中的通知范围缓存必须同步失效。</summary>
    internal static void Link(UaServer server, UaNodeId source, UaNodeId reference, UaNodeId target)
        => server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] { new UaModelReference(source, reference, target) }));

    /// <summary>不同来源的告警使用独立业务身份，默认来源仍为真实Server对象。</summary>
    internal static UaCondition Alarm(UaServer server, string name, UaNodeId source = default, UaNodeId type = default)
        => server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new(name, 1),
            Name = name,
            SourceNode = source.IsNull ? UaNodeIds.Server : source,
            EventType = type.IsNull ? UaNodeIds.OffNormalAlarmType : type
        });
}
