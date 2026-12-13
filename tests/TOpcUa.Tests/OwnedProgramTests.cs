using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>程序的专属数据与父状态活动规则在同一原子视图内提交，删除遵守真实结构所有权。</summary>
public sealed class OwnedProgramTests
{
    /// <summary>业务跨层边沿使用独立编号，标准程序状态和转换始终引用生成常量。</summary>
    private const uint CrossEntryNumber = 1701;

    /// <summary>安装不提前活动，父状态进入采用各程序默认Ready/Halted，禁止单独删除属性与类型默认值分离。</summary>
    [TestCase(false, TestName = "OwnedProgram_ReadyOnParentEntry")]
    [TestCase(true, TestName = "OwnedProgram_HaltedOnParentEntryWithoutAutoDelete")]
    public async Task ParentStateControlsTheConfiguredProgramEntryWithoutForgingAControl(bool halted)
    {
        await using var server = new UaServer(); var initial = halted ? UaNodeIds.ProgramStateMachineTypeHalted : UaNodeIds.ProgramStateMachineTypeReady;
        var model = new OwnedProgramTestModel(server, new UaProgramOptions
        {
            NodeId = new("owned-default-entry", 1),
            Name = "Defaults",
            InitialState = initial,
            AutoDelete = halted,
            TransitionHandler = ProgramTestModel.Results
        }, parallel: true);
        var root = model.Create(); var program = model.Get(root); var sibling = model.Get(root, true);
        Assert.That(program.Current.Active, Is.False); Assert.That(sibling.Current.Active, Is.False);
        Assert.That(model.InstanceCount(), Is.EqualTo(2)); Assert.That(server.Programs.Count, Is.EqualTo(2));
        var field = ProgramTestModel.Resolve(server, program.NodeId, new UaQualifiedName(0, "CurrentState"), new UaQualifiedName(0, "Id"));
        Assert.That(field.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadStateNotActive));
        ProgramTestModel.Reject(() => root.GetSubmachine(OwnedProgramTestModel.ProgramName).Activate(), UaStatusCodes.BadInvalidState);
        root.Activate(); Assert.That(program.Current.Active, Is.False); root.Transition(model.Outer.StartId);
        Assert.That(program.Current.Active, Is.True); Assert.That(program.Current.StateId, Is.EqualTo(initial));
        Assert.That(sibling.Current.StateId, Is.EqualTo(initial)); Assert.That(program.Current.TransitionId.IsNull, Is.True);
        Assert.That(program.Diagnostic.LastMethodCall, Is.Null); Assert.That(program.Diagnostic.LastTransitionTime, Is.EqualTo(default(DateTime)));
        Assert.That(ProgramTestModel.Read(server, program, "Deletable").Value!.Value.GetBoolean(), Is.False);
        Assert.That(program.GetFinalResults(), Is.Empty); Assert.That(program.RecycleCount, Is.Zero);
        Assert.That(server.Programs.Count, Is.EqualTo(2));
    }

    /// <summary>父退出停用子机但保留结果和真实控制诊断，重入Ready后下一次Start才清除结果并累计重复。</summary>
    [Test]
    public async Task ParentExitAndReentryPreserveResultsAndOnlyARealRestartCountsAsRecycle()
    {
        await using var server = new UaServer(); var model = new OwnedProgramTestModel(server, parallel: true);
        var root = model.Create(); root.Activate(); root.Transition(model.Outer.StartId);
        var program = model.Get(root); var sibling = model.Get(root, true);
        await RequireCall(server, program, UaNodeIds.ProgramStateMachineTypeStart);
        await RequireCall(server, program, UaNodeIds.ProgramStateMachineTypeHalt);
        var diagnostic = program.Diagnostic; var parent = root.Current;
        Assert.That(program.GetFinalResults().Single().GetUInt32(), Is.EqualTo(73));
        root.Transition(model.Outer.BackId); Assert.That(program.Current.Active, Is.False);
        Assert.That(program.Diagnostic.LastMethodCallTime, Is.EqualTo(diagnostic.LastMethodCallTime));
        Assert.That(program.GetFinalResults().Single().GetUInt32(), Is.EqualTo(73));
        root.Transition(model.Outer.StartId);
        Assert.That(program.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
        Assert.That(program.GetFinalResults().Single().GetUInt32(), Is.EqualTo(73)); Assert.That(program.RecycleCount, Is.Zero);
        Assert.That(sibling.RecycleCount, Is.Zero); Assert.That(sibling.Diagnostic.LastMethodCall, Is.Null);
        await RequireCall(server, program, UaNodeIds.ProgramStateMachineTypeStart);
        Assert.That(program.RecycleCount, Is.EqualTo(1)); Assert.That(program.GetFinalResults(), Is.Empty);
        Assert.That(root.Current.StateId, Is.EqualTo(parent.StateId)); Assert.That(root.Current.TransitionId, Is.EqualTo(model.Outer.StartId));
        Assert.That(sibling.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
    }

    /// <summary>父状态重入不重置程序运行预算，超限Start保持原结果且父图仍可退出。</summary>
    [Test]
    public async Task ReenteringTheParentCannotResetTheProgramRecycleLimit()
    {
        await using var server = new UaServer(); var model = new OwnedProgramTestModel(server, recycles: 0);
        var root = model.Create(); root.Activate(); root.Transition(model.Outer.StartId); var program = model.Get(root);
        await RequireCall(server, program, UaNodeIds.ProgramStateMachineTypeStart); await RequireCall(server, program, UaNodeIds.ProgramStateMachineTypeHalt);
        root.Transition(model.Outer.BackId); root.Transition(model.Outer.StartId);
        var rejected = await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart);
        Assert.That(rejected.StatusCode, Is.EqualTo(UaStatusCodes.BadNotExecutable));
        Assert.That(program.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
        Assert.That(program.RecycleCount, Is.Zero); Assert.That(program.GetFinalResults().Single().GetUInt32(), Is.EqualTo(73));
        root.Transition(model.Outer.BackId); Assert.That(root.Current.StateId, Is.EqualTo(model.Outer.InitialId));
    }

    /// <summary>尚未活动的全部子程序也计入整批容量，失败不发布父节点；移除多余声明后原身份可成功恢复。</summary>
    [TestCase(1u, TestName = "OwnedProgram_GroupCapacityRejectsBeforePublication")]
    [TestCase(2u, TestName = "OwnedProgram_GroupCapacityAtLimit")]
    public async Task InstalledInactiveProgramsUseTheirExactSharedTypeCapacity(uint capacity)
    {
        await using var server = new UaServer(); var model = new OwnedProgramTestModel(server, parallel: true, capacity: capacity);
        if (capacity == 1)
        {
            ProgramTestModel.Reject(() => model.Create(), UaStatusCodes.BadResourceUnavailable);
            Assert.That(server.Programs.Count, Is.Zero); Assert.That(server.StateMachines.Count, Is.Zero); Assert.That(model.InstanceCount(), Is.Zero);
            Assert.That(server.AddressSpace.TryGetNode(model.Outer.Id("Instance"), out _), Is.False);
            server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { model.Outer.Id(OwnedProgramTestModel.SecondName.Name!) }));
        }
        var root = model.Create(); Assert.That(model.InstanceCount(), Is.EqualTo(capacity));
        root.Remove(); Assert.That(model.InstanceCount(), Is.Zero); Assert.That(server.Programs.Count, Is.Zero);
    }

    /// <summary>状态子程序的可信移除与显式AutoDelete均退役原组；不能留下父图指向已删除的子机。</summary>
    [TestCase(false, TestName = "OwnedProgram_HostRemoveRetiresOriginalGroup")]
    [TestCase(true, TestName = "OwnedProgram_AutoDeleteRetiresOriginalGroup")]
    public async Task RemovingAnOwnedProgramRetiresItsOriginalOwnershipGroup(bool automatic)
    {
        await using var server = new UaServer(); var model = new OwnedProgramTestModel(server, new UaProgramOptions
        {
            NodeId = new("owned-removal-defaults", 1),
            Name = "Defaults",
            AutoDelete = automatic,
            TransitionHandler = ProgramTestModel.Results
        }, parallel: true);
        var root = model.Create(); root.Activate(); root.Transition(model.Outer.StartId); var program = model.Get(root); var sibling = model.Get(root, true);
        var field = ProgramTestModel.Resolve(server, program.NodeId, new UaQualifiedName(0, "RecycleCount"));
        if (automatic) await RequireCall(server, program, UaNodeIds.ProgramStateMachineTypeHalt);
        else program.Remove();
        Assert.That(server.StateMachines.Count, Is.Zero); Assert.That(server.Programs.Count, Is.Zero); Assert.That(model.InstanceCount(), Is.Zero);
        ProgramTestModel.Reject(() => _ = root.Current, UaStatusCodes.BadNodeIdUnknown);
        ProgramTestModel.Reject(() => _ = sibling.Current, UaStatusCodes.BadNodeIdUnknown);
        Assert.That(field.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(server.AddressSpace.TryGetNode(root.NodeId, out _), Is.False);
        var recreated = model.Create(); recreated.Activate(); recreated.Transition(model.Outer.StartId);
        Assert.That(model.Get(recreated).Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
    }

    /// <summary>准备器异常、取消与捕获重入不能提交子程序数据或改变父状态，恢复后真实Halt仍产生正确结果。</summary>
    [TestCase("throw", TestName = "OwnedProgram_PreparationExceptionIsAtomic")]
    [TestCase("cancel", TestName = "OwnedProgram_PreparationCancellationIsAtomic")]
    [TestCase("reenter", TestName = "OwnedProgram_PreparationCaughtReentryIsAtomic")]
    public async Task OwnedProgramPreparationFailureKeepsTheWholeGroupUsable(string fault)
    {
        await using var server = new UaServer(); using var canceled = new CancellationTokenSource(); canceled.Cancel();
        UaStateMachine? root = null; var fail = true;
        var model = new OwnedProgramTestModel(server, new UaProgramOptions
        {
            NodeId = new("owned-failure-defaults", 1),
            Name = "Defaults",
            TransitionHandler = context =>
            {
                if (!fail) return ProgramTestModel.Results(context);
                if (fault == "throw") throw new InvalidOperationException("The owned program result could not be prepared.");
                if (fault == "cancel") throw new OperationCanceledException(canceled.Token);
                try { root!.Remove(); } catch (UaException) { }
                return ProgramTestModel.Results(context);
            }
        });
        root = model.Create(); root.Activate(); root.Transition(model.Outer.StartId); var program = model.Get(root);
        var parent = root.Current; var before = program.Current;
        if (fault == "cancel") Assert.That(Assert.Throws<OperationCanceledException>(() => program.Transition(UaNodeIds.ProgramStateMachineTypeReadyToHalted))!.CancellationToken,
            Is.EqualTo(canceled.Token));
        else if (fault == "throw") Assert.Throws<InvalidOperationException>(() => program.Transition(UaNodeIds.ProgramStateMachineTypeReadyToHalted));
        else ProgramTestModel.Reject(() => program.Transition(UaNodeIds.ProgramStateMachineTypeReadyToHalted), UaStatusCodes.BadInvalidState);
        Assert.That(root.Current, Is.EqualTo(parent)); Assert.That(program.Current, Is.EqualTo(before)); Assert.That(program.GetFinalResults(), Is.Empty);
        fail = false; await RequireCall(server, program, UaNodeIds.ProgramStateMachineTypeHalt);
        Assert.That(program.GetFinalResults().Single().GetUInt32(), Is.EqualTo(73));
    }

    /// <summary>无真实程序边沿的Running/Suspended配置会绕过Start及预算，必须原子拒绝后允许合法初态激活。</summary>
    [TestCase(false, false, TestName = "OwnedProgram_RejectsDirectRunningEntry")]
    [TestCase(false, true, TestName = "OwnedProgram_RejectsDirectSuspendedEntry")]
    [TestCase(true, false, TestName = "Program_RejectsGenericRunningReactivation")]
    [TestCase(true, true, TestName = "Program_RejectsGenericSuspendedReactivation")]
    public async Task DirectActivationCannotBypassTheProgramControlLifecycle(bool standalone, bool suspended)
    {
        await using var server = new UaServer(); var model = new OwnedProgramTestModel(server);
        UaStateMachine machine;
        if (standalone)
        {
            machine = server.StateMachines.Create(new UaStateMachineOptions { NodeId = new("generic-entry-program", 1), Name = "Generic", TypeDefinition = model.TypeId });
            machine.Deactivate();
        }
        else
        {
            var root = model.Create(); root.Activate(); root.Transition(model.Outer.StartId);
            machine = root.GetSubmachine(OwnedProgramTestModel.ProgramName); machine.Deactivate();
        }
        var before = machine.Current;
        ProgramTestModel.Reject(() => machine.Activate(suspended ? UaNodeIds.ProgramStateMachineTypeSuspended : UaNodeIds.ProgramStateMachineTypeRunning), UaStatusCodes.BadInvalidState);
        Assert.That(machine.Current, Is.EqualTo(before));
        machine.Activate(); var program = server.Programs.Get(machine.NodeId);
        Assert.That(program.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
        await RequireCall(server, program, UaNodeIds.ProgramStateMachineTypeStart);
        Assert.That(program.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeRunning)); Assert.That(program.RecycleCount, Is.Zero);
    }

    /// <summary>跨层直接进入遵守程序初始化分区，非法目标不发布父状态，合法Ready/Halted不伪造结果及方法来源。</summary>
    [TestCase("Ready", TestName = "OwnedProgram_CrossEntryReadyKeepsRealOrigin")]
    [TestCase("Halted", TestName = "OwnedProgram_CrossEntryHaltedKeepsRealOrigin")]
    [TestCase("Running", TestName = "OwnedProgram_CrossEntryRunningRejectsAtomically")]
    [TestCase("Suspended", TestName = "OwnedProgram_CrossEntrySuspendedRejectsAtomically")]
    public async Task CrossLevelEntryCannotForgeAProgramStartOrTerminalResult(string target)
    {
        await using var server = new UaServer(); var model = new OwnedProgramTestModel(server);
        var state = target switch
        {
            "Ready" => UaNodeIds.ProgramStateMachineTypeReady,
            "Halted" => UaNodeIds.ProgramStateMachineTypeHalted,
            "Running" => UaNodeIds.ProgramStateMachineTypeRunning,
            _ => UaNodeIds.ProgramStateMachineTypeSuspended
        };
        var nodes = new List<UaNode>(); var references = new List<UaModelReference>(); var edge = model.Outer.Id("CrossEntry");
        StateMachineTestModel.AddTransition(nodes, references, model.Outer.TypeId, edge, new(1, "CrossEntry"), CrossEntryNumber, model.Outer.InitialId, state);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        var root = model.Create(); root.Activate(); var program = model.Get(root); var before = root.Current;
        if (target is "Running" or "Suspended")
        {
            ProgramTestModel.Reject(() => root.Transition(edge), UaStatusCodes.BadInvalidState);
            Assert.That(root.Current, Is.EqualTo(before)); Assert.That(program.Current.Active, Is.False);
            root.Transition(model.Outer.StartId);
        }
        else
        {
            root.Transition(edge); Assert.That(program.Current.StateId, Is.EqualTo(state));
            Assert.That(program.Current.TransitionId.IsNull, Is.True);
        }
        Assert.That(program.Diagnostic.LastMethodCall, Is.Null); Assert.That(program.GetFinalResults(), Is.Empty); Assert.That(program.RecycleCount, Is.Zero);
    }

    /// <summary>原声明失效退役状态所属程序及全部兄弟，替代节点仍归外部模型，旧句柄不能接管新身份。</summary>
    [TestCase(false, TestName = "OwnedProgram_DeletedDeclarationRetiresGroup")]
    [TestCase(true, TestName = "OwnedProgram_ReplacedDeclarationRetiresGroup")]
    public async Task OriginalOwnedProgramDeclarationKeepsItsGroupLifecycle(bool replace)
    {
        await using var server = new UaServer(); var model = new OwnedProgramTestModel(server, parallel: true);
        var root = model.Create(); var program = model.Get(root);
        var replacement = new UaNode(model.DeclarationId, NodeClass.Object, OwnedProgramTestModel.ProgramName, default, typeDefinition: model.TypeId);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(replace ? new[] { replacement } : null, new[] { model.DeclarationId }));
        Assert.That(server.StateMachines.Count, Is.Zero); Assert.That(server.Programs.Count, Is.Zero); Assert.That(model.InstanceCount(), Is.Zero);
        ProgramTestModel.Reject(() => _ = program.Current, UaStatusCodes.BadNodeIdUnknown);
        if (replace) { Assert.That(server.AddressSpace.TryGetNode(model.DeclarationId, out var kept), Is.True); Assert.That(kept, Is.SameAs(replacement)); }
    }

    /// <summary>停机关闭未活动程序和实际控制，不能通过程序目录恢复旧状态子机。</summary>
    [Test]
    public async Task ShutdownRetiresInactiveOwnedProgramsAndTheirDynamicFields()
    {
        await using var server = new UaServer(); var model = new OwnedProgramTestModel(server); var root = model.Create(); var program = model.Get(root);
        var field = ProgramTestModel.Resolve(server, program.NodeId, new UaQualifiedName(0, "RecycleCount"));
        var programs = server.Programs; var machines = server.StateMachines;
        await server.DisposeAsync(); Assert.That(programs.Count, Is.Zero); Assert.That(machines.Count, Is.Zero);
        Assert.That(field.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        ProgramTestModel.Reject(() => _ = program.Current, UaStatusCodes.BadSessionClosed);
        ProgramTestModel.Reject(() => programs.Get(program.NodeId), UaStatusCodes.BadSessionClosed);
    }

    /// <summary>程序父级的初态与专用子程序在模型发布前同时安装，父控制与子控制分别更新自己的诊断。</summary>
    [Test]
    public async Task AProgramParentInstallsItsOwnedProgramInitialStateInTheSamePublication()
    {
        await using var server = new UaServer(); var parentType = ProgramTestModel.Define(server, "program-parent");
        var childType = ProgramTestModel.Define(server, "program-leaf", defaults: new UaProgramOptions
        {
            NodeId = new("program-leaf-defaults", 1),
            Name = "Leaf",
            TransitionHandler = ProgramTestModel.Results
        });
        var declaration = new UaNodeId("program-parent/Processing", 1);
        var ready = new UaNodeId("program-parent/Ready", 1);
        Assert.That(server.AddressSpace.TryGetNode(UaNodeIds.ProgramStateMachineTypeReadyStateNumber, out var number), Is.True);
        var nodes = new List<UaNode> { new(declaration, NodeClass.Object, OwnedProgramTestModel.ProgramName, default, typeDefinition: childType) };
        var references = new List<UaModelReference> { new(parentType, UaNodeIds.HasComponent, declaration),
            new(ready, UaNodeIds.HasSubStateMachine, declaration) };
        StateMachineTestModel.AddState(nodes, references, parentType, ready, new(0, "Ready"), number!.Read(UaAttributeIds.Value).Value!.Value.GetUInt32());
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        var parent = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("program-parent-instance", 1),
            Name = "Parent",
            TypeDefinition = parentType,
            TransitionHandler = ProgramTestModel.Results
        });
        var child = server.Programs.Get(parent.GetSubmachine(OwnedProgramTestModel.ProgramName).NodeId);
        Assert.That(child.Current.Active, Is.True); Assert.That(child.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
        Assert.That(child.Current.TransitionId.IsNull, Is.True); Assert.That(child.Diagnostic.LastMethodCall, Is.Null);
        Assert.That(server.Programs.Count, Is.EqualTo(2));
        await RequireCall(server, parent, UaNodeIds.ProgramStateMachineTypeStart); Assert.That(child.Current.Active, Is.False);
        await RequireCall(server, parent, UaNodeIds.ProgramStateMachineTypeHalt); await RequireCall(server, parent, UaNodeIds.ProgramStateMachineTypeReset);
        Assert.That(child.Current.Active, Is.True); await RequireCall(server, child, UaNodeIds.ProgramStateMachineTypeStart);
        Assert.That(parent.Diagnostic.LastMethodCall, Is.EqualTo("Reset")); Assert.That(child.Diagnostic.LastMethodCall, Is.EqualTo("Start"));
        Assert.That(parent.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
        parent.Remove(); Assert.That(server.Programs.Count, Is.Zero); Assert.That(server.StateMachines.Count, Is.Zero);
    }

    /// <summary>状态所属程序中的独立组件仍按自己的子树退场，不能把其局部删除扩大为父状态组删除。</summary>
    [TestCase(false, TestName = "OwnedProgram_IndependentDescendantHostRemoveIsLocal")]
    [TestCase(true, TestName = "OwnedProgram_IndependentDescendantAutoDeleteIsLocal")]
    public async Task IndependentProgramDescendantsPreserveTheirOwnedProgramContainer(bool automatic)
    {
        await using var server = new UaServer(); var model = new OwnedProgramTestModel(server);
        var leafType = ProgramTestModel.Define(server, "owned-independent-leaf", defaults: new UaProgramOptions
        {
            NodeId = new("owned-independent-defaults", 1),
            Name = "Leaf",
            AutoDelete = automatic,
            TransitionHandler = ProgramTestModel.Results
        });
        var holder = new UaNode(new("owned-independent-holder", 1), NodeClass.Object, new(1, "Holder"), default, typeDefinition: UaNodeIds.BaseObjectType);
        var leafDeclaration = new UaNode(new("owned-independent-leaf-declaration", 1), NodeClass.Object, new(1, "Leaf"), default, typeDefinition: leafType);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { holder, leafDeclaration }, addedReferences: new[] {
            new UaModelReference(model.TypeId, UaNodeIds.HasComponent, holder.NodeId), new(holder.NodeId, UaNodeIds.HasComponent, leafDeclaration.NodeId) }));
        var root = model.Create(); var owned = model.Get(root);
        var leaf = server.Programs.Get(owned.GetComponentMachine(new(1, "Holder"), new(1, "Leaf")).NodeId);
        Assert.That(owned.Current.Active, Is.False); Assert.That(leaf.Current.Active, Is.True);
        if (automatic) await RequireCall(server, leaf, UaNodeIds.ProgramStateMachineTypeHalt);
        else leaf.Remove();
        Assert.That(server.Programs.Count, Is.EqualTo(1)); Assert.That(server.StateMachines.Count, Is.EqualTo(2));
        Assert.That(root.Current.Active, Is.False); Assert.That(owned.Current.Active, Is.False);
        root.Activate(); root.Transition(model.Outer.StartId); await RequireCall(server, owned, UaNodeIds.ProgramStateMachineTypeStart);
        await RequireCall(server, owned, UaNodeIds.ProgramStateMachineTypeHalt);
        Assert.That(owned.GetFinalResults().Single().GetUInt32(), Is.EqualTo(73));
        root.Remove(); Assert.That(server.Programs.Count, Is.Zero); Assert.That(server.StateMachines.Count, Is.Zero);
    }

    /// <summary>只有标准类型声明却没有程序注册时整组拒绝，不能发布没有诊断、结果和容量引擎的伪程序。</summary>
    [Test]
    public async Task AnUnregisteredOwnedProgramTypeCannotInstallAPartialGroup()
    {
        await using var server = new UaServer(); var outer = new StateMachineTestModel(server, "unregistered-owned-parent");
        var type = new UaNodeId("unregistered-owned-type", 1); var nodes = new List<UaNode> {
            new(type, NodeClass.ObjectType, new(1, "UnregisteredProgram"), default) };
        var references = new List<UaModelReference> { new(UaNodeIds.ProgramStateMachineType, UaNodeIds.HasSubtype, type) };
        HierarchicalStateMachineTestModel.AddChild(nodes, references, outer, OwnedProgramTestModel.ProgramName, type, outer.ReadyId);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        ProgramTestModel.Reject(() => outer.Create(), UaStatusCodes.BadTypeDefinitionInvalid);
        Assert.That(server.StateMachines.Count, Is.Zero); Assert.That(server.AddressSpace.TryGetNode(outer.Id("Instance"), out _), Is.False);
        var standalone = server.Programs.Create(new UaProgramOptions { NodeId = new("registered-after-rejection", 1), Name = "Recovered" });
        Assert.That(standalone.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady)); Assert.That(server.Programs.Count, Is.EqualTo(1));
    }

    /// <summary>每个控制都沿实际标准声明解析并断言业务状态码，失败不能被后继断言掩盖。</summary>
    private static async Task RequireCall(UaServer server, UaProgram program, UaNodeId method)
        => Assert.That((await ProgramTestModel.Call(server, program, method)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
}
