using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过真实标准方法核对确认、复核和锁存之间的状态转换，避免仅与实现自身的布尔映射比较。</summary>
public sealed class ConditionTransitionTests
{
    /// <summary>重新告警后的再次确认必须开始新的复核阶段，旧复核不能替代对本次确认的复核。</summary>
    [Test]
    public async Task AcknowledgingAReminderRequiresANewConfirmation()
    {
        await using var server = new UaServer();
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("reminder-confirmation", 1),
            Name = "reminder-confirmation",
            RequiresConfirmation = true
        });
        var active = condition.SetActive(true);
        Assert.That((await Call(server, condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, Arguments(active))).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Call(server, condition, UaNodeIds.AcknowledgeableConditionTypeConfirm, Arguments(active))).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        var reminder = condition.ProcessReAlarm();
        Assert.That(reminder.Confirmed, Is.True);
        Assert.That((await Call(server, condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, Arguments(reminder))).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(condition.Current.Confirmed, Is.False);
        Assert.That((await Call(server, condition, UaNodeIds.AcknowledgeableConditionTypeConfirm, Arguments(reminder))).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(condition.Current.Confirmed, Is.True);
    }

    /// <summary>来源恢复后Active反映真实输入而锁存继续保留；未确认或未复核的Reset均须无副作用拒绝。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task LatchingRetainsAnInactiveAlarmUntilAcknowledgementConfirmationAndReset(bool confirmation)
    {
        await using var server = new UaServer();
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("latched-transition", 1),
            Name = "latched-transition",
            Latching = true,
            RequiresConfirmation = confirmation
        });
        var active = condition.SetActive(true);
        Assert.That((await Call(server, condition, UaNodeIds.AlarmConditionTypeReset)).StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        var inactive = condition.SetActive(false);
        Assert.That(inactive.Active, Is.False);
        Assert.That(inactive.Latched && inactive.Retain, Is.True);
        Assert.That((await Call(server, condition, UaNodeIds.AlarmConditionTypeReset)).StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(inactive.EventId.ToArray()));
        Assert.That((await Call(server, condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, Arguments(active))).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        if (confirmation)
        {
            var before = condition.Current;
            Assert.That((await Call(server, condition, UaNodeIds.AlarmConditionTypeReset)).StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
            Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
            Assert.That((await Call(server, condition, UaNodeIds.AcknowledgeableConditionTypeConfirm, Arguments(active))).StatusCode,
                Is.EqualTo(UaStatusCodes.Good));
        }
        Assert.That(condition.Current.Retain, Is.True);
        Assert.That((await Call(server, condition, UaNodeIds.AlarmConditionTypeReset)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(condition.Current.Latched || condition.Current.Retain || condition.Current.Active, Is.False);
        Assert.That(server.Conditions.RetainedEvents(), Is.Empty);
    }

    /// <summary>实际转换才更新时间；注释、同值报告、再次提醒及确认旧分支不能重写当前活动时刻。</summary>
    [Test]
    public async Task TwoStateMetadataTracksEdgesAndPreservesHistoricalBranchTimes()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("state-times", 1), Name = "state-times", RequiresConfirmation = true });
        var initial = Read(server, condition, "ActiveState", "TransitionTime").Value!.Value.GetDateTime();
        clock.Advance(TimeSpan.FromSeconds(1));
        var old = condition.SetActive(true);
        var activeAt = clock.GetUtcNow().UtcDateTime;
        Assert.That(Read(server, condition, "ActiveState", "TransitionTime").Value!.Value.GetDateTime(), Is.EqualTo(activeAt));
        Assert.That(activeAt, Is.GreaterThan(initial));
        Assert.That(Read(server, condition, "ActiveState", "Name").Value!.Value.Value, Is.EqualTo(new UaQualifiedName(0, "Active")));
        Assert.That(Read(server, condition, "ActiveState", "Number").Value!.Value.GetUInt32(), Is.EqualTo(1));
        Assert.That(Read(server, condition, "ActiveState", "TrueState").Value!.Value.Value, Is.EqualTo(new UaLocalizedText("Active")));
        Assert.That(Read(server, condition, "ActiveState", "FalseState").Value!.Value.Value, Is.EqualTo(new UaLocalizedText("Inactive")));
        Assert.That(Read(server, condition, "EnabledState", "EffectiveTransitionTime").Value!.Value.GetDateTime(), Is.EqualTo(activeAt));
        clock.Advance(TimeSpan.FromSeconds(1));
        condition.SetActive(true, new UaLocalizedText("still active"));
        Assert.That(Read(server, condition, "ActiveState", "TransitionTime").Value!.Value.GetDateTime(), Is.EqualTo(activeAt));
        condition.SetActive(false);
        var inactiveAt = clock.GetUtcNow().UtcDateTime;
        clock.Advance(TimeSpan.FromSeconds(1));
        condition.SetActive(true);
        var currentAt = clock.GetUtcNow().UtcDateTime;
        var history = server.Conditions.RetainedEvents().Single(value => !((UaNodeId)EventValue(value, "BranchId").Value!).IsNull);
        Assert.That(EventValue(history, "ActiveState/TransitionTime").GetDateTime(), Is.EqualTo(inactiveAt));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That((await Call(server, condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, Arguments(old))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Read(server, condition, "AckedState", "Id").Value!.Value.GetBoolean(), Is.False);
        Assert.That(Read(server, condition, "ActiveState", "TransitionTime").Value!.Value.GetDateTime(), Is.EqualTo(currentAt));
        var updated = server.Conditions.RetainedEvents().Single(value => !((UaNodeId)EventValue(value, "BranchId").Value!).IsNull);
        Assert.That(EventValue(updated, "AckedState/TransitionTime").GetDateTime(), Is.EqualTo(clock.GetUtcNow().UtcDateTime));
        Assert.That(EventValue(updated, "ActiveState/TransitionTime").GetDateTime(), Is.EqualTo(inactiveAt));
    }

    /// <summary>历史分支重新报告共享抑制状态时沿用真实边沿时刻，不能把本次旧分支确认时刻冒充抑制转换。</summary>
    [Test]
    public async Task SharedStateTimesAreNotRestampedWhenAnOldBranchIsAcknowledged()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("shared-times", 1), Name = "shared-times", RequiresConfirmation = true });
        var old = condition.SetActive(true);
        condition.SetActive(false);
        condition.SetActive(true);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That((await Call(server, condition, UaNodeIds.AlarmConditionTypeSuppress)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var suppressedAt = clock.GetUtcNow().UtcDateTime;
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That((await Call(server, condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, Arguments(old))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var history = server.Conditions.RetainedEvents().Single(value => !((UaNodeId)EventValue(value, "BranchId").Value!).IsNull);
        Assert.That(EventValue(history, "SuppressedState/TransitionTime").GetDateTime(), Is.EqualTo(suppressedAt));
        Assert.That(Read(server, condition, "SuppressedState", "TransitionTime").Value!.Value.GetDateTime(), Is.EqualTo(suppressedAt));
    }

    /// <summary>六条搁置转换均保留准确声明节点、名称、编号及转换时刻，同状态拒绝不能改变最近转换。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ShelvingMetadataFollowsAllSixEdgesAndRejectsDuplicateMutations(bool comments)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("shelving-graph", 1), Name = "shelving-graph" });
        condition.SetActive(true);
        Assert.That(Read(server, condition, "ShelvingState", "LastTransition").StatusCode, Is.EqualTo(UaStatusCodes.BadStateNotActive));
        Assert.That((UaNodeId[])Read(server, condition, "ShelvingState", "AvailableStates").Value!.Value.Value!, Has.Length.EqualTo(3));
        var steps = new[]
        {
            (UaNodeIds.ShelvedStateMachineTypeTimedShelve, UaNodeIds.ShelvedStateMachineTypeTimedShelve2, UaNodeIds.ShelvedStateMachineTypeUnshelvedToTimedShelved, "TimedShelved", 2u, 12u),
            (UaNodeIds.ShelvedStateMachineTypeOneShotShelve, UaNodeIds.ShelvedStateMachineTypeOneShotShelve2, UaNodeIds.ShelvedStateMachineTypeTimedShelvedToOneShotShelved, "OneShotShelved", 3u, 23u),
            (UaNodeIds.ShelvedStateMachineTypeTimedShelve, UaNodeIds.ShelvedStateMachineTypeTimedShelve2, UaNodeIds.ShelvedStateMachineTypeOneShotShelvedToTimedShelved, "TimedShelved", 2u, 32u),
            (UaNodeIds.ShelvedStateMachineTypeUnshelve, UaNodeIds.ShelvedStateMachineTypeUnshelve2, UaNodeIds.ShelvedStateMachineTypeTimedShelvedToUnshelved, "Unshelved", 1u, 21u),
            (UaNodeIds.ShelvedStateMachineTypeOneShotShelve, UaNodeIds.ShelvedStateMachineTypeOneShotShelve2, UaNodeIds.ShelvedStateMachineTypeUnshelvedToOneShotShelved, "OneShotShelved", 3u, 13u),
            (UaNodeIds.ShelvedStateMachineTypeUnshelve, UaNodeIds.ShelvedStateMachineTypeUnshelve2, UaNodeIds.ShelvedStateMachineTypeOneShotShelvedToUnshelved, "Unshelved", 1u, 31u)
        };
        foreach (var step in steps)
        {
            clock.Advance(TimeSpan.FromMilliseconds(1));
            var timed = step.Item1 == UaNodeIds.ShelvedStateMachineTypeTimedShelve;
            var inputs = timed ? new[] { UaVariant.FromDouble(1000) } : Array.Empty<UaVariant>();
            if (comments) inputs = inputs.Append(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("transition"))).ToArray();
            var request = new CallMethodRequest { ObjectId = condition.ShelvingStateId, MethodId = comments ? step.Item2 : step.Item1, InputArguments = inputs };
            Assert.That((await server.AddressSpace.CallAsync(request)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(Read(server, condition, "ShelvingState", "CurrentState", "Name").Value!.Value.Value, Is.EqualTo(new UaQualifiedName(0, step.Item4)));
            Assert.That(Read(server, condition, "ShelvingState", "CurrentState", "Number").Value!.Value.GetUInt32(), Is.EqualTo(step.Item5));
            Assert.That(Read(server, condition, "ShelvingState", "LastTransition", "Id").Value!.Value.Value, Is.EqualTo(step.Item3));
            Assert.That(Read(server, condition, "ShelvingState", "LastTransition", "Number").Value!.Value.GetUInt32(), Is.EqualTo(step.Item6));
            Assert.That(Read(server, condition, "ShelvingState", "LastTransition", "TransitionTime").Value!.Value.GetDateTime(), Is.EqualTo(clock.GetUtcNow().UtcDateTime));
            var before = condition.Current;
            Assert.That((await server.AddressSpace.CallAsync(request)).StatusCode,
                Is.EqualTo(step.Item1 == UaNodeIds.ShelvedStateMachineTypeUnshelve ? UaStatusCodes.BadConditionNotShelved : UaStatusCodes.BadConditionAlreadyShelved));
            Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        }
    }

    /// <summary>到期解除和OneShot的自动解除都必须推进最近转换，不借普通注释或确认制造转换时刻。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task AutomaticUnshelvingPublishesTheActualTransition(bool oneShot)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("automatic-transition", 1), Name = "automatic-transition" });
        condition.SetActive(true);
        var shelve = new CallMethodRequest
        {
            ObjectId = condition.ShelvingStateId,
            MethodId = oneShot ? UaNodeIds.ShelvedStateMachineTypeOneShotShelve : UaNodeIds.ShelvedStateMachineTypeTimedShelve,
            InputArguments = oneShot ? Array.Empty<UaVariant>() : new[] { UaVariant.FromDouble(1000) }
        };
        Assert.That((await server.AddressSpace.CallAsync(shelve)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromSeconds(1));
        if (oneShot) condition.SetActive(false);
        Assert.That(condition.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeUnshelved));
        Assert.That(Read(server, condition, "ShelvingState", "LastTransition", "Id").Value!.Value.Value,
            Is.EqualTo(oneShot ? UaNodeIds.ShelvedStateMachineTypeOneShotShelvedToUnshelved : UaNodeIds.ShelvedStateMachineTypeTimedShelvedToUnshelved));
        Assert.That(Read(server, condition, "ShelvingState", "LastTransition", "TransitionTime").Value!.Value.GetDateTime(), Is.EqualTo(clock.GetUtcNow().UtcDateTime));
    }

    /// <summary>限值非活动状态明确返回BadStateNotActive，实际图边保留编号与时刻，普通同值输入不覆盖最近转换。</summary>
    [Test]
    public async Task ExclusiveLimitMetadataDistinguishesInactiveStateFromTheLastDeclaredTransition()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("limit-graph", 1),
            Name = "limit-graph",
            EventType = UaNodeIds.ExclusiveLevelAlarmType,
            Limits = new UaAlarmLimits { High = 10, HighHigh = 20 }
        });
        Assert.That(Read(server, condition, "LimitState", "CurrentState").StatusCode, Is.EqualTo(UaStatusCodes.BadStateNotActive));
        condition.Evaluate(15);
        Assert.That(Read(server, condition, "LimitState", "CurrentState", "Id").Value!.Value.Value, Is.EqualTo(UaNodeIds.ExclusiveLimitStateMachineTypeHigh));
        Assert.That(Read(server, condition, "LimitState", "LastTransition").StatusCode, Is.EqualTo(UaStatusCodes.BadStateNotActive));
        clock.Advance(TimeSpan.FromSeconds(1));
        condition.Evaluate(25);
        var transitionedAt = clock.GetUtcNow().UtcDateTime;
        Assert.That(Read(server, condition, "LimitState", "LastTransition", "Id").Value!.Value.Value, Is.EqualTo(UaNodeIds.ExclusiveLimitStateMachineTypeHighToHighHigh));
        clock.Advance(TimeSpan.FromSeconds(1));
        condition.Evaluate(25, message: new UaLocalizedText("unchanged limit"));
        Assert.That(Read(server, condition, "LimitState", "LastTransition", "TransitionTime").Value!.Value.GetDateTime(), Is.EqualTo(transitionedAt));
        condition.Evaluate(5);
        Assert.That(Read(server, condition, "LimitState", "CurrentState").StatusCode, Is.EqualTo(UaStatusCodes.BadStateNotActive));
        Assert.That(Read(server, condition, "LimitState", "LastTransition", "Id").Value!.Value.Value, Is.EqualTo(UaNodeIds.ExclusiveLimitStateMachineTypeHighToHighHigh));
        var available = (UaNodeId[])Read(server, condition, "LimitState", "AvailableTransitions").Value!.Value.Value!;
        Assert.That(available, Has.Length.EqualTo(4));
        Assert.That(available, Does.Contain(UaNodeIds.ExclusiveLimitStateMachineTypeHighToHighHigh));
    }

    /// <summary>模型读取按标准浏览名逐段解析，不假定内部节点文本或私有字段布局。</summary>
    private static UaDataValue Read(UaServer server, UaCondition condition, params string[] path)
    {
        var id = condition.NodeId;
        foreach (var name in path)
            id = server.AddressSpace.Browse(new BrowseDescription
            {
                NodeId = id,
                BrowseDirection = BrowseDirection.Forward,
                ResultMask = UaBrowseResultMasks.All
            }).Single(item => item.BrowseName.Name == name).NodeId.NodeId;
        Assert.That(server.AddressSpace.TryGetNode(id, out var node), Is.True);
        return node!.Read(UaAttributeIds.Value);
    }

    /// <summary>不可变历史正文与当前模型分别核对，避免以当前变量伪造旧代次证据。</summary>
    private static UaVariant EventValue(UaEvent value, string path)
        => value.Read(UaEvent.FieldKey(path.Split('/').Select(name => new UaQualifiedName(0, name)).ToArray(), UaAttributeIds.Value));

    /// <summary>确认必须使用实际事件身份及本地化注释，不能在测试中写入确认位。</summary>
    private static UaVariant[] Arguments(UaConditionSnapshot value) => new[]
    {
        new UaVariant(UaBuiltInType.ByteString, value.EventId.ToArray()),
        new UaVariant(UaBuiltInType.LocalizedText, default(UaLocalizedText))
    };

    /// <summary>类型声明方法走正式对象关系、参数验证和条件业务调用。</summary>
    private static ValueTask<CallMethodResult> Call(UaServer server, UaCondition condition, UaNodeId method, params UaVariant[] inputs)
        => server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = condition.NodeId, MethodId = method, InputArguments = inputs });
}
