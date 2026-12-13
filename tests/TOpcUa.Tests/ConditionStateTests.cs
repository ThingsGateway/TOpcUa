using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过真实地址空间方法验证条件代次、分支、确认、搁置和对话，不读写私有运行时状态。</summary>
public sealed class ConditionStateTests
{
    /// <summary>每例独占服务器及可推进时钟，未监听时也使用生产地址空间和事件引擎。</summary>
    private UaServer _server = null!;
    /// <summary>边界推进不依赖墙钟或实际等待。</summary>
    private HandshakeClock _clock = null!;

    /// <summary>标准模型安装在真实构造路径上，身份和字段缺失会在创建实例时直接暴露。</summary>
    [SetUp]
    public void CreateServer()
    {
        _clock = new HandshakeClock();
        _server = new UaServer("urn:condition-state-tests", _clock);
    }

    /// <summary>每例停止自己的条件和订阅调度，不能留下跨用例定时器。</summary>
    [TearDown]
    public async Task StopServer() => await _server.DisposeAsync();

    /// <summary>同一轮中的旧EventId仍有效，重新激活后旧身份只能确认历史分支，不能确认当前告警。</summary>
    [Test]
    public async Task HistoricalEventIdsAcknowledgeOnlyTheirOriginalBranchAcrossReactivation()
    {
        var condition = Create(requiresConfirmation: true);
        var first = condition.SetActive(true, new UaLocalizedText("first"), 700);
        condition.SetActive(false, new UaLocalizedText("returned"));
        var second = condition.SetActive(true, new UaLocalizedText("second"), 800);
        Assert.That(second.Acked, Is.False);
        Assert.That((await Invoke(condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, first.EventId, new UaLocalizedText("old"))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(condition.Current.Acked, Is.False);
        Assert.That(condition.Current.Comment.Text, Is.Null);
        var retained = _server.Conditions.RetainedEvents();
        Assert.That(retained, Has.Length.EqualTo(2));
        var branch = retained.Single(value => !Field(value, "BranchId").Value!.Equals(default(UaNodeId)));
        Assert.That(Field(branch, "AckedState/Id").GetBoolean(), Is.True);
        Assert.That(Field(branch, "ConfirmedState/Id").GetBoolean(), Is.False);
        Assert.That((await Invoke(condition, UaNodeIds.AcknowledgeableConditionTypeConfirm, first.EventId, new UaLocalizedText("reviewed"))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_server.Conditions.RetainedEvents(), Has.Length.EqualTo(1));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(second.EventId.ToArray()));
        Assert.That(condition.Current.Acked, Is.False);
    }

    /// <summary>确认、复核及未知身份返回准确标准状态，拒绝路径不能改变当前注释或确认位。</summary>
    [Test]
    public async Task ConfirmRequiresAcknowledgementAndDuplicateOrForeignIdsHaveExactStatuses()
    {
        var condition = Create(requiresConfirmation: true);
        var other = Create("other");
        var active = condition.SetActive(true);
        var foreign = other.SetActive(true);
        Assert.That((await Invoke(condition, UaNodeIds.AcknowledgeableConditionTypeConfirm, active.EventId, default)).StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That((await Invoke(condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, foreign.EventId, default)).StatusCode, Is.EqualTo(UaStatusCodes.BadEventIdUnknown));
        Assert.That((await Invoke(condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, active.EventId, new UaLocalizedText("ack"))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Invoke(condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, active.EventId, new UaLocalizedText("wrong"))).StatusCode, Is.EqualTo(UaStatusCodes.BadConditionBranchAlreadyAcked));
        Assert.That(condition.Current.Comment.Text, Is.EqualTo("ack"));
        Assert.That((await Invoke(condition, UaNodeIds.AcknowledgeableConditionTypeConfirm, active.EventId, default)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Invoke(condition, UaNodeIds.AcknowledgeableConditionTypeConfirm, active.EventId, default)).StatusCode, Is.EqualTo(UaStatusCodes.BadConditionBranchAlreadyConfirmed));
    }

    /// <summary>分支达到上限后不丢弃已有待确认状态，不半提交新消息、严重程度或当前输入。</summary>
    [Test]
    public void BranchCapacityRejectsNewActivationWithoutDiscardingRetainedState()
    {
        var condition = _server.Conditions.Create(new UaConditionOptions { NodeId = new("bounded", 1), Name = "bounded", MaximumBranches = 1 });
        condition.SetActive(true);
        condition.SetActive(false);
        condition.SetActive(true);
        var before = condition.SetActive(false, new UaLocalizedText("preserve"), 600);
        var error = Assert.Throws<UaException>(() => condition.SetActive(true, new UaLocalizedText("rejected"), 900));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(condition.Current.Severity, Is.EqualTo(600));
        Assert.That(Field(condition.Current.Event, "Message").Value, Is.EqualTo(new UaLocalizedText("preserve")));
        Assert.That(_server.Conditions.RetainedEvents(), Has.Length.EqualTo(2));
    }

    /// <summary>锁存输入恢复正常后Active恢复，确认完成前拒绝复位，显式复位才清除锁存和保留。</summary>
    [Test]
    public async Task LatchingResetsOnlyAfterTheInputHasReturnedToNormal()
    {
        var condition = Create(latching: true);
        var active = condition.SetActive(true);
        Assert.That((await Call(condition.NodeId, UaNodeIds.AlarmConditionTypeReset)).StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(condition.SetActive(false).Active, Is.False);
        Assert.That((await Call(condition.NodeId, UaNodeIds.AlarmConditionTypeReset)).StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That((await Invoke(condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, active.EventId, default)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Call(condition.NodeId, UaNodeIds.AlarmConditionTypeReset2, new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("reset")))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(condition.Current.Active, Is.False);
        Assert.That(condition.Current.Latched, Is.False);
        Assert.That(condition.Current.Retain, Is.False);
        Assert.That(condition.Current.Comment.Text, Is.EqualTo("reset"));
    }

    /// <summary>定时搁置目标为独立对象，精确截止前仍搁置，截止时解除且重复取消返回标准状态。</summary>
    [Test]
    public async Task TimedShelvingUsesTheShelvingObjectAndExactMonotonicDeadline()
    {
        var condition = Create();
        condition.SetActive(true);
        Assert.That((await Call(condition.NodeId, UaNodeIds.ShelvedStateMachineTypeTimedShelve, UaVariant.FromDouble(1000))).StatusCode, Is.EqualTo(UaStatusCodes.BadMethodInvalid));
        Assert.That((await Call(condition.ShelvingStateId, UaNodeIds.ShelvedStateMachineTypeTimedShelve, UaVariant.FromDouble(1000))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        _clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.That(condition.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeTimedShelved));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(condition.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeUnshelved));
        Assert.That((await Call(condition.ShelvingStateId, UaNodeIds.ShelvedStateMachineTypeUnshelve)).StatusCode, Is.EqualTo(UaStatusCodes.BadConditionNotShelved));
    }

    /// <summary>停用、抑制及搁置分别贡献复合位，只有最后一个原因清除后事件与可读变量才同时恢复false。</summary>
    [Test]
    public async Task SuppressedOrShelvedIncludesOutOfServiceAndPreservesIndependentCauses()
    {
        var condition = Create();
        condition.SetActive(true);
        var composite = _server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = condition.NodeId,
            BrowseDirection = BrowseDirection.Forward,
            ResultMask = UaBrowseResultMasks.All
        }).Single(value => value.BrowseName.Name == "SuppressedOrShelved").NodeId.NodeId;
        Assert.That(_server.AddressSpace.TryGetNode(composite, out var variable), Is.True);
        Assert.That((await Call(condition.NodeId, UaNodeIds.AlarmConditionTypeRemoveFromService)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Field(condition.Current.Event, "SuppressedOrShelved").GetBoolean(), Is.True);
        Assert.That(variable!.Read(UaAttributeIds.Value).Value!.Value.GetBoolean(), Is.True);
        Assert.That((await Call(condition.NodeId, UaNodeIds.AlarmConditionTypeSuppress)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Call(condition.NodeId, UaNodeIds.AlarmConditionTypeUnsuppress)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Field(condition.Current.Event, "SuppressedOrShelved").GetBoolean(), Is.True);
        Assert.That((await Call(condition.ShelvingStateId, UaNodeIds.ShelvedStateMachineTypeTimedShelve, UaVariant.FromDouble(1000))).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Call(condition.NodeId, UaNodeIds.AlarmConditionTypePlaceInService)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Field(condition.Current.Event, "SuppressedOrShelved").GetBoolean(), Is.True);
        Assert.That((await Call(condition.ShelvingStateId, UaNodeIds.ShelvedStateMachineTypeUnshelve)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Field(condition.Current.Event, "SuppressedOrShelved").GetBoolean(), Is.False);
        Assert.That(variable.Read(UaAttributeIds.Value).Value!.Value.GetBoolean(), Is.False);
    }

    /// <summary>六条标准转换允许两种搁置模式互换，重复模式与非法替换不改变原事件，旧期限不能提前解除新搁置。</summary>
    [TestCase(false, TestName = "ConditionShelving_ModeTransitions_V1")]
    [TestCase(true, TestName = "ConditionShelving_ModeTransitions_V2")]
    public async Task SwitchingShelvingModesPreservesValidationAndTheReplacementDeadline(bool comments)
    {
        var condition = Create();
        condition.SetActive(true);
        var timed = comments ? UaNodeIds.ShelvedStateMachineTypeTimedShelve2 : UaNodeIds.ShelvedStateMachineTypeTimedShelve;
        var oneShot = comments ? UaNodeIds.ShelvedStateMachineTypeOneShotShelve2 : UaNodeIds.ShelvedStateMachineTypeOneShotShelve;
        var comment = new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("mode changed"));
        var first = comments ? new[] { UaVariant.FromDouble(1000), comment } : new[] { UaVariant.FromDouble(1000) };
        var single = comments ? new[] { comment } : Array.Empty<UaVariant>();
        Assert.That((await Call(condition.ShelvingStateId, timed, first)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var before = condition.Current;
        Assert.That((await Call(condition.ShelvingStateId, timed, first)).StatusCode, Is.EqualTo(UaStatusCodes.BadConditionAlreadyShelved));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That((await Call(condition.ShelvingStateId, oneShot, single)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        before = condition.Current;
        Assert.That(before.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeOneShotShelved));
        Assert.That((await Call(condition.ShelvingStateId, oneShot, single)).StatusCode, Is.EqualTo(UaStatusCodes.BadConditionAlreadyShelved));
        var invalid = comments ? new[] { UaVariant.FromDouble(double.NaN), comment } : new[] { UaVariant.FromDouble(double.NaN) };
        Assert.That((await Call(condition.ShelvingStateId, timed, invalid)).StatusCode, Is.EqualTo(UaStatusCodes.BadShelvingTimeOutOfRange));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        var replacement = comments ? new[] { UaVariant.FromDouble(2000), comment } : new[] { UaVariant.FromDouble(2000) };
        Assert.That((await Call(condition.ShelvingStateId, timed, replacement)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        _clock.Advance(TimeSpan.FromMilliseconds(1000));
        Assert.That(condition.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeTimedShelved));
        _clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.That(condition.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeTimedShelved));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(condition.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeUnshelved));
    }

    /// <summary>一个条件到期或被移除后必须继续跟踪其它实例的原期限，普通未搁置实例访问也能推进已经到期的状态。</summary>
    [Test]
    public async Task EarliestShelvingExpiryAndRemovalKeepTheRemainingDeadlines()
    {
        var first = Create("first-deadline");
        var second = Create("second-deadline");
        var idle = Create("unshelved-observer");
        Assert.That((await Call(first.ShelvingStateId, UaNodeIds.ShelvedStateMachineTypeTimedShelve, UaVariant.FromDouble(1000))).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Call(second.ShelvingStateId, UaNodeIds.ShelvedStateMachineTypeTimedShelve, UaVariant.FromDouble(3000))).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        _clock.Advance(TimeSpan.FromMilliseconds(1000));
        Assert.That(idle.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeUnshelved));
        Assert.That(first.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeUnshelved));
        Assert.That(second.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeTimedShelved));
        Assert.That((await Call(first.ShelvingStateId, UaNodeIds.ShelvedStateMachineTypeTimedShelve, UaVariant.FromDouble(500))).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_server.Conditions.Remove(first.NodeId), Is.True);
        _clock.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.That(second.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeTimedShelved));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(second.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeUnshelved));
    }

    /// <summary>单次搁置在实际ActiveState恢复正常后解除，锁存独立保持但不延长单次搁置。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task OneShotShelvingFollowsActiveStateIncludingLatching(bool latching)
    {
        var condition = Create(latching: latching);
        condition.SetActive(true);
        Assert.That((await Call(condition.ShelvingStateId, UaNodeIds.ShelvedStateMachineTypeOneShotShelve)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var returned = condition.SetActive(false);
        Assert.That(returned.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeUnshelved));
        Assert.That(returned.Latched, Is.EqualTo(latching));
        if (latching)
        {
            Assert.That((await Invoke(condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, returned.EventId, default)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That((await Call(condition.NodeId, UaNodeIds.AlarmConditionTypeReset)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(condition.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeUnshelved));
        }
    }

    /// <summary>具体限值类型对等值不激活，越界后互斥选择高高限，非互斥同时保持两个高限状态。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ExclusiveAndNonExclusiveLimitsPreserveTheirDistinctBoundarySemantics(bool exclusive)
    {
        var condition = _server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("limit", 1),
            Name = "limit",
            EventType = exclusive ? UaNodeIds.ExclusiveLevelAlarmType : UaNodeIds.NonExclusiveLevelAlarmType,
            Limits = new UaAlarmLimits { High = 10, HighHigh = 20, Low = -10, LowLow = -20 }
        });
        Assert.That(condition.Evaluate(10).Active, Is.False);
        var high = condition.Evaluate(21);
        Assert.That(high.Active, Is.True);
        if (exclusive) Assert.That(Field(high.Event, "LimitState/CurrentState/Id").Value, Is.EqualTo(UaNodeIds.ExclusiveLimitStateMachineTypeHighHigh));
        else
        {
            Assert.That(Field(high.Event, "HighHighState/Id").GetBoolean(), Is.True);
            Assert.That(Field(high.Event, "HighState/Id").GetBoolean(), Is.True);
        }
        Assert.That(condition.Evaluate(0).Active, Is.False);
    }

    /// <summary>对话无效回应及重复回应没有副作用，选项数组在开始对话时已经独占复制。</summary>
    [Test]
    public async Task DialogResponsesValidateTheActiveCycleAndOwnTheOptions()
    {
        var condition = _server.Conditions.Create(new UaConditionOptions { NodeId = new("dialog", 1), Name = "dialog", EventType = UaNodeIds.DialogConditionType });
        var choices = new[] { new UaLocalizedText("continue"), new UaLocalizedText("stop") };
        var active = condition.BeginDialog(new UaLocalizedText("choose"), choices, 0, 0, 1);
        choices[0] = new UaLocalizedText("mutated");
        Assert.That(((UaLocalizedText[])Field(active.Event, "ResponseOptionSet").Value!)[0].Text, Is.EqualTo("continue"));
        Assert.That((await Call(condition.NodeId, UaNodeIds.DialogConditionTypeRespond, UaVariant.FromInt32(2))).StatusCode, Is.EqualTo(UaStatusCodes.BadDialogResponseInvalid));
        Assert.That(condition.Current.Retain, Is.True);
        Assert.That((await Call(condition.NodeId, UaNodeIds.DialogConditionTypeRespond2, UaVariant.FromInt32(1), new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("stopped")))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Field(condition.Current.Event, "LastResponse").GetInt32(), Is.EqualTo(1));
        Assert.That(condition.Current.Retain, Is.False);
        Assert.That((await Call(condition.NodeId, UaNodeIds.DialogConditionTypeRespond, UaVariant.FromInt32(0))).StatusCode, Is.EqualTo(UaStatusCodes.BadDialogNotActive));
    }

    /// <summary>移除及同NodeId重建不能让旧对象继续报告或向新实例提交旧EventId。</summary>
    [Test]
    public async Task RemovingAndRecreatingTheIdentityNeverRevivesTheOldObjectOrEvent()
    {
        var old = Create();
        var before = old.SetActive(true);
        Assert.That(_server.Conditions.Remove(old.NodeId), Is.True);
        Assert.That(_server.AddressSpace.TryGetNode(old.NodeId, out _), Is.False);
        var next = Create();
        Assert.That(Assert.Throws<UaException>(() => old.SetActive(false))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        next.SetActive(true);
        Assert.That((await Invoke(next, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, before.EventId, default)).StatusCode, Is.EqualTo(UaStatusCodes.BadEventIdUnknown));
        Assert.That(next.Current.Acked, Is.False);
    }

    /// <summary>禁用只清除对外Retain，禁用期间的新输入仍保留代次和快照，重新启用可继续确认旧分支。</summary>
    [Test]
    public async Task DisabledInputChangesDoNotLoseHistoricalGenerationsOrExposeAStaleCurrentEvent()
    {
        var condition = Create();
        var first = condition.SetActive(true);
        Assert.That((await Call(condition.NodeId, UaNodeIds.ConditionTypeDisable)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        condition.SetActive(false, new UaLocalizedText("hidden normal"));
        var second = condition.SetActive(true, new UaLocalizedText("hidden active"), 800);
        Assert.That(second.Enabled, Is.False);
        Assert.That(second.Retain, Is.False);
        Assert.That(Field(second.Event, "EnabledState/Id").GetBoolean(), Is.False);
        Assert.That(Field(second.Event, "Message").Value, Is.EqualTo(new UaLocalizedText("hidden active")));
        Assert.That(_server.Conditions.RetainedEvents(), Is.Empty);
        Assert.That((await Invoke(condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, first.EventId, default)).StatusCode, Is.EqualTo(UaStatusCodes.BadConditionDisabled));
        Assert.That((await Call(condition.NodeId, UaNodeIds.ConditionTypeEnable)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_server.Conditions.RetainedEvents(), Has.Length.EqualTo(2));
        Assert.That((await Invoke(condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, first.EventId, default)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(condition.Current.Acked, Is.False);
    }

    /// <summary>普通条件由宿主维护Retain，可确认条件由确认位保留，二者都不伪造ActiveState。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task NonAlarmConditionsHaveTheirOwnRetentionCycle(bool acknowledgeable)
    {
        var type = UaNodeIds.AcknowledgeableConditionType;
        if (!acknowledgeable)
        {
            type = new UaNodeId("plain-condition-type", 1);
            _server.AddressSpace.AddNode(new UaNode(type, NodeClass.ObjectType, new UaQualifiedName(1, "PlainCondition"), default));
            _server.AddressSpace.AddReference(UaNodeIds.ConditionType, UaNodeIds.HasSubtype, type);
        }
        var condition = _server.Conditions.Create(new UaConditionOptions { NodeId = new("plain", 1), Name = "plain", EventType = type });
        var state = condition.SetRetained(true, new UaLocalizedText("attention"));
        Assert.That(state.Retain, Is.True);
        Assert.That(state.Active, Is.False);
        condition.SetRetained(false);
        Assert.That(condition.Current.Retain, Is.EqualTo(acknowledgeable));
        if (acknowledgeable)
        {
            Assert.That((await Invoke(condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, state.EventId, default)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(condition.Current.Retain, Is.False);
        }
    }

    /// <summary>历史分支的限值字段属于原输入周期，确认旧高限不能把新低限写入旧快照。</summary>
    [Test]
    public async Task HistoricalLimitBranchesNeverBorrowTheCurrentInputs()
    {
        var condition = _server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("branch-limit", 1),
            Name = "branch-limit",
            EventType = UaNodeIds.NonExclusiveLevelAlarmType,
            RequiresConfirmation = true,
            Limits = new UaAlarmLimits { High = 10, Low = -10 }
        });
        var high = condition.Evaluate(20);
        condition.Evaluate(0);
        condition.Evaluate(-20);
        Assert.That((await Invoke(condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, high.EventId, default)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var branch = _server.Conditions.RetainedEvents().Single(value => ((UaNodeId)Field(value, "BranchId").Value!).IsNull == false);
        Assert.That(Field(branch, "LowState/Id").GetBoolean(), Is.False);
        Assert.That(Field(condition.Current.Event, "LowState/Id").GetBoolean(), Is.True);
        Assert.That(condition.Current.Acked, Is.False);
    }

    /// <summary>定时期限的非法分区均不留下部分搁置，错误之后仍能正常申请和解除。</summary>
    [TestCase(0d, TestName = "ConditionShelvingDuration_Zero")]
    [TestCase(-1d, TestName = "ConditionShelvingDuration_Negative")]
    [TestCase(double.NaN, TestName = "ConditionShelvingDuration_NaN")]
    [TestCase(double.PositiveInfinity, TestName = "ConditionShelvingDuration_Infinite")]
    [TestCase(28_800_001d, TestName = "ConditionShelvingDuration_AboveMaximum")]
    public async Task InvalidShelvingDurationCannotChangeTheState(double duration)
    {
        var condition = Create();
        var before = condition.SetActive(true);
        Assert.That((await Call(condition.ShelvingStateId, UaNodeIds.ShelvedStateMachineTypeTimedShelve, UaVariant.FromDouble(duration))).StatusCode,
            Is.EqualTo(UaStatusCodes.BadShelvingTimeOutOfRange));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(condition.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeUnshelved));
        Assert.That((await Call(condition.ShelvingStateId, UaNodeIds.ShelvedStateMachineTypeTimedShelve, UaVariant.FromDouble(1000))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Call(condition.ShelvingStateId, UaNodeIds.ShelvedStateMachineTypeUnshelve)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>变化率按每秒及单调时间评估，同刻输入拒绝后不污染下一次有效基线。</summary>
    [Test]
    public void RateOfChangeUsesTheLastAcceptedSampleAndExactThresholdBoundary()
    {
        var condition = _server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("rate", 1),
            Name = "rate",
            EventType = UaNodeIds.ExclusiveRateOfChangeAlarmType,
            Limits = new UaAlarmLimits { High = 10 }
        });
        Assert.That(condition.Evaluate(100).Active, Is.False);
        Assert.That(Assert.Throws<UaException>(() => condition.Evaluate(1000))!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.That(condition.Evaluate(120).Active, Is.False);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(condition.Evaluate(131).Active, Is.True);
    }

    /// <summary>事件状态身份必须可浏览为真实StateType，并能沿标准转换图定位端点和原因方法。</summary>
    [Test]
    public async Task ReportedStateIdsResolveToReadableStateObjectsAndCompleteTransitionEdges()
    {
        var condition = Create();
        Assert.That((await Call(condition.ShelvingStateId, UaNodeIds.ShelvedStateMachineTypeTimedShelve, UaVariant.FromDouble(1000))).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        var state = condition.Current.ShelvingState;
        Assert.That(_server.AddressSpace.TryGetNode(state, out var node), Is.True);
        Assert.That(node!.TypeDefinition, Is.EqualTo(UaNodeIds.StateType));
        var number = _server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = state,
            ReferenceTypeId = UaNodeIds.HasProperty,
            BrowseDirection = BrowseDirection.Forward
        }).Single().NodeId.NodeId;
        Assert.That(_server.AddressSpace.TryGetNode(number, out var property), Is.True);
        Assert.That(property!.Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(2));
        Assert.That(property.Write(new UaDataValue(UaVariant.FromUInt32(9)), _clock.GetUtcNow().UtcDateTime), Is.EqualTo(UaStatusCodes.BadNotWritable));
        var transition = UaNodeIds.ShelvedStateMachineTypeUnshelvedToTimedShelved;
        Assert.That(References(transition, UaNodeIds.FromState), Is.EqualTo(new[] { UaNodeIds.ShelvedStateMachineTypeUnshelved }));
        Assert.That(References(transition, UaNodeIds.ToState), Is.EqualTo(new[] { state }));
        Assert.That(References(transition, UaNodeIds.HasCause), Is.EquivalentTo(new[] { UaNodeIds.ShelvedStateMachineTypeTimedShelve, UaNodeIds.ShelvedStateMachineTypeTimedShelve2 }));
        Assert.That(References(transition, UaNodeIds.HasEffect), Is.EqualTo(new[] { UaNodeIds.AlarmConditionType }));
        var limit = _server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("graph-limit", 1),
            Name = "graph-limit",
            EventType = UaNodeIds.ExclusiveLevelAlarmType,
            Limits = new UaAlarmLimits { HighHigh = 20, High = 10 }
        });
        var high = (UaNodeId)Field(limit.Evaluate(15).Event, "LimitState/CurrentState/Id").Value!;
        var highHigh = (UaNodeId)Field(limit.Evaluate(25).Event, "LimitState/CurrentState/Id").Value!;
        Assert.That(_server.AddressSpace.TryGetNode(highHigh, out var highHighNode), Is.True);
        Assert.That(highHighNode!.TypeDefinition, Is.EqualTo(UaNodeIds.StateType));
        Assert.That(References(UaNodeIds.ExclusiveLimitStateMachineTypeHighToHighHigh, UaNodeIds.FromState), Is.EqualTo(new[] { high }));
        Assert.That(References(UaNodeIds.ExclusiveLimitStateMachineTypeHighToHighHigh, UaNodeIds.ToState), Is.EqualTo(new[] { highHigh }));
    }

    /// <summary>按真实引用类型浏览图，不通过源生成数组对自身声明进行断言。</summary>
    private UaNodeId[] References(UaNodeId node, UaNodeId reference) => _server.AddressSpace.Browse(new BrowseDescription
    { NodeId = node, ReferenceTypeId = reference, BrowseDirection = BrowseDirection.Forward }).Select(item => item.NodeId.NodeId).ToArray();

    /// <summary>每例使用明确业务身份，实例创建仍走完整标准类型和模型验证。</summary>
    private UaCondition Create(string name = "alarm", bool requiresConfirmation = false, bool latching = false)
        => _server.Conditions.Create(new UaConditionOptions { NodeId = new(name, 1), Name = name, RequiresConfirmation = requiresConfirmation, Latching = latching });

    /// <summary>事件操作使用实际标准Call参数，不直接执行生产处理器。</summary>
    private ValueTask<CallMethodResult> Invoke(UaCondition condition, UaNodeId method, ReadOnlyMemory<byte> eventId, UaLocalizedText comment)
        => Call(condition.NodeId, method, new UaVariant(UaBuiltInType.ByteString, eventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, comment));

    /// <summary>调用经过HasMethod继承、实例覆盖和源生成参数校验，错误返回准确逐方法状态。</summary>
    private ValueTask<CallMethodResult> Call(UaNodeId target, UaNodeId method, params UaVariant[] inputs)
        => _server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = target, MethodId = method, InputArguments = inputs });

    /// <summary>将斜线分隔的字段路径转换为标准命名空间限定名，并读取事件快照中的值。</summary>
    private static UaVariant Field(UaEvent value, string path) => value.Read(UaEvent.FieldKey(path.Split('/').Select(name => new UaQualifiedName(0, name)).ToArray(), UaAttributeIds.Value));
}
