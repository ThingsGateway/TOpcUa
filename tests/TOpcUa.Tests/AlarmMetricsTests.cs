using System;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>标准指标通过真实告警状态和可推进时钟核对，不能把滑动窗口工具或节点存在当作统计行为。</summary>
public sealed class AlarmMetricsTests
{
    /// <summary>直接引用变更后的首次激活必须计数，范围重建不能在新活动状态写入后吞掉真实边沿。</summary>
    [Test]
    public async Task DirectReferenceBeforeActivationKeepsTheFirstActivationCount()
    {
        await using var server = new UaServer();
        var parent = new UaNodeId("direct-metrics-parent", 1);
        var source = new UaNodeId("direct-metrics-source", 1);
        server.AddressSpace.AddNode(new UaNode(parent, NodeClass.Object, new(1, "Parent"), default,
            eventNotifier: EventNotifierType.SubscribeToEvents));
        server.AddressSpace.AddNode(new UaNode(source, NodeClass.Object, new(1, "Source"), default));
        var metrics = server.Conditions.CreateMetrics(new() { NodeId = new("direct-metrics", 1), Name = "Metrics", ParentId = parent });
        var alarm = server.Conditions.Create(new() { NodeId = new("direct-metrics-alarm", 1), Name = "Alarm", SourceNode = source });
        var version = server.AddressSpace.ModelVersion;
        server.AddressSpace.AddReference(parent, UaNodeIds.HasEventSource, source);
        Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(version));
        alarm.SetActive(true);
        Assert.That(metrics.Current.AlarmCount, Is.EqualTo(1));
        alarm.SetActive(true);
        Assert.That(metrics.Current.AlarmCount, Is.EqualTo(1));
    }

    /// <summary>已有活动来源加入局部范围后，宿主和协议读取都重建持续时间基线且不虚构激活次数。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task DirectReferenceRefreshesExistingActivityBeforeReading(bool nodeRead)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var parent = new UaNodeId("active-metrics-parent", 1);
        var source = new UaNodeId("active-metrics-source", 1);
        server.AddressSpace.AddNode(new UaNode(parent, NodeClass.Object, new(1, "Parent"), default,
            eventNotifier: EventNotifierType.SubscribeToEvents));
        server.AddressSpace.AddNode(new UaNode(source, NodeClass.Object, new(1, "Source"), default));
        var metrics = server.Conditions.CreateMetrics(new() { NodeId = new("active-metrics", 1), Name = "Metrics", ParentId = parent });
        var alarm = server.Conditions.Create(new() { NodeId = new("active-metrics-alarm", 1), Name = "Alarm", SourceNode = source });
        alarm.SetActive(true);
        server.AddressSpace.AddReference(parent, UaNodeIds.HasEventSource, source);
        var fieldId = AlarmTypeTestModel.Resolve(server, metrics.NodeId, "MaximumActiveState");
        Assert.That(server.AddressSpace.TryGetNode(fieldId, out var field), Is.True);
        if (nodeRead) _ = field!.Read(UaAttributeIds.Value);
        else _ = metrics.Current;
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.That(metrics.Current.MaximumActiveState, Is.EqualTo(TimeSpan.FromSeconds(3)));
        Assert.That(field!.Read(UaAttributeIds.Value).Value!.Value.GetDouble(), Is.EqualTo(3000));
        Assert.That(metrics.Current.AlarmCount, Is.Zero);
        alarm.SetActive(false);
        alarm.SetActive(true);
        Assert.That(metrics.Current.AlarmCount, Is.EqualTo(1));
    }

    /// <summary>每Rate分钟发布完整周期数量，普通重复报告不重计，重新告警只推进其峰值；空周期参与平均。</summary>
    [Test]
    public async Task CompletedMinuteWindowsTrackCountsPeaksAndEmptyPeriods()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var metrics = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("minute-metrics", 1), Name = "minute-metrics", Rate = 2 });
        var alarm = Alarm(server);
        alarm.SetActive(true);
        alarm.SetActive(true, new UaLocalizedText("same activation"));
        alarm.ProcessReAlarm();
        alarm.ProcessReAlarm();
        alarm.SetActive(false);
        alarm.SetActive(true);
        Assert.That(metrics.Current.AlarmCount, Is.EqualTo(2));
        Assert.That(metrics.Current.MaximumReAlarmCount, Is.EqualTo(2));
        clock.Advance(TimeSpan.FromMinutes(2).Subtract(TimeSpan.FromTicks(1)));
        Assert.That(metrics.Current.CurrentAlarmRate, Is.Zero);
        Assert.That(metrics.Current.MaximumAlarmRate, Is.Zero);
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.That(metrics.Current.CurrentAlarmRate, Is.EqualTo(2));
        Assert.That(metrics.Current.MaximumAlarmRate, Is.EqualTo(2));
        Assert.That(metrics.Current.AverageAlarmRate, Is.EqualTo(2));
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.That(metrics.Current.CurrentAlarmRate, Is.EqualTo(2));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.That(metrics.Current.CurrentAlarmRate, Is.Zero);
        Assert.That(metrics.Current.AverageAlarmRate, Is.EqualTo(1));
        alarm.SetActive(false);
        alarm.SetActive(true);
        Assert.That(metrics.Current.AlarmCount, Is.EqualTo(3));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.That(metrics.Current.CurrentAlarmRate, Is.EqualTo(1));
        Assert.That(metrics.Current.MaximumAlarmRate, Is.EqualTo(2));
        Assert.That(metrics.Current.AverageAlarmRate, Is.EqualTo(1));
    }

    /// <summary>当前持续状态按单调时间投影，完成后峰值保留；确认旧分支不结束新分支的未确认计时。</summary>
    [Test]
    public async Task DurationsIncludeOngoingStatesAndHistoricalAcknowledgementUsesItsOwnStart()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var metrics = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("duration-metrics", 1), Name = "duration-metrics" });
        var alarm = Alarm(server);
        var first = alarm.SetActive(true);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.That(metrics.Current.MaximumActiveState, Is.EqualTo(TimeSpan.FromSeconds(10)));
        Assert.That(metrics.Current.MaximumUnAck, Is.EqualTo(TimeSpan.FromSeconds(10)));
        alarm.SetActive(false);
        clock.Advance(TimeSpan.FromSeconds(5));
        alarm.SetActive(true);
        Assert.That(metrics.Current.MaximumActiveState, Is.EqualTo(TimeSpan.FromSeconds(10)));
        Assert.That(metrics.Current.MaximumUnAck, Is.EqualTo(TimeSpan.FromSeconds(15)));
        Assert.That((await AlarmTypeTestModel.Call(server, alarm, UaNodeIds.AcknowledgeableConditionTypeAcknowledge,
            new UaVariant(UaBuiltInType.ByteString, first.EventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, default(UaLocalizedText)))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromSeconds(16));
        Assert.That(metrics.Current.MaximumActiveState, Is.EqualTo(TimeSpan.FromSeconds(16)));
        Assert.That(metrics.Current.MaximumUnAck, Is.EqualTo(TimeSpan.FromSeconds(16)));
    }

    /// <summary>同一刻度开始的多个状态共享起点而分别退出，移除一个告警不能提前清空另一个状态的持续时间。</summary>
    [Test]
    public async Task EqualStartTimesRetainTheRemainingActiveAndUnacknowledgedAlarm()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var metrics = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("equal-starts", 1), Name = "equal-starts" });
        var first = Alarm(server, "first");
        var second = Alarm(server, "second");
        first.SetActive(true);
        second.SetActive(true);
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.That(server.Conditions.Remove(first.NodeId), Is.True);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.That(metrics.Current.MaximumActiveState, Is.EqualTo(TimeSpan.FromSeconds(7)));
        Assert.That(metrics.Current.MaximumUnAck, Is.EqualTo(TimeSpan.FromSeconds(7)));
        Assert.That(metrics.Current.AlarmCount, Is.EqualTo(2));
    }

    /// <summary>复位遍历期间时间继续推进，移除早期分支后其余分支仍从同一批次基线计时且不重计激活。</summary>
    [Test]
    public async Task ResetUsesOneTimeBaselineForAllActiveBranches()
    {
        var clock = new AlarmSeedClock();
        await using var server = new UaServer(timeProvider: clock);
        var metrics = server.Conditions.CreateMetrics(new() { NodeId = new("seed-clock", 1), Name = "seed-clock" });
        var first = Alarm(server, "seed-first");
        var last = Alarm(server, "seed-last");
        first.SetActive(true);
        last.SetActive(true);
        var eventId = last.Current.EventId.ToArray();
        clock.ReadStep = TimeSpan.FromMilliseconds(1);
        metrics.Reset();
        clock.ReadStep = TimeSpan.Zero;
        var baseline = metrics.Current;
        Assert.That(baseline.AlarmCount, Is.Zero);
        Assert.That(last.Current.EventId.ToArray(), Is.EqualTo(eventId));
        Assert.That(server.Conditions.Remove(first.NodeId), Is.True);
        var elapsed = TimeSpan.FromSeconds(2);
        clock.Advance(elapsed);
        var remaining = metrics.Current;
        Assert.That(remaining.MaximumActiveState, Is.EqualTo(baseline.MaximumActiveState + elapsed));
        Assert.That(remaining.MaximumUnAck, Is.EqualTo(baseline.MaximumUnAck + elapsed));
        Assert.That(remaining.AlarmCount, Is.Zero);
        last.SetActive(false);
        last.SetActive(true);
        Assert.That(metrics.Current.AlarmCount, Is.EqualTo(1));
    }

    /// <summary>复位清除所有指标但不改变真实告警；已有活动和历史未确认从复位时刻重新计时，不重计激活。</summary>
    [Test]
    public async Task ResetRebasesExistingStatesWithoutCountingOrAcknowledgingThem()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var metrics = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("reset-metrics", 1), Name = "reset-metrics" });
        var alarm = Alarm(server);
        alarm.SetActive(true);
        alarm.ProcessReAlarm();
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.That(metrics.Current.CurrentAlarmRate, Is.EqualTo(1));
        var original = alarm.Current;
        metrics.Reset();
        var reset = metrics.Current;
        Assert.That(reset.AlarmCount, Is.Zero);
        Assert.That(reset.CurrentAlarmRate + reset.MaximumAlarmRate + reset.AverageAlarmRate + reset.MaximumReAlarmCount, Is.Zero);
        Assert.That(reset.MaximumActiveState + reset.MaximumUnAck, Is.EqualTo(TimeSpan.Zero));
        Assert.That(reset.StartTime, Is.EqualTo(clock.GetUtcNow().UtcDateTime));
        Assert.That(alarm.Current.EventId.ToArray(), Is.EqualTo(original.EventId.ToArray()));
        Assert.That(alarm.Current.Active && !alarm.Current.Acked, Is.True);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.That(metrics.Current.MaximumActiveState, Is.EqualTo(TimeSpan.FromSeconds(2)));
        Assert.That(metrics.Current.MaximumUnAck, Is.EqualTo(TimeSpan.FromSeconds(2)));
        alarm.SetActive(false);
        alarm.SetActive(true);
        Assert.That(metrics.Current.AlarmCount, Is.EqualTo(1));
    }

    /// <summary>初始化不把已经发生的活动补记为新告警；宿主标记的干扰告警只从区间速率排除。</summary>
    [Test]
    public async Task ExistingStatesAreBaselinedAndNuisanceAlarmsRemainInTotalCounts()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var normal = Alarm(server);
        normal.SetActive(true);
        clock.Advance(TimeSpan.FromSeconds(10));
        var metrics = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("nuisance-metrics", 1), Name = "nuisance-metrics" });
        Assert.That(metrics.Current.AlarmCount, Is.Zero);
        Assert.That(metrics.Current.MaximumActiveState, Is.EqualTo(TimeSpan.Zero));
        var nuisance = server.Conditions.Create(new UaConditionOptions { NodeId = new("nuisance", 1), Name = "nuisance", ExcludeFromAlarmRate = true });
        nuisance.SetActive(true);
        normal.SetActive(false);
        normal.SetActive(true);
        Assert.That(metrics.Current.AlarmCount, Is.EqualTo(2));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.That(metrics.Current.CurrentAlarmRate, Is.EqualTo(1));
        Assert.That(metrics.Current.AverageAlarmRate, Is.EqualTo(1));
    }

    /// <summary>局部指标沿真实通知图去重且随引用修改失效；Server指标覆盖全部来源，路由切换不伪造一次激活。</summary>
    [Test]
    public async Task NotifierScopeTracksRealGraphChangesWithoutDoubleCounting()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var area = new UaNodeId("area", 1);
        var source = new UaNodeId("source", 1);
        server.AddressSpace.AddNode(new UaNode(area, NodeClass.Object, new UaQualifiedName(1, "area"), default,
            typeDefinition: UaNodeIds.BaseObjectType, eventNotifier: EventNotifierType.SubscribeToEvents));
        server.AddressSpace.AddNode(new UaNode(source, NodeClass.Object, new UaQualifiedName(1, "source"), default, typeDefinition: UaNodeIds.BaseObjectType));
        var all = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("all-metrics", 1), Name = "all-metrics" });
        var local = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("local-metrics", 1), Name = "local-metrics", ParentId = area });
        var inside = server.Conditions.Create(new UaConditionOptions { NodeId = new("inside", 1), Name = "inside", SourceNode = source });
        inside.SetActive(true);
        Assert.That(all.Current.AlarmCount, Is.EqualTo(1));
        Assert.That(local.Current.AlarmCount, Is.Zero);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] { new UaModelReference(area, UaNodeIds.HasNotifier, source),
            new UaModelReference(area, UaNodeIds.HasEventSource, source), new UaModelReference(source, UaNodeIds.HasEventSource, area) }));
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.That(local.Current.MaximumActiveState, Is.EqualTo(TimeSpan.FromSeconds(3)));
        Assert.That(local.Current.AlarmCount, Is.Zero);
        inside.SetActive(false);
        inside.SetActive(true);
        Assert.That(local.Current.AlarmCount, Is.EqualTo(1));
        Assert.That(all.Current.AlarmCount, Is.EqualTo(2));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences: new[] { new UaModelReference(area, UaNodeIds.HasNotifier, source),
            new UaModelReference(area, UaNodeIds.HasEventSource, source) }));
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.That(local.Current.MaximumActiveState, Is.EqualTo(TimeSpan.FromSeconds(3)));
        inside.SetActive(false);
        inside.SetActive(true);
        Assert.That(local.Current.AlarmCount, Is.EqualTo(1));
        Assert.That(all.Current.AlarmCount, Is.EqualTo(3));
    }

    /// <summary>数量预算在卸载、外部删除和同编号替换后准确回收，旧包装器不能复位替代对象。</summary>
    [Test]
    public async Task RemovalAndReplacementReleaseCapacityWithoutRevivingOldHandles()
    {
        await using var server = new UaServer { MaximumAlarmMetrics = 1 };
        var options = new UaAlarmMetricsOptions { NodeId = new("owned-metrics", 1), Name = "owned-metrics" };
        var first = server.Conditions.CreateMetrics(options);
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.CreateMetrics(options with { NodeId = new("extra", 1) }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        first.Remove();
        var second = server.Conditions.CreateMetrics(options);
        Assert.That(Assert.Throws<UaException>(() => first.Reset())!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(Assert.Throws<UaException>(() => first.Remove())!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        server.AddressSpace.RemoveOwnedNodes(second.ModelNodes);
        var third = server.Conditions.CreateMetrics(options);
        Assert.That(Assert.Throws<UaException>(() => second.Reset())!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        var alarm = Alarm(server);
        alarm.SetActive(true);
        Assert.That(third.Current.AlarmCount, Is.EqualTo(1));
        Assert.That(alarm.Current.Active, Is.True);
    }

    /// <summary>非法身份、周期或父对象不安装半个指标；零预算禁用和负预算拒绝均有正常后继对照。</summary>
    [TestCase(0, TestName = "AlarmMetrics_ZeroRate")]
    [TestCase(1, TestName = "AlarmMetrics_StandardIdentity")]
    [TestCase(2, TestName = "AlarmMetrics_EmptyName")]
    [TestCase(3, TestName = "AlarmMetrics_MissingParent")]
    [TestCase(4, TestName = "AlarmMetrics_VariableParent")]
    public async Task InvalidConfigurationDoesNotLeavePartialNodes(int invalid)
    {
        await using var server = new UaServer();
        var options = new UaAlarmMetricsOptions
        {
            NodeId = invalid == 1 ? UaNodeIds.AlarmMetricsType : new UaNodeId("invalid-metrics", 1),
            Name = invalid == 2 ? " " : "invalid-metrics",
            Rate = invalid == 0 ? (ushort)0 : (ushort)1,
            ParentId = invalid switch { 3 => new UaNodeId("absent", 1), 4 => UaNodeIds.ServerStatusState, _ => UaNodeIds.Server }
        };
        if (invalid is 3 or 4) Assert.That(Assert.Throws<UaException>(() => server.Conditions.CreateMetrics(options))!.StatusCode, Is.EqualTo(UaStatusCodes.BadParentNodeIdInvalid));
        else if (invalid == 0) Assert.Throws<ArgumentOutOfRangeException>(() => server.Conditions.CreateMetrics(options));
        else Assert.Throws<ArgumentException>(() => server.Conditions.CreateMetrics(options));
        if (invalid != 1) Assert.That(server.AddressSpace.TryGetNode(options.NodeId, out _), Is.False);
        var valid = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("valid-metrics", 1), Name = "valid-metrics", Rate = ushort.MaxValue });
        Assert.That(valid.Current.Rate, Is.EqualTo(ushort.MaxValue));
        Alarm(server).SetActive(true);
        Assert.That(valid.Current.AlarmCount, Is.EqualTo(1));
    }

    /// <summary>目录关闭后指标不能复位或继续报告，显式禁用安装预算不影响普通告警采纳。</summary>
    [Test]
    public async Task DisabledCapacityAndStoppedManagersRejectNewMetricOperations()
    {
        await using (var disabled = new UaServer { MaximumAlarmMetrics = 0 })
        {
            Assert.That(Assert.Throws<UaException>(() => disabled.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("disabled-metrics", 1), Name = "disabled-metrics" }))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
            Assert.That(Alarm(disabled).SetActive(true).Active, Is.True);
        }
        await using var server = new UaServer();
        var metrics = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("stopped-metrics", 1), Name = "stopped-metrics" });
        await server.DisposeAsync();
        Assert.That(Assert.Throws<UaException>(() => metrics.Reset())!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
    }

    /// <summary>系统校时只能改变后续UTC观测时间，已接纳周期、持续时间和统计起点均不能跳变。</summary>
    [Test]
    public async Task WallClockCorrectionsCannotAdvanceOrReverseMetricWindowsAndDurations()
    {
        var clock = new AlarmRateClock();
        await using var server = new UaServer(timeProvider: clock);
        var metrics = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("wall-clock", 1), Name = "wall-clock" });
        Alarm(server).SetActive(true);
        var start = metrics.Current.StartTime;
        clock.Advance(TimeSpan.FromSeconds(30));
        clock.AdjustWallClock(TimeSpan.FromDays(2));
        Assert.That(metrics.Current.CurrentAlarmRate, Is.Zero);
        Assert.That(metrics.Current.MaximumActiveState, Is.EqualTo(TimeSpan.FromSeconds(30)));
        clock.AdjustWallClock(TimeSpan.FromDays(-4));
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.That(metrics.Current.CurrentAlarmRate, Is.EqualTo(1));
        Assert.That(metrics.Current.MaximumUnAck, Is.EqualTo(TimeSpan.FromMinutes(1)));
        Assert.That(metrics.Current.StartTime, Is.EqualTo(start));
        metrics.Reset();
        Assert.That(metrics.Current.StartTime, Is.EqualTo(clock.GetUtcNow().UtcDateTime));
        Assert.That(metrics.Current.MaximumActiveState, Is.EqualTo(TimeSpan.Zero));
    }

    /// <summary>禁用期间的状态不进指标，重新启用只建立基线，不把同一活动重复计数；非告警条件始终不参与。</summary>
    [Test]
    public async Task DisabledIntervalsAndNonAlarmConditionsCannotCreateFalseActivations()
    {
        var clock = new AlarmRateClock();
        await using var server = new UaServer(timeProvider: clock);
        var metrics = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("enabled-metrics", 1), Name = "enabled-metrics" });
        var plain = server.Conditions.Create(new UaConditionOptions { NodeId = new("plain-condition", 1), Name = "plain-condition", EventType = UaNodeIds.AcknowledgeableConditionType });
        plain.SetRetained(true);
        var alarm = Alarm(server);
        alarm.SetActive(true);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.That((await AlarmTypeTestModel.Call(server, alarm, UaNodeIds.ConditionTypeDisable)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.That(metrics.Current.MaximumActiveState, Is.EqualTo(TimeSpan.FromSeconds(5)));
        Assert.That((await AlarmTypeTestModel.Call(server, alarm, UaNodeIds.ConditionTypeEnable)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(metrics.Current.AlarmCount, Is.EqualTo(1));
        clock.Advance(TimeSpan.FromSeconds(8));
        Assert.That(metrics.Current.MaximumActiveState, Is.EqualTo(TimeSpan.FromSeconds(8)));
        alarm.SetActive(false);
        alarm.SetActive(true);
        Assert.That(metrics.Current.AlarmCount, Is.EqualTo(2));
        clock.Advance(TimeSpan.FromSeconds(27));
        Assert.That(metrics.Current.CurrentAlarmRate, Is.EqualTo(2));
    }

    /// <summary>父对象通知能力写入后立即结束原范围计时，恢复只重建基线；替代父对象不能接管旧指标且容量须归还。</summary>
    [Test]
    public async Task ParentNotifierChangesAndReplacementInvalidateTheOriginalScope()
    {
        var clock = new AlarmRateClock();
        await using var server = new UaServer(timeProvider: clock) { MaximumAlarmMetrics = 1 };
        var parent = new UaNodeId("metric-parent", 1);
        server.AddressSpace.AddNode(new UaNode(parent, NodeClass.Object, new UaQualifiedName(1, "metric-parent"), default,
            eventNotifier: EventNotifierType.SubscribeToEvents, options: new UaNodeOptions
            { WriteMask = (uint)AttributeWriteMask.EventNotifier, UserWriteMask = (uint)AttributeWriteMask.EventNotifier }));
        var metrics = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("parent-metrics", 1), Name = "parent-metrics", ParentId = parent });
        var alarm = server.Conditions.Create(new UaConditionOptions { NodeId = new("parent-alarm", 1), Name = "parent-alarm", SourceNode = parent });
        alarm.SetActive(true);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.That(server.AddressSpace.WriteAttribute(new WriteValue
        {
            NodeId = parent,
            AttributeId = UaAttributeIds.EventNotifier,
            Value = new UaDataValue(UaVariant.FromByte(0))
        }, clock.GetUtcNow().UtcDateTime, null), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Assert.Throws<UaException>(() => _ = metrics.Current)!.StatusCode, Is.EqualTo(UaStatusCodes.BadNotSupported));
        var countId = AlarmTypeTestModel.Resolve(server, metrics.NodeId, "AlarmCount");
        server.AddressSpace.TryGetNode(countId, out var count);
        Assert.That(count!.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNotSupported));
        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.That(server.AddressSpace.WriteAttribute(new WriteValue
        {
            NodeId = parent,
            AttributeId = UaAttributeIds.EventNotifier,
            Value = new UaDataValue(UaVariant.FromByte((byte)EventNotifierType.SubscribeToEvents))
        }, clock.GetUtcNow().UtcDateTime, null), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(metrics.Current.MaximumActiveState, Is.EqualTo(TimeSpan.FromSeconds(4)));
        Assert.That(metrics.Current.AlarmCount, Is.EqualTo(1));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { new UaNode(parent, NodeClass.Object, new UaQualifiedName(1, "replacement"), default,
            eventNotifier: EventNotifierType.SubscribeToEvents) }, removedNodes: new[] { parent }));
        Assert.That(count.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(Assert.Throws<UaException>(() => metrics.Reset())!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        var replacement = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("replacement-metrics", 1), Name = "replacement-metrics", ParentId = parent });
        Assert.That(replacement.Current.AlarmCount, Is.Zero);
        alarm.SetActive(false);
        alarm.SetActive(true);
        Assert.That(replacement.Current.AlarmCount, Is.EqualTo(1));
    }

    /// <summary>并发模型提交、条件安装回调及告警写入必须遵守同一锁序；最终真实激活数不能因种子采样丢失或重复。</summary>
    [Test]
    public async Task ConcurrentModelTransactionsAndConditionMutationsKeepExactCounts()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var metrics = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions { NodeId = new("concurrent-metrics", 1), Name = "concurrent-metrics" });
        var alarm = Alarm(server);
        using var ready = new Barrier(2);
        var models = Task.Run(() =>
        {
            ready.SignalAndWait(timeout.Token);
            for (var index = 0; index < 16; index++)
            {
                var node = new UaNode(new UaNodeId("parallel-node-" + index, 1), NodeClass.Object, new UaQualifiedName(1, "parallel-node"), default);
                server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { node }), timeout.Token);
                server.AddressSpace.RemoveOwnedNodes(new[] { node });
            }
        }, timeout.Token);
        var changes = Task.Run(() =>
        {
            ready.SignalAndWait(timeout.Token);
            for (var index = 0; index < 16; index++) { alarm.SetActive(true); alarm.SetActive(false); }
        }, timeout.Token);
        await Task.WhenAll(models, changes).WaitAsync(timeout.Token);
        Assert.That(metrics.Current.AlarmCount, Is.EqualTo(16));
        Assert.That(alarm.Current.Active, Is.False);
        metrics.Reset();
        Assert.That(metrics.Current.AlarmCount, Is.Zero);
        alarm.SetActive(true);
        Assert.That(metrics.Current.AlarmCount, Is.EqualTo(1));
    }

    /// <summary>测试条件使用真实标准离散类型，每次创建拥有独立身份及完整模型。</summary>
    private static UaCondition Alarm(UaServer server, string name = "metric-alarm")
        => server.Conditions.Create(new UaConditionOptions { NodeId = new(name, 1), Name = name });
}
