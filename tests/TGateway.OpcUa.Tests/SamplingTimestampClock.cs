using System;

namespace TGateway.OpcUa.Tests;

/// <summary>按指定频率推进整数刻度，用于区分毫秒换算后重合的相邻采样边界。</summary>
internal sealed class SamplingTimestampClock(long frequency) : TimeProvider
{
    /// <summary>只有测试主动推进单调时间，采样本身不会推进时钟。</summary>
    private long _timestamp;

    /// <summary>提供构造时固定的正频率，覆盖系统时钟之外的合法TimeProvider。</summary>
    public override long TimestampFrequency => frequency;

    /// <summary>返回未经浮点换算的当前刻度。</summary>
    public override long GetTimestamp() => _timestamp;

    /// <summary>数据时标使用同一时间域，精度由DateTimeOffset的刻度决定。</summary>
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(_timestamp / (double)frequency);

    /// <summary>按整数推进相邻刻度，以覆盖截止时刻的前一刻度和精确到期点。</summary>
    internal void AdvanceTicks(long ticks) => _timestamp = checked(_timestamp + ticks);
}
