using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>四种标准状态转换效果验证实际告警控制、通知范围、整批拒绝和模型生命周期。</summary>
public sealed class AlarmTransitionEffectsTests
{
    /// <summary>禁用清除Retain与汇总基线，启用恢复尚未完成的动作；重复指令不生成身份，启用不增加物理激活次数。</summary>
    [Test]
    public async Task FourEffectsPreserveBranchesAndDoNotCountEnableAsAnotherActivation()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var alarm = AlarmTransitionTestModel.Alarm(server, "controlled");
        var summary = server.Conditions.CreateSummary(new UaAlarmSummaryOptions { NodeId = new("effect-summary", 1), Name = "effect-summary" });
        var metrics = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("effect-metrics", 1), Name = "effect-metrics" });
        var first = alarm.SetActive(true);
        alarm.SetActive(false);
        alarm.SetActive(true);
        var controls = new[] { UaNodeIds.HasEffectDisable, UaNodeIds.HasEffectEnable, UaNodeIds.HasEffectSuppressed, UaNodeIds.HasEffectUnsuppressed };
        foreach (var control in controls)
        {
            var (machine, transition) = AlarmTransitionTestModel.Machine(server, "control-" + control);
            AlarmTransitionTestModel.Link(server, transition.NodeId, control, alarm.NodeId);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId), Is.EqualTo(1));
            var changed = alarm.Current;
            var enabled = control != UaNodeIds.HasEffectDisable;
            Assert.That(changed.Enabled, Is.EqualTo(enabled));
            Assert.That(changed.Active, Is.True);
            Assert.That(changed.Retain, Is.EqualTo(enabled));
            Assert.That(changed.Suppressed, Is.EqualTo(control == UaNodeIds.HasEffectSuppressed));
            Assert.That(summary.Current.ActiveCount, Is.EqualTo(enabled ? 1u : 0u));
            Assert.That(summary.Current.UnacknowledgedCount, Is.EqualTo(enabled ? 2u : 0u));
            Assert.That(metrics.Current.AlarmCount, Is.EqualTo(2));
            Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId), Is.Zero);
            Assert.That(alarm.Current.EventId.ToArray(), Is.EqualTo(changed.EventId.ToArray()));
        }
        var acknowledged = await AlarmTypeTestModel.Call(server, alarm, UaNodeIds.AcknowledgeableConditionTypeAcknowledge,
            new UaVariant(UaBuiltInType.ByteString, first.EventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, default(UaLocalizedText)));
        Assert.That(acknowledged.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(alarm.Current.Acked, Is.False);
        Assert.That(summary.Current.UnacknowledgedCount, Is.EqualTo(1));
    }

    /// <summary>通知图含环与多路径仍只控制一次，只有组成关系的来源及普通Condition不属于告警效果范围。</summary>
    [Test]
    public async Task NotificationScopesDeduplicateCyclesAndExcludeCompositionOnlySources()
    {
        await using var server = new UaServer();
        var root = AlarmTransitionTestModel.Object(server, "scope-root");
        var child = AlarmTransitionTestModel.Object(server, "scope-child");
        var outside = AlarmTransitionTestModel.Object(server, "component-only");
        AlarmTransitionTestModel.Link(server, root.NodeId, UaNodeIds.HasNotifier, child.NodeId);
        AlarmTransitionTestModel.Link(server, child.NodeId, UaNodeIds.HasNotifier, root.NodeId);
        AlarmTransitionTestModel.Link(server, root.NodeId, UaNodeIds.HasComponent, outside.NodeId);
        var local = AlarmTransitionTestModel.Alarm(server, "local", child.NodeId);
        var excluded = AlarmTransitionTestModel.Alarm(server, "excluded", outside.NodeId);
        var condition = AlarmTransitionTestModel.Alarm(server, "plain-condition", child.NodeId, UaNodeIds.AcknowledgeableConditionType);
        var (machine, transition) = AlarmTransitionTestModel.Machine(server);
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectSuppressed, root.NodeId);
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectSuppressed, child.NodeId);
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectSuppressed, local.NodeId);
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId), Is.EqualTo(1));
        Assert.That(local.Current.Suppressed, Is.True);
        Assert.That(excluded.Current.Suppressed || condition.Current.Suppressed, Is.False);
        var original = local.Current.EventId.ToArray();
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId), Is.Zero);
        Assert.That(local.Current.EventId.ToArray(), Is.EqualTo(original));
        AlarmTransitionTestModel.Link(server, root.NodeId, UaNodeIds.HasEventSource, outside.NodeId);
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId), Is.EqualTo(1));
        Assert.That(excluded.Current.Suppressed, Is.True);
        Assert.That(local.Current.EventId.ToArray(), Is.EqualTo(original));
    }

    /// <summary>类型目标匹配派生告警，仅作用于包含状态机的Object通知子树，已禁用告警仍可被Enable查到。</summary>
    [Test]
    public async Task TypeEffectsUseTheContainingObjectAndIncludeDisabledDerivedAlarms()
    {
        await using var server = new UaServer();
        var parent = AlarmTransitionTestModel.Object(server, "type-scope");
        var child = AlarmTransitionTestModel.Object(server, "type-child");
        AlarmTransitionTestModel.Link(server, parent.NodeId, UaNodeIds.HasNotifier, child.NodeId);
        var local = AlarmTransitionTestModel.Alarm(server, "type-local", child.NodeId, UaNodeIds.SystemOffNormalAlarmType);
        var other = AlarmTransitionTestModel.Alarm(server, "other-type", child.NodeId, UaNodeIds.DiscreteAlarmType);
        var outside = AlarmTransitionTestModel.Alarm(server, "outside-type");
        var (machine, disable) = AlarmTransitionTestModel.Machine(server, parent: parent.NodeId);
        AlarmTransitionTestModel.Link(server, disable.NodeId, UaNodeIds.HasEffectDisable, UaNodeIds.OffNormalAlarmType);
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, disable.NodeId), Is.EqualTo(1));
        Assert.That(local.Current.Enabled, Is.False);
        Assert.That(other.Current.Enabled && outside.Current.Enabled, Is.True);
        var enable = AlarmTransitionTestModel.Object(server, "type-enable", UaNodeIds.TransitionType);
        AlarmTransitionTestModel.Link(server, machine.NodeId, UaNodeIds.HasComponent, enable.NodeId);
        AlarmTransitionTestModel.Link(server, enable.NodeId, UaNodeIds.HasEffectEnable, UaNodeIds.OffNormalAlarmType);
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, enable.NodeId), Is.EqualTo(1));
        Assert.That(local.Current.Enabled, Is.True);
    }

    /// <summary>类型效果缺少包含Object时在应用任何直接目标之前拒绝，添加真实父对象后可正常重试。</summary>
    [Test]
    public async Task MissingTypeScopeRejectsAllEarlierTargetsBeforeAValidRetry()
    {
        await using var server = new UaServer();
        var alarm = AlarmTransitionTestModel.Alarm(server, "unscoped");
        var (machine, transition) = AlarmTransitionTestModel.Machine(server);
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectDisable, alarm.NodeId);
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectDisable, UaNodeIds.AlarmConditionType);
        var before = alarm.Current.EventId.ToArray();
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadParentNodeIdInvalid));
        Assert.That(alarm.Current.Enabled, Is.True);
        Assert.That(alarm.Current.EventId.ToArray(), Is.EqualTo(before));
        AlarmTransitionTestModel.Link(server, UaNodeIds.Server, UaNodeIds.HasComponent, machine.NodeId);
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId), Is.EqualTo(1));
        Assert.That(alarm.Current.Enabled, Is.False);
    }

    /// <summary>重叠直接和范围目标出现互斥指令时，前序告警、全部EventId及汇总都不能提前变化。</summary>
    [TestCase(false, TestName = "AlarmEffects_ConflictingEnable")]
    [TestCase(true, TestName = "AlarmEffects_ConflictingSuppression")]
    public async Task ConflictingInstructionsRejectTheEntireResolvedBatch(bool suppression)
    {
        await using var server = new UaServer();
        var first = AlarmTransitionTestModel.Alarm(server, "conflict-first");
        var second = AlarmTransitionTestModel.Alarm(server, "conflict-second");
        first.SetActive(true);
        second.SetActive(true);
        var summary = server.Conditions.CreateSummary(new UaAlarmSummaryOptions { NodeId = new("conflict-summary", 1), Name = "conflict-summary" });
        var before = new[] { first.Current.EventId.ToArray(), second.Current.EventId.ToArray() };
        var (machine, transition) = AlarmTransitionTestModel.Machine(server);
        var effect = suppression ? UaNodeIds.HasEffectSuppressed : UaNodeIds.HasEffectDisable;
        var opposite = suppression ? UaNodeIds.HasEffectUnsuppressed : UaNodeIds.HasEffectEnable;
        AlarmTransitionTestModel.Link(server, transition.NodeId, effect, first.NodeId);
        AlarmTransitionTestModel.Link(server, transition.NodeId, effect, UaNodeIds.Server);
        AlarmTransitionTestModel.Link(server, transition.NodeId, opposite, second.NodeId);
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(first.Current.Enabled && second.Current.Enabled, Is.True);
        Assert.That(first.Current.Suppressed || second.Current.Suppressed, Is.False);
        Assert.That(first.Current.EventId.ToArray(), Is.EqualTo(before[0]));
        Assert.That(second.Current.EventId.ToArray(), Is.EqualTo(before[1]));
        Assert.That(summary.Current.ActiveCount, Is.EqualTo(2));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences: new[] { new UaModelReference(transition.NodeId, opposite, second.NodeId) }));
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId), Is.EqualTo(2));
        Assert.That(first.Current.Enabled, Is.EqualTo(suppression));
        Assert.That(second.Current.Suppressed, Is.EqualTo(suppression));
    }

    /// <summary>模型可表达但当前无法执行的效果目标会拒绝完整批次，不能先改变排在前面的合法告警。</summary>
    [Test]
    public async Task UnsupportedTargetsAndUnownedAlarmNodesDoNotPartiallyApply()
    {
        await using var server = new UaServer();
        var alarm = AlarmTransitionTestModel.Alarm(server, "valid-target");
        var (machine, transition) = AlarmTransitionTestModel.Machine(server);
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectSuppressed, alarm.NodeId);
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectSuppressed, UaNodeIds.Boolean);
        var before = alarm.Current.EventId.ToArray();
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadNotSupported));
        Assert.That(alarm.Current.EventId.ToArray(), Is.EqualTo(before));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences: new[]
            { new UaModelReference(transition.NodeId, UaNodeIds.HasEffectSuppressed, UaNodeIds.Boolean) }));
        var unowned = AlarmTransitionTestModel.Object(server, "unowned", UaNodeIds.OffNormalAlarmType);
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectSuppressed, unowned.NodeId);
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadNotSupported));
        Assert.That(alarm.Current.Suppressed, Is.False);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { unowned.NodeId }));
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId), Is.EqualTo(1));
    }

    /// <summary>HasEffect只是通用语义声明，具体子引用才产生控制；用户定义的子引用沿真实继承图正确执行。</summary>
    [Test]
    public async Task GenericEffectsStayDescriptiveWhileCustomSubtypesControlTheAlarm()
    {
        await using var server = new UaServer();
        var alarm = AlarmTransitionTestModel.Alarm(server, "subtype-target");
        var (machine, transition) = AlarmTransitionTestModel.Machine(server);
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffect, UaNodeIds.AlarmConditionType);
        var before = alarm.Current.EventId.ToArray();
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId), Is.Zero);
        Assert.That(alarm.Current.EventId.ToArray(), Is.EqualTo(before));
        var subtype = new UaNode(new UaNodeId("custom-effect", 1), NodeClass.ReferenceType, new UaQualifiedName(1, "custom-effect"),
            new UaLocalizedText("custom-effect"), options: new UaNodeOptions { InverseName = new UaLocalizedText("custom-inverse") });
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { subtype }, addedReferences: new[]
            { new UaModelReference(UaNodeIds.HasEffectSuppressed, UaNodeIds.HasSubtype, subtype.NodeId),
              new UaModelReference(transition.NodeId, subtype.NodeId, alarm.NodeId) }));
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId), Is.EqualTo(1));
        Assert.That(alarm.Current.Suppressed, Is.True);
    }

    /// <summary>不合法来源与Disable目标约束在模型事务内拒绝；同批普通新增节点及引用必须一起回滚。</summary>
    [TestCase(false, TestName = "AlarmEffects_InvalidSource")]
    [TestCase(true, TestName = "AlarmEffects_InvalidDisableTarget")]
    public async Task InvalidEffectReferencesRollBackTheWholeModelTransaction(bool invalidTarget)
    {
        await using var server = new UaServer();
        var alarm = AlarmTransitionTestModel.Alarm(server, "model-target");
        var (machine, transition) = AlarmTransitionTestModel.Machine(server);
        var added = new UaNode(new UaNodeId("rejected-addition", 1), NodeClass.Object, new UaQualifiedName(1, "rejected-addition"),
            new UaLocalizedText("rejected-addition"), typeDefinition: UaNodeIds.BaseObjectType);
        var before = server.AddressSpace.ModelVersion;
        Assert.That(Assert.Throws<UaException>(() => server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { added }, addedReferences: new[]
            { new UaModelReference(invalidTarget ? transition.NodeId : machine.NodeId, UaNodeIds.HasEffectDisable,
                invalidTarget ? UaNodeIds.Boolean : alarm.NodeId) })))!.StatusCode, Is.EqualTo(UaStatusCodes.BadReferenceNotAllowed));
        Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(before));
        Assert.That(server.AddressSpace.TryGetNode(added.NodeId, out _), Is.False);
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId), Is.Zero);
        Assert.That(alarm.Current.Enabled, Is.True);
    }

    /// <summary>转换必须属于指定实例或其类型祖先；删除和同编号替代不能继续借用旧转换的归属。</summary>
    [Test]
    public async Task TransitionOwnershipAndReplacementAreValidatedBeforeControl()
    {
        await using var server = new UaServer();
        var alarm = AlarmTransitionTestModel.Alarm(server, "ownership-target");
        var (machine, transition) = AlarmTransitionTestModel.Machine(server);
        var (other, _) = AlarmTransitionTestModel.Machine(server, "other-machine");
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectDisable, alarm.NodeId);
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.ApplyTransitionEffects(other.NodeId, transition.NodeId))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.ApplyTransitionEffects(alarm.NodeId, transition.NodeId))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { transition.NodeId }));
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        var replacement = AlarmTransitionTestModel.Object(server, "effect-machine/transition", UaNodeIds.TransitionType);
        AlarmTransitionTestModel.Link(server, replacement.NodeId, UaNodeIds.HasEffectDisable, alarm.NodeId);
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.ApplyTransitionEffects(machine.NodeId, replacement.NodeId))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        Assert.That(alarm.Current.Enabled, Is.True);
        AlarmTransitionTestModel.Link(server, machine.NodeId, UaNodeIds.HasComponent, replacement.NodeId);
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, replacement.NodeId), Is.EqualTo(1));
    }

    /// <summary>类型声明中的转换由派生状态机实例使用，另一个无关类型实例不得借用这份声明。</summary>
    [Test]
    public async Task InheritedTransitionDeclarationsAreRestrictedToTheirActualTypeHierarchy()
    {
        await using var server = new UaServer();
        var baseType = new UaNode(new UaNodeId("machine-base", 1), NodeClass.ObjectType, new UaQualifiedName(1, "machine-base"), new UaLocalizedText("machine-base"));
        var derivedType = new UaNode(new UaNodeId("machine-derived", 1), NodeClass.ObjectType, new UaQualifiedName(1, "machine-derived"), new UaLocalizedText("machine-derived"));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { baseType, derivedType }, addedReferences: new[]
            { new UaModelReference(UaNodeIds.StateMachineType, UaNodeIds.HasSubtype, baseType.NodeId),
              new UaModelReference(baseType.NodeId, UaNodeIds.HasSubtype, derivedType.NodeId) }));
        var machine = AlarmTransitionTestModel.Object(server, "typed-machine", derivedType.NodeId);
        var transition = AlarmTransitionTestModel.Object(server, "declared-transition", UaNodeIds.TransitionType);
        AlarmTransitionTestModel.Link(server, baseType.NodeId, UaNodeIds.HasComponent, transition.NodeId);
        var alarm = AlarmTransitionTestModel.Alarm(server, "declared-target");
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectSuppressed, alarm.NodeId);
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId), Is.EqualTo(1));
        var unrelated = AlarmTransitionTestModel.Object(server, "unrelated-machine", UaNodeIds.StateMachineType);
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.ApplyTransitionEffects(unrelated.NodeId, transition.NodeId))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidArgument));
    }

    /// <summary>Unsuppressed只清除显式控制位，其他引擎仍生效时不产生假解除事件；最后来源退出后正常解除。</summary>
    [Test]
    public async Task UnsuppressionCannotClearAnIndependentAutomaticSource()
    {
        await using var server = new UaServer();
        var alarm = AlarmTransitionTestModel.Alarm(server, "automatic-target");
        var group = server.Conditions.CreateGroup(new UaAlarmGroupOptions
        {
            NodeId = new("automatic-group", 1),
            Name = "automatic-group",
            TypeDefinition = UaNodeIds.AlarmSuppressionGroupType
        });
        group.AddMember(alarm);
        using var engine = new UaAlarmSuppressionEngine(server.Conditions);
        engine.RegisterSuppressionGroup(group, () => true);
        engine.Evaluate();
        var (machine, transition) = AlarmTransitionTestModel.Machine(server);
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectUnsuppressed, alarm.NodeId);
        var before = alarm.Current.EventId.ToArray();
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId), Is.Zero);
        Assert.That(alarm.Current.Suppressed, Is.True);
        Assert.That(alarm.Current.EventId.ToArray(), Is.EqualTo(before));
        Assert.That(engine.Unregister(group.NodeId), Is.True);
        Assert.That(alarm.Current.Suppressed, Is.False);
    }

    /// <summary>预取消无副作用；审批回调内控制自身告警时整批拒绝，正常回调结束后同批可成功执行。</summary>
    [Test]
    public async Task CancellationAndApprovalReentryRejectBeforeAnyAlarmChanges()
    {
        await using var server = new UaServer();
        var first = AlarmTransitionTestModel.Alarm(server, "reentry-first");
        var (machine, transition) = AlarmTransitionTestModel.Machine(server);
        uint reentryStatus = UaStatusCodes.Good;
        var second = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("reentry-second", 1),
            Name = "reentry-second",
            OperationHandler = (_, _) =>
            {
                reentryStatus = Assert.Throws<UaException>(() => server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId))!.StatusCode;
                return UaStatusCodes.BadUserAccessDenied;
            }
        });
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectDisable, first.NodeId);
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectDisable, second.NodeId);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var before = first.Current.EventId.ToArray();
        Assert.Throws<OperationCanceledException>(() => server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId, cancelled.Token));
        Assert.That(first.Current.EventId.ToArray(), Is.EqualTo(before));
        var rejected = await AlarmTypeTestModel.Call(server, second, UaNodeIds.ConditionTypeDisable);
        Assert.That(rejected.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(reentryStatus, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(first.Current.Enabled && second.Current.Enabled, Is.True);
        Assert.That(first.Current.EventId.ToArray(), Is.EqualTo(before));
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId), Is.EqualTo(2));
    }

    /// <summary>删除来源或整服停止后，目录不能更新残留实例；失败不改变仍可读取的业务节点状态。</summary>
    [Test]
    public async Task MissingSourcesAndStoppedManagersRejectMutation()
    {
        var server = new UaServer();
        var manager = server.Conditions;
        try
        {
            var source = AlarmTransitionTestModel.Object(server, "removed-source");
            var alarm = AlarmTransitionTestModel.Alarm(server, "removed-source-alarm", source.NodeId);
            var (machine, transition) = AlarmTransitionTestModel.Machine(server);
            AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectDisable, alarm.NodeId);
            server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { source.NodeId }));
            Assert.That(Assert.Throws<UaException>(() => server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
            Assert.That(alarm.Current.Enabled, Is.True);
            await server.DisposeAsync();
            Assert.That(Assert.Throws<UaException>(() => manager.ApplyTransitionEffects(machine.NodeId, transition.NodeId))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSessionClosed));
        }
        finally { await server.DisposeAsync(); }
    }

    /// <summary>启用与抑制同批合并为一个事件；禁用期间仅抑制变化更新真实变量而不向订阅重发保留事件。</summary>
    [Test]
    public async Task CombinedControlsPublishOnceAndDisabledSuppressionKeepsItsSilentBaseline()
    {
        await using var server = new UaServer();
        var alarm = AlarmTransitionTestModel.Alarm(server, "combined");
        alarm.SetActive(true);
        var (machine, transition) = AlarmTransitionTestModel.Machine(server);
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectDisable, alarm.NodeId);
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectSuppressed, alarm.NodeId);
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId), Is.EqualTo(1));
        Assert.That(!alarm.Current.Enabled && alarm.Current.Suppressed && !alarm.Current.Retain, Is.True);
        var enable = AlarmTransitionTestModel.Object(server, "combined-enable", UaNodeIds.TransitionType);
        AlarmTransitionTestModel.Link(server, machine.NodeId, UaNodeIds.HasComponent, enable.NodeId);
        AlarmTransitionTestModel.Link(server, enable.NodeId, UaNodeIds.HasEffectEnable, alarm.NodeId);
        AlarmTransitionTestModel.Link(server, enable.NodeId, UaNodeIds.HasEffectUnsuppressed, alarm.NodeId);
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, enable.NodeId), Is.EqualTo(1));
        Assert.That(alarm.Current.Enabled && !alarm.Current.Suppressed && alarm.Current.Retain, Is.True);
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, enable.NodeId), Is.Zero);
    }

    /// <summary>远端效果不能被当成本地同NodeId告警；整批拒绝保留前序合法目标和事件正文。</summary>
    [Test]
    public async Task RemoteTargetsAreRejectedWithoutControllingAnUnrelatedLocalIdentity()
    {
        await using var server = new UaServer();
        var alarm = AlarmTransitionTestModel.Alarm(server, "remote-shadow");
        var (machine, transition) = AlarmTransitionTestModel.Machine(server);
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectDisable, alarm.NodeId);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[]
            { new UaModelReference(transition.NodeId, UaNodeIds.HasEffectDisable, alarm.NodeId)
                { TargetNamespaceUri = "urn:test:remote-effects", TargetServerUri = "urn:test:remote-server", TargetNodeClass = NodeClass.Object } }));
        var before = alarm.Current.EventId.ToArray();
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadNotSupported));
        Assert.That(alarm.Current.Enabled, Is.True);
        Assert.That(alarm.Current.EventId.ToArray(), Is.EqualTo(before));
    }

    /// <summary>具体效果声明的精确上限允许重复范围但只改每个告警一次，超出一条在任何状态提交前拒绝。</summary>
    [Test]
    public async Task EffectCapacityAcceptsItsExactBoundaryAndRejectsTheNextDeclaration()
    {
        const int effectLimit = 256;
        await using var server = new UaServer();
        var alarm = AlarmTransitionTestModel.Alarm(server, "capacity-target");
        var (machine, transition) = AlarmTransitionTestModel.Machine(server);
        var scopes = Enumerable.Range(0, effectLimit + 1).Select(index => new UaNode(new UaNodeId("effect-scope-" + index, 1),
            NodeClass.Object, new UaQualifiedName(1, "effect-scope-" + index), new UaLocalizedText("effect-scope"), typeDefinition: UaNodeIds.BaseObjectType)).ToArray();
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(scopes, addedReferences: scopes.Select(scope =>
            new UaModelReference(scope.NodeId, UaNodeIds.HasNotifier, UaNodeIds.Server))));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: scopes.Take(effectLimit).Select(scope =>
            new UaModelReference(transition.NodeId, UaNodeIds.HasEffectSuppressed, scope.NodeId))));
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId), Is.EqualTo(1));
        var before = alarm.Current.EventId.ToArray();
        AlarmTransitionTestModel.Link(server, transition.NodeId, UaNodeIds.HasEffectSuppressed, scopes[effectLimit].NodeId);
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(alarm.Current.EventId.ToArray(), Is.EqualTo(before));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences: new[]
            { new UaModelReference(transition.NodeId, UaNodeIds.HasEffectSuppressed, scopes[effectLimit].NodeId) }));
        Assert.That(server.Conditions.ApplyTransitionEffects(machine.NodeId, transition.NodeId), Is.Zero);
    }
}
