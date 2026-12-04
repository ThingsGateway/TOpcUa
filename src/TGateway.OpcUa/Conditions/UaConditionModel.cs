using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>安装源生成的条件类型、字段和可调用方法，所有标准身份仅来自具名常量。</summary>
internal static class UaConditionModel
{
    /// <summary>仅在服务器构造期间调用，标准类型安装不会报告业务模型变更或创建调度器。</summary>
    internal static void Install(UaAddressSpace space, UaMethodHandler handler)
    {
        foreach (var reference in new (UaNodeId Id, string Name, string Inverse)[]
        {
            (UaNodeIds.FromState, "FromState", "ToTransition"), (UaNodeIds.ToState, "ToState", "FromTransition"),
            (UaNodeIds.HasCause, "HasCause", "MayBeCausedBy"), (UaNodeIds.HasEffect, "HasEffect", "MayBeEffectedBy"),
            (UaNodeIds.HasSubStateMachine, "HasSubStateMachine", "SubStateMachineOf")
        })
        {
            space.AddNode(new UaNode(reference.Id, NodeClass.ReferenceType, new UaQualifiedName(0, reference.Name), new UaLocalizedText(reference.Name),
                options: new UaNodeOptions { InverseName = new UaLocalizedText(reference.Inverse) }));
            space.AddReference(UaNodeIds.NonHierarchicalReferences, UaNodeIds.HasSubtype, reference.Id);
        }
        space.AddNode(new UaNode(UaNodeIds.HasCondition, NodeClass.ReferenceType, new UaQualifiedName(0, "HasCondition"), new UaLocalizedText("HasCondition"),
            options: new UaNodeOptions { InverseName = new UaLocalizedText("IsConditionOf") }));
        space.AddReference(UaNodeIds.NonHierarchicalReferences, UaNodeIds.HasSubtype, UaNodeIds.HasCondition);
        space.AddNode(new UaNode(UaNodeIds.HasGuard, NodeClass.ReferenceType, new UaQualifiedName(0, "HasGuard"), new UaLocalizedText("HasGuard"),
            options: new UaNodeOptions { InverseName = new UaLocalizedText("GuardOf") }));
        space.AddReference(UaNodeIds.HasComponent, UaNodeIds.HasSubtype, UaNodeIds.HasGuard);
        foreach (var effect in new (UaNodeId Id, string Name, string Inverse)[]
        {
            (UaNodeIds.HasEffectDisable, "HasEffectDisable", "MayBeDisabledBy"), (UaNodeIds.HasEffectEnable, "HasEffectEnable", "MayBeEnabledBy"),
            (UaNodeIds.HasEffectSuppressed, "HasEffectSuppressed", "MayBeSuppressedBy"), (UaNodeIds.HasEffectUnsuppressed, "HasEffectUnsuppressed", "MayBeUnsuppressedBy")
        })
        {
            space.AddNode(new UaNode(effect.Id, NodeClass.ReferenceType, new UaQualifiedName(0, effect.Name), new UaLocalizedText(effect.Name),
                options: new UaNodeOptions { InverseName = new UaLocalizedText(effect.Inverse) }));
            space.AddReference(UaNodeIds.HasEffect, UaNodeIds.HasSubtype, effect.Id);
        }
        space.AddNode(new UaNode(UaNodeIds.AlarmGroupMember, NodeClass.ReferenceType, new UaQualifiedName(0, "AlarmGroupMember"), new UaLocalizedText("AlarmGroupMember"),
            options: new UaNodeOptions { InverseName = new UaLocalizedText("MemberOfAlarmGroup") }));
        space.AddReference(UaNodeIds.Organizes, UaNodeIds.HasSubtype, UaNodeIds.AlarmGroupMember);
        space.AddNode(new UaNode(UaNodeIds.HasAlarmSuppressionGroup, NodeClass.ReferenceType, new UaQualifiedName(0, "HasAlarmSuppressionGroup"),
            new UaLocalizedText("HasAlarmSuppressionGroup"), options: new UaNodeOptions { InverseName = new UaLocalizedText("IsAlarmSuppressionGroupOf") }));
        space.AddReference(UaNodeIds.HasComponent, UaNodeIds.HasSubtype, UaNodeIds.HasAlarmSuppressionGroup);
        space.AddNode(new UaNode(UaNodeIds.AlarmSuppressionGroupMember, NodeClass.ReferenceType, new UaQualifiedName(0, "AlarmSuppressionGroupMember"),
            new UaLocalizedText("AlarmSuppressionGroupMember"), options: new UaNodeOptions { InverseName = new UaLocalizedText("MemberOfAlarmSuppressionGroup") }));
        space.AddReference(UaNodeIds.AlarmGroupMember, UaNodeIds.HasSubtype, UaNodeIds.AlarmSuppressionGroupMember);
        foreach (var type in UaConditionDeclarations.Types)
            space.AddNode(new UaNode(type.Id, type.Class, new UaQualifiedName(0, type.Name), new UaLocalizedText(type.Name),
                type.Class == NodeClass.VariableType ? type.DataType : default, options: new UaNodeOptions { IsAbstract = type.Abstract }));
        foreach (var type in UaConditionDeclarations.Types) space.AddReference(type.Base, UaNodeIds.HasSubtype, type.Id);
        foreach (var field in UaConditionDeclarations.Fields)
        {
            space.AddNode(new UaNode(field.Id, field.Class, new UaQualifiedName(0, field.Name), new UaLocalizedText(field.Name),
                field.Class == NodeClass.Variable ? field.DataType : default,
                value: field.Id == UaNodeIds.ConditionTypeSupportsFilteredRetain ? new UaDataValue(UaVariant.FromBoolean(true)) : default,
                valueRank: field.Rank, typeDefinition: field.TypeDefinition));
            space.AddReference(field.Parent, field.Reference, field.Id);
        }
        foreach (var method in UaConditionMethods.Create())
            space.AddMethod(method.Owner, new UaNode(method.Id, NodeClass.Method, new UaQualifiedName(0, method.Name), new UaLocalizedText(method.Name),
                method: new UaMethod(method.Inputs, method.Outputs, handler)), method.InputId, method.OutputId);
        foreach (var method in UaProgramMethods.Declarations)
            space.AddMethod(UaNodeIds.ProgramStateMachineType, new UaNode(method.Id, NodeClass.Method, new UaQualifiedName(0, method.Name),
                new UaLocalizedText(method.Name), method: new UaMethod(null, null, handler) { Executable = false }), default, default);
        foreach (var state in UaConditionGraphs.States)
            AddGraphNode(space, state.Owner, state.Id, state.NumberId, state.Name, state.Number, UaNodeIds.StateType, "StateNumber");
        foreach (var transition in UaConditionGraphs.Transitions)
        {
            AddGraphNode(space, transition.Owner, transition.Id, transition.NumberId, transition.Name, transition.Number, UaNodeIds.TransitionType, "TransitionNumber");
            space.AddReference(transition.Id, UaNodeIds.FromState, transition.From);
            space.AddReference(transition.Id, UaNodeIds.ToState, transition.To);
            foreach (var effect in transition.Effects)
            {
                space.AddReference(transition.Id, UaNodeIds.HasEffect, effect);
                space.AddReference(transition.Owner, UaNodeIds.GeneratesEvent, effect);
            }
            foreach (var cause in transition.Causes) space.AddReference(transition.Id, UaNodeIds.HasCause, cause);
        }
    }

    /// <summary>标准状态及转换各自拥有真实只读编号属性，不把CurrentState的NodeId指向未安装节点。</summary>
    private static void AddGraphNode(UaAddressSpace space, UaNodeId owner, UaNodeId id, UaNodeId numberId, string name, uint number, UaNodeId type, string property)
    {
        space.AddNode(new UaNode(id, NodeClass.Object, new UaQualifiedName(0, name), new UaLocalizedText(name), typeDefinition: type));
        space.AddReference(owner, UaNodeIds.HasComponent, id);
        space.AddNode(new UaNode(numberId, NodeClass.Variable, new UaQualifiedName(0, property), new UaLocalizedText(property), UaNodeIds.UInt32,
            new UaDataValue(UaVariant.FromUInt32(number)), typeDefinition: UaNodeIds.PropertyType));
        space.AddReference(id, UaNodeIds.HasProperty, numberId);
    }
}
