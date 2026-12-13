using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通用有限状态机的状态身份、类型约束、Guard/Choice、方法及生命周期回归。</summary>
public sealed class StateMachineTests
{
    /// <summary>直接添加引用不推进批次版本，已激活状态机仍须在下一次转换前采纳新增的告警效果。</summary>
    [Test]
    public async Task DirectReferenceChangeRebuildsAnActiveMachineGraph()
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server);
        var alarm = AlarmTransitionTestModel.Alarm(server, "direct-reference-effect");
        var machine = model.Create();
        machine.Activate();
        var version = server.AddressSpace.ModelVersion;

        server.AddressSpace.AddReference(model.StartId, UaNodeIds.HasEffectDisable, alarm.NodeId);

        Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(version));
        Assert.That(alarm.Current.Enabled, Is.True);
        Assert.That(machine.Transition(model.StartId).StateId, Is.EqualTo(model.ReadyId));
        Assert.That(alarm.Current.Enabled, Is.False);
    }

    /// <summary>未激活字段为BadStateNotActive，转换后的真实编号、首次声明Id和源时标一致。</summary>
    [Test]
    public async Task ActivationTransitionsAndDeactivationPreserveTheProtocolIdentityAndHistory()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var model = new StateMachineTestModel(server);
        var machine = model.Create();
        Assert.That(StateMachineTestModel.Read(server, machine, "CurrentState").StatusCode, Is.EqualTo(UaStatusCodes.BadStateNotActive));
        var initial = machine.Activate();
        Assert.That(initial.StateId, Is.EqualTo(model.InitialId));
        Assert.That(StateMachineTestModel.Read(server, machine, "CurrentState", "Number").Value!.Value.GetUInt32(), Is.EqualTo(StateMachineTestModel.InitialNumber));
        Assert.That(StateMachineTestModel.Read(server, machine, "LastTransition").StatusCode, Is.EqualTo(UaStatusCodes.BadStateNotActive));
        clock.Advance(TimeSpan.FromSeconds(1));
        var ready = machine.Transition(model.StartId);
        Assert.That(ready.StateId, Is.EqualTo(model.ReadyId));
        Assert.That(ready.TransitionId, Is.EqualTo(model.StartId));
        Assert.That(ready.StateTime, Is.EqualTo(clock.GetUtcNow().UtcDateTime));
        Assert.That(StateMachineTestModel.Read(server, machine, "CurrentState", "Id").Value!.Value.Value, Is.EqualTo(model.ReadyId));
        Assert.That(StateMachineTestModel.Read(server, machine, "LastTransition", "Number").Value!.Value.GetUInt32(), Is.EqualTo(StateMachineTestModel.StartNumber));
        Assert.That(StateMachineTestModel.Read(server, machine, "LastTransition", "TransitionTime").Value!.Value.GetDateTime(), Is.EqualTo(ready.TransitionTime));
        Assert.That(StateMachineTestModel.Read(server, machine, "CurrentState").SourceTimestamp, Is.EqualTo(ready.StateTime));
        clock.Advance(TimeSpan.FromSeconds(1));
        machine.Deactivate();
        Assert.That(StateMachineTestModel.Read(server, machine, "LastTransition", "Id").StatusCode, Is.EqualTo(UaStatusCodes.BadStateNotActive));
        Assert.That(machine.Activate().TransitionId, Is.EqualTo(ready.TransitionId));
        Assert.That(machine.Current.TransitionTime, Is.EqualTo(ready.TransitionTime));
    }

    /// <summary>错误边沿、外部身份及重复激活均无状态副作用，后继合法转换仍可成功。</summary>
    [Test]
    public async Task InvalidEdgesAndRepeatedActivationLeaveTheMachineUsable()
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server);
        var machine = model.Create();
        Reject(() => machine.Transition(model.StartId), UaStatusCodes.BadInvalidState);
        var original = machine.Activate();
        Reject(() => machine.Activate(), UaStatusCodes.BadInvalidState);
        Reject(() => machine.Transition(model.BackId), UaStatusCodes.BadInvalidState);
        Reject(() => machine.Transition(new UaNodeId("unknown-edge", 1)), UaStatusCodes.BadInvalidState);
        Assert.That(machine.Current, Is.EqualTo(original));
        Assert.That(machine.Transition(model.StartId).StateId, Is.EqualTo(model.ReadyId));
        Assert.That(machine.Transition(model.BackId).StateId, Is.EqualTo(model.InitialId));
    }

    /// <summary>实例方法的Executable随状态变化，类型方法保持不可执行；标准Call可通过类型方法身份解析实例。</summary>
    [TestCase(false, TestName = "StateMachine_CauseWithoutArguments")]
    [TestCase(true, TestName = "StateMachine_CauseWithOptionalInput")]
    public async Task CauseMethodsUseInstanceSignaturesAndDoNotMutateTheType(bool optional)
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server, optional: optional);
        var machine = model.Create();
        var method = StateMachineTestModel.Resolve(server, machine.NodeId, StateMachineTestModel.ProceedName);
        Assert.That(method.Read(UaAttributeIds.Executable).Value!.Value.GetBoolean(), Is.False);
        machine.Activate();
        Assert.That(method.Read(UaAttributeIds.Executable).Value!.Value.GetBoolean(), Is.True);
        if (optional)
        {
            var invalid = await server.AddressSpace.CallAsync(new CallMethodRequest
            {
                ObjectId = machine.NodeId,
                MethodId = method.NodeId,
                InputArguments = new[] { UaVariant.FromBoolean(true) }
            });
            Assert.That(invalid.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
            Assert.That(machine.Current.StateId, Is.EqualTo(model.InitialId));
        }
        var called = await server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = machine.NodeId, MethodId = model.MethodId });
        Assert.That(called.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(machine.Current.StateId, Is.EqualTo(model.ReadyId));
        Assert.That(method.Read(UaAttributeIds.Executable).Value!.Value.GetBoolean(), Is.False);
        Assert.That(server.AddressSpace.TryGetNode(model.MethodId, out var declaration), Is.True);
        Assert.That(declaration!.Method!.Executable, Is.False);
        var wrongOwner = await server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = UaNodeIds.Server, MethodId = method.NodeId });
        Assert.That(wrongOwner.StatusCode, Is.EqualTo(UaStatusCodes.BadMethodInvalid));
    }

    /// <summary>可用集合为完整类型图子集，调用方修改原数组不改变实例；失效更新不改列表、时标或当前状态。</summary>
    [Test]
    public async Task AvailableSetsAreOwnedAndCannotSilentlyRemoveAnActiveState()
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server);
        var machine = model.Create();
        machine.Activate();
        var original = machine.Current;
        var transitions = new[] { model.BackId };
        machine.SetAvailable(null, transitions);
        transitions[0] = model.StartId;
        Assert.That((UaNodeId[])StateMachineTestModel.Read(server, machine, "AvailableTransitions").Value!.Value.Value!, Is.EqualTo(new[] { model.BackId }));
        Reject(() => machine.Transition(model.StartId), UaStatusCodes.BadInvalidState);
        Reject(() => machine.SetAvailable(new[] { model.ReadyId }, null), UaStatusCodes.BadInvalidState);
        Reject(() => machine.SetAvailable(new[] { model.InitialId, model.InitialId }, null), UaStatusCodes.BadInvalidState);
        Assert.That(machine.Current, Is.EqualTo(original));
        machine.SetAvailable(null, null);
        Assert.That(machine.Transition(model.StartId).StateId, Is.EqualTo(model.ReadyId));
        machine.Deactivate();
        machine.SetAvailable(Array.Empty<UaNodeId>(), Array.Empty<UaNodeId>());
        Reject(() => machine.Activate(), UaStatusCodes.BadInvalidState);
        machine.SetAvailable(null, null);
        Assert.That(machine.Activate(model.ReadyId).StateId, Is.EqualTo(model.ReadyId));
    }

    /// <summary>普通守卫false及异常都保持原状态；重试成功时传入真实实例、规范转换和守卫身份。</summary>
    [Test]
    public async Task GuardRefusalAndExceptionsDoNotCommitAndCanRecover()
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server, guard: true);
        var allow = false;
        var throws = false;
        UaStateMachineGuardContext observed = default;
        var machine = model.Create(context => { observed = context; if (throws) throw new InvalidOperationException("Guard failed."); return allow; });
        var original = machine.Activate();
        Reject(() => machine.Transition(model.StartId), UaStatusCodes.BadInvalidState);
        Assert.That(observed, Is.EqualTo(new UaStateMachineGuardContext(machine.NodeId, model.StartId, model.GuardId)));
        throws = true;
        Assert.Throws<InvalidOperationException>(() => machine.Transition(model.StartId));
        Assert.That(machine.Current, Is.EqualTo(original));
        throws = false; allow = true;
        Assert.That(machine.Transition(model.StartId).StateId, Is.EqualTo(model.ReadyId));
    }

    /// <summary>守卫递归写入、回调内取消及模型变更都在状态提交前拒绝，恢复后可正常执行。</summary>
    [TestCase("reentry", TestName = "StateMachine_GuardReentry")]
    [TestCase("caught", TestName = "StateMachine_GuardCaughtReentry")]
    [TestCase("cancel", TestName = "StateMachine_GuardCancellation")]
    [TestCase("model", TestName = "StateMachine_GuardModelChange")]
    public async Task GuardsCannotCrossThePreparationBoundary(string mode)
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server, guard: true);
        using var cancelled = new CancellationTokenSource();
        var fault = true;
        UaStateMachine? machine = null;
        machine = model.Create(_ =>
        {
            if (!fault) return true;
            if (mode == "reentry") machine!.Deactivate();
            else if (mode == "caught")
            {
                try { machine!.Deactivate(); }
                catch (UaException) { }
            }
            else if (mode == "cancel") cancelled.Cancel();
            else server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { new UaNode(new("guard-side-node", 1), NodeClass.Object,
                new(1, "Side"), new("Side"), typeDefinition: UaNodeIds.BaseObjectType) }));
            return true;
        });
        var original = machine.Activate();
        if (mode == "cancel") Assert.Throws<OperationCanceledException>(() => machine.Transition(model.StartId, cancelled.Token));
        else Reject(() => machine.Transition(model.StartId), UaStatusCodes.BadInvalidState);
        Assert.That(machine.Current, Is.EqualTo(original));
        fault = false;
        Assert.That(machine.Transition(model.StartId).StateId, Is.EqualTo(model.ReadyId));
    }

    /// <summary>Choice在同一操作走到稳定状态，真守卫优先；全部false时仅Else出边生效。</summary>
    [TestCase(true, TestName = "StateMachine_ChoiceTrueGuard")]
    [TestCase(false, TestName = "StateMachine_ChoiceElseGuard")]
    public async Task ChoicesNeverExposeAPseudoStateAsTheStableCurrentState(bool allowed)
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server, choice: true);
        var machine = model.Create(_ => allowed);
        machine.Activate();
        var current = machine.Transition(model.StartId);
        Assert.That(current.StateId, Is.EqualTo(allowed ? model.ReadyId : model.InitialId));
        Assert.That(current.TransitionId, Is.EqualTo(allowed ? model.ChooseId : model.FallbackId));
        Assert.That(StateMachineTestModel.Read(server, machine, "CurrentState", "Id").Value!.Value.Value, Is.EqualTo(current.StateId));
    }

    /// <summary>选择链无可用后继或循环时整批拒绝，首边沿告警效果不会提前泄漏；修复可用集合后可重试。</summary>
    [Test]
    public async Task UnresolvedChoicesCannotPartiallyApplyAnEarlierAlarmEffect()
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server, choice: true);
        var alarm = AlarmTransitionTestModel.Alarm(server, "choice-effect");
        AlarmTransitionTestModel.Link(server, model.StartId, UaNodeIds.HasEffectDisable, alarm.NodeId);
        var machine = model.Create(_ => true);
        var original = machine.Activate();
        machine.SetAvailable(null, new[] { model.StartId });
        Reject(() => machine.Transition(model.StartId), UaStatusCodes.BadInvalidState);
        Assert.That(alarm.Current.Enabled, Is.True);
        Assert.That(machine.Current, Is.EqualTo(original));
        machine.SetAvailable(null, null);
        Assert.That(machine.Transition(model.StartId).StateId, Is.EqualTo(model.ReadyId));
        Assert.That(alarm.Current.Enabled, Is.False);
    }

    /// <summary>表达式操作数读取实例Input，类型默认值不变；Expression正文替换会使缓存失效。</summary>
    [Test]
    public async Task ExpressionGuardsReadInstanceValuesAndRecompileChangedExpressions()
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server, expression: true);
        var machine = model.Create();
        machine.Activate();
        Reject(() => machine.Transition(model.StartId), UaStatusCodes.BadInvalidState);
        var input = StateMachineTestModel.Resolve(server, machine.NodeId, StateMachineTestModel.InputName);
        input.UpdateValue(new UaDataValue(UaVariant.FromBoolean(true)));
        Assert.That(machine.Transition(model.StartId).StateId, Is.EqualTo(model.ReadyId));
        Assert.That(server.AddressSpace.TryGetNode(model.Id("Input"), out var declaration), Is.True);
        Assert.That(declaration!.Read(UaAttributeIds.Value).Value!.Value.GetBoolean(), Is.False);
        machine.Transition(model.BackId);
        var expression = StateMachineTestModel.InstanceExpression(server, machine);
        var deny = new ContentFilter
        {
            Elements = new[] { new ContentFilterElement { FilterOperator = FilterOperator.Equals,
            FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromBoolean(false) }),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromBoolean(true) }) } } }
        };
        expression.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(deny))));
        Reject(() => machine.Transition(model.StartId), UaStatusCodes.BadInvalidState);
        expression.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(StateMachineTestModel.Expression(model.TypeId)))));
        Assert.That(machine.Transition(model.StartId).StateId, Is.EqualTo(model.ReadyId));
    }

    /// <summary>正文数组原地变更后必须重新编译守卫，重新发布同一数组也不能继续使用旧计划。</summary>
    [TestCase(false, TestName = "StateMachine_ExpressionBodyMutationInvalidatesCache")]
    [TestCase(true, TestName = "StateMachine_ExpressionRepublishInvalidatesCache")]
    public async Task ExpressionCacheObservesInPlaceBodyChanges(bool republish)
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server, expression: true);
        var machine = model.Create();
        var expression = StateMachineTestModel.InstanceExpression(server, machine);
        var allow = UaMessageEncoding.EncodeExtension(new ContentFilter
        {
            Elements = new[] { new ContentFilterElement
        {
            FilterOperator = FilterOperator.Equals,
            FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromBoolean(true) }),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromBoolean(true) }) }
        } }
        });
        var deny = UaMessageEncoding.EncodeExtension(new ContentFilter
        {
            Elements = new[] { new ContentFilterElement
        {
            FilterOperator = FilterOperator.Equals,
            FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromBoolean(false) }),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromBoolean(true) }) }
        } }
        });
        var original = allow.Body!.AsSpan().ToArray();
        Assert.That(deny.Body, Has.Length.EqualTo(original.Length));
        expression.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, allow)));
        machine.Activate();
        Assert.That(machine.Transition(model.StartId).StateId, Is.EqualTo(model.ReadyId));
        var before = machine.Transition(model.BackId);

        deny.Body!.AsSpan().CopyTo(allow.Body);
        if (republish) expression.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, allow)));
        Reject(() => machine.Transition(model.StartId), UaStatusCodes.BadInvalidState);
        Assert.That(machine.Current, Is.EqualTo(before));

        original.AsSpan().CopyTo(allow.Body);
        Assert.That(machine.Transition(model.StartId).StateId, Is.EqualTo(model.ReadyId));
    }

    /// <summary>相同正文改成不可解码的编码方式时必须拒绝转换，不能命中已验证的二进制计划。</summary>
    [Test]
    public async Task ExpressionCacheIncludesTheEncodingKind()
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server, expression: true);
        var machine = model.Create();
        var input = StateMachineTestModel.Resolve(server, machine.NodeId, StateMachineTestModel.InputName);
        input.UpdateValue(new UaDataValue(UaVariant.FromBoolean(true)));
        var expression = StateMachineTestModel.InstanceExpression(server, machine);
        var encoded = (UaExtensionObject)expression.Read(UaAttributeIds.Value).Value!.Value.Value!;
        machine.Activate();
        Assert.That(machine.Transition(model.StartId).StateId, Is.EqualTo(model.ReadyId));
        var before = machine.Transition(model.BackId);

        expression.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject,
            encoded with { Encoding = (byte)UaExtensionObjectEncodings.None })));
        Reject(() => machine.Transition(model.StartId), UaStatusCodes.BadInvalidState);
        Assert.That(machine.Current, Is.EqualTo(before));

        expression.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, encoded)));
        Assert.That(machine.Transition(model.StartId).StateId, Is.EqualTo(model.ReadyId));
    }

    /// <summary>任意告警效果目标失效时，当前状态、事件身份和其他合法告警均不改变。</summary>
    [Test]
    public async Task AForeignAlarmEffectRejectsTheWholeStateTransition()
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server);
        var alarm = AlarmTransitionTestModel.Alarm(server, "valid-effect");
        var foreign = new UaNode(new("foreign-effect", 1), NodeClass.Object, new(1, "Foreign"), new("Foreign"), typeDefinition: UaNodeIds.DiscreteAlarmType);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { foreign }, addedReferences: new[] {
            new UaModelReference(model.StartId, UaNodeIds.HasEffectDisable, alarm.NodeId), new(model.StartId, UaNodeIds.HasEffectDisable, foreign.NodeId) }));
        var machine = model.Create();
        var original = machine.Activate();
        var before = alarm.Current;
        Reject(() => machine.Transition(model.StartId), UaStatusCodes.BadNotSupported);
        Assert.That(machine.Current, Is.EqualTo(original));
        Assert.That(alarm.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(alarm.Current.Enabled, Is.True);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { foreign.NodeId }));
        Assert.That(machine.Transition(model.StartId).StateId, Is.EqualTo(model.ReadyId));
        Assert.That(alarm.Current.Enabled, Is.False);
    }

    /// <summary>删除任一原字段关闭旧句柄，目录回收容量；同NodeId新实例不继承旧状态或方法。</summary>
    [Test]
    public async Task DeletedFieldsRetireTheOriginalInstanceAndReleaseCapacity()
    {
        await using var server = new UaServer { MaximumStateMachines = 1 };
        var model = new StateMachineTestModel(server);
        var old = model.Create();
        old.Activate();
        Reject(() => model.Create(name: "OverCapacity"), UaStatusCodes.BadResourceUnavailable);
        var state = StateMachineTestModel.Resolve(server, old.NodeId, new UaQualifiedName(0, "CurrentState"));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { state.NodeId }));
        Assert.That(server.StateMachines.Count, Is.Zero);
        Reject(() => old.Transition(model.StartId), UaStatusCodes.BadNodeIdUnknown);
        server.AddressSpace.RemoveOwnedNodes(old.ModelNodes);
        var replacement = model.Create();
        Assert.That(replacement.Current.Active, Is.False);
        Assert.That(replacement.Activate().StateId, Is.EqualTo(model.InitialId));
        Reject(old.Remove, UaStatusCodes.BadNodeIdUnknown);
        replacement.Remove();
        Assert.That(server.StateMachines.Count, Is.Zero);
    }

    /// <summary>服务器停止永久关闭旧句柄及动态字段，目录懒创建不能越过停止边界。</summary>
    [Test]
    public async Task ShutdownClosesStateMachineMutationsAndDynamicReads()
    {
        var server = new UaServer();
        var model = new StateMachineTestModel(server);
        var machine = model.Create();
        machine.Activate();
        var field = StateMachineTestModel.Resolve(server, machine.NodeId, new UaQualifiedName(0, "CurrentState"));
        await server.DisposeAsync();
        Reject(() => machine.Transition(model.StartId), UaStatusCodes.BadSessionClosed);
        Assert.That(field.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.Throws<ObjectDisposedException>(() => _ = server.StateMachines);
    }

    /// <summary>派生状态及转换副本保留最初声明Id，继承方法和事件效果仍实际生效。</summary>
    [Test]
    public async Task DerivedCopiesPreserveCanonicalIdentitiesAndInheritedCauses()
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server, abstractType: true);
        var nodes = new List<UaNode> { new(model.Id("DerivedType"), NodeClass.ObjectType, new(1, "Derived"), new("Derived")) };
        var references = new List<UaModelReference> { new(model.TypeId, UaNodeIds.HasSubtype, model.Id("DerivedType")) };
        StateMachineTestModel.AddState(nodes, references, model.Id("DerivedType"), model.Id("DerivedInitial"), StateMachineTestModel.InitialName,
            StateMachineTestModel.InitialNumber, UaNodeIds.InitialStateType);
        StateMachineTestModel.AddState(nodes, references, model.Id("DerivedType"), model.Id("DerivedReady"), StateMachineTestModel.ReadyName, StateMachineTestModel.ReadyNumber);
        StateMachineTestModel.AddTransition(nodes, references, model.Id("DerivedType"), model.Id("DerivedStart"), StateMachineTestModel.StartName,
            StateMachineTestModel.StartNumber, model.Id("DerivedInitial"), model.Id("DerivedReady"));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        var machine = server.StateMachines.Create(new UaStateMachineOptions
        {
            NodeId = model.Id("DerivedInstance"),
            Name = "DerivedInstance",
            TypeDefinition = model.Id("DerivedType"),
            EventType = model.EventId
        });
        Assert.That(machine.Activate(model.Id("DerivedInitial")).StateId, Is.EqualTo(model.InitialId));
        var called = await server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = machine.NodeId, MethodId = model.MethodId });
        Assert.That(called.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(machine.Current.StateId, Is.EqualTo(model.ReadyId));
        Assert.That(machine.Current.TransitionId, Is.EqualTo(model.StartId));
    }

    /// <summary>派生类型不能改变已有边沿From/To；拒绝发生在创建事务前，目录和模型均无半实例。</summary>
    [Test]
    public async Task DerivedTransitionsCannotReverseAnInheritedEdge()
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server);
        var nodes = new List<UaNode> { new(model.Id("DerivedType"), NodeClass.ObjectType, new(1, "Derived"), new("Derived")) };
        var references = new List<UaModelReference> { new(model.TypeId, UaNodeIds.HasSubtype, model.Id("DerivedType")) };
        StateMachineTestModel.AddTransition(nodes, references, model.Id("DerivedType"), model.Id("WrongStart"), StateMachineTestModel.StartName,
            StateMachineTestModel.StartNumber, model.ReadyId, model.InitialId);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        var instance = model.Id("InvalidInstance");
        Reject(() => server.StateMachines.Create(new UaStateMachineOptions { NodeId = instance, Name = "InvalidInstance", TypeDefinition = model.Id("DerivedType") }),
            UaStatusCodes.BadInvalidState);
        Assert.That(server.StateMachines.Count, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(instance, out _), Is.False);
        Assert.That(model.Create().Activate().StateId, Is.EqualTo(model.InitialId));
    }

    /// <summary>方法准备器失败、错误输出及错误输入均不能推进转换，合法输出与状态在同一次Call成功返回。</summary>
    [TestCase("failure", TestName = "StateMachine_MethodBusinessFailure")]
    [TestCase("output", TestName = "StateMachine_MethodMalformedOutput")]
    public async Task MethodResultsAreValidatedBeforeCommittingTheTransition(string failure)
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server, optional: true, output: true);
        var fault = true;
        UaStateMachine? machine = null;
        machine = model.Create(handler: context =>
        {
            Assert.That(context.ObjectId, Is.EqualTo(machine!.NodeId));
            Assert.That(machine.Current.StateId, Is.EqualTo(model.InitialId));
            if (fault && failure == "failure") return new CallMethodResult { StatusCode = UaStatusCodes.BadInvalidArgument };
            return new CallMethodResult { OutputArguments = new[] { fault ? UaVariant.FromBoolean(true) : UaVariant.FromUInt32(73) } };
        });
        var original = machine.Activate();
        var failed = await server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = machine.NodeId, MethodId = model.MethodId });
        Assert.That(failed.StatusCode, Is.EqualTo(failure == "failure" ? UaStatusCodes.BadInvalidArgument : UaStatusCodes.BadUnexpectedError));
        Assert.That(machine.Current, Is.EqualTo(original));
        Assert.That(failed.OutputArguments, Is.Null.Or.Empty);
        fault = false;
        var success = await server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = machine.NodeId, MethodId = model.MethodId });
        Assert.That(success.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(success.OutputArguments!.Single().GetUInt32(), Is.EqualTo(73u));
        Assert.That(machine.Current.StateId, Is.EqualTo(model.ReadyId));
    }

    /// <summary>仅含Argument属性的类型方法也能通过源生成解码绑定实例，类型不需要可执行委托。</summary>
    [Test]
    public async Task UnboundModelMethodsAreBoundFromTheirStandardArgumentMetadata()
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server, optional: true, output: true, unbound: true);
        UaVariant observed = default;
        var machine = model.Create(handler: context =>
        {
            observed = context.InputArguments.Span[0];
            return new CallMethodResult { OutputArguments = new[] { UaVariant.FromUInt32(89) } };
        });
        machine.Activate();
        var result = await server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = machine.NodeId, MethodId = model.MethodId });
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(observed.Type, Is.EqualTo(UaBuiltInType.Null));
        Assert.That(result.OutputArguments!.Single().GetUInt32(), Is.EqualTo(89u));
        Assert.That(machine.Current.StateId, Is.EqualTo(model.ReadyId));
        Assert.That(server.AddressSpace.TryGetNode(model.MethodId, out var declaration), Is.True);
        Assert.That(declaration!.Method, Is.Null);
    }

    /// <summary>模型方法输出数量相同但类型改变也必须拒绝旧绑定；恢复原合同后同一机器可继续正常运行。</summary>
    [Test]
    public async Task SameArityMethodChangesCannotReuseTheOriginalInstanceBinding()
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server, output: true, unbound: true);
        var machine = model.Create(handler: _ => new CallMethodResult { OutputArguments = new[] { UaVariant.FromUInt32(1) } });
        var original = machine.Activate();
        Assert.That(server.AddressSpace.TryGetNode(model.Id("Method/Output"), out var output), Is.True);
        var saved = output!.Read(UaAttributeIds.Value);
        output.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, new[] { UaMessageEncoding.EncodeExtension(new Argument
            { Name = "Result", DataType = UaNodeIds.Boolean, ValueRank = UaValueRanks.Scalar }) }, true)));
        var changed = new UaNode(model.Id("ModelChange"), NodeClass.Object, new(1, "ModelChange"), new("ModelChange"), typeDefinition: UaNodeIds.BaseObjectType);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { changed }));
        Reject(() => machine.Transition(model.StartId), UaStatusCodes.BadInvalidState);
        Assert.That(machine.Current, Is.EqualTo(original));
        output.UpdateValue(saved);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { changed.NodeId }));
        Assert.That(machine.Transition(model.StartId).StateId, Is.EqualTo(model.ReadyId));
    }

    /// <summary>图结构的不同非法分区均在创建事务之前拒绝，不能只验证最简单的错误身份。</summary>
    [TestCase("state-number", TestName = "StateMachine_DuplicateStateNumber")]
    [TestCase("transition-number", TestName = "StateMachine_DuplicateTransitionNumber")]
    [TestCase("endpoint", TestName = "StateMachine_AmbiguousEndpoint")]
    [TestCase("number-missing", TestName = "StateMachine_MissingTransitionNumber")]
    [TestCase("initial", TestName = "StateMachine_TwoInitialStates")]
    [TestCase("generates", TestName = "StateMachine_MissingGeneratesEvent")]
    [TestCase("guard", TestName = "StateMachine_WrongGuardType")]
    [TestCase("cause", TestName = "StateMachine_ForeignCauseMethod")]
    public async Task InvalidGraphPartitionsCannotPublishAPartialInstance(string fault)
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server);
        if (fault == "state-number")
            StateMachineTestModel.Resolve(server, model.ReadyId, new UaQualifiedName(0, "StateNumber")).UpdateValue(new UaDataValue(UaVariant.FromUInt32(StateMachineTestModel.InitialNumber)));
        else if (fault == "transition-number")
            StateMachineTestModel.Resolve(server, model.BackId, new UaQualifiedName(0, "TransitionNumber")).UpdateValue(new UaDataValue(UaVariant.FromUInt32(StateMachineTestModel.StartNumber)));
        else if (fault == "endpoint") AlarmTransitionTestModel.Link(server, model.StartId, UaNodeIds.ToState, model.InitialId);
        else if (fault == "number-missing")
            server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { StateMachineTestModel.Resolve(server, model.StartId, new UaQualifiedName(0, "TransitionNumber")).NodeId }));
        else if (fault == "initial")
        {
            var nodes = new List<UaNode>(); var references = new List<UaModelReference>();
            StateMachineTestModel.AddState(nodes, references, model.TypeId, model.Id("SecondInitial"), new(1, "SecondInitial"),
                StateMachineTestModel.ChoiceNumber, UaNodeIds.InitialStateType);
            server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        }
        else if (fault == "generates") server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences:
            new[] { new UaModelReference(model.TypeId, UaNodeIds.GeneratesEvent, model.EventId) }));
        else if (fault == "guard")
        {
            var variable = new UaNode(model.GuardId, NodeClass.Variable, new(1, "InvalidGuard"), new("InvalidGuard"), UaNodeIds.Boolean,
                new UaDataValue(UaVariant.FromBoolean(true)), typeDefinition: UaNodeIds.BaseDataVariableType);
            server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { variable }, addedReferences:
                new[] { new UaModelReference(model.StartId, UaNodeIds.HasGuard, variable.NodeId) }));
        }
        else
        {
            var foreign = new UaNode(model.Id("ForeignMethod"), NodeClass.Method, new(1, "Foreign"), new("Foreign"),
                method: new UaMethod(null, null, static (_, _) => ValueTask.FromResult(new CallMethodResult())));
            server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { foreign }, addedReferences: new[] {
                new UaModelReference(UaNodeIds.Server, UaNodeIds.HasComponent, foreign.NodeId), new(model.StartId, UaNodeIds.HasCause, foreign.NodeId) }));
        }
        Reject(() => model.Create(), UaStatusCodes.BadInvalidState);
        Assert.That(server.StateMachines.Count, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(model.Id("Instance"), out _), Is.False);
    }

    /// <summary>Else只能独占一个Choice出边，Choice出边不得同时声明方法原因。</summary>
    [TestCase("mixed", TestName = "StateMachine_ElseCannotMixWithOtherGuards")]
    [TestCase("duplicate", TestName = "StateMachine_ElseIsUniquePerChoice")]
    [TestCase("cause", TestName = "StateMachine_ChoiceCannotHaveCause")]
    public async Task MalformedChoiceContractsAreRejectedAtCreation(string fault)
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server, choice: true);
        if (fault == "cause") AlarmTransitionTestModel.Link(server, model.ChooseId, UaNodeIds.HasCause, model.MethodId);
        else
        {
            var removed = fault == "duplicate" ? new[] { new UaModelReference(model.ChooseId, UaNodeIds.HasGuard, model.GuardId) } : null;
            server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] {
                new UaModelReference(model.ChooseId, UaNodeIds.HasGuard, model.Id("Else")) }, removedReferences: removed));
        }
        Reject(() => model.Create(_ => true), UaStatusCodes.BadInvalidState);
        Assert.That(server.StateMachines.Count, Is.Zero);
    }

    /// <summary>多个普通守卫按AND判断；循环Choice有界失败且后继模型修复可恢复。</summary>
    [Test]
    public async Task AllGuardsAreRequiredAndChoiceCyclesHaveABoundedFailure()
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server, guard: true);
        var second = new UaNode(model.Id("SecondGuard"), NodeClass.Variable, new(1, "SecondGuard"), new("SecondGuard"), UaNodeIds.LocalizedText,
            new UaDataValue(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("Second guard"))), typeDefinition: UaNodeIds.GuardVariableType);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { second }, addedReferences: new[] { new UaModelReference(model.StartId, UaNodeIds.HasGuard, second.NodeId) }));
        var all = false;
        var machine = model.Create(context => context.GuardId == model.GuardId || all);
        machine.Activate();
        Reject(() => machine.Transition(model.StartId), UaStatusCodes.BadInvalidState);
        all = true;
        Assert.That(machine.Transition(model.StartId).StateId, Is.EqualTo(model.ReadyId));
        var choices = new StateMachineTestModel(server, "cycle", choice: true);
        var old = new UaModelReference(choices.ChooseId, UaNodeIds.ToState, choices.ReadyId);
        var cycle = new UaModelReference(choices.ChooseId, UaNodeIds.ToState, choices.ChoiceId);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] { cycle }, removedReferences: new[] { old }));
        var calls = 0;
        var looping = choices.Create(_ => { calls++; return true; });
        var original = looping.Activate();
        Reject(() => looping.Transition(choices.StartId), UaStatusCodes.BadInvalidState);
        Assert.That(looping.Current, Is.EqualTo(original));
        Assert.That(calls, Is.InRange(1, 256));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] { old }, removedReferences: new[] { cycle }));
        Assert.That(looping.Transition(choices.StartId).StateId, Is.EqualTo(choices.ReadyId));
    }

    /// <summary>表达式可用基本AttributeOperand，不能使用事件高级运算或循环元素引用绕过合法性检查。</summary>
    [TestCase("attribute", TestName = "StateMachine_GuardAttributeOperand")]
    [TestCase("declaration", TestName = "StateMachine_GuardDeclaredVariableOperand")]
    [TestCase("advanced", TestName = "StateMachine_GuardRejectsAdvancedOperator")]
    [TestCase("cycle", TestName = "StateMachine_GuardRejectsElementCycle")]
    public async Task ExpressionFiltersValidateTheirActualOperandContract(string partition)
    {
        await using var server = new UaServer();
        var model = new StateMachineTestModel(server, expression: true);
        var machine = model.Create();
        machine.Activate();
        StateMachineTestModel.Resolve(server, machine.NodeId, StateMachineTestModel.InputName).UpdateValue(new UaDataValue(UaVariant.FromBoolean(true)));
        var filter = StateMachineTestModel.Expression(model.TypeId);
        if (partition == "attribute") filter.Elements![0].FilterOperands![0] = UaMessageEncoding.EncodeExtension(new AttributeOperand
        {
            NodeId = model.TypeId,
            AttributeId = UaAttributeIds.Value,
            BrowsePath = new RelativePath
            {
                Elements = new[] {
                new RelativePathElement { ReferenceTypeId = UaNodeIds.HasComponent, TargetName = StateMachineTestModel.InputName } }
            }
        });
        else if (partition == "declaration") filter.Elements![0].FilterOperands![0] = UaMessageEncoding.EncodeExtension(new AttributeOperand
        { NodeId = model.Id("Input"), AttributeId = UaAttributeIds.Value });
        else if (partition == "advanced") filter.Elements![0].FilterOperator = FilterOperator.OfType;
        else filter.Elements![0].FilterOperands![0] = UaMessageEncoding.EncodeExtension(new ElementOperand { Index = 0 });
        var expression = StateMachineTestModel.InstanceExpression(server, machine);
        expression.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(filter))));
        if (partition is "attribute" or "declaration") Assert.That(machine.Transition(model.StartId).StateId, Is.EqualTo(model.ReadyId));
        else
        {
            Reject(() => machine.Transition(model.StartId), partition == "advanced" ? UaStatusCodes.BadFilterOperatorInvalid : UaStatusCodes.BadFilterOperandInvalid);
            Assert.That(machine.Current.StateId, Is.EqualTo(model.InitialId));
            expression.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(StateMachineTestModel.Expression(model.TypeId)))));
            Assert.That(machine.Transition(model.StartId).StateId, Is.EqualTo(model.ReadyId));
        }
    }

    /// <summary>协议状态精确断言，不能用任意异常掩盖安装、守卫或生命周期的错误分类。</summary>
    private static void Reject(Action action, uint status)
        => Assert.That(Assert.Throws<UaException>(action)!.StatusCode, Is.EqualTo(status));
}
