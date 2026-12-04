using System;
using System.Collections.Generic;
using System.Threading;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>以手算边界验证聚合时间轴的品质索引、自然顺序和返回值所有权。</summary>
public sealed class AggregateTimelineTests
{
    /// <summary>固定 UTC 原点使插值结果不依赖系统时钟。</summary>
    private static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>无额外品质修订的插值标记。</summary>
    private const uint Interpolated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated;

    /// <summary>手工列出最后非坏点和半秒插值，覆盖索引开始、结束及空集合。</summary>
    public static IEnumerable<TestCaseData> Cases()
    {
        yield return new TestCaseData(Array.Empty<uint>(), null, null, UaStatusCodes.BadNoData).SetName("AggregateTimeline_Empty");
        yield return new TestCaseData(new[] { UaStatusCodes.Good }, 0, 0d, UaStatusCodes.UncertainDataSubNormal | Interpolated).SetName("AggregateTimeline_SingleGood");
        yield return new TestCaseData(new[] { UaStatusCodes.BadNoData }, null, null, UaStatusCodes.BadNoData).SetName("AggregateTimeline_SingleBad");
        yield return new TestCaseData(new[] { UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.Good }, 2, 5d, Interpolated).SetName("AggregateTimeline_AllGood");
        yield return new TestCaseData(new[] { UaStatusCodes.BadNoData, UaStatusCodes.Good, UaStatusCodes.Good }, 2, null, UaStatusCodes.BadNoData).SetName("AggregateTimeline_BadHead");
        yield return new TestCaseData(new[] { UaStatusCodes.Good, UaStatusCodes.BadNoData, UaStatusCodes.Good }, 2, 5d, UaStatusCodes.UncertainDataSubNormal | Interpolated).SetName("AggregateTimeline_BadMiddle");
        yield return new TestCaseData(new[] { UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.BadNoData }, 1, 5d, Interpolated).SetName("AggregateTimeline_BadTail");
        yield return new TestCaseData(new[] { UaStatusCodes.BadNoData, UaStatusCodes.BadNoData, UaStatusCodes.BadNoData }, null, null, UaStatusCodes.BadNoData).SetName("AggregateTimeline_AllBad");
        yield return new TestCaseData(new[] { UaStatusCodes.Good, UaStatusCodes.UncertainDataSubNormal, UaStatusCodes.Good }, 2, 5d, UaStatusCodes.UncertainDataSubNormal | Interpolated).SetName("AggregateTimeline_UncertainMiddle");
    }

    /// <summary>非坏不等于 Good，前驱、精确命中与跳坏插值共享一致的原始顺序和完整品质。</summary>
    [TestCaseSource(nameof(Cases))]
    public void QualityPartitionsKeepPredecessorsBoundsAndExtrapolation(uint[] statuses, int? lastUsable, double? interpolated, uint quality)
    {
        var records = new UaHistoryRecord[statuses.Length];
        for (var index = 0; index < records.Length; index++)
            records[index] = new UaHistoryRecord(new UaDataValue(UaVariant.FromDouble(index * 10d), statuses[index], Origin.AddSeconds(index)));
        var timeline = new UaAggregateTimeline(records, CancellationToken.None);
        Assert.That(timeline.FirstTime, Is.EqualTo(records.Length == 0 ? (DateTime?)null : Origin));
        Assert.That(timeline.LastTime, Is.EqualTo(records.Length == 0 ? (DateTime?)null : Origin.AddSeconds(records.Length - 1)));
        Assert.That(timeline.Previous(Origin, true, false), Is.Null);
        var previous = timeline.Previous(Origin.AddSeconds(3), true, false);
        if (lastUsable.HasValue)
        {
            Assert.That(previous!.Value.SourceTimestamp, Is.EqualTo(Origin.AddSeconds(lastUsable.Value)));
            Assert.That(previous.Value.Value!.Value.GetDouble(), Is.EqualTo(lastUsable.Value * 10d));
            Assert.That(timeline.RequiresExtrapolation(Origin.AddSeconds(lastUsable.Value)), Is.False);
            Assert.That(timeline.RequiresExtrapolation(Origin.AddSeconds(lastUsable.Value).AddTicks(1)), Is.True);
        }
        else
        {
            Assert.That(previous, Is.Null);
            Assert.That(timeline.RequiresExtrapolation(Origin.AddSeconds(3)), Is.False);
        }
        var bound = timeline.Bound(Origin.AddMilliseconds(500), false, false, false, new UaAggregateOptions());
        Assert.That(bound.SourceTimestamp, Is.EqualTo(Origin.AddMilliseconds(500)));
        Assert.That(bound.StatusCode, Is.EqualTo(quality));
        if (interpolated.HasValue) Assert.That(bound.Value!.Value.GetDouble(), Is.EqualTo(interpolated.Value));
        else Assert.That(bound.Value, Is.Null);
        var raw = timeline.Read(Origin, Origin.AddSeconds(3), true, true, CancellationToken.None);
        Assert.That(raw.Length, Is.EqualTo(statuses.Length));
        for (var index = 0; index < raw.Length; index++)
        {
            Assert.That(raw[index].StatusCode, Is.EqualTo(statuses[index]));
            Assert.That(raw[index].Value!.Value.GetDouble(), Is.EqualTo(index * 10d));
            Assert.That(timeline.Bound(Origin.AddSeconds(index), true, false, false, new UaAggregateOptions()).StatusCode,
                Is.EqualTo(statuses[index]));
        }
        if (raw.Length != 0)
        {
            raw[0] = new UaDataValue(UaVariant.FromDouble(-1));
            Assert.That(timeline.Read(Origin, Origin, true, true, CancellationToken.None)[0].Value!.Value.GetDouble(), Is.Zero);
        }
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        if (records.Length != 0)
            Assert.Throws<OperationCanceledException>(() => new UaAggregateTimeline(records, canceled.Token));
    }
}
