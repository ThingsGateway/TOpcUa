using System.Collections.Generic;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>安装源生成的条件类型、字段和可调用方法，所有标准身份仅来自具名常量。</summary>
internal static class UaConditionModel
{
    /// <summary>在服务器构造期间分批发布类型和字段，父类型关系先于字段绑定就绪；不报告业务模型变更。</summary>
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
        var nodes = new List<UaNode>(UaConditionDeclarations.Fields.Length);
        foreach (var type in UaConditionDeclarations.Types)
            nodes.Add(new UaNode(type.Id, type.Class, new UaQualifiedName(0, type.Name), new UaLocalizedText(type.Name),
                type.Class == NodeClass.VariableType ? type.DataType : default, options: type.Abstract ? new UaNodeOptions { IsAbstract = true } : null));
        space.AddNodes(nodes);
        nodes.Clear();
        foreach (var type in UaConditionDeclarations.Types) space.AddReference(type.Base, UaNodeIds.HasSubtype, type.Id);
        foreach (var field in UaConditionDeclarations.Fields)
        {
            nodes.Add(new UaNode(field.Id, field.Class, new UaQualifiedName(0, field.Name), new UaLocalizedText(field.Name),
                field.Class == NodeClass.Variable ? field.DataType : default,
                value: field.Id == UaNodeIds.ConditionTypeSupportsFilteredRetain ? new UaDataValue(UaVariant.FromBoolean(true)) : default,
                valueRank: field.Rank, typeDefinition: field.TypeDefinition));
        }
        space.AddNodes(nodes);
        foreach (var field in UaConditionDeclarations.Fields) space.AddReference(field.Parent, field.Reference, field.Id);
        foreach (var method in UaConditionMethods.Create())
            space.AddMethod(method.Owner, new UaNode(method.Id, NodeClass.Method, new UaQualifiedName(0, method.Name), new UaLocalizedText(method.Name),
                method: new UaMethod(method.Inputs, method.Outputs, handler)), method.InputId, method.OutputId);
        foreach (var method in UaProgramMethods.Declarations)
            space.AddMethod(UaNodeIds.ProgramStateMachineType, new UaNode(method.Id, NodeClass.Method, new UaQualifiedName(0, method.Name),
                new UaLocalizedText(method.Name), method: new UaMethod(null, null, handler) { Executable = false }), default, default);
        nodes.Clear();
        foreach (var state in UaConditionGraphs.States)
            AddGraphNodes(nodes, state.Id, state.NumberId, state.Name, state.Number, UaNodeIds.StateType, "StateNumber");
        foreach (var transition in UaConditionGraphs.Transitions)
            AddGraphNodes(nodes, transition.Id, transition.NumberId, transition.Name, transition.Number, UaNodeIds.TransitionType, "TransitionNumber");
        space.AddNodes(nodes);
        foreach (var state in UaConditionGraphs.States)
        {
            space.AddReference(state.Owner, UaNodeIds.HasComponent, state.Id);
            space.AddReference(state.Id, UaNodeIds.HasProperty, state.NumberId);
        }
        foreach (var transition in UaConditionGraphs.Transitions)
        {
            space.AddReference(transition.Owner, UaNodeIds.HasComponent, transition.Id);
            space.AddReference(transition.Id, UaNodeIds.HasProperty, transition.NumberId);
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

    /// <summary>收集状态或转换及其只读编号属性，整图节点批量可见后再连接拥有者和跳转关系。</summary>
    private static void AddGraphNodes(List<UaNode> nodes, UaNodeId id, UaNodeId numberId, string name, uint number, UaNodeId type, string property)
    {
        nodes.Add(new UaNode(id, NodeClass.Object, new UaQualifiedName(0, name), new UaLocalizedText(name), typeDefinition: type));
        nodes.Add(new UaNode(numberId, NodeClass.Variable, new UaQualifiedName(0, property), new UaLocalizedText(property), UaNodeIds.UInt32,
            new UaDataValue(UaVariant.FromUInt32(number)), typeDefinition: UaNodeIds.PropertyType));
    }
}
