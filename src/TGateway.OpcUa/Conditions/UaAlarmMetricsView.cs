using System;

namespace TGateway.OpcUa;

/// <summary>报告时发布的不可变统计基线，节点采样只做单调时间投影，不取得条件目录锁或访问可变索引。</summary>
internal sealed record UaAlarmMetricsView(DateTime StartTime, uint AlarmCount, long MaximumActive, long MaximumUnAck,
    long? ActiveStart, long? UnAckStart, uint MaximumReAlarmCount, long WindowStart, ulong WindowCount,
    ulong CompletedCount, long CompletedWindows, double CurrentRate, double MaximumRate, ushort Rate)
{
    /// <summary>空周期也参与平均；只报告完整Rate分钟区间，读者之间不修改共享窗口。</summary>
    internal UaAlarmMetricsSnapshot Read(long now)
    {
        var windows = Math.Max(0, now - WindowStart) / TimeSpan.FromMinutes(Rate).Ticks;
        var current = windows == 0 ? CurrentRate : windows == 1 ? WindowCount : 0;
        var maximum = windows == 0 ? MaximumRate : Math.Max(MaximumRate, WindowCount);
        var count = (double)CompletedCount + (windows == 0 ? 0 : WindowCount);
        var periods = (double)CompletedWindows + windows;
        return new UaAlarmMetricsSnapshot(AlarmCount, StartTime,
            TimeSpan.FromTicks(Math.Max(MaximumActive, ActiveStart is { } active ? Math.Max(0, now - active) : 0)),
            TimeSpan.FromTicks(Math.Max(MaximumUnAck, UnAckStart is { } unack ? Math.Max(0, now - unack) : 0)),
            current, maximum, MaximumReAlarmCount, periods == 0 ? 0 : count / periods, Rate);
    }
}
