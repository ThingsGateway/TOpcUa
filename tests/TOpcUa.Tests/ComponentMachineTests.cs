using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>普通组件中的有限状态机使用真实类型图与共同所有权组，运行状态不与容器状态混合。</summary>
public sealed class ComponentMachineTests
{
    /// <summary>兄弟组件复用同一类型时分别安装真实状态字段，但State和Transition对象只保留在类型声明。</summary>
    [Test]
    public async Task NestedMachineDeclarationsInstallRealFieldsWithoutDuplicatingTypeStates()
    {
        await using var server = new UaServer();
        var outer = new StateMachineMemberTestModel(server);
        var inner = new StateMachineTestModel(server, "embedded");
        AddController(server, outer.BaseType, inner.TypeId);
        var machine = outer.Create();
        Assert.That(server.StateMachines.Count, Is.EqualTo(3));
        foreach (var component in new[] { StateMachineMemberTestModel.First, StateMachineMemberTestModel.Second })
        {
            var node = StateMachineTestModel.Resolve(server, machine.NodeId, component, ControllerName);
            Assert.That(node.TypeDefinition, Is.EqualTo(inner.TypeId));
            var state = StateMachineTestModel.Resolve(server, node.NodeId, new UaQualifiedName(0, "CurrentState"));
            Assert.That(state.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadStateNotActive));
            Assert.That(server.AddressSpace.Browse(new BrowseDescription
            {
                NodeId = node.NodeId,
                ReferenceTypeId = UaNodeIds.HasComponent,
                NodeClassMask = (uint)NodeClass.Object,
                ResultMask = UaBrowseResultMasks.All
            }), Is.Empty);
        }
    }

    /// <summary>普通组件内的机器可以在容器停用时运行，兄弟状态与父机有效时间也不会被它的转换改写。</summary>
    [Test]
    public async Task IndependentComponentMachinesKeepSeparateStateAndDoNotChangeTheirContainer()
    {
        await using var server = new UaServer(); var outer = new StateMachineMemberTestModel(server);
        var inner = new StateMachineTestModel(server, "independent"); AddController(server, outer.BaseType, inner.TypeId);
        var root = Create(outer);
        var first = root.GetComponentMachine(StateMachineMemberTestModel.First, ControllerName);
        var second = root.GetComponentMachine(StateMachineMemberTestModel.Second, ControllerName);
        Assert.That(first.Parent, Is.Null); Assert.That(root.Submachines, Is.Empty);
        var container = root.Current;
        first.Activate(); first.Transition(inner.StartId);
        Assert.That(first.Current.StateId, Is.EqualTo(inner.ReadyId));
        Assert.That(second.Current.Active, Is.False); Assert.That(root.Current, Is.EqualTo(container));
        root.Activate(); var activeContainer = root.Current;
        first.Transition(inner.BackId);
        Assert.That(root.Current, Is.EqualTo(activeContainer));
        root.Deactivate();
        Assert.That(first.Current.Active, Is.True); Assert.That(first.Current.StateId, Is.EqualTo(inner.InitialId));
        Assert.That(root.GetComponentMachine(StateMachineMemberTestModel.First, ControllerName), Is.SameAs(first));
        Reject(() => root.GetComponentMachine(StateMachineMemberTestModel.First), UaStatusCodes.BadNodeIdUnknown);
        Assert.Throws<ArgumentException>(() => root.GetComponentMachine());
    }

    /// <summary>嵌入机器的Guard使用真实实例来源，拒绝、异常、取消及捕获的回调重入都不能影响其他机器。</summary>
    [TestCase("refuse", TestName = "ComponentMachine_GuardRefusalAndRecovery")]
    [TestCase("throw", TestName = "ComponentMachine_GuardExceptionAndRecovery")]
    [TestCase("cancel", TestName = "ComponentMachine_GuardCancellationAndRecovery")]
    [TestCase("reenter", TestName = "ComponentMachine_GuardCaughtReentryAndRecovery")]
    public async Task ComponentGuardFailuresPreserveEveryStateAndAllowRecovery(string fault)
    {
        await using var server = new UaServer(); using var cancellation = new CancellationTokenSource();
        var outer = new StateMachineMemberTestModel(server); var inner = new StateMachineTestModel(server, "embedded-guard", guard: true);
        AddController(server, outer.BaseType, inner.TypeId); var reject = true; UaStateMachine? root = null;
        UaStateMachineGuardContext observed = default;
        root = Create(outer, context =>
        {
            observed = context;
            if (!reject) return true;
            if (fault == "throw") throw new InvalidOperationException("The test host refused its guard.");
            if (fault == "cancel") cancellation.Cancel();
            if (fault == "reenter") Reject(() => root!.Activate(), UaStatusCodes.BadInvalidState);
            return fault != "refuse";
        });
        var first = root.GetComponentMachine(StateMachineMemberTestModel.First, ControllerName);
        var second = root.GetComponentMachine(StateMachineMemberTestModel.Second, ControllerName);
        first.Activate(); var before = first.Current; var beforeRoot = root.Current; var beforeSecond = second.Current;
        if (fault == "throw") Assert.Throws<InvalidOperationException>(() => first.Transition(inner.StartId));
        else if (fault == "cancel") Assert.Throws<OperationCanceledException>(() => first.Transition(inner.StartId, cancellation.Token));
        else Reject(() => first.Transition(inner.StartId), UaStatusCodes.BadInvalidState);
        Assert.That(first.Current, Is.EqualTo(before)); Assert.That(root.Current, Is.EqualTo(beforeRoot));
        Assert.That(second.Current, Is.EqualTo(beforeSecond));
        Assert.That(observed.MachineId, Is.EqualTo(first.NodeId)); Assert.That(observed.TransitionId, Is.EqualTo(inner.StartId));
        Assert.That(observed.GuardId, Is.EqualTo(inner.GuardId));
        reject = false; first.Transition(inner.StartId);
        Assert.That(first.Current.StateId, Is.EqualTo(inner.ReadyId)); Assert.That(root.Current, Is.EqualTo(beforeRoot));
    }

    /// <summary>组件路径只能返回原所有权组的机器，即使地址空间中存在指向另一组的真实引用也不能借用句柄。</summary>
    [Test]
    public async Task ComponentLookupCannotCrossOwnershipGroupsOrUseAnEmptyPath()
    {
        await using var server = new UaServer(); var outer = new StateMachineMemberTestModel(server);
        var inner = new StateMachineTestModel(server, "foreign-controller"); AddController(server, outer.BaseType, inner.TypeId);
        var root = Create(outer); var foreign = inner.Create(name: "Foreign");
        server.AddressSpace.AddReference(root.NodeId, UaNodeIds.HasComponent, foreign.NodeId);
        Reject(() => root.GetComponentMachine(new UaQualifiedName(1, "Foreign")), UaStatusCodes.BadNodeIdUnknown);
        Assert.Throws<ArgumentNullException>(() => root.GetComponentMachine(null!));
        Assert.Throws<ArgumentException>(() => root.GetComponentMachine(new UaQualifiedName[101]));
        var local = root.GetComponentMachine(StateMachineMemberTestModel.First, ControllerName); local.Activate();
        Assert.That(foreign.Current.Active, Is.False);
        root.Remove(); Assert.That(server.StateMachines.Count, Is.EqualTo(1));
        foreign.Activate(); foreign.Transition(inner.StartId); Assert.That(foreign.Current.StateId, Is.EqualTo(inner.ReadyId));
    }

    /// <summary>停止关闭整个所有权组及所属方法，旧动态字段不能在宿主停机后返回成功历史状态。</summary>
    [Test]
    public async Task ShutdownRetiresEveryComponentMachineAndItsMethods()
    {
        await using var server = new UaServer(); var outer = new StateMachineMemberTestModel(server);
        var inner = new StateMachineTestModel(server, "shutdown-controller"); AddController(server, outer.BaseType, inner.TypeId);
        var root = Create(outer); var first = root.GetComponentMachine(StateMachineMemberTestModel.First, ControllerName);
        first.Activate(); var method = StateMachineTestModel.Resolve(server, first.NodeId, StateMachineTestModel.ProceedName);
        var value = StateMachineTestModel.Resolve(server, first.NodeId, new UaQualifiedName(0, "CurrentState"));
        var manager = server.StateMachines;
        await server.DisposeAsync();
        Assert.That(manager.Count, Is.Zero); Assert.That(method.Method!.Executable, Is.False);
        Assert.That(value.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Reject(() => first.Transition(inner.StartId), UaStatusCodes.BadSessionClosed);
        Reject(() => root.GetComponentMachine(StateMachineMemberTestModel.First, ControllerName), UaStatusCodes.BadSessionClosed);
    }

    /// <summary>嵌入根可以再拥有真正状态子机，只有它的活动状态决定后代激活，外层容器仍独立。</summary>
    [Test]
    public async Task ComponentMachinesCanOwnSubstateMachinesWithoutJoiningTheirContainerState()
    {
        await using var server = new UaServer(); var outer = new StateMachineMemberTestModel(server);
        var inner = new StateMachineTestModel(server, "independent-parent"); var leaf = new StateMachineTestModel(server, "owned-leaf");
        var nodes = new List<UaNode>(); var references = new List<UaModelReference>();
        var name = new UaQualifiedName(1, "Leaf");
        HierarchicalStateMachineTestModel.AddChild(nodes, references, inner, name, leaf.TypeId, inner.ReadyId);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        AddController(server, outer.BaseType, inner.TypeId); var root = Create(outer);
        var controller = root.GetComponentMachine(StateMachineMemberTestModel.First, ControllerName);
        var child = controller.GetSubmachine(name);
        Assert.That(server.StateMachines.Count, Is.EqualTo(5)); Assert.That(child.Parent, Is.SameAs(controller));
        controller.Activate(); Assert.That(child.Current.Active, Is.False);
        controller.Transition(inner.StartId); Assert.That(child.Current.StateId, Is.EqualTo(leaf.InitialId));
        child.Transition(leaf.StartId); Assert.That(child.Current.StateId, Is.EqualTo(leaf.ReadyId));
        Assert.That(root.Current.Active, Is.False);
        controller.Transition(inner.BackId); Assert.That(child.Current.Active, Is.False);
        Assert.That(controller.Current.StateId, Is.EqualTo(inner.InitialId));
    }

    /// <summary>声明本身覆盖类型默认变量；改写真实方法元数据后旧实例不能按旧签名提交状态。</summary>
    [Test]
    public async Task EmbeddedDeclarationOverridesAreUsedAndSignatureChangesRequireRecreation()
    {
        await using var server = new UaServer(); var outer = new StateMachineMemberTestModel(server);
        var inner = new StateMachineTestModel(server, "overrides", expression: true, optional: true, unbound: true);
        var declaration = AddController(server, outer.BaseType, inner.TypeId);
        var input = new UaNode(new UaNodeId("embedded-override-input", 1), NodeClass.Variable, StateMachineTestModel.InputName,
            new UaLocalizedText("Input"), UaNodeIds.Boolean, new UaDataValue(UaVariant.FromBoolean(true)),
            writable: true, typeDefinition: UaNodeIds.BaseDataVariableType);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { input },
            addedReferences: new[] { new UaModelReference(declaration, UaNodeIds.HasComponent, input.NodeId) }));
        var root = Create(outer); var first = root.GetComponentMachine(StateMachineMemberTestModel.First, ControllerName);
        Assert.That(StateMachineTestModel.Read(server, first, "CurrentState").StatusCode, Is.EqualTo(UaStatusCodes.BadStateNotActive));
        first.Activate(); first.Transition(inner.StartId);
        Assert.That(first.Current.StateId, Is.EqualTo(inner.ReadyId)); first.Transition(inner.BackId);
        var before = first.Current;
        var changed = new UaMethod(new[] { new Argument { Name = "Mode", DataType = UaNodeIds.Boolean,
            ValueRank = UaValueRanks.Scalar } }, null, static (_, _) => ValueTask.FromResult(new CallMethodResult()), optionalInputCount: 1);
        var arguments = StateMachineTestModel.Resolve(server, inner.MethodId, new UaQualifiedName(0, "InputArguments"));
        arguments.UpdateValue(changed.CreateArgumentsNode(arguments.NodeId, true).Read(UaAttributeIds.Value));
        var description = StateMachineTestModel.Resolve(server, inner.MethodId, new UaQualifiedName(0, "Mode"));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { changed.CreateOptionalInputNode(description.NodeId, 0) },
            removedNodes: new[] { description.NodeId }, addedReferences: new[] { new UaModelReference(inner.MethodId,
                UaNodeIds.HasOptionalInputArgumentDescription, description.NodeId) }));
        Reject(() => first.Transition(inner.StartId), UaStatusCodes.BadInvalidState);
        Assert.That(first.Current, Is.EqualTo(before));
        root.Remove(); var rebuilt = Create(outer).GetComponentMachine(StateMachineMemberTestModel.First, ControllerName);
        rebuilt.Activate(); rebuilt.Transition(inner.StartId);
        Assert.That(rebuilt.Current.StateId, Is.EqualTo(inner.ReadyId));
    }

    /// <summary>嵌入声明被删除或同身份替代时，整组节点和方法退休，不能留下仍可调用的兄弟机器。</summary>
    [TestCase(false, TestName = "ComponentMachine_DeletedDeclarationRetiresGroup")]
    [TestCase(true, TestName = "ComponentMachine_ReplacedDeclarationRetiresGroup")]
    public async Task RemovingAnEmbeddedDeclarationRetiresTheWholeOriginalGroup(bool replace)
    {
        await using var server = new UaServer(); var outer = new StateMachineMemberTestModel(server);
        var inner = new StateMachineTestModel(server, "retirement"); var declaration = AddController(server, outer.BaseType, inner.TypeId);
        var root = Create(outer); var first = root.GetComponentMachine(StateMachineMemberTestModel.First, ControllerName);
        var second = root.GetComponentMachine(StateMachineMemberTestModel.Second, ControllerName);
        first.Activate(); second.Activate();
        var method = StateMachineTestModel.Resolve(server, first.NodeId, StateMachineTestModel.ProceedName);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(replace ? new[] { new UaNode(declaration, NodeClass.Object,
            ControllerName, default, typeDefinition: inner.TypeId) } : null, removedNodes: new[] { declaration },
            addedReferences: replace ? new[] { new UaModelReference(outer.BaseType, UaNodeIds.HasComponent, declaration) } : null));
        Assert.That(server.StateMachines.Count, Is.Zero); Assert.That(method.Method!.Executable, Is.False);
        Assert.That(server.AddressSpace.TryGetNode(root.NodeId, out _), Is.False);
        Assert.That(server.AddressSpace.TryGetNode(second.NodeId, out _), Is.False);
        Reject(() => first.Transition(inner.StartId), UaStatusCodes.BadNodeIdUnknown);
        Reject(() => { _ = second.Current; }, UaStatusCodes.BadNodeIdUnknown);
        Assert.That(Create(outer).Current.Active, Is.False);
    }

    /// <summary>嵌入声明未退休但增加字段时，旧组拒绝结构漂移，重建后两个路径都展开新字段。</summary>
    [Test]
    public async Task ChangedEmbeddedTypeMembersRequireACompleteGroupRebuild()
    {
        await using var server = new UaServer(); var outer = new StateMachineMemberTestModel(server);
        var inner = new StateMachineTestModel(server, "changed-members"); AddController(server, outer.BaseType, inner.TypeId);
        var root = Create(outer); var first = root.GetComponentMachine(StateMachineMemberTestModel.First, ControllerName);
        first.Activate(); var before = first.Current;
        var added = StateMachineMemberTestModel.Property("EmbeddedAdded", new UaQualifiedName(1, "Added"), UaVariant.FromUInt32(37), UaNodeIds.UInt32);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { added },
            addedReferences: new[] { new UaModelReference(inner.TypeId, UaNodeIds.HasProperty, added.NodeId) }));
        Reject(() => first.Transition(inner.StartId), UaStatusCodes.BadInvalidState);
        Assert.That(first.Current, Is.EqualTo(before)); Assert.That(root.Current.Active, Is.False);
        root.Remove(); var rebuilt = Create(outer);
        foreach (var component in new[] { StateMachineMemberTestModel.First, StateMachineMemberTestModel.Second })
            Assert.That(StateMachineTestModel.Resolve(server, rebuilt.NodeId, component, ControllerName, new UaQualifiedName(1, "Added"))
                .Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(37));
    }

    /// <summary>目录剩余额度包含所有嵌入机器；边界前失败无节点，精确边界成功，移除组后额度可复用。</summary>
    [TestCase(2, TestName = "ComponentMachine_InsufficientServerCapacity")]
    [TestCase(3, TestName = "ComponentMachine_ExactServerCapacity")]
    public async Task ComponentMachineCapacityIsSharedWithTheWholeOwnershipGroup(int maximum)
    {
        await using var server = new UaServer { MaximumStateMachines = maximum };
        var outer = new StateMachineMemberTestModel(server); var inner = new StateMachineTestModel(server, "capacity");
        AddController(server, outer.BaseType, inner.TypeId);
        if (maximum == 2)
        {
            Reject(() => Create(outer), UaStatusCodes.BadResourceUnavailable);
            Assert.That(server.StateMachines.Count, Is.Zero);
            Assert.That(server.AddressSpace.TryGetNode(outer.Machine.Id("Instance"), out _), Is.False);
        }
        else
        {
            var root = Create(outer); Assert.That(server.StateMachines.Count, Is.EqualTo(maximum));
            Reject(() => inner.Create(), UaStatusCodes.BadResourceUnavailable);
            root.GetComponentMachine(StateMachineMemberTestModel.Second, ControllerName).Remove();
            Assert.That(server.StateMachines.Count, Is.Zero);
        }
        Assert.That(inner.Create().Current.Active, Is.False); Assert.That(server.StateMachines.Count, Is.EqualTo(1));
    }

    /// <summary>组件绕回祖先机器类型也属于递归，失败后删除声明可在原身份重新创建完整实例。</summary>
    [Test]
    public async Task RecursiveComponentMachineTypesFailWithoutInstallingPartialNodes()
    {
        await using var server = new UaServer(); var outer = new StateMachineMemberTestModel(server);
        var declaration = AddController(server, outer.BaseType, outer.Machine.TypeId);
        Reject(() => Create(outer), UaStatusCodes.BadEncodingLimitsExceeded);
        Assert.That(server.StateMachines.Count, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(outer.Machine.Id("Instance"), out _), Is.False);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { declaration }));
        Assert.That(Create(outer).Current.Active, Is.False); Assert.That(server.StateMachines.Count, Is.EqualTo(1));
    }

    /// <summary>独立机器路径与状态子机共用32层边界，超过一层时尚未安装根或占用容量。</summary>
    [TestCase(32, TestName = "ComponentMachine_ExactDepthBoundary")]
    [TestCase(33, TestName = "ComponentMachine_DepthBoundaryPlusOne")]
    public async Task ComponentMachineDepthUsesTheWholeOwnershipPath(int depth)
    {
        await using var server = new UaServer(); var models = new StateMachineTestModel[depth];
        for (var index = 0; index < depth; index++) models[index] = new(server, "component-depth-" + index);
        for (var index = 0; index < depth - 1; index++) AttachContainer(server, models[index], models[index + 1].TypeId);
        if (depth == 33)
        {
            Reject(() => models[0].Create(), UaStatusCodes.BadEncodingLimitsExceeded);
            Assert.That(server.StateMachines.Count, Is.Zero);
            Assert.That(server.AddressSpace.TryGetNode(models[0].Id("Instance"), out _), Is.False);
        }
        else
        {
            var root = models[0].Create(); var current = root;
            for (var index = 1; index < depth; index++) current = current.GetComponentMachine(new UaQualifiedName(1, "Container"), ControllerName);
            current.Activate(); current.Transition(models[depth - 1].StartId);
            Assert.That(current.Current.StateId, Is.EqualTo(models[depth - 1].ReadyId));
            Assert.That(root.Current.Active, Is.False); Assert.That(server.StateMachines.Count, Is.EqualTo(depth));
        }
    }

    /// <summary>整组128台额度也包含普通组件机器，不允许多个独立根绕过层级总量上限。</summary>
    [TestCase(127, TestName = "ComponentMachine_ExactGroupCapacity")]
    [TestCase(128, TestName = "ComponentMachine_GroupCapacityPlusOne")]
    public async Task ComponentMachineCountUsesTheWholeOwnershipGroup(int embeddedCount)
    {
        await using var server = new UaServer { MaximumStateMachines = 200 };
        var outer = new StateMachineTestModel(server, "component-group"); var inner = new StateMachineTestModel(server, "component-shared");
        var container = new UaNode(outer.Id("Container"), NodeClass.Object, new UaQualifiedName(1, "Container"), default,
            typeDefinition: UaNodeIds.BaseObjectType);
        var nodes = new List<UaNode> { container }; var references = new List<UaModelReference>
            { new(outer.TypeId, UaNodeIds.HasComponent, container.NodeId) };
        for (var index = 0; index < embeddedCount; index++)
        {
            var node = new UaNode(outer.Id("Controller" + index), NodeClass.Object, new UaQualifiedName(1, "Controller" + index),
                default, typeDefinition: inner.TypeId);
            nodes.Add(node); references.Add(new(container.NodeId, UaNodeIds.HasComponent, node.NodeId));
        }
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        if (embeddedCount == 128)
        {
            Reject(() => outer.Create(), UaStatusCodes.BadEncodingLimitsExceeded);
            Assert.That(server.StateMachines.Count, Is.Zero);
            Assert.That(server.AddressSpace.TryGetNode(outer.Id("Instance"), out _), Is.False);
        }
        else
        {
            var root = outer.Create(); Assert.That(server.StateMachines.Count, Is.EqualTo(128));
            var last = root.GetComponentMachine(new UaQualifiedName(1, "Container"), new UaQualifiedName(1, "Controller126"));
            last.Activate(); last.Transition(inner.StartId); Assert.That(last.Current.StateId, Is.EqualTo(inner.ReadyId));
            root.Remove(); Assert.That(server.StateMachines.Count, Is.Zero);
        }
    }

    /// <summary>普通组件方法仍由宿主求和，机器控制没有输出，避免把容器方法输出误传给零输出转换原因。</summary>
    internal static UaStateMachine Create(StateMachineMemberTestModel outer, Func<UaStateMachineGuardContext, bool>? guard = null)
        => outer.Machine.Create(guard: guard, handler: context => context.InputArguments.Length == 2
            ? StateMachineMemberTestModel.Sum(context) : new CallMethodResult());

    /// <summary>组件链每层都通过普通Object承载独立机器，不把它写成必须拥有父状态的直接子机。</summary>
    private static void AttachContainer(UaServer server, StateMachineTestModel owner, UaNodeId type)
    {
        var node = new UaNode(owner.Id("Container"), NodeClass.Object, new UaQualifiedName(1, "Container"), default,
            typeDefinition: UaNodeIds.BaseObjectType);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { node },
            addedReferences: new[] { new UaModelReference(owner.TypeId, UaNodeIds.HasComponent, node.NodeId) }));
        AddController(server, node.NodeId, type);
    }

    /// <summary>失败必须保留预期的UA状态，不能把任意异常当作正确拒绝。</summary>
    internal static void Reject(Action action, uint status) => Assert.That(Assert.Throws<UaException>(() => action())!.StatusCode, Is.EqualTo(status));

    /// <summary>业务限定名与类型声明集中使用字符串身份，不依赖生产实例NodeId的拼接格式。</summary>
    internal static readonly UaQualifiedName ControllerName = new(1, "Controller");

    /// <summary>在组件类型上声明一个真实独立机器，不附加任何HasSubStateMachine父状态关系。</summary>
    internal static UaNodeId AddController(UaServer server, UaNodeId ownerType, UaNodeId machineType)
    {
        var id = new UaNodeId(ownerType + "/Controller", 1);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { new UaNode(id, NodeClass.Object,
            ControllerName, new UaLocalizedText("Controller"), typeDefinition: machineType) },
            addedReferences: new[] { new UaModelReference(ownerType, UaNodeIds.HasComponent, id) }));
        return id;
    }
}
