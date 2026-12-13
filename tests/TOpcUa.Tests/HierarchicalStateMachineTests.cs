using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>层级状态机的进入退出、跨层目标、准备失败、模型所有权和容量回归。</summary>
public sealed class HierarchicalStateMachineTests
{
    /// <summary>整树128台及32层边界可用，第一台或第一层超额在安装前明确失败；额度不是仅检查根机器。</summary>
    [TestCase(false, false, TestName = "Hierarchy_MachineCountAtLimit")]
    [TestCase(false, true, TestName = "Hierarchy_MachineCountBeyondLimit")]
    [TestCase(true, false, TestName = "Hierarchy_DepthAtLimit")]
    [TestCase(true, true, TestName = "Hierarchy_DepthBeyondLimit")]
    public async Task WholeTreeBoundsRejectOnlyTheFirstExceededSize(bool deep, bool exceeds)
    {
        await using var server = new UaServer { MaximumStateMachines = 256 };
        var outer = new StateMachineTestModel(server, "bound-root");
        var nodes = new List<UaNode>(); var references = new List<UaModelReference>();
        var count = deep ? exceeds ? 32 : 31 : exceeds ? 128 : 127;
        var parent = outer;
        var shared = new StateMachineTestModel(server, "shared-bound-child");
        for (var index = 0; index < count; index++)
        {
            var child = deep ? new StateMachineTestModel(server, "depth-child-" + index) : shared;
            HierarchicalStateMachineTestModel.AddChild(nodes, references, parent, new(1, "Child" + index), child.TypeId, parent.InitialId);
            if (deep) parent = child;
        }
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        if (exceeds)
        {
            Assert.That(Assert.Throws<UaException>(() => outer.Create())!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
            Assert.That(server.StateMachines.Count, Is.Zero);
            Assert.That(server.AddressSpace.TryGetNode(outer.Id("Instance"), out _), Is.False);
            return;
        }
        var root = outer.Create(); root.Activate();
        Assert.That(server.StateMachines.Count, Is.EqualTo(count + 1));
        Assert.That(Flatten(root).Select(machine => machine.Current.Active), Is.All.True);
        root.Transition(outer.StartId);
        Assert.That(Flatten(root).Skip(1).Select(machine => machine.Current.Active), Is.All.False);
        root.Remove();
        Assert.That(server.StateMachines.Count, Is.Zero);
    }

    /// <summary>父机声明的边沿可在同一个深层子机内转换，未退出的中间父状态与本地历史保持不变。</summary>
    [Test]
    public async Task AnAncestorOwnedEdgeWithinOneDescendantPreservesIntermediateHistory()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var model = new HierarchicalStateMachineTestModel(server);
        var edge = model.Outer.Id("DeepLocalEdge");
        var nodes = new List<UaNode>(); var references = new List<UaModelReference>();
        StateMachineTestModel.AddTransition(nodes, references, model.Outer.TypeId, edge, new(1, "DeepLocalEdge"),
            HierarchicalStateMachineTestModel.ChoiceEntryNumber, model.Deep.InitialId, model.Deep.ReadyId);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        var root = model.Create(); root.Activate(); root.Transition(model.EnterId);
        var left = root.GetSubmachine(HierarchicalStateMachineTestModel.LeftName);
        var deep = left.GetSubmachine(HierarchicalStateMachineTestModel.DeepName);
        var parentState = root.Current.StateTime; var leftBefore = left.Current;
        clock.Advance(TimeSpan.FromSeconds(1)); root.Transition(edge);
        Assert.That(deep.Current.StateId, Is.EqualTo(model.Deep.ReadyId));
        Assert.That(root.Current.StateTime, Is.EqualTo(parentState));
        Assert.That(root.Current.TransitionId, Is.EqualTo(edge));
        Assert.That(left.Current.StateTime, Is.EqualTo(leftBefore.StateTime));
        Assert.That(left.Current.TransitionId, Is.EqualTo(leftBefore.TransitionId));
        Assert.That(left.Current.EffectiveTransitionTime, Is.EqualTo(clock.GetUtcNow().UtcDateTime));
        Assert.That(deep.Current.TransitionId.IsNull, Is.True);
    }

    /// <summary>普通对象、HasProperty与标准动态字段额外属性均建立真实独占实例，业务数组不串改另一机器或声明。</summary>
    [Test]
    public async Task BusinessComponentsAndExtendedStandardFieldsOwnTheirInstanceValues()
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server);
        var current = model.Id("Current"); var info = model.Id("CurrentInfo");
        var component = model.Id("Component"); var value = model.Id("ArrayValue"); var property = model.Id("Property");
        var nodes = new[] {
            new UaNode(current, NodeClass.Variable, new(0, "CurrentState"), new("CurrentState"), UaNodeIds.LocalizedText,
                typeDefinition: UaNodeIds.FiniteStateVariableType),
            new UaNode(info, NodeClass.Variable, new(1, "Info"), new("Info"), UaNodeIds.String,
                new UaDataValue(new UaVariant(UaBuiltInType.String, "metadata")), typeDefinition: UaNodeIds.PropertyType),
            new UaNode(component, NodeClass.Object, new(1, "Component"), new("Component"), typeDefinition: UaNodeIds.BaseObjectType),
            new UaNode(value, NodeClass.Variable, new(1, "Values"), new("Values"), UaNodeIds.UInt32,
                new UaDataValue(new UaVariant(UaBuiltInType.UInt32, new uint[] { 3, 7 }, true)), writable: true, valueRank: UaValueRanks.OneDimension,
                typeDefinition: UaNodeIds.BaseDataVariableType, options: new UaNodeOptions { ArrayDimensions = new uint[] { 2 } }),
            new UaNode(property, NodeClass.Variable, new(1, "Property"), new("Property"), UaNodeIds.Boolean,
                new UaDataValue(UaVariant.FromBoolean(true)), typeDefinition: UaNodeIds.PropertyType) };
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: new[] {
            new UaModelReference(model.TypeId, UaNodeIds.HasComponent, current), new(current, UaNodeIds.HasProperty, info),
            new(model.TypeId, UaNodeIds.HasComponent, component), new(component, UaNodeIds.HasComponent, value),
            new(model.TypeId, UaNodeIds.HasProperty, property) }));
        var first = model.Create(); var second = model.Create(name: "Second");
        first.Activate(); second.Activate();
        var firstValue = StateMachineTestModel.Resolve(server, first.NodeId, new UaQualifiedName(1, "Component"), new UaQualifiedName(1, "Values"));
        var secondValue = StateMachineTestModel.Resolve(server, second.NodeId, new UaQualifiedName(1, "Component"), new UaQualifiedName(1, "Values"));
        var array = (uint[])firstValue.Read(UaAttributeIds.Value).Value!.Value.Value!;
        array[0] = 19;
        Assert.That((uint[])secondValue.Read(UaAttributeIds.Value).Value!.Value.Value!, Is.EqualTo(new uint[] { 3, 7 }));
        Assert.That((uint[])nodes[3].Read(UaAttributeIds.Value).Value!.Value.Value!, Is.EqualTo(new uint[] { 3, 7 }));
        Assert.That((uint[])firstValue.Read(UaAttributeIds.ArrayDimensions).Value!.Value.Value!, Is.EqualTo(new uint[] { 2 }));
        Assert.That(StateMachineTestModel.Resolve(server, first.NodeId, new UaQualifiedName(0, "CurrentState"), new UaQualifiedName(1, "Info"))
            .Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo("metadata"));
        Assert.That(StateMachineTestModel.Resolve(server, first.NodeId, new UaQualifiedName(1, "Property")).Read(UaAttributeIds.Value).Value!.Value.GetBoolean(), Is.True);
        first.Transition(model.StartId);
        Assert.That(StateMachineTestModel.Read(server, first, "CurrentState", "Id").Value!.Value.Value, Is.EqualTo(model.ReadyId));
    }

    /// <summary>模型新增Guard、业务变量、标准额外属性及普通对象不能被旧实例静默省略，重建后新成员参与真实运行。</summary>
    [TestCase("guard", TestName = "Hierarchy_NewGuardRequiresInstanceRebuild")]
    [TestCase("variable", TestName = "Hierarchy_NewVariableRequiresInstanceRebuild")]
    [TestCase("property", TestName = "Hierarchy_NewStandardPropertyRequiresInstanceRebuild")]
    [TestCase("object", TestName = "Hierarchy_NewObjectRequiresInstanceRebuild")]
    public async Task MemberStructureChangesCannotContinueUsingAnIncompleteInstance(string change)
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server);
        var root = model.Create(_ => false); var original = root.Activate();
        var nodes = new List<UaNode>(); var references = new List<UaModelReference>();
        var added = model.Id("AddedMember");
        if (change == "guard")
        {
            nodes.Add(new(added, NodeClass.Variable, new(1, "Added"), new("Added"), UaNodeIds.LocalizedText,
                new UaDataValue(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("Allowed"))), typeDefinition: UaNodeIds.GuardVariableType));
            references.Add(new(model.StartId, UaNodeIds.HasGuard, added));
        }
        else if (change == "property")
        {
            var current = model.Id("CurrentDeclaration");
            nodes.Add(new(current, NodeClass.Variable, new(0, "CurrentState"), new("CurrentState"), UaNodeIds.LocalizedText,
                typeDefinition: UaNodeIds.FiniteStateVariableType));
            nodes.Add(new(added, NodeClass.Variable, new(1, "Added"), new("Added"), UaNodeIds.Boolean,
                new UaDataValue(UaVariant.FromBoolean(true)), typeDefinition: UaNodeIds.PropertyType));
            references.Add(new(model.TypeId, UaNodeIds.HasComponent, current)); references.Add(new(current, UaNodeIds.HasProperty, added));
        }
        else
        {
            nodes.Add(change == "object" ? new(added, NodeClass.Object, new(1, "Added"), new("Added"), typeDefinition: UaNodeIds.BaseObjectType)
                : new(added, NodeClass.Variable, new(1, "Added"), new("Added"), UaNodeIds.Boolean,
                    new UaDataValue(UaVariant.FromBoolean(true)), typeDefinition: UaNodeIds.BaseDataVariableType));
            references.Add(new(model.TypeId, UaNodeIds.HasComponent, added));
        }
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        Reject(() => root.Transition(model.StartId));
        Assert.That(root.Current, Is.EqualTo(original));
        root.Remove(); var replacement = model.Create(_ => true); replacement.Activate();
        replacement.Transition(model.StartId);
        Assert.That(replacement.Current.StateId, Is.EqualTo(model.ReadyId));
        if (change == "property") Assert.That(StateMachineTestModel.Resolve(server, replacement.NodeId, new UaQualifiedName(0, "CurrentState"),
            new UaQualifiedName(1, "Added")).Read(UaAttributeIds.Value).Value!.Value.GetBoolean(), Is.True);
        else if (change != "guard") Assert.That(StateMachineTestModel.Resolve(server, replacement.NodeId, new UaQualifiedName(1, "Added")).NodeId, Is.Not.EqualTo(added));
    }

    /// <summary>具体基型可新增子机及跨层边沿，但新增本地边沿和本地状态仍须拒绝。</summary>
    [TestCase("cross", TestName = "Hierarchy_ConcreteSubtypeAddsSubmachineAndCrossEdge")]
    [TestCase("edge", TestName = "Hierarchy_ConcreteSubtypeRejectsNewLocalEdge")]
    [TestCase("state", TestName = "Hierarchy_ConcreteSubtypeRejectsNewLocalState")]
    public async Task ConcreteInheritanceAllowsOnlyTheStandardHierarchicalExtension(string change)
    {
        await using var server = new UaServer();
        var parent = new StateMachineTestModel(server, "base-machine");
        var child = new StateMachineTestModel(server, "sub-machine");
        var type = parent.Id("Derived"); var edge = parent.Id("DerivedEdge");
        var sub = parent.Id("DerivedChild"); var instance = parent.Id("DerivedInstance");
        var nodes = new List<UaNode> { new(type, NodeClass.ObjectType, new(1, "Derived"), new("Derived")),
            new(sub, NodeClass.Object, HierarchicalStateMachineTestModel.LeftName, new("Left"), typeDefinition: child.TypeId) };
        var references = new List<UaModelReference> { new(parent.TypeId, UaNodeIds.HasSubtype, type),
            new(type, UaNodeIds.HasComponent, sub), new(parent.ReadyId, UaNodeIds.HasSubStateMachine, sub) };
        if (change == "state") StateMachineTestModel.AddState(nodes, references, type, parent.Id("Added"), new(1, "Added"), StateMachineTestModel.ChoiceNumber);
        else StateMachineTestModel.AddTransition(nodes, references, type, edge, new(1, "DerivedEdge"), HierarchicalStateMachineTestModel.EnterNumber,
            parent.InitialId, change == "cross" ? child.ReadyId : parent.ReadyId);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        if (change != "cross")
        {
            Reject(() => server.StateMachines.Create(new UaStateMachineOptions { NodeId = instance, Name = "DerivedInstance", TypeDefinition = type }));
            Assert.That(server.StateMachines.Count, Is.Zero);
            Assert.That(server.AddressSpace.TryGetNode(instance, out _), Is.False);
            return;
        }
        var root = server.StateMachines.Create(new UaStateMachineOptions { NodeId = instance, Name = "DerivedInstance", TypeDefinition = type });
        root.Activate(); root.Transition(edge);
        Assert.That(root.Current.StateId, Is.EqualTo(parent.ReadyId));
        Assert.That(root.GetSubmachine(HierarchicalStateMachineTestModel.LeftName).Current.StateId, Is.EqualTo(child.ReadyId));
        Assert.That(root.Current.TransitionId, Is.EqualTo(edge));
        root.Remove();
        Assert.That(server.StateMachines.Count, Is.Zero);
    }

    /// <summary>子机准备回调拒绝、抛错、取消和捕获重入都不能改变任何父子快照，取消或故障解除后真实方法恢复。</summary>
    [TestCase("false", TestName = "Hierarchy_ChildGuardRefusal")]
    [TestCase("throw", TestName = "Hierarchy_ChildGuardException")]
    [TestCase("cancel", TestName = "Hierarchy_ChildGuardCancellation")]
    [TestCase("reentry", TestName = "Hierarchy_ChildGuardCaughtReentry")]
    [TestCase("result", TestName = "Hierarchy_ChildMethodBusinessFailure")]
    public async Task ChildCallbacksCannotPartiallyCommitAParentOrSibling(string fault)
    {
        await using var server = new UaServer();
        var model = new HierarchicalStateMachineTestModel(server, parallel: true, guard: fault != "result");
        using var cancellation = new CancellationTokenSource();
        var fail = true;
        UaStateMachine? root = null;
        UaStateMachineGuardContext seen = default;
        root = model.Create(context =>
        {
            seen = context;
            if (!fail) return true;
            if (fault == "false") return false;
            if (fault == "throw") throw new InvalidOperationException("The child guard failed.");
            if (fault == "cancel") cancellation.Cancel();
            if (fault == "reentry") { try { root!.Deactivate(); } catch (UaException) { } }
            return true;
        }, _ => new CallMethodResult { StatusCode = fail && fault == "result" ? UaStatusCodes.BadInvalidArgument : UaStatusCodes.Good });
        root.Activate(); root.Transition(model.Outer.StartId);
        var left = root.GetSubmachine(HierarchicalStateMachineTestModel.LeftName);
        var snapshots = Flatten(root).Select(machine => machine.Current).ToArray();
        var request = new CallMethodRequest { ObjectId = left.NodeId, MethodId = model.Left.MethodId };
        if (fault == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(async () => await server.AddressSpace.CallAsync(request, cancellation.Token));
        else
        {
            var result = await server.AddressSpace.CallAsync(request, cancellation.Token);
            Assert.That(result.StatusCode, Is.EqualTo(fault switch
            {
                "result" => UaStatusCodes.BadInvalidArgument,
                "throw" => UaStatusCodes.BadUnexpectedError,
                _ => UaStatusCodes.BadInvalidState
            }));
        }
        Assert.That(Flatten(root).Select(machine => machine.Current), Is.EqualTo(snapshots));
        if (fault != "result") Assert.That(seen, Is.EqualTo(new UaStateMachineGuardContext(left.NodeId, model.Left.StartId, model.Left.GuardId)));
        fail = false;
        var recovery = await server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = left.NodeId, MethodId = model.Left.MethodId });
        Assert.That(recovery.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(left.Current.StateId, Is.EqualTo(model.Left.ReadyId));
        Assert.That(root.GetSubmachine(HierarchicalStateMachineTestModel.RightName).Current.StateId, Is.EqualTo(model.Right.InitialId));
    }

    /// <summary>父状态决定哪些子机活动；进入三级状态后父退出和停用都关闭后代品质，再进入重新使用初态。</summary>
    [Test]
    public async Task ParentEntryExitAndDeactivationControlEveryDescendant()
    {
        await using var server = new UaServer();
        var model = new HierarchicalStateMachineTestModel(server);
        var root = model.Create();
        var left = root.GetSubmachine(HierarchicalStateMachineTestModel.LeftName);
        var right = root.GetSubmachine(HierarchicalStateMachineTestModel.RightName);
        var deep = left.GetSubmachine(HierarchicalStateMachineTestModel.DeepName);
        Assert.That(server.StateMachines.Count, Is.EqualTo(4));
        Assert.That(StateMachineTestModel.Resolve(server, root.NodeId, HierarchicalStateMachineTestModel.LeftName).NodeId, Is.EqualTo(left.NodeId));
        Assert.That(left.Parent, Is.SameAs(root));
        Assert.That(left.ParentStateId, Is.EqualTo(model.Outer.ReadyId));
        Reject(() => left.Activate());
        root.Activate();
        Assert.That(right.Current.StateId, Is.EqualTo(model.Right.InitialId));
        Assert.That(right.Current.Active, Is.True);
        AssertInactive(server, left, deep);
        root.Transition(model.Outer.StartId);
        Assert.That(left.Current.StateId, Is.EqualTo(model.Left.InitialId));
        AssertInactive(server, right, deep);
        left.Transition(model.Left.StartId);
        Assert.That(deep.Current.Active, Is.True);
        deep.Transition(model.Deep.StartId);
        root.Transition(model.Outer.BackId);
        AssertInactive(server, left, deep);
        Assert.That(deep.Current.StateId, Is.EqualTo(model.Deep.ReadyId));
        root.Transition(model.Outer.StartId);
        left.Transition(model.Left.StartId);
        Assert.That(deep.Current.StateId, Is.EqualTo(model.Deep.InitialId));
        root.Deactivate();
        AssertInactive(server, root, left, right, deep);
        Assert.That(root.Activate().StateId, Is.EqualTo(model.Outer.InitialId));
        Assert.That(right.Current.Active, Is.True);
    }

    /// <summary>子机本地转换改变祖先有效信息，不能伪造父级本地转换或源时标。</summary>
    [Test]
    public async Task DescendantTransitionsUpdateEffectiveTimeWithoutForgingParentHistory()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var model = new HierarchicalStateMachineTestModel(server);
        var root = model.Create();
        root.Activate(); root.Transition(model.Outer.StartId);
        var parent = root.Current;
        var left = root.GetSubmachine(HierarchicalStateMachineTestModel.LeftName);
        var leftState = left.Current;
        clock.Advance(TimeSpan.FromSeconds(2));
        var result = await server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = left.NodeId, MethodId = model.Left.MethodId });
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(left.Current.StateId, Is.EqualTo(model.Left.ReadyId));
        Assert.That(left.Current.StateTime, Is.GreaterThan(leftState.StateTime));
        Assert.That(root.Current.TransitionId, Is.EqualTo(parent.TransitionId));
        Assert.That(root.Current.TransitionTime, Is.EqualTo(parent.TransitionTime));
        Assert.That(root.Current.StateTime, Is.EqualTo(parent.StateTime));
        Assert.That(root.Current.EffectiveTransitionTime, Is.EqualTo(clock.GetUtcNow().UtcDateTime));
        Assert.That(root.Current.EffectiveDisplayName, Is.EqualTo(left.GetSubmachine(HierarchicalStateMachineTestModel.DeepName).Current.StateDisplayName));
        Assert.That(StateMachineTestModel.Read(server, root, "LastTransition", "TransitionTime").Value!.Value.GetDateTime(), Is.EqualTo(parent.TransitionTime));
        Assert.That(StateMachineTestModel.Read(server, root, "LastTransition", "EffectiveTransitionTime").Value!.Value.GetDateTime(), Is.EqualTo(clock.GetUtcNow().UtcDateTime));
    }

    /// <summary>跨层端点可以直接进入二级或三级目标，父级中间状态和不相关兄弟按真实所属关系处理。</summary>
    [TestCase(false, TestName = "Hierarchy_EnterSecondLevel")]
    [TestCase(true, TestName = "Hierarchy_EnterThirdLevel")]
    public async Task CrossLevelEntrySelectsTheExplicitTargetInsteadOfItsInitialState(bool deepTarget)
    {
        await using var server = new UaServer();
        var model = new HierarchicalStateMachineTestModel(server);
        var root = model.Create(); root.Activate();
        var left = root.GetSubmachine(HierarchicalStateMachineTestModel.LeftName);
        var deep = left.GetSubmachine(HierarchicalStateMachineTestModel.DeepName);
        root.Transition(deepTarget ? model.DeepId : model.EnterId);
        Assert.That(root.Current.StateId, Is.EqualTo(model.Outer.ReadyId));
        Assert.That(left.Current.StateId, Is.EqualTo(model.Left.ReadyId));
        Assert.That(deep.Current.StateId, Is.EqualTo(deepTarget ? model.Deep.ReadyId : model.Deep.InitialId));
        Assert.That(deep.Current.Active, Is.True);
        Assert.That(root.GetSubmachine(HierarchicalStateMachineTestModel.RightName).Current.Active, Is.False);
        Assert.That(root.Current.TransitionId, Is.EqualTo(deepTarget ? model.DeepId : model.EnterId));
        Assert.That(left.Current.TransitionId.IsNull, Is.True);
    }

    /// <summary>跨层原因方法以真正子状态决定可执行性，并在返回父状态时一并退出后代。</summary>
    [Test]
    public async Task CrossLevelCauseTracksTheActiveSourceAndExitsItsSubtree()
    {
        await using var server = new UaServer();
        var model = new HierarchicalStateMachineTestModel(server);
        var root = model.Create(); root.Activate();
        var method = StateMachineTestModel.Resolve(server, root.NodeId, HierarchicalStateMachineTestModel.JumpName);
        Assert.That(method.Method!.Executable, Is.False);
        root.Transition(model.Outer.StartId);
        Assert.That(method.Method!.Executable, Is.False);
        var left = root.GetSubmachine(HierarchicalStateMachineTestModel.LeftName);
        left.Transition(model.Left.StartId);
        Assert.That(method.Method!.Executable, Is.True);
        var called = await server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = root.NodeId, MethodId = model.JumpId });
        Assert.That(called.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(root.Current.StateId, Is.EqualTo(model.Outer.InitialId));
        Assert.That(root.Current.TransitionId, Is.EqualTo(model.LeaveId));
        AssertInactive(server, left, left.GetSubmachine(HierarchicalStateMachineTestModel.DeepName));
        Assert.That(method.Method.Executable, Is.False);
    }

    /// <summary>兄弟跨层转换支持更换父状态及同父状态分叉，同父时保留父状态进入时间。</summary>
    [TestCase(false, TestName = "Hierarchy_SiblingAcrossParentStates")]
    [TestCase(true, TestName = "Hierarchy_ParallelSiblingTransition")]
    public async Task SiblingTransitionsPreserveOnlyTheUnaffectedParentState(bool parallel)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var model = new HierarchicalStateMachineTestModel(server, parallel: parallel);
        var root = model.Create(); root.Activate(); root.Transition(model.Outer.StartId);
        var previous = root.Current;
        var left = root.GetSubmachine(HierarchicalStateMachineTestModel.LeftName);
        var right = root.GetSubmachine(HierarchicalStateMachineTestModel.RightName);
        clock.Advance(TimeSpan.FromSeconds(1));
        root.Transition(model.SwapId);
        AssertInactive(server, left);
        Assert.That(right.Current.Active, Is.True);
        Assert.That(right.Current.StateId, Is.EqualTo(model.Right.ReadyId));
        Assert.That(root.Current.StateId, Is.EqualTo(parallel ? model.Outer.ReadyId : model.Outer.InitialId));
        Assert.That(root.Current.StateTime, parallel ? Is.EqualTo(previous.StateTime) : Is.GreaterThan(previous.StateTime));
        Assert.That(root.Current.TransitionId, Is.EqualTo(model.SwapId));
    }

    /// <summary>没有InitialState的子机不会凭空选择状态，所属父状态活动后可显式进入。</summary>
    [Test]
    public async Task SubmachineWithoutInitialStateRequiresAnExplicitActivation()
    {
        await using var server = new UaServer();
        var model = new HierarchicalStateMachineTestModel(server);
        ChangeType(server, model.Left.InitialId, UaNodeIds.InitialStateType, UaNodeIds.StateType);
        var root = model.Create(); root.Activate(); root.Transition(model.Outer.StartId);
        var left = root.GetSubmachine(HierarchicalStateMachineTestModel.LeftName);
        AssertInactive(server, left);
        Reject(() => left.Activate());
        Assert.That(left.Activate(model.Left.ReadyId).StateId, Is.EqualTo(model.Left.ReadyId));
        Assert.That(left.GetSubmachine(HierarchicalStateMachineTestModel.DeepName).Current.Active, Is.True);
    }

    /// <summary>同一子机类型复用时本地方法和可用集合各归自己的实例，不串改兄弟状态。</summary>
    [Test]
    public async Task ReusedSubmachineTypesHaveIndependentMethodsAndAvailableSets()
    {
        await using var server = new UaServer();
        var model = new HierarchicalStateMachineTestModel(server, shared: true, parallel: true, cross: false);
        var root = model.Create(); root.Activate(); root.Transition(model.Outer.StartId);
        var left = root.GetSubmachine(HierarchicalStateMachineTestModel.LeftName);
        var right = root.GetSubmachine(HierarchicalStateMachineTestModel.RightName);
        left.SetAvailable(null, Array.Empty<UaNodeId>());
        var refused = await server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = left.NodeId, MethodId = model.Left.MethodId });
        Assert.That(refused.StatusCode, Is.EqualTo(UaStatusCodes.BadNotExecutable));
        var accepted = await server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = right.NodeId, MethodId = model.Left.MethodId });
        Assert.That(accepted.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(left.Current.StateId, Is.EqualTo(model.Left.InitialId));
        Assert.That(right.Current.StateId, Is.EqualTo(model.Left.ReadyId));
        Assert.That(left.NodeId, Is.Not.EqualTo(right.NodeId));
        left.SetAvailable(null, null);
        Assert.That(left.Transition(model.Left.StartId).StateId, Is.EqualTo(model.Left.ReadyId));
    }

    /// <summary>子机Choice失败、显式目标不可用和预取消不能泄漏父级首次边沿或告警效果，恢复后可正常提交。</summary>
    [TestCase("choice", TestName = "Hierarchy_ChoiceFailureIsAtomic")]
    [TestCase("available", TestName = "Hierarchy_UnavailableTargetIsAtomic")]
    [TestCase("cancel", TestName = "Hierarchy_CancellationIsAtomic")]
    public async Task PreparationFailuresKeepEverySnapshotAndAlarmEffectUnchanged(string fault)
    {
        await using var server = new UaServer();
        var model = new HierarchicalStateMachineTestModel(server, choice: true);
        var alarm = AlarmTransitionTestModel.Alarm(server, "hierarchy-effect");
        AlarmTransitionTestModel.Link(server, model.EnterId, UaNodeIds.HasEffectDisable, alarm.NodeId);
        var root = model.Create(_ => true); root.Activate();
        var left = root.GetSubmachine(HierarchicalStateMachineTestModel.LeftName);
        var snapshots = Flatten(root).Select(machine => machine.Current).ToArray();
        if (fault == "choice") left.SetAvailable(null, Array.Empty<UaNodeId>());
        else if (fault == "available") left.SetAvailable(new[] { model.Left.InitialId }, null);
        using var cancellation = new CancellationTokenSource();
        if (fault == "cancel") cancellation.Cancel();
        if (fault == "cancel") Assert.Throws<OperationCanceledException>(() => root.Transition(model.EnterId, cancellation.Token));
        else
        {
            var entry = fault == "choice" ? AddChoiceEntry(model) : model.EnterId;
            if (fault == "choice") AlarmTransitionTestModel.Link(server, entry, UaNodeIds.HasEffectDisable, alarm.NodeId);
            Reject(() => root.Transition(entry));
        }
        Assert.That(Flatten(root).Select(machine => machine.Current), Is.EqualTo(snapshots));
        Assert.That(alarm.Current.Enabled, Is.True);
        left.SetAvailable(null, null);
        root.Transition(model.EnterId);
        Assert.That(root.Current.StateId, Is.EqualTo(model.Outer.ReadyId));
        Assert.That(left.Current.StateId, Is.EqualTo(model.Left.ReadyId));
        Assert.That(alarm.Current.Enabled, Is.False);
    }

    /// <summary>共享类型跨层端点无法唯一定位时、子机孤立、多父和递归类型都在安装前整批拒绝。</summary>
    [TestCase("ambiguous", TestName = "Hierarchy_RejectsSharedEndpointAmbiguity")]
    [TestCase("orphan", TestName = "Hierarchy_RejectsOrphanSubmachine")]
    [TestCase("owners", TestName = "Hierarchy_RejectsMultipleParentStates")]
    [TestCase("cycle", TestName = "Hierarchy_RejectsRecursiveTypes")]
    public async Task InvalidHierarchiesCannotInstallAPartialTree(string fault)
    {
        await using var server = new UaServer();
        var model = new HierarchicalStateMachineTestModel(server, shared: fault == "ambiguous");
        if (fault == "orphan") server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences:
            new[] { new UaModelReference(model.Outer.ReadyId, UaNodeIds.HasSubStateMachine, model.Outer.Id("Left")) }));
        else if (fault == "owners") server.AddressSpace.AddReference(model.Outer.InitialId, UaNodeIds.HasSubStateMachine, model.Outer.Id("Left"));
        else if (fault == "cycle")
            ChangeType(server, model.Outer.Id("Left"), model.Left.TypeId, model.Outer.TypeId);
        var error = Assert.Throws<UaException>(() => model.Create());
        Assert.That(error!.StatusCode, Is.EqualTo(fault == "cycle" ? UaStatusCodes.BadEncodingLimitsExceeded : UaStatusCodes.BadInvalidState));
        Assert.That(server.StateMachines.Count, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(model.Outer.Id("Instance"), out _), Is.False);
    }

    /// <summary>整树数量计入服务器配额，容量拒绝和节点冲突都不留下根或子机。</summary>
    [TestCase(false, TestName = "Hierarchy_WholeTreeCapacity")]
    [TestCase(true, TestName = "Hierarchy_WholeTreeNodeConflict")]
    public async Task InstallationChecksTheWholeTreeBeforeRegistration(bool conflict)
    {
        await using var server = new UaServer { MaximumStateMachines = conflict ? 4 : 3 };
        var model = new HierarchicalStateMachineTestModel(server);
        if (conflict)
        {
            var foreign = new UaNode(model.Outer.Id("Instance"), NodeClass.Object, new(1, "Foreign"), new("Foreign"), typeDefinition: UaNodeIds.BaseObjectType);
            server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { foreign }));
        }
        var error = Assert.Throws<UaException>(() => model.Create());
        Assert.That(error!.StatusCode, Is.EqualTo(conflict ? UaStatusCodes.BadNodeIdExists : UaStatusCodes.BadResourceUnavailable));
        Assert.That(server.StateMachines.Count, Is.Zero);
        if (conflict)
        {
            Assert.That(server.AddressSpace.TryGetNode(model.Outer.Id("Instance"), out var original), Is.True);
            Assert.That(original!.BrowseName.Name, Is.EqualTo("Foreign"));
        }
        else Assert.That(server.AddressSpace.TryGetNode(model.Outer.Id("Instance"), out _), Is.False);
    }

    /// <summary>任意所属字段或子声明被删除都会关闭整树；子句柄卸载按整树所有权回收全部节点。</summary>
    [TestCase("field", TestName = "Hierarchy_DeletedFieldRetiresWholeTree")]
    [TestCase("declaration", TestName = "Hierarchy_DeletedDeclarationRetiresWholeTree")]
    [TestCase("remove", TestName = "Hierarchy_ChildRemovalUnloadsWholeTree")]
    [TestCase("stop", TestName = "Hierarchy_StopRetiresWholeTree")]
    public async Task TreeOwnershipAndShutdownRetireEveryHandle(string mode)
    {
        await using var server = new UaServer();
        var model = new HierarchicalStateMachineTestModel(server);
        var root = model.Create(); root.Activate();
        var machines = Flatten(root).ToArray();
        var manager = server.StateMachines;
        var field = StateMachineTestModel.Resolve(server, machines[1].NodeId, new UaQualifiedName(0, "CurrentState"));
        if (mode == "field") server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { field.NodeId }));
        else if (mode == "declaration") server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { model.Outer.Id("Left") }));
        else if (mode == "remove") machines[1].Remove();
        else await server.DisposeAsync();
        Assert.That(manager.Count, Is.Zero);
        foreach (var machine in machines)
        {
            Assert.Throws<UaException>(() => _ = machine.Current);
            Assert.Throws<UaException>(() => machine.Activate());
        }
        Assert.That(field.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        if (mode == "remove")
            foreach (var machine in machines) Assert.That(server.AddressSpace.TryGetNode(machine.NodeId, out _), Is.False);
    }

    /// <summary>类型运行期间新增子机结构必须显式重建，旧实例不能省略新声明继续提交本地转换。</summary>
    [Test]
    public async Task StructuralModelChangesCannotSilentlyOmitANewSubmachine()
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server);
        var root = model.Create(); root.Activate();
        var child = new StateMachineTestModel(server, "late-child");
        var nodes = new List<UaNode>(); var references = new List<UaModelReference>();
        HierarchicalStateMachineTestModel.AddChild(nodes, references, model, new(1, "Late"), child.TypeId, model.ReadyId);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        Reject(() => root.Transition(model.StartId));
        Assert.That(root.Current.StateId, Is.EqualTo(model.InitialId));
        root.Remove();
        var replacement = model.Create(); replacement.Activate(); replacement.Transition(model.StartId);
        Assert.That(replacement.GetSubmachine(new(1, "Late")).Current.Active, Is.True);
    }

    /// <summary>临时业务边沿指向Choice，复用标准图的真实状态而不修改引擎内部。</summary>
    private static UaNodeId AddChoiceEntry(HierarchicalStateMachineTestModel model)
    {
        var nodes = new List<UaNode>(); var references = new List<UaModelReference>();
        var id = model.Outer.Id("EnterChoice");
        StateMachineTestModel.AddTransition(nodes, references, model.Outer.TypeId, id, new(1, "EnterChoice"), HierarchicalStateMachineTestModel.ChoiceEntryNumber,
            model.Outer.InitialId, model.Left.ChoiceId);
        model.Server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        return id;
    }

    /// <summary>从根状态机开始枚举运行中的状态机层次。</summary>
    internal static IEnumerable<UaStateMachine> Flatten(UaStateMachine root)
    {
        yield return root;
        foreach (var child in root.Submachines)
            foreach (var descendant in Flatten(child)) yield return descendant;
    }

    /// <summary>停用断言同时检查运行标记和真实标准字段品质，不用单一布尔值代替协议行为。</summary>
    private static void AssertInactive(UaServer server, params UaStateMachine[] machines)
    {
        foreach (var machine in machines)
        {
            Assert.That(machine.Current.Active, Is.False);
            Assert.That(StateMachineTestModel.Read(server, machine, "CurrentState").StatusCode, Is.EqualTo(UaStatusCodes.BadStateNotActive));
            Assert.That(StateMachineTestModel.Read(server, machine, "LastTransition").StatusCode, Is.EqualTo(UaStatusCodes.BadStateNotActive));
        }
    }

    /// <summary>非法层级操作必须带有明确标准状态码，不能靠任意异常使负例通过。</summary>
    private static void Reject(Action operation)
        => Assert.That(Assert.Throws<UaException>(() => operation())!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));

    /// <summary>在一次地址空间更新中替换 HasTypeDefinition 引用，保留节点标识。</summary>
    private static void ChangeType(UaServer server, UaNodeId id, UaNodeId previous, UaNodeId next)
        => server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] { new UaModelReference(id, UaNodeIds.HasTypeDefinition, next) },
            removedReferences: new[] { new UaModelReference(id, UaNodeIds.HasTypeDefinition, previous) }));
}
