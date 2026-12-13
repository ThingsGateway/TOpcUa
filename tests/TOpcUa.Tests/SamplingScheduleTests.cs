using System;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过生产监控项与可推进时钟验证采样周期，读取次数与实际通知共同证明未补造历史样本。
/// </summary>
public sealed class SamplingScheduleTests
{
    /// <summary>每秒10^17个刻度可区分浮点比较会合并的相邻整数时刻。</summary>
    private const long FineTimestampFrequency = 100_000_000_000_000_000;
    /// <summary>每个用例独立推进采样时刻，避免调度线程和墙钟误差参与断言。</summary>
    private HandshakeClock _clock = null!;
    /// <summary>实际绑定节点的地址空间保持到整个用例结束。</summary>
    private UaAddressSpace _space = null!;
    /// <summary>被测项经正常构造和参数修订取得采样间隔。</summary>
    private UaMonitoredItemState _item = null!;
    /// <summary>宿主当前值只在实际读取时生成通知时标。</summary>
    private int _value;
    /// <summary>记录真实读取次数，长停顿不能循环补读。</summary>
    private int _reads;
    /// <summary>宿主在指定一次调用中失败，后继周期仍应恢复。</summary>
    private bool _failRead;

    /// <summary>经正常地址空间注册和监控项构造建立100毫秒采样周期。</summary>
    [SetUp]
    public void CreateState() => Create(100);

    /// <summary>迟到的不足一周期余量应保留，后继原定边界仍执行实际读取。</summary>
    [TestCase(1)]
    [TestCase(9)]
    [TestCase(99)]
    public void LateSamplePreservesNextBoundary(int lateness)
    {
        SampleAndTake(0, 1);
        var late = SampleAndTake(100 + lateness, 2);
        Assert.That(late.ServerTimestamp, Is.EqualTo(_clock.GetUtcNow().UtcDateTime));
        var next = SampleAndTake(100 - lateness, 3);
        Assert.That(next.Value!.Value.GetInt32(), Is.EqualTo(3));
        Assert.That(next.ServerTimestamp, Is.EqualTo(_clock.GetUtcNow().UtcDateTime));
        Assert.That(_reads, Is.EqualTo(3));
    }

    /// <summary>小于一毫秒的迟到也使用整数刻度保留余量，不能因浮点截断把下一边界推迟。</summary>
    [TestCase(1)]
    [TestCase(4)]
    [TestCase(9)]
    public void TickLatenessPreservesExactBoundary(int lateTicks)
    {
        SampleAndTake(0, 1);
        _clock.Advance(TimeSpan.FromTicks(100 * TimeSpan.TicksPerMillisecond + lateTicks));
        SampleAndTake(0, 2);
        _clock.Advance(TimeSpan.FromTicks(100 * TimeSpan.TicksPerMillisecond - lateTicks - 1));
        Assert.That(_item.Sample(_clock, _clock.GetTimestamp()), Is.False);
        Assert.That(_reads, Is.EqualTo(2));
        _clock.Advance(TimeSpan.FromTicks(1));
        SampleAndTake(0, 3);
        Assert.That(_reads, Is.EqualTo(3));
    }

    /// <summary>可配置时钟的相邻刻度不能因浮点比较相等而提前采样或在同一时刻重复读取。</summary>
    [Test]
    public void FineTimestampFrequencyKeepsAdjacentTicksDistinct()
    {
        var clock = new SamplingTimestampClock(FineTimestampFrequency);
        Create(100, timeProvider: clock);
        _value = 1;
        Assert.That(_item.Sample(clock, clock.GetTimestamp()), Is.True);
        _item.Take();
        clock.AdvanceTicks(FineTimestampFrequency / 10 - 1);
        _value = 2;
        Assert.That(_item.Sample(clock, clock.GetTimestamp()), Is.False);
        Assert.That(_reads, Is.EqualTo(1));
        clock.AdvanceTicks(1);
        Assert.That(_item.Sample(clock, clock.GetTimestamp()), Is.True);
        Assert.That(_item.Sample(clock, clock.GetTimestamp()), Is.False);
        Assert.That(_reads, Is.EqualTo(2));
    }

    /// <summary>周期长于单调刻度可表示跨度时保持未到期，不能因整数溢出反复读取。</summary>
    [Test]
    public void PeriodBeyondTimestampRangeRemainsPending()
    {
        var clock = new SamplingTimestampClock(long.MaxValue);
        Create(2000, timeProvider: clock);
        _value = 1;
        Assert.That(_item.Sample(clock, clock.GetTimestamp()), Is.True);
        _item.Take();
        clock.AdvanceTicks(long.MaxValue);
        Assert.That(_item.Sample(clock, clock.GetTimestamp()), Is.False);
        Assert.That(_item.Sample(clock, clock.GetTimestamp()), Is.False);
        Assert.That(_reads, Is.EqualTo(1));
    }

    /// <summary>跨过多个周期只采当前值一次，余量决定下个边界而非重放漏掉的样本。</summary>
    [Test]
    public void LongPauseReadsOnceAndPreservesRemainder()
    {
        SampleAndTake(0, 1);
        SampleAndTake(659, 2);
        Assert.That(_reads, Is.EqualTo(2));
        Assert.That(_item.Sample(_clock, _clock.GetTimestamp()), Is.False);
        Assert.That(_reads, Is.EqualTo(2));
        SampleAndTake(41, 3);
        Assert.That(_reads, Is.EqualTo(3));
    }

    /// <summary>值未变化也完成该周期读取，不能把下一次变化推迟到上次实际时刻之后。</summary>
    [Test]
    public void UnchangedLateValueStillAdvancesSchedule()
    {
        SampleAndTake(0, 1);
        _clock.Advance(TimeSpan.FromMilliseconds(109));
        Assert.That(_item.Sample(_clock, _clock.GetTimestamp()), Is.False);
        Assert.That(_reads, Is.EqualTo(2));
        SampleAndTake(91, 2);
        Assert.That(_reads, Is.EqualTo(3));
    }

    /// <summary>失败通知使用实际读取时标，恢复后的正常值仍在原定边界到达。</summary>
    [Test]
    public void FailedLateReadKeepsNextBoundary()
    {
        SampleAndTake(0, 1);
        _failRead = true;
        _clock.Advance(TimeSpan.FromMilliseconds(101));
        Assert.That(_item.Sample(_clock, _clock.GetTimestamp()), Is.True);
        var failure = _item.Take().Value;
        Assert.That(failure.StatusCode, Is.EqualTo(UaStatusCodes.BadCommunicationError));
        Assert.That(failure.ServerTimestamp, Is.EqualTo(_clock.GetUtcNow().UtcDateTime));
        _failRead = false;
        SampleAndTake(99, 2);
        Assert.That(_reads, Is.EqualTo(3));
    }

    /// <summary>节点声明的最小间隔继续约束采样，余量按修订后的有效周期计算。</summary>
    [Test]
    public void NodeMinimumIntervalRemainsEffective()
    {
        Create(100, 150);
        Assert.That(_item.SamplingInterval, Is.EqualTo(150));
        SampleAndTake(0, 1);
        _clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.That(_item.Sample(_clock, _clock.GetTimestamp()), Is.False);
        Assert.That(_reads, Is.EqualTo(1));
        SampleAndTake(59, 2);
        SampleAndTake(141, 3);
        Assert.That(_reads, Is.EqualTo(3));
    }

    /// <summary>禁用期间不读取，重新启用后的首次值建立新的周期起点。</summary>
    [Test]
    public void ReenabledItemStartsFromItsNewInitialSample()
    {
        SampleAndTake(0, 1);
        SampleAndTake(101, 2);
        _item.SetMode(MonitoringMode.Disabled);
        _clock.Advance(TimeSpan.FromMilliseconds(38));
        Assert.That(_item.Sample(_clock, _clock.GetTimestamp()), Is.False);
        Assert.That(_reads, Is.EqualTo(2));
        _item.SetMode(MonitoringMode.Reporting);
        SampleAndTake(0, 3);
        _clock.Advance(TimeSpan.FromMilliseconds(61));
        Assert.That(_item.Sample(_clock, _clock.GetTimestamp()), Is.False);
        SampleAndTake(39, 4);
        Assert.That(_reads, Is.EqualTo(4));
    }

    /// <summary>准备节点时允许正常构造读取，计数从监控项安装完毕开始。</summary>
    private void Create(double interval, double minimum = 0, TimeProvider? timeProvider = null)
    {
        _clock = new HandshakeClock();
        _space = new UaAddressSpace("urn:sampling-schedule-tests");
        _value = _reads = 0;
        _failRead = false;
        var node = new UaNode(new UaNodeId("sampled-number", 1), NodeClass.Variable,
            new UaQualifiedName(1, "SampledNumber"), default, UaNodeIds.Int32,
            new UaDataValue(UaVariant.FromInt32(0)), options: new UaNodeOptions
            {
                ValueReader = ReadValue,
                MinimumSamplingInterval = minimum
            });
        _space.AddNode(node);
        _item = new UaMonitoredItemState(1, node, _space, new MonitoredItemCreateRequest
        {
            ItemToMonitor = new ReadValueId { NodeId = node.NodeId, AttributeId = UaAttributeIds.Value },
            MonitoringMode = MonitoringMode.Reporting,
            RequestedParameters = new MonitoringParameters
            {
                ClientHandle = 1,
                SamplingInterval = interval,
                QueueSize = 8,
                DiscardOldest = true
            }
        }, TimestampsToReturn.Both, interval, new UaSubscriptionOptions(), timeProvider ?? _clock);
        _reads = 0;
    }

    /// <summary>真实宿主回调记录读取次数，失败也必须计入一次已到期采样。</summary>
    private UaDataValue ReadValue()
    {
        _reads++;
        if (_failRead) throw new UaException(UaStatusCodes.BadCommunicationError, "The sample source is unavailable.");
        return new UaDataValue(UaVariant.FromInt32(_value), SourceTimestamp: _clock.GetUtcNow().UtcDateTime);
    }

    /// <summary>按指定经过时长采样并消费独立通知，同时核对两个时标来自实际时刻。</summary>
    private UaDataValue SampleAndTake(int elapsedMilliseconds, int value)
    {
        _clock.Advance(TimeSpan.FromMilliseconds(elapsedMilliseconds));
        _value = value;
        Assert.That(_item.Sample(_clock, _clock.GetTimestamp()), Is.True);
        var actual = _item.Take().Value;
        Assert.That(actual.Value!.Value.GetInt32(), Is.EqualTo(value));
        Assert.That(actual.SourceTimestamp, Is.EqualTo(_clock.GetUtcNow().UtcDateTime));
        Assert.That(actual.ServerTimestamp, Is.EqualTo(_clock.GetUtcNow().UtcDateTime));
        return actual;
    }
}
