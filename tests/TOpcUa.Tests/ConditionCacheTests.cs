using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>客户端按真实过滤投影消费条件，刷新、分支、丢失和容量都不能误删最后完整可见状态。</summary>
public sealed class ConditionCacheTests
{
    /// <summary>每例独占正式服务器模型，过滤合同必须经生产事件计划验证。</summary>
    private UaServer _server = null!;
    /// <summary>投影复用正式选择计划，测试不自己拼接正确结果列。</summary>
    private UaEventFilterPlan _plan = null!;

    /// <summary>创建完整标准模型并编译源生成选择布局及真实OfType过滤图。</summary>
    [SetUp]
    public void CreateServer()
    {
        _server = new UaServer();
        _plan = new UaEventFilterPlan(UaConditionCache.CreateFilter(), _server.AddressSpace);
        Assert.That(_plan.Status, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>每例释放服务器拥有的订阅和条件调度器。</summary>
    [TearDown]
    public async Task StopServer() => await _server.DisposeAsync();

    /// <summary>End之前旧目录保持完整，End后只移除本目标中本次未返回的陈旧条件。</summary>
    [Test]
    public void RefreshReplacesOnlyItsTargetAtTheMatchingEndMarker()
    {
        var cache = new UaConditionCache();
        var original = Alarm("original").SetActive(true);
        var replacement = Alarm("replacement").SetActive(true);
        Refresh(cache, original.Event);
        Refresh(cache, original.Event, subscription: 2);
        Assert.That(cache.RequiresRefresh(1, 17), Is.False);
        Assert.That(cache.Apply(1, Marker(UaNodeIds.RefreshStartEventType)), Is.False);
        Assert.That(cache.Apply(1, Project(replacement.Event)), Is.False);
        Assert.That(cache.GetSnapshot(1, 17).Single().ConditionId, Is.EqualTo(original.Event.InstanceId));
        Assert.That(cache.Apply(1, Marker(UaNodeIds.RefreshEndEventType)), Is.True);
        Assert.That(cache.GetSnapshot(1, 17).Single().ConditionId, Is.EqualTo(replacement.Event.InstanceId));
        Assert.That(cache.GetSnapshot(2, 17).Single().ConditionId, Is.EqualTo(original.Event.InstanceId));
        Assert.That(cache.GetSnapshot(1, 18), Is.Empty);
    }

    /// <summary>同条件的历史分支与当前分支分别存活，重复EventId不重复更新，原输入数组不被缓存借用。</summary>
    [Test]
    public void BranchKeysAndEventIdentityOwnershipRemainIndependent()
    {
        var cache = new UaConditionCache();
        var condition = Alarm("branches");
        condition.SetActive(true);
        condition.SetActive(false);
        condition.SetActive(true);
        cache.Apply(1, Marker(UaNodeIds.RefreshStartEventType));
        foreach (var value in _server.Conditions.RetainedEvents()) cache.Apply(1, Project(value));
        cache.Apply(1, Marker(UaNodeIds.RefreshEndEventType));
        Assert.That(cache.GetSnapshot(1, 17), Has.Length.EqualTo(2));
        Assert.That(cache.GetSnapshot(1, 17).Count(value => value.BranchId.IsNull), Is.EqualTo(1));
        var incoming = Project(condition.Current.Event);
        var before = condition.Current.EventId.ToArray();
        Assert.That(cache.Apply(1, incoming), Is.False);
        ((byte[])incoming.EventFields![UaConditionEventLayout.EventId].Value!)[0] ^= byte.MaxValue;
        Assert.That(cache.GetSnapshot(1, 17).Single(value => value.BranchId.IsNull).EventId.ToArray(), Is.EqualTo(before));
    }

    /// <summary>溢出或RefreshRequired发生在刷新中时，End不能提交不完整候选；后继完整刷新可以恢复可信资格。</summary>
    [TestCase(false, TestName = "ConditionCache_OverflowDuringRefresh")]
    [TestCase(true, TestName = "ConditionCache_RequiredDuringRefresh")]
    public void LossMarkersPreserveTheLastCompleteSnapshot(bool required)
    {
        var cache = new UaConditionCache();
        var old = Alarm("old").SetActive(true);
        var next = Alarm("next").SetActive(true);
        Refresh(cache, old.Event);
        cache.Apply(1, Marker(UaNodeIds.RefreshStartEventType));
        cache.Apply(1, Project(next.Event));
        cache.Apply(1, Marker(required ? UaNodeIds.RefreshRequiredEventType : UaNodeIds.EventQueueOverflowEventType));
        Assert.That(cache.Apply(1, Marker(UaNodeIds.RefreshEndEventType)), Is.False);
        Assert.That(cache.GetSnapshot(1, 17).Single().ConditionId, Is.EqualTo(old.Event.InstanceId));
        Assert.That(cache.RequiresRefresh(1, 17), Is.True);
        Refresh(cache, next.Event);
        Assert.That(cache.GetSnapshot(1, 17).Single().ConditionId, Is.EqualTo(next.Event.InstanceId));
        Assert.That(cache.RequiresRefresh(1, 17), Is.False);
    }

    /// <summary>连接中断显式取消候选，迟到End无资格清空原快照，重复Start同样不能覆盖在途批次。</summary>
    [Test]
    public void InterruptedAndDuplicateRefreshMarkersNeverEraseTheCommittedSnapshot()
    {
        var cache = new UaConditionCache();
        var value = Alarm("interrupted").SetActive(true);
        Refresh(cache, value.Event);
        cache.Apply(1, Marker(UaNodeIds.RefreshStartEventType));
        Assert.That(Assert.Throws<UaException>(() => cache.Apply(1, Marker(UaNodeIds.RefreshStartEventType)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadRefreshInProgress));
        cache.Invalidate(1);
        Assert.That(Assert.Throws<UaException>(() => cache.Apply(1, Marker(UaNodeIds.RefreshEndEventType)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(cache.GetSnapshot(1, 17).Single().EventId.ToArray(), Is.EqualTo(value.EventId.ToArray()));
        Assert.That(cache.RequiresRefresh(1, 17), Is.True);
        cache.Apply(1, Marker(UaNodeIds.RefreshStartEventType));
        cache.Apply(1, Marker(UaNodeIds.RefreshEndEventType));
        Assert.That(cache.GetSnapshot(1, 17), Is.Empty);
        Assert.That(cache.RequiresRefresh(1, 17), Is.False);
    }

    /// <summary>在途候选与可见状态共同占用真实预算，失败不淘汰旧条件，End和Forget均准确归还容量。</summary>
    [Test]
    public void CapacityCountsPendingSnapshotsAndRecoversAfterAbortAndForget()
    {
        var cache = new UaConditionCache(maximumEntries: 2, maximumTargets: 1);
        var old = Alarm("capacity-old").SetActive(true);
        var first = Alarm("capacity-first").SetActive(true);
        var second = Alarm("capacity-second").SetActive(true);
        Refresh(cache, old.Event);
        cache.Apply(1, Marker(UaNodeIds.RefreshStartEventType));
        cache.Apply(1, Project(first.Event));
        Assert.That(Assert.Throws<UaException>(() => cache.Apply(1, Project(second.Event)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        cache.Apply(1, Marker(UaNodeIds.RefreshEndEventType));
        Assert.That(cache.GetSnapshot(1, 17).Single().ConditionId, Is.EqualTo(old.Event.InstanceId));
        Assert.That(cache.Apply(1, Project(second.Event)), Is.True);
        Assert.That(cache.GetSnapshot(1, 17), Has.Length.EqualTo(2));
        Assert.That(Assert.Throws<UaException>(() => cache.Apply(2, Marker(UaNodeIds.RefreshStartEventType)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        cache.Forget(1, 17);
        Refresh(cache, first.Event, subscription: 2);
        Assert.That(cache.GetSnapshot(2, 17).Single().ConditionId, Is.EqualTo(first.Event.InstanceId));
    }

    /// <summary>完整清除事件只移除其分支，确认与恢复正常的实际服务器状态不能被缓存误保留。</summary>
    [Test]
    public async Task RetainFalseRemovesOnlyTheCompletedBranch()
    {
        var condition = Alarm("clear");
        var state = condition.SetActive(true);
        var cache = new UaConditionCache();
        Refresh(cache, state.Event);
        condition.SetActive(false);
        var response = await _server.AddressSpace.CallAsync(new CallMethodRequest
        {
            ObjectId = condition.NodeId,
            MethodId = UaNodeIds.AcknowledgeableConditionTypeAcknowledge,
            InputArguments = new[]
            { new UaVariant(UaBuiltInType.ByteString, state.EventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, default(UaLocalizedText)) }
        });
        Assert.That(response.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(condition.Current.Retain, Is.False);
        Assert.That(cache.Apply(1, Project(condition.Current.Event)), Is.True);
        Assert.That(cache.GetSnapshot(1, 17), Is.Empty);
    }

    /// <summary>错误列、标签或EventId均不能被解释为合法清除，拒绝后下一条正常事件仍能更新。</summary>
    [TestCase("count", TestName = "ConditionCache_MissingColumn")]
    [TestCase("retain", TestName = "ConditionCache_RetainArray")]
    [TestCase("optional", TestName = "ConditionCache_InvalidOptionalState")]
    [TestCase("empty", TestName = "ConditionCache_EmptyEventId")]
    [TestCase("identity", TestName = "ConditionCache_NullConditionIdentity")]
    [TestCase("scalar", TestName = "ConditionCache_InvalidScalarStorage")]
    public void InvalidNotificationsLeaveTheCommittedStateIntact(string defect)
    {
        var condition = Alarm("invalid");
        var before = condition.SetActive(true);
        var cache = new UaConditionCache();
        Refresh(cache, before.Event);
        var notification = Project(condition.SetActive(true, severity: 700).Event);
        var fields = notification.EventFields!;
        switch (defect)
        {
            case "count": notification.EventFields = fields.SkipLast(1).ToArray(); break;
            case "retain": fields[UaConditionEventLayout.Retain] = new UaVariant(UaBuiltInType.Boolean, new[] { false }, true); break;
            case "optional": fields[UaConditionEventLayout.Acked] = UaVariant.FromInt32(1); break;
            case "empty": fields[UaConditionEventLayout.EventId] = new UaVariant(UaBuiltInType.ByteString, Array.Empty<byte>()); break;
            case "identity": fields[UaConditionEventLayout.ConditionId] = new UaVariant(UaBuiltInType.NodeId, default(UaNodeId)); break;
            case "scalar": fields[UaConditionEventLayout.Retain] = new UaVariant(UaBuiltInType.Boolean, "invalid"); break;
        }
        Assert.That(Assert.Throws<UaException>(() => cache.Apply(1, notification))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(cache.GetSnapshot(1, 17).Single().EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(cache.Apply(1, Project(condition.Current.Event)), Is.True);
        Assert.That(cache.GetSnapshot(1, 17).Single().Severity, Is.EqualTo(700));
    }

    /// <summary>创建真实业务条件，默认确认策略使恢复正常后仍需确认。</summary>
    private UaCondition Alarm(string name) => _server.Conditions.Create(new UaConditionOptions { NodeId = new(name, 1), Name = name });
    /// <summary>固定布局实际从正式事件计划投影，不手工模拟成功字段数组。</summary>
    private EventFieldList Project(UaEvent value) => new() { ClientHandle = 17, EventFields = _plan.Select(value) };
    /// <summary>控制标记也经过相同选择计划，非条件字段应返回标准空Variant。</summary>
    private EventFieldList Marker(UaNodeId type) => Project(new UaEvent(type, UaNodeIds.Server, "refresh", DateTime.UtcNow, default, UaEvent.MinimumSeverity));
    /// <summary>完整批次在匹配的Start和End之间提交一条保留状态。</summary>
    private void Refresh(UaConditionCache cache, UaEvent value, uint subscription = 1)
    {
        cache.Apply(subscription, Marker(UaNodeIds.RefreshStartEventType));
        cache.Apply(subscription, Project(value));
        cache.Apply(subscription, Marker(UaNodeIds.RefreshEndEventType));
    }
}
