using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>内嵌程序拥有独立状态、结果和容量，程序局部退场不得删除容器或让兄弟使用错误快照槽。</summary>
public sealed class ComponentProgramTests
{
    /// <summary>每个程序在整组发布之前进入Ready，真实字段和专属目录同时可见，外层保持原停用状态。</summary>
    [Test]
    public async Task ComponentProgramsInstallTheirOwnInitialStateAndDiagnosticsAtomically()
    {
        await using var server = new UaServer(); var model = new ComponentProgramTestModel(server); var root = model.Create();
        var first = model.Get(root); var second = model.Get(root, true);
        Assert.That(server.Programs.Count, Is.EqualTo(2)); Assert.That(server.StateMachines.Count, Is.EqualTo(3));
        Assert.That(model.InstanceCount(), Is.EqualTo(2)); Assert.That(root.Current.Active, Is.False);
        foreach (var program in new[] { first, second })
        {
            Assert.That(program.Current.Active, Is.True); Assert.That(program.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
            Assert.That(program.Diagnostic.CreateSessionId.IsNull, Is.True); Assert.That(program.Diagnostic.LastMethodCall, Is.Null.Or.Empty);
            Assert.That(program.GetFinalResults(), Is.Empty);
            Assert.That(ProgramTestModel.Resolve(server, program.NodeId, new UaQualifiedName(0, "FinalResultData"), ProgramTestModel.ResultName)
                .Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
        }
        ProgramTestModel.Reject(() => server.Programs.Get(root.NodeId), UaStatusCodes.BadNodeIdUnknown);
    }

    /// <summary>实际标准原因方法和终态结果只属于指定程序，Reset保留结果，Start清除并递增本程序重复计数。</summary>
    [Test]
    public async Task ComponentControlsResultsAndRecycleCountsDoNotChangeTheirContainerOrSibling()
    {
        await using var server = new UaServer(); var model = new ComponentProgramTestModel(server); var root = model.Create();
        root.Activate(); var before = root.Current; var first = model.Get(root); var second = model.Get(root, true);
        Assert.That((await ProgramTestModel.Call(server, first, UaNodeIds.ProgramStateMachineTypeStart)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await ProgramTestModel.Call(server, first, UaNodeIds.ProgramStateMachineTypeHalt)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(first.GetFinalResults().Single().GetUInt32(), Is.EqualTo(73));
        Assert.That(first.Diagnostic.LastMethodCall, Is.EqualTo("Halt"));
        Assert.That((await ProgramTestModel.Call(server, first, UaNodeIds.ProgramStateMachineTypeReset)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(first.GetFinalResults().Single().GetUInt32(), Is.EqualTo(73));
        Assert.That((await ProgramTestModel.Call(server, first, UaNodeIds.ProgramStateMachineTypeStart)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(first.GetFinalResults(), Is.Empty); Assert.That(first.RecycleCount, Is.EqualTo(1));
        Assert.That(second.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
        Assert.That(second.RecycleCount, Is.Zero); Assert.That(second.Diagnostic.LastMethodCall, Is.Null.Or.Empty);
        Assert.That(root.Current, Is.EqualTo(before));
    }

    /// <summary>组件采用自己类型的可选节点及初态配置，AutoDelete初始Halted不能被误认为真实终态转换。</summary>
    [TestCase(false, TestName = "ComponentProgram_ReadyWithoutDiagnostics")]
    [TestCase(true, TestName = "ComponentProgram_HaltedWithoutPrematureAutoDelete")]
    public async Task ComponentDefaultsControlOptionalNodesAndInitialLifecycle(bool halted)
    {
        await using var server = new UaServer();
        var initial = halted ? UaNodeIds.ProgramStateMachineTypeHalted : UaNodeIds.ProgramStateMachineTypeReady;
        var controls = new[] { UaNodeIds.ProgramStateMachineTypeStart, UaNodeIds.ProgramStateMachineTypeReset };
        var model = new ComponentProgramTestModel(server, new UaProgramOptions
        {
            NodeId = new("unused-template", 1),
            Name = "Unused",
            InitialState = initial,
            Diagnostics = false,
            AutoDelete = true,
            ControlMethods = controls,
            TransitionHandler = ProgramTestModel.Results
        });
        var root = model.Create(); controls[0] = UaNodeIds.ProgramStateMachineTypeHalt;
        var first = model.Get(root);
        Assert.That(first.Current.StateId, Is.EqualTo(initial)); Assert.That(model.InstanceCount(), Is.EqualTo(2));
        var fields = server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = first.NodeId,
            ReferenceTypeId = UaNodeIds.Aggregates,
            IncludeSubtypes = true,
            ResultMask = UaBrowseResultMasks.All
        });
        Assert.That(fields.Select(value => value.BrowseName.Name), Does.Not.Contain("ProgramDiagnostic"));
        Assert.That(fields.Select(value => value.BrowseName.Name), Does.Not.Contain("Halt"));
        Assert.That(fields.Select(value => value.BrowseName.Name), Does.Contain("Start"));
        if (halted) Assert.That((await ProgramTestModel.Call(server, first, UaNodeIds.ProgramStateMachineTypeReset)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await ProgramTestModel.Call(server, first, UaNodeIds.ProgramStateMachineTypeStart)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>精确两实例容量允许整组，少一个额度时整份拒绝，释放或缩小声明后可用同一身份恢复。</summary>
    [TestCase(1u, TestName = "ComponentProgram_GroupCapacityRejectsAtomically")]
    [TestCase(2u, TestName = "ComponentProgram_GroupCapacityAtLimit")]
    public async Task ComponentTypeCapacityIncludesEveryPendingProgramBeforeInstallation(uint capacity)
    {
        await using var server = new UaServer(); var model = new ComponentProgramTestModel(server, capacity: capacity);
        if (capacity == 1)
        {
            ProgramTestModel.Reject(() => model.Create(), UaStatusCodes.BadResourceUnavailable);
            Assert.That(server.Programs.Count, Is.Zero); Assert.That(server.StateMachines.Count, Is.Zero); Assert.That(model.InstanceCount(), Is.Zero);
            Assert.That(server.AddressSpace.TryGetNode(model.Outer.Machine.Id("Instance"), out _), Is.False);
            server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { StateMachineMemberTestModel.Id("Second") }));
            var root = model.Create(); Assert.That(model.InstanceCount(), Is.EqualTo(1)); root.Remove();
        }
        else
        {
            var root = model.Create(); Assert.That(model.InstanceCount(), Is.EqualTo(2));
            ProgramTestModel.Reject(() => server.Programs.Create(new UaProgramOptions
            {
                NodeId = new("overflow-program", 1),
                Name = "Overflow",
                TypeDefinition = model.TypeId
            }), UaStatusCodes.BadResourceUnavailable);
            root.Remove();
        }
        Assert.That(model.InstanceCount(), Is.Zero);
        var standalone = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("recovered-program", 1),
            Name = "Recovered",
            TypeDefinition = model.TypeId,
            TransitionHandler = ProgramTestModel.Results
        });
        Assert.That((await ProgramTestModel.Call(server, standalone, UaNodeIds.ProgramStateMachineTypeStart)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>根程序与组件程序都占用共同祖先的同一批额度，不允许根在组件校验后额外插入而超额。</summary>
    [Test]
    public async Task RootAndDerivedComponentProgramsShareAncestorCapacityInOneInstallation()
    {
        await using var server = new UaServer(); var outer = new StateMachineMemberTestModel(server);
        var shared = new UaNodeId("shared-program-capacity", 1); var containerType = new UaNodeId("container-program-type", 1);
        var childType = new UaNodeId("child-program-type", 1);
        server.Programs.DefineType(new UaProgramTypeOptions { NodeId = shared, Name = "Shared", MaximumInstances = 2 });
        server.Programs.DefineType(new UaProgramTypeOptions { NodeId = containerType, Name = "Container", BaseType = shared });
        server.Programs.DefineType(new UaProgramTypeOptions { NodeId = childType, Name = "Child", BaseType = shared });
        ComponentMachineTests.AddController(server, outer.BaseType, childType);
        var secondReference = new UaModelReference(containerType, UaNodeIds.HasComponent, StateMachineMemberTestModel.Id("Second"));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] {
            new UaModelReference(containerType, UaNodeIds.HasComponent, StateMachineMemberTestModel.Id("First")), secondReference }));
        var options = new UaProgramOptions
        {
            NodeId = new("shared-container", 1),
            Name = "Container",
            TypeDefinition = containerType,
            MethodHandler = StateMachineMemberTestModel.Sum
        };
        ProgramTestModel.Reject(() => server.Programs.Create(options), UaStatusCodes.BadResourceUnavailable);
        Assert.That(server.Programs.Count, Is.Zero); Assert.That(server.StateMachines.Count, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(options.NodeId, out _), Is.False);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences: new[] { secondReference }));
        var program = server.Programs.Create(options);
        Assert.That(server.Programs.Count, Is.EqualTo(2)); Assert.That(server.StateMachines.Count, Is.EqualTo(2));
        Assert.That(ProgramTestModel.Resolve(server, shared, new UaQualifiedName(0, "InstanceCount"))
            .Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(2));
        program.Remove(); Assert.That(server.Programs.Count, Is.Zero);
    }

    /// <summary>模型提交冲突发生在准备之后，专属计数和句柄仍不能泄漏，移除冲突后原请求可成功。</summary>
    [Test]
    public async Task AModelConflictCannotLeakPreparedProgramRegistrations()
    {
        await using var server = new UaServer(); var model = new ComponentProgramTestModel(server);
        var id = model.Outer.Machine.Id("Instance");
        server.AddressSpace.AddNode(new UaNode(id, NodeClass.Object, new(1, "Conflict"), default, typeDefinition: UaNodeIds.BaseObjectType));
        ProgramTestModel.Reject(() => model.Create(), UaStatusCodes.BadNodeIdExists);
        Assert.That(server.Programs.Count, Is.Zero); Assert.That(server.StateMachines.Count, Is.Zero); Assert.That(model.InstanceCount(), Is.Zero);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { id }));
        Assert.That(model.Get(model.Create()).Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
    }

    /// <summary>终态坏结果只更新对应失败诊断，外层和兄弟不变，修复准备器后的同一控制可继续完成。</summary>
    [Test]
    public async Task InvalidComponentResultsRejectWithoutChangingOtherMachinesAndAllowRecovery()
    {
        await using var server = new UaServer(); var reject = true;
        var model = new ComponentProgramTestModel(server, new UaProgramOptions
        {
            NodeId = new("unused-results", 1),
            Name = "Results",
            TransitionHandler = context => context.TargetStateId == UaNodeIds.ProgramStateMachineTypeHalted && reject
                ? new() { FinalResults = new[] { UaVariant.FromBoolean(true) } } : ProgramTestModel.Results(context)
        });
        var root = model.Create(); var first = model.Get(root); var second = model.Get(root, true); var before = root.Current;
        Assert.That((await ProgramTestModel.Call(server, first, UaNodeIds.ProgramStateMachineTypeHalt)).StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(first.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady)); Assert.That(first.GetFinalResults(), Is.Empty);
        Assert.That(first.Diagnostic.LastMethodReturnStatus, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(second.Diagnostic.LastMethodCall, Is.Null.Or.Empty); Assert.That(root.Current, Is.EqualTo(before));
        reject = false;
        Assert.That((await ProgramTestModel.Call(server, first, UaNodeIds.ProgramStateMachineTypeHalt)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(first.GetFinalResults().Single().GetUInt32(), Is.EqualTo(73));
    }

    /// <summary>局部删除清除程序及它的组件机器，保留快照空槽后兄弟仍能按自己的固定索引转换和卸载。</summary>
    [TestCase(false, TestName = "ComponentProgram_HostRemovePreservesContainer")]
    [TestCase(true, TestName = "ComponentProgram_AutoDeletePreservesContainer")]
    public async Task RemovingAComponentProgramPreservesItsContainerAndSurvivingSibling(bool automatic)
    {
        await using var server = new UaServer();
        var model = new ComponentProgramTestModel(server, new UaProgramOptions
        {
            NodeId = new("unused-removal", 1),
            Name = "Removal",
            AutoDelete = automatic,
            TransitionHandler = ProgramTestModel.Results
        });
        var leaf = new StateMachineTestModel(server, "program-owned-machine");
        var holder = new UaNode(new("program-component-holder", 1), NodeClass.Object, new(1, "Holder"), default,
            typeDefinition: UaNodeIds.BaseObjectType);
        var leafDeclaration = new UaNode(new("program-component-leaf", 1), NodeClass.Object, new(1, "Leaf"), default, typeDefinition: leaf.TypeId);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { holder, leafDeclaration }, addedReferences: new[] {
            new UaModelReference(model.TypeId, UaNodeIds.HasComponent, holder.NodeId), new(holder.NodeId, UaNodeIds.HasComponent, leafDeclaration.NodeId) }));
        var root = model.Create(); var first = model.Get(root); var second = model.Get(root, true);
        var firstLeaf = first.GetComponentMachine(new(1, "Holder"), new(1, "Leaf")); firstLeaf.Activate();
        var secondLeaf = second.GetComponentMachine(new(1, "Holder"), new(1, "Leaf"));
        var oldField = ProgramTestModel.Resolve(server, first.NodeId, new UaQualifiedName(0, "RecycleCount"));
        Assert.That(server.StateMachines.Count, Is.EqualTo(5));
        if (automatic) Assert.That((await ProgramTestModel.Call(server, first, UaNodeIds.ProgramStateMachineTypeHalt)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        else first.Remove();
        Assert.That(model.InstanceCount(), Is.EqualTo(1)); Assert.That(server.Programs.Count, Is.EqualTo(1));
        Assert.That(server.StateMachines.Count, Is.EqualTo(3)); Assert.That(root.Current.Active, Is.False);
        Assert.That(server.AddressSpace.TryGetNode(first.NodeId, out _), Is.False);
        Assert.That(oldField.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        ProgramTestModel.Reject(() => _ = first.Current, UaStatusCodes.BadNodeIdUnknown);
        ProgramTestModel.Reject(() => _ = firstLeaf.Current, UaStatusCodes.BadNodeIdUnknown);
        ProgramTestModel.Reject(() => server.Programs.Get(first.NodeId), UaStatusCodes.BadNodeIdUnknown);
        secondLeaf.Activate(); secondLeaf.Transition(leaf.StartId);
        Assert.That(secondLeaf.Current.StateId, Is.EqualTo(leaf.ReadyId));
        Assert.That((await ProgramTestModel.Call(server, second, UaNodeIds.ProgramStateMachineTypeStart)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(second.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeRunning));
        root.Activate(); root.Transition(model.Outer.Machine.StartId);
        Assert.That(root.Current.StateId, Is.EqualTo(model.Outer.Machine.ReadyId));
        root.Remove(); Assert.That(server.Programs.Count, Is.Zero); Assert.That(server.StateMachines.Count, Is.Zero);
        Assert.That(model.InstanceCount(), Is.Zero);
    }

    /// <summary>源声明删除或替代仍退役原组，局部程序能力不允许新节点接管旧所有权和诊断。</summary>
    [TestCase(false, TestName = "ComponentProgram_DeletedDeclarationRetiresOwnership")]
    [TestCase(true, TestName = "ComponentProgram_ReplacedDeclarationRetiresOwnership")]
    public async Task ComponentProgramDeclarationsKeepOriginalGroupOwnership(bool replace)
    {
        await using var server = new UaServer(); var model = new ComponentProgramTestModel(server); var root = model.Create();
        var first = model.Get(root); var second = model.Get(root, true);
        var replacement = new UaNode(model.DeclarationId, NodeClass.Object, ComponentMachineTests.ControllerName, default, typeDefinition: model.TypeId);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(replace ? new[] { replacement } : null, new[] { model.DeclarationId }));
        Assert.That(server.Programs.Count, Is.Zero); Assert.That(server.StateMachines.Count, Is.Zero); Assert.That(model.InstanceCount(), Is.Zero);
        ProgramTestModel.Reject(() => _ = first.Diagnostic, UaStatusCodes.BadNodeIdUnknown);
        ProgramTestModel.Reject(() => _ = second.Current, UaStatusCodes.BadNodeIdUnknown);
        Assert.That(server.AddressSpace.TryGetNode(model.DeclarationId, out var current), Is.EqualTo(replace));
        if (replace) Assert.That(current, Is.SameAs(replacement));
    }

    /// <summary>非法默认初态在发布任何根之前拒绝，纠正类型合同后可创建独立程序，不保留失败计数。</summary>
    [Test]
    public async Task InvalidComponentInitialStateCannotInstallAPartialGroup()
    {
        await using var server = new UaServer();
        var model = new ComponentProgramTestModel(server, new UaProgramOptions
        {
            NodeId = new("unused-initial", 1),
            Name = "Initial",
            InitialState = UaNodeIds.ProgramStateMachineTypeRunning
        });
        ProgramTestModel.Reject(() => model.Create(), UaStatusCodes.BadInvalidState);
        Assert.That(model.InstanceCount(), Is.Zero); Assert.That(server.Programs.Count, Is.Zero); Assert.That(server.StateMachines.Count, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(model.Outer.Machine.Id("Instance"), out _), Is.False);
        var standalone = server.Programs.Create(new UaProgramOptions { NodeId = new("valid-after-initial-failure", 1), Name = "Valid", TypeDefinition = model.TypeId });
        Assert.That(standalone.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
    }

    /// <summary>停止关闭组件程序目录和动态读，旧句柄不能在停机后继续返回诊断或触发懒创建。</summary>
    [Test]
    public async Task ShutdownRetiresComponentProgramsAndRejectsFurtherDirectoryLookup()
    {
        var server = new UaServer(); var model = new ComponentProgramTestModel(server); var root = model.Create();
        var first = model.Get(root); var manager = server.Programs;
        var field = ProgramTestModel.Resolve(server, first.NodeId, new UaQualifiedName(0, "RecycleCount"));
        await server.DisposeAsync();
        Assert.That(manager.Count, Is.Zero); Assert.That(field.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        ProgramTestModel.Reject(() => manager.Get(first.NodeId), UaStatusCodes.BadSessionClosed);
        ProgramTestModel.Reject(() => _ = first.Diagnostic, UaStatusCodes.BadSessionClosed);
    }

    /// <summary>类型默认转换准备器收到真实组件身份，异常、取消或捕获的外层重入均保持全组快照，正常后继仍可提交。</summary>
    [TestCase("throw", TestName = "ComponentProgram_DefaultHandlerExceptionIsAtomic")]
    [TestCase("cancel", TestName = "ComponentProgram_DefaultHandlerCancellationIsAtomic")]
    [TestCase("reenter", TestName = "ComponentProgram_DefaultHandlerCaughtReentryIsAtomic")]
    public async Task ComponentDefaultHandlersCannotPartiallyCommitOrReenterTheirContainer(string fault)
    {
        await using var server = new UaServer(); using var cancellation = new CancellationTokenSource();
        var fail = true; UaStateMachine? root = null; UaNodeId observed = default;
        var model = new ComponentProgramTestModel(server, new UaProgramOptions
        {
            NodeId = new("unused-fault-handler", 1),
            Name = "FaultHandler",
            TransitionHandler = context =>
            {
                observed = context.ProgramId;
                if (fail && fault == "throw") throw new InvalidOperationException("The component program preparation failed.");
                if (fail && fault == "cancel") cancellation.Cancel();
                if (fail && fault == "reenter") ProgramTestModel.Reject(() => root!.Activate(), UaStatusCodes.BadInvalidState);
                return ProgramTestModel.Results(context);
            }
        });
        root = model.Create(); var first = model.Get(root); var second = model.Get(root, true);
        var before = first.Current; var beforeRoot = root.Current; var beforeSecond = second.Current;
        if (fault == "throw") Assert.Throws<InvalidOperationException>(() => first.Transition(UaNodeIds.ProgramStateMachineTypeReadyToRunning));
        else if (fault == "cancel") Assert.Throws<OperationCanceledException>(() => first.Transition(UaNodeIds.ProgramStateMachineTypeReadyToRunning, cancellation.Token));
        else ProgramTestModel.Reject(() => first.Transition(UaNodeIds.ProgramStateMachineTypeReadyToRunning), UaStatusCodes.BadInvalidState);
        Assert.That(observed, Is.EqualTo(first.NodeId)); Assert.That(first.Current, Is.EqualTo(before));
        Assert.That(root.Current, Is.EqualTo(beforeRoot)); Assert.That(second.Current, Is.EqualTo(beforeSecond));
        fail = false; first.Transition(UaNodeIds.ProgramStateMachineTypeReadyToRunning);
        Assert.That(first.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeRunning));
        Assert.That(second.Current, Is.EqualTo(beforeSecond));
    }

    /// <summary>通用创建入口遇到已注册程序类型也必须安装专属行为，不能产生有标准字段但无诊断和结果引擎的伪实例。</summary>
    [Test]
    public async Task GenericCreationOfARegisteredProgramUsesTheSameSpecializedLifecycle()
    {
        await using var server = new UaServer();
        var type = ProgramTestModel.Define(server, defaults: new UaProgramOptions
        {
            NodeId = new("unused-generic", 1),
            Name = "Generic",
            TransitionHandler = ProgramTestModel.Results
        });
        var machine = server.StateMachines.Create(new UaStateMachineOptions
        {
            NodeId = new("generic-program-instance", 1),
            Name = "Generic",
            TypeDefinition = type
        });
        var program = server.Programs.Get(machine.NodeId);
        Assert.That(program.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
        Assert.That((await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeHalt)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(program.GetFinalResults().Single().GetUInt32(), Is.EqualTo(73));
        machine.Remove(); Assert.That(server.Programs.Count, Is.Zero);
    }

    /// <summary>并发读取合法旧视图或退役品质，局部退场不得令已经开始的结果/诊断读取获得空的专属数据载体。</summary>
    [Test]
    public async Task ConcurrentDynamicReadsRemainValidWhileAComponentProgramIsRemoved()
    {
        await using var server = new UaServer(); var model = new ComponentProgramTestModel(server);
        for (var round = 0; round < 12; round++)
        {
            var root = model.Create(); var program = model.Get(root);
            Assert.That((await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeHalt)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
            var fields = new[] { ProgramTestModel.Resolve(server, program.NodeId, new UaQualifiedName(0, "RecycleCount")),
                ProgramTestModel.Resolve(server, program.NodeId, new UaQualifiedName(0, "ProgramDiagnostic")),
                ProgramTestModel.Resolve(server, program.NodeId, new UaQualifiedName(0, "FinalResultData"), ProgramTestModel.ResultName) };
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reader = Task.Run(() =>
            {
                foreach (var field in fields) Assert.That(field.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.Good));
                started.SetResult();
                for (var index = 0; index < 2000; index++)
                    foreach (var field in fields)
                    {
                        var value = field.Read(UaAttributeIds.Value);
                        Assert.That(value.StatusCode, Is.AnyOf(UaStatusCodes.Good, UaStatusCodes.BadNoData, UaStatusCodes.BadNodeIdUnknown));
                        if (value.StatusCode == UaStatusCodes.Good) Assert.That(value.Value, Is.Not.Null);
                    }
            });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10)); program.Remove(); await reader.WaitAsync(TimeSpan.FromSeconds(10));
            foreach (var field in fields) Assert.That(field.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
            Assert.That(model.Get(root, true).Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady)); root.Remove();
        }
    }
}
