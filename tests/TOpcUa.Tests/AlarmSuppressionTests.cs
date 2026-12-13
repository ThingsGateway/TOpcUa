using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>显式抑制评估的初始值、多个来源合并、动态组与生命周期通过真实状态和事件身份核对。</summary>
public sealed class AlarmSuppressionTests
{
    /// <summary>首次评估即应用来源当前值；两个规则交接和重复评估不产生假边沿，注销只撤销自身贡献。</summary>
    [Test]
    public async Task FirstEvaluationAndSourceHandoffsPreserveOneContinuousSuppressionEdge()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var alarm = Alarm(server, "overlap");
        var left = Group(server, "left", alarm);
        var right = Group(server, "right", alarm);
        var first = true;
        var second = false;
        using var engine = new UaAlarmSuppressionEngine(server.Conditions);
        engine.RegisterSuppressionGroup(left, () => first);
        engine.RegisterSuppressionGroup(right, () => second);
        engine.Evaluate();
        Assert.That(alarm.Current.Suppressed, Is.True);
        var identity = alarm.Current.EventId.ToArray();
        var transitionedAt = Field(alarm.Current.Event, "SuppressedState", "TransitionTime").GetDateTime();
        clock.Advance(TimeSpan.FromSeconds(1));
        first = false;
        second = true;
        engine.Evaluate();
        Assert.That(alarm.Current.EventId.ToArray(), Is.EqualTo(identity));
        Assert.That(Field(alarm.Current.Event, "SuppressedState", "TransitionTime").GetDateTime(), Is.EqualTo(transitionedAt));
        engine.Evaluate();
        Assert.That(alarm.Current.EventId.ToArray(), Is.EqualTo(identity));
        Assert.That(engine.Unregister(left.NodeId), Is.True);
        Assert.That(alarm.Current.EventId.ToArray(), Is.EqualTo(identity));
        Assert.That(engine.Unregister(right.NodeId), Is.True);
        Assert.That(alarm.Current.Suppressed, Is.False);
        Assert.That(alarm.Current.EventId.ToArray(), Is.Not.EqualTo(identity));
        Assert.That(engine.Unregister(right.NodeId), Is.False);
    }

    /// <summary>人工和两个独立引擎的抑制来源互不覆盖，最后来源解除才清除实际状态。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ManualControlAndIndependentEnginesKeepTheirOwnContributions(bool manual)
    {
        await using var server = new UaServer();
        var alarm = Alarm(server, "independent");
        var group = Group(server, "independent-group", alarm);
        using var first = new UaAlarmSuppressionEngine(server.Conditions);
        using var second = new UaAlarmSuppressionEngine(server.Conditions);
        first.RegisterSuppressionGroup(group, () => true);
        second.RegisterSuppressionGroup(group, () => true);
        first.Evaluate();
        second.Evaluate();
        if (manual) Assert.That((await server.AddressSpace.CallAsync(new CallMethodRequest
        {
            ObjectId = alarm.NodeId,
            MethodId = UaNodeIds.AlarmConditionTypeSuppress
        })).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        else Assert.That((await server.AddressSpace.CallAsync(new CallMethodRequest
        {
            ObjectId = alarm.NodeId,
            MethodId = UaNodeIds.AlarmConditionTypeUnsuppress
        })).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var before = alarm.Current.EventId.ToArray();
        first.Dispose();
        Assert.That(alarm.Current.Suppressed, Is.True);
        Assert.That(alarm.Current.EventId.ToArray(), Is.EqualTo(before));
        second.Dispose();
        Assert.That(alarm.Current.Suppressed, Is.EqualTo(manual));
        if (manual)
        {
            Assert.That((await server.AddressSpace.CallAsync(new CallMethodRequest
            {
                ObjectId = alarm.NodeId,
                MethodId = UaNodeIds.AlarmConditionTypeUnsuppress
            })).StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(alarm.Current.Suppressed, Is.False);
        }
        Assert.Throws<ObjectDisposedException>(() => first.Evaluate());
    }

    /// <summary>动态添加、移除和删除组在下一次评估采纳，删除重建的同NodeId组不会继承旧规则。</summary>
    [Test]
    public async Task DynamicMembersAndRetiredGroupsReleaseOnlyTheirPreviousTargets()
    {
        await using var server = new UaServer();
        var one = Alarm(server, "dynamic-one");
        var two = Alarm(server, "dynamic-two");
        var group = Group(server, "dynamic-group", one);
        using var engine = new UaAlarmSuppressionEngine(server.Conditions);
        engine.RegisterSuppressionGroup(group, () => true);
        engine.Evaluate();
        Assert.That(one.Current.Suppressed, Is.True);
        Assert.That(two.Current.Suppressed, Is.False);
        group.AddMember(two);
        group.RemoveMember(one.NodeId);
        engine.Evaluate();
        Assert.That(one.Current.Suppressed, Is.False);
        Assert.That(two.Current.Suppressed, Is.True);
        group.Remove();
        var replacement = Group(server, "dynamic-group", one);
        engine.Evaluate();
        Assert.That(one.Current.Suppressed || two.Current.Suppressed, Is.False);
        engine.RegisterSuppressionGroup(replacement, () => true);
        engine.Evaluate();
        Assert.That(one.Current.Suppressed, Is.True);
        Assert.That(two.Current.Suppressed, Is.False);
    }

    /// <summary>首发标记与标准FirstInGroup对象一致；主告警活动只抑制其他成员，恢复正常后清除自身贡献。</summary>
    [Test]
    public async Task FirstInGroupUsesThePublishedObjectAndTracksTheMastersActualActivity()
    {
        await using var server = new UaServer();
        var master = Alarm(server, "master");
        var follower = Alarm(server, "follower");
        var group = master.FirstInGroup;
        group.AddMember(master);
        group.AddMember(follower);
        var published = server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = master.NodeId,
            BrowseDirection = BrowseDirection.Forward,
            ResultMask = UaBrowseResultMasks.All
        }).Single(value => value.BrowseName.Name == "FirstInGroup");
        Assert.That(published.NodeId.NodeId, Is.EqualTo(group.NodeId));
        Assert.That(published.TypeDefinition.NodeId, Is.EqualTo(UaNodeIds.AlarmGroupType));
        using var engine = new UaAlarmSuppressionEngine(server.Conditions);
        engine.RegisterFirstInGroupAlarm(master);
        engine.Evaluate();
        Assert.That(Field(master.Current.Event, "FirstInGroupFlag").GetBoolean(), Is.False);
        master.SetActive(true);
        engine.Evaluate();
        Assert.That(Field(master.Current.Event, "FirstInGroupFlag").GetBoolean(), Is.True);
        Assert.That(master.Current.Suppressed, Is.False);
        Assert.That(follower.Current.Suppressed, Is.True);
        var newcomer = Alarm(server, "new-follower");
        group.AddMember(newcomer);
        engine.Evaluate();
        Assert.That(newcomer.Current.Suppressed, Is.True);
        master.SetActive(false);
        engine.Evaluate();
        Assert.That(Field(master.Current.Event, "FirstInGroupFlag").GetBoolean(), Is.False);
        Assert.That(follower.Current.Suppressed || newcomer.Current.Suppressed, Is.False);
    }

    /// <summary>来源抛错及来源重入不能提交另一规则的新状态；修正来源后同一引擎仍可成功评估。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task SourceFailureOrReentryCannotPublishAHalfEvaluatedRuleSet(bool reenter)
    {
        await using var server = new UaServer();
        var left = Alarm(server, "atomic-left");
        var right = Alarm(server, "atomic-right");
        var leftGroup = Group(server, "atomic-left-group", left);
        var rightGroup = Group(server, "atomic-right-group", right);
        using var engine = new UaAlarmSuppressionEngine(server.Conditions);
        var active = false;
        var fail = false;
        engine.RegisterSuppressionGroup(leftGroup, () => active);
        engine.RegisterSuppressionGroup(rightGroup, () =>
        {
            if (fail)
            {
                if (reenter) engine.Evaluate();
                else throw new InvalidOperationException("The process input is unavailable.");
            }
            return active;
        });
        engine.Evaluate();
        var leftBefore = left.Current.EventId.ToArray();
        var rightBefore = right.Current.EventId.ToArray();
        active = fail = true;
        if (reenter) Assert.That(Assert.Throws<UaException>(() => engine.Evaluate())!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        else Assert.Throws<InvalidOperationException>(() => engine.Evaluate());
        Assert.That(left.Current.EventId.ToArray(), Is.EqualTo(leftBefore));
        Assert.That(right.Current.EventId.ToArray(), Is.EqualTo(rightBefore));
        fail = false;
        engine.Evaluate();
        Assert.That(left.Current.Suppressed && right.Current.Suppressed, Is.True);
    }

    /// <summary>组类型、重复注册、容量和跨目录输入在写入前拒绝，注销后容量可复用。</summary>
    [Test]
    public async Task RegistrationLimitsAndOwnershipDoNotCorruptExistingRules()
    {
        await using var server = new UaServer();
        await using var foreign = new UaServer();
        var alarm = Alarm(server, "bounded");
        var ordinary = server.Conditions.CreateGroup(new UaAlarmGroupOptions { NodeId = new("ordinary", 1), Name = "ordinary" });
        var group = Group(server, "bounded-group", alarm);
        var extra = Group(server, "extra-group", alarm);
        var other = Group(foreign, "foreign-group", Alarm(foreign, "foreign"));
        using var engine = new UaAlarmSuppressionEngine(server.Conditions, maximumGroups: 1);
        Assert.That(Assert.Throws<UaException>(() => engine.RegisterSuppressionGroup(ordinary, () => true))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        Assert.That(Assert.Throws<UaException>(() => engine.RegisterSuppressionGroup(other, () => true))!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        engine.RegisterSuppressionGroup(group, () => true);
        Assert.That(Assert.Throws<UaException>(() => engine.RegisterSuppressionGroup(group, () => false))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(Assert.Throws<UaException>(() => engine.RegisterSuppressionGroup(extra, () => true))!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        engine.Evaluate();
        Assert.That(alarm.Current.Suppressed, Is.True);
        engine.Unregister(group.NodeId);
        engine.RegisterSuppressionGroup(extra, () => true);
        engine.Evaluate();
        Assert.That(alarm.Current.Suppressed, Is.True);
    }

    /// <summary>服务器停止和条件退役后的释放仍可回收本引擎持有对象，不能向替代实例报告状态。</summary>
    [Test]
    public async Task DisposalAfterRemovalAndStopDoesNotApplyOldControlToReplacementInstances()
    {
        await using var server = new UaServer();
        var alarm = Alarm(server, "retired-target");
        var group = Group(server, "retired-group", alarm);
        var engine = new UaAlarmSuppressionEngine(server.Conditions);
        engine.RegisterSuppressionGroup(group, () => true);
        engine.Evaluate();
        Assert.That(server.Conditions.Remove(alarm.NodeId), Is.True);
        var replacement = Alarm(server, "retired-target");
        group.AddMember(replacement);
        engine.Evaluate();
        Assert.That(replacement.Current.Suppressed, Is.True);
        await server.DisposeAsync();
        Assert.DoesNotThrow(() => engine.Dispose());
        Assert.DoesNotThrow(() => engine.Dispose());
    }

    /// <summary>来源期间发生事务或直接引用修改时拒绝本次混合目录，下一次评估按完整的新成员关系应用。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ModelChangesDuringSamplingCannotCommitAMixedMemberSnapshot(bool directReference)
    {
        await using var server = new UaServer();
        var one = Alarm(server, "graph-one");
        var two = Alarm(server, "graph-two");
        var group = Group(server, "graph-group", one);
        var mutate = true;
        using var engine = new UaAlarmSuppressionEngine(server.Conditions);
        engine.RegisterSuppressionGroup(group, () =>
        {
            if (mutate)
            {
                mutate = false;
                if (directReference) server.AddressSpace.AddReference(group.NodeId, UaNodeIds.AlarmGroupMember, two.NodeId);
                else group.AddMember(two);
            }
            return true;
        });
        var oneBefore = one.Current.EventId.ToArray();
        var twoBefore = two.Current.EventId.ToArray();
        Assert.That(Assert.Throws<UaException>(() => engine.Evaluate())!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(one.Current.EventId.ToArray(), Is.EqualTo(oneBefore));
        Assert.That(two.Current.EventId.ToArray(), Is.EqualTo(twoBefore));
        engine.Evaluate();
        Assert.That(one.Current.Suppressed && two.Current.Suppressed, Is.True);
    }

    /// <summary>条件审批中不能通过释放或注销引擎重入修改同条件，拒绝后规则仍完整且后继正常释放。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ApprovalCallbacksCannotReenterTheSameAlarmThroughEngineCleanup(bool dispose)
    {
        await using var server = new UaServer();
        UaAlarmSuppressionEngine? engine = null;
        UaAlarmGroup? group = null;
        var alarm = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("cleanup-reentry", 1),
            Name = "cleanup-reentry",
            OperationHandler = (_, _) =>
            {
                Assert.That(Assert.Throws<UaException>(() => { if (dispose) engine!.Dispose(); else engine!.Unregister(group!.NodeId); })!.StatusCode,
                    Is.EqualTo(UaStatusCodes.BadInvalidState));
                return UaStatusCodes.BadUserAccessDenied;
            }
        });
        group = Group(server, "cleanup-reentry-group", alarm);
        using var owned = new UaAlarmSuppressionEngine(server.Conditions);
        engine = owned;
        engine.RegisterSuppressionGroup(group, () => true);
        engine.Evaluate();
        var before = alarm.Current.EventId.ToArray();
        Assert.That((await server.AddressSpace.CallAsync(new CallMethodRequest
        {
            ObjectId = alarm.NodeId,
            MethodId = UaNodeIds.AlarmConditionTypeUnsuppress
        })).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(alarm.Current.EventId.ToArray(), Is.EqualTo(before));
        Assert.That(alarm.Current.Suppressed, Is.True);
        engine.Dispose();
        Assert.That(alarm.Current.Suppressed, Is.False);
    }

    /// <summary>使用给定名称创建条件，名称同时用作命名空间 1 中的节点标识。</summary>
    private static UaCondition Alarm(UaServer server, string name)
        => server.Conditions.Create(new UaConditionOptions { NodeId = new(name, 1), Name = name });

    /// <summary>在服务器创建标准抑制组，并将指定告警登记为成员。</summary>
    private static UaAlarmGroup Group(UaServer server, string name, UaCondition alarm)
    {
        var group = server.Conditions.CreateGroup(new UaAlarmGroupOptions { NodeId = new(name, 1), Name = name, TypeDefinition = UaNodeIds.AlarmSuppressionGroupType });
        group.AddMember(alarm);
        return group;
    }

    /// <summary>事件字段按标准浏览路径读取，状态和元数据断言不依赖内部变量名。</summary>
    private static UaVariant Field(UaEvent value, params string[] path)
        => value.Read(UaEvent.FieldKey(path.Select(name => new UaQualifiedName(0, name)).ToArray(), UaAttributeIds.Value));
}
