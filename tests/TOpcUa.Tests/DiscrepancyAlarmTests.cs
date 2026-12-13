using System;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>偏差告警按真实单调时间评估持续偏差，精确容差、目标变化和失败重试均不能串改计时基线。</summary>
public sealed class DiscrepancyAlarmTests
{
    /// <summary>连续偏差在期限之前、相等、之后分别核对，等于容差仍正常，恢复后必须重新计时。</summary>
    [Test]
    public async Task ContinuousMismatchUsesTheExactDeadlineAndRecoveryRestartsTiming()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = Create(server, TimeSpan.FromSeconds(10), 2);
        Assert.That(condition.EvaluateDiscrepancy(8, 10).Active, Is.False);
        Assert.That(condition.EvaluateDiscrepancy(12, 10).Active, Is.False);
        Assert.That(condition.EvaluateDiscrepancy(7, 10).Active, Is.False);
        clock.Advance(TimeSpan.FromSeconds(10).Subtract(TimeSpan.FromTicks(1)));
        Assert.That(condition.EvaluateDiscrepancy(7, 10).Active, Is.False);
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.That(condition.EvaluateDiscrepancy(7, 10).Active, Is.True);
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.That(condition.EvaluateDiscrepancy(7, 10).Active, Is.True);
        Assert.That(condition.EvaluateDiscrepancy(10, 10).Active, Is.False);
        Assert.That(condition.EvaluateDiscrepancy(13, 10).Active, Is.False);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.That(condition.EvaluateDiscrepancy(13, 10).Active, Is.True);
    }

    /// <summary>目标变化不能沿用上一命令已累计的等待时间；相同目标重复评估则继续原基线。</summary>
    [Test]
    public async Task ANewTargetRestartsTheDeadlineWithoutRequiringANormalSample()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = Create(server, TimeSpan.FromSeconds(10));
        condition.EvaluateDiscrepancy(0, 10);
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.That(condition.EvaluateDiscrepancy(0, 20).Active, Is.False);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(condition.EvaluateDiscrepancy(0, 20).Active, Is.False);
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.That(condition.EvaluateDiscrepancy(0, 20).Active, Is.True);
    }

    /// <summary>非有限输入和非法严重程度不得采纳新目标、正文或计时，合法后继沿用原连续偏差基线。</summary>
    [TestCase(0, TestName = "Discrepancy_InvalidActual")]
    [TestCase(1, TestName = "Discrepancy_InvalidTarget")]
    [TestCase(2, TestName = "Discrepancy_InvalidSeverity")]
    public async Task InvalidInputDoesNotReplaceTheExistingDeadline(int invalid)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = Create(server, TimeSpan.FromSeconds(10));
        var before = condition.EvaluateDiscrepancy(0, 10);
        clock.Advance(TimeSpan.FromSeconds(9));
        if (invalid == 2)
            Assert.That(Assert.Throws<UaException>(() => condition.EvaluateDiscrepancy(0, 20, new UaLocalizedText("invalid update"), 0))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadOutOfRange));
        else Assert.Throws<ArgumentOutOfRangeException>(() => condition.EvaluateDiscrepancy(invalid == 0 ? double.NaN : 0,
            invalid == 1 ? double.PositiveInfinity : 20, new UaLocalizedText("invalid update")));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(condition.EvaluateDiscrepancy(0, 10).Active, Is.True);
    }

    /// <summary>分支容量不足时原事件与活动状态不变，真实确认释放准入后相同连续偏差可立即完成。</summary>
    [Test]
    public async Task CapacityFailurePreservesStateAndAcknowledgementAllowsThePendingActivation()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock) { MaximumConditionBranches = 1 };
        var condition = Create(server, TimeSpan.FromSeconds(1));
        condition.EvaluateDiscrepancy(0, 10);
        clock.Advance(TimeSpan.FromSeconds(1));
        var first = condition.EvaluateDiscrepancy(0, 10);
        condition.EvaluateDiscrepancy(10, 10);
        var before = condition.EvaluateDiscrepancy(0, 10);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(Assert.Throws<UaException>(() => condition.EvaluateDiscrepancy(0, 10))!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(condition.Current.Active, Is.False);
        Assert.That((await AlarmTypeTestModel.Call(server, condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge,
            new UaVariant(UaBuiltInType.ByteString, first.EventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, default(UaLocalizedText)))).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(condition.EvaluateDiscrepancy(0, 10).Active, Is.True);
    }

    /// <summary>零等待首次偏差立即激活；目标身份和等待毫秒同时出现在真实模型和事件中。</summary>
    [Test]
    public async Task ZeroDelayActivatesImmediatelyAndPublishesTheConfiguredTarget()
    {
        await using var server = new UaServer();
        var condition = Create(server, TimeSpan.Zero, 0.5);
        var active = condition.EvaluateDiscrepancy(0, 1);
        Assert.That(active.Active, Is.True);
        Assert.That(AlarmTypeTestModel.Read(server, condition, "ExpectedTime").GetDouble(), Is.Zero);
        Assert.That(AlarmTypeTestModel.Read(server, condition, "Tolerance").GetDouble(), Is.EqualTo(0.5));
        Assert.That(AlarmTypeTestModel.EventValue(active, "TargetValueNode").Value, Is.EqualTo(UaNodeIds.ServerStatusState));
    }

    /// <summary>目标必须为实际变量，期限和容差必须有界；失败后同一身份仍可用于合法创建。</summary>
    [TestCase(0, TestName = "Discrepancy_NullTarget")]
    [TestCase(1, TestName = "Discrepancy_MissingTarget")]
    [TestCase(2, TestName = "Discrepancy_ObjectTarget")]
    [TestCase(3, TestName = "Discrepancy_NegativeTime")]
    [TestCase(4, TestName = "Discrepancy_ExcessiveTime")]
    [TestCase(5, TestName = "Discrepancy_NegativeTolerance")]
    [TestCase(6, TestName = "Discrepancy_NonfiniteTolerance")]
    public async Task InvalidConfigurationLeavesNoPartialCondition(int invalid)
    {
        await using var server = new UaServer();
        var metadata = new UaDiscrepancyAlarmOptions
        {
            TargetValueNode = invalid switch
            {
                0 => default,
                1 => new UaNodeId("absent", 1),
                2 => UaNodeIds.Server,
                _ => UaNodeIds.ServerStatusState
            },
            ExpectedTime = invalid switch { 3 => TimeSpan.FromTicks(-1), 4 => TimeSpan.FromDays(366), _ => TimeSpan.Zero },
            Tolerance = invalid switch { 5 => -1, 6 => double.NaN, _ => 1 }
        };
        var options = new UaConditionOptions
        {
            NodeId = new("discrepancy-invalid", 1),
            Name = "discrepancy-invalid",
            EventType = UaNodeIds.DiscrepancyAlarmType,
            DiscrepancyAlarm = metadata
        };
        if (invalid is 1 or 2) Assert.That(Assert.Throws<UaException>(() => server.Conditions.Create(options))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        else if (invalid == 0) Assert.Throws<ArgumentException>(() => server.Conditions.Create(options));
        else Assert.Throws<ArgumentOutOfRangeException>(() => server.Conditions.Create(options));
        Assert.That(server.AddressSpace.TryGetNode(options.NodeId, out _), Is.False);
        var valid = server.Conditions.Create(options with { DiscrepancyAlarm = new UaDiscrepancyAlarmOptions { TargetValueNode = UaNodeIds.ServerStatusState } });
        Assert.That(valid.EvaluateDiscrepancy(0, 1).Active, Is.True);
    }

    /// <summary>未配置和错误类型明确拒绝专用评估，不能把普通告警悄悄转换为偏差告警。</summary>
    [Test]
    public async Task EvaluationRequiresTheCorrectAlarmTypeAndMetadata()
    {
        await using var server = new UaServer();
        var options = new UaConditionOptions
        {
            NodeId = new("discrepancy-type", 1),
            Name = "discrepancy-type",
            DiscrepancyAlarm = new UaDiscrepancyAlarmOptions { TargetValueNode = UaNodeIds.ServerStatusState }
        };
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.Create(options))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        var condition = server.Conditions.Create(options with { DiscrepancyAlarm = null });
        Assert.That(Assert.Throws<UaException>(() => condition.EvaluateDiscrepancy(0, 1))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        var missing = server.Conditions.Create(options with
        {
            NodeId = new("discrepancy-unconfigured", 1),
            Name = "discrepancy-unconfigured",
            EventType = UaNodeIds.DiscrepancyAlarmType,
            DiscrepancyAlarm = null
        });
        Assert.That(Assert.Throws<UaException>(() => missing.EvaluateDiscrepancy(0, 1))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        Assert.That(missing.SetActive(true).Active, Is.True);
    }

    /// <summary>测试使用已存在的标准变量作为目标身份，实际值和目标值只由宿主评估入口提交。</summary>
    private static UaCondition Create(UaServer server, TimeSpan expected, double tolerance = 0)
        => server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("discrepancy-timed", 1),
            Name = "discrepancy-timed",
            EventType = UaNodeIds.DiscrepancyAlarmType,
            DiscrepancyAlarm = new UaDiscrepancyAlarmOptions { TargetValueNode = UaNodeIds.ServerStatusState, ExpectedTime = expected, Tolerance = tolerance }
        });
}
