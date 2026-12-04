using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>跨层Choice循环必须在有界准备阶段拒绝，不能发布半棵树或消耗后继合法业务。</summary>
public sealed class HierarchicalStateMachineLoopTests
{
    /// <summary>跨层边沿使用独立具名编号，与测试图原本的本地转换区分。</summary>
    private const uint EnterChildNumber = 2003, ReturnChoiceNumber = 2011, RecoverNumber = 2017;

    /// <summary>父Choice与后代Choice互相进入超过步骤预算时原快照完整保持，修正模型后同一实例可继续。</summary>
    [Test]
    public async Task CrossLevelChoiceCyclesRejectAtomicallyAndRecoverAfterTheCycleIsRemoved()
    {
        await using var server = new UaServer();
        var root = new StateMachineTestModel(server, "loop-parent", choice: true);
        var child = new StateMachineTestModel(server, "loop-child", choice: true);
        var nodes = new List<UaNode>(); var references = new List<UaModelReference>();
        var name = new UaQualifiedName(1, "Child");
        HierarchicalStateMachineTestModel.AddChild(nodes, references, root, name, child.TypeId, root.ReadyId);
        var enter = root.Id("CrossEnter"); var repeat = root.Id("CrossRepeat");
        StateMachineTestModel.AddTransition(nodes, references, root.TypeId, enter, new(1, "CrossEnter"), EnterChildNumber, root.ChoiceId, child.ChoiceId);
        StateMachineTestModel.AddTransition(nodes, references, root.TypeId, repeat, new(1, "CrossRepeat"), ReturnChoiceNumber, child.ChoiceId, root.ChoiceId);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes,
            removedNodes: new[] { root.ChooseId, root.FallbackId, child.ChooseId, child.FallbackId }, addedReferences: references));
        var machine = root.Create(); var submachine = machine.GetSubmachine(name); machine.Activate();
        var before = machine.Current; var beforeChild = submachine.Current;
        Assert.That(Assert.Throws<UaException>(() => machine.Transition(root.StartId))!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(machine.Current, Is.EqualTo(before)); Assert.That(submachine.Current, Is.EqualTo(beforeChild));
        Assert.That(server.StateMachines.Count, Is.EqualTo(2));
        nodes.Clear(); references.Clear();
        var recovery = root.Id("CrossRecover");
        StateMachineTestModel.AddTransition(nodes, references, root.TypeId, recovery, new(1, "CrossRecover"), RecoverNumber, child.ChoiceId, child.ReadyId);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, removedNodes: new[] { repeat }, addedReferences: references));
        machine.Transition(root.StartId);
        Assert.That(machine.Current.StateId, Is.EqualTo(root.ReadyId));
        Assert.That(submachine.Current.StateId, Is.EqualTo(child.ReadyId));
        Assert.That(machine.Current.TransitionId, Is.EqualTo(recovery));
        Assert.That(submachine.Current.Active, Is.True);
    }
}
