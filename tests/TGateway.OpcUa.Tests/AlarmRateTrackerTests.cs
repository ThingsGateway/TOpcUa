using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>告警滑动窗口的数量、精确期限、乱序输入、峰值和容量通过可推进时钟独立核对。</summary>
public sealed class AlarmRateTrackerTests
{
    /// <summary>窗口起点包含该激活，超过一个刻度才淘汰；峰值不随空窗口下降且Reset同时清零。</summary>
    [Test]
    public void WindowCountsActivationsAtTheExactBoundaryAndKeepsTheHistoricalPeak()
    {
        var clock = new HandshakeClock();
        var tracker = new UaAlarmRateTracker(TimeSpan.FromSeconds(10), clock);
        Assert.That(tracker.CurrentAlarmRate, Is.Zero);
        tracker.RecordActivation();
        clock.Advance(TimeSpan.FromSeconds(5));
        tracker.RecordActivation();
        tracker.RecordActivation();
        Assert.That(tracker.CurrentAlarmRate, Is.EqualTo(3));
        Assert.That(tracker.MaximumAlarmRate, Is.EqualTo(3));
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.That(tracker.CurrentAlarmRate, Is.EqualTo(3));
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.That(tracker.CurrentAlarmRate, Is.EqualTo(2));
        Assert.That(tracker.GetActivationsInWindow(), Has.Count.EqualTo(2));
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.That(tracker.CurrentAlarmRate, Is.Zero);
        Assert.That(tracker.MaximumAlarmRate, Is.EqualTo(3));
        tracker.Reset();
        Assert.That(tracker.MaximumAlarmRate, Is.Zero);
        tracker.RecordActivation();
        Assert.That(tracker.CurrentAlarmRate, Is.EqualTo(1));
        Assert.That(tracker.MaximumAlarmRate, Is.EqualTo(1));
    }

    /// <summary>显式乱序、过期和未来时刻不破坏淘汰顺序，返回列表为独占副本且同一时刻多次激活分别计数。</summary>
    [Test]
    public void OutOfOrderExplicitTimesKeepSortedOwnershipAndDoNotRetainExpiredActivations()
    {
        var clock = new HandshakeClock();
        var tracker = new UaAlarmRateTracker(TimeSpan.FromSeconds(10), clock);
        var now = clock.GetUtcNow().UtcDateTime;
        tracker.RecordActivation(now.AddSeconds(-1));
        tracker.RecordActivation(now.AddSeconds(-9));
        tracker.RecordActivation(now.AddSeconds(-11));
        tracker.RecordActivation(now.AddSeconds(1));
        tracker.RecordActivation(now.AddSeconds(-9));
        Assert.That(tracker.CurrentAlarmRate, Is.EqualTo(4));
        Assert.That(tracker.MaximumAlarmRate, Is.EqualTo(4));
        var copy = (DateTime[])tracker.GetActivationsInWindow();
        Assert.That(copy, Is.EqualTo(new[] { now.AddSeconds(-9), now.AddSeconds(-9), now.AddSeconds(-1), now.AddSeconds(1) }));
        copy[0] = DateTime.MinValue;
        Assert.That(tracker.GetActivationsInWindow()[0], Is.EqualTo(now.AddSeconds(-9)));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.That(tracker.GetActivationsInWindow(), Is.EqualTo(new[] { now.AddSeconds(-1), now.AddSeconds(1) }));
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.That(tracker.GetActivationsInWindow(), Is.EqualTo(new[] { now.AddSeconds(1) }));
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.That(tracker.CurrentAlarmRate, Is.Zero);
    }

    /// <summary>精确容量内全部激活保留，超额拒绝不降低峰值或丢弃正文，过期释放与Reset都允许继续采集。</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(3)]
    public void CapacityFailurePreservesTheWindowAndReleasesSpaceAfterExpiry(int capacity)
    {
        var clock = new HandshakeClock();
        var tracker = new UaAlarmRateTracker(TimeSpan.FromSeconds(1), clock, capacity);
        for (var index = 0; index < capacity; index++) tracker.RecordActivation();
        var before = tracker.GetActivationsInWindow().ToArray();
        Assert.That(Assert.Throws<UaException>(() => tracker.RecordActivation())!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(tracker.CurrentAlarmRate, Is.EqualTo(capacity));
        Assert.That(tracker.MaximumAlarmRate, Is.EqualTo(capacity));
        Assert.That(tracker.GetActivationsInWindow(), Is.EqualTo(before));
        clock.Advance(TimeSpan.FromSeconds(1) + TimeSpan.FromTicks(1));
        Assert.That(tracker.CurrentAlarmRate, Is.Zero);
        if (capacity > 0)
        {
            tracker.RecordActivation();
            tracker.Reset();
            tracker.RecordActivation();
            Assert.That(tracker.CurrentAlarmRate, Is.EqualTo(1));
            Assert.That(tracker.MaximumAlarmRate, Is.EqualTo(1));
        }
    }

    /// <summary>未过半的过期前缀在实际容量边界复用，压缩不能错移仍有效的中间记录。</summary>
    [Test]
    public void PartiallyExpiredPrefixesAreReusedAtCapacityWithoutLosingInteriorTimes()
    {
        var clock = new HandshakeClock();
        var tracker = new UaAlarmRateTracker(TimeSpan.FromSeconds(10), clock, 4);
        var start = clock.GetUtcNow().UtcDateTime;
        tracker.RecordActivation();
        clock.Advance(TimeSpan.FromSeconds(5));
        tracker.RecordActivation();
        tracker.RecordActivation();
        tracker.RecordActivation();
        clock.Advance(TimeSpan.FromSeconds(5) + TimeSpan.FromTicks(1));
        tracker.RecordActivation();
        Assert.That(tracker.CurrentAlarmRate, Is.EqualTo(4));
        Assert.That(tracker.GetActivationsInWindow(), Is.EqualTo(new[] { start.AddSeconds(5), start.AddSeconds(5), start.AddSeconds(5), clock.GetUtcNow().UtcDateTime }));
        Assert.That(tracker.MaximumAlarmRate, Is.EqualTo(4));
    }

    /// <summary>多线程记录不会丢失激活或峰值，窗口查询与记录共用同一完整临界区。</summary>
    [Test]
    public void ConcurrentRecordingPreservesEveryActivationAndTheExactPeak()
    {
        var clock = new HandshakeClock();
        var tracker = new UaAlarmRateTracker(TimeSpan.FromMinutes(1), clock, 1024);
        Parallel.For(0, 1024, _ => tracker.RecordActivation());
        Assert.That(tracker.CurrentAlarmRate, Is.EqualTo(1024));
        Assert.That(tracker.MaximumAlarmRate, Is.EqualTo(1024));
        Assert.That(tracker.GetActivationsInWindow().All(time => time == clock.GetUtcNow().UtcDateTime), Is.True);
    }

    /// <summary>非法窗口和负容量不能建立不明确的计数合同，合法零容量由实际写入明确拒绝。</summary>
    [Test]
    public void InvalidWindowAndNegativeCapacityAreRejectedBeforeRecording()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new UaAlarmRateTracker(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UaAlarmRateTracker(TimeSpan.FromTicks(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UaAlarmRateTracker(maximumActivations: -1));
    }

    /// <summary>系统墙钟向前或向后校正都不改变既有记录的单调期限，显式记录在接纳时转换而后保持独立。</summary>
    [TestCase(-3600)]
    [TestCase(3600)]
    public void WallClockCorrectionsCannotMovePreviouslyAcceptedActivationDeadlines(int offsetSeconds)
    {
        var clock = new AlarmRateClock();
        var tracker = new UaAlarmRateTracker(TimeSpan.FromSeconds(10), clock);
        tracker.RecordActivation();
        tracker.RecordActivation(clock.GetUtcNow().UtcDateTime);
        clock.Advance(TimeSpan.FromSeconds(5));
        clock.AdjustWallClock(TimeSpan.FromSeconds(offsetSeconds));
        Assert.That(tracker.CurrentAlarmRate, Is.EqualTo(2));
        tracker.RecordActivation(clock.GetUtcNow().UtcDateTime);
        clock.Advance(TimeSpan.FromSeconds(5) + TimeSpan.FromTicks(1));
        Assert.That(tracker.CurrentAlarmRate, Is.EqualTo(1));
        Assert.That(tracker.GetActivationsInWindow(), Is.EqualTo(new[] { clock.GetUtcNow().UtcDateTime.AddSeconds(-5).AddTicks(-1) }));
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.That(tracker.CurrentAlarmRate, Is.Zero);
        Assert.That(tracker.MaximumAlarmRate, Is.EqualTo(3));
    }

    /// <summary>UTC、本地及未指定时区输入表达相同的业务时刻，不能因DateTime.Kind不同而分配不同窗口位置。</summary>
    [TestCase(DateTimeKind.Utc)]
    [TestCase(DateTimeKind.Local)]
    [TestCase(DateTimeKind.Unspecified)]
    public void ExplicitTimeKindsNormalizeTheSameOccurrenceBeforeWindowInsertion(DateTimeKind kind)
    {
        var clock = new HandshakeClock();
        var tracker = new UaAlarmRateTracker(TimeSpan.FromSeconds(10), clock);
        var expected = clock.GetUtcNow().UtcDateTime.AddSeconds(-5);
        var input = kind == DateTimeKind.Local ? expected.ToLocalTime() : DateTime.SpecifyKind(expected, kind);
        tracker.RecordActivation(input);
        Assert.That(tracker.GetActivationsInWindow(), Is.EqualTo(new[] { expected }));
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.That(tracker.CurrentAlarmRate, Is.EqualTo(1));
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.That(tracker.CurrentAlarmRate, Is.Zero);
    }
}
