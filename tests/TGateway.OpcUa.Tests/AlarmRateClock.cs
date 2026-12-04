using System;

namespace TGateway.OpcUa.Tests;

/// <summary>告警计数测试分别控制单调经过时间与墙钟校正，证明已接纳窗口不随系统校时倒退或提前过期。</summary>
internal sealed class AlarmRateClock : TimeProvider
{
    /// <summary>窗口期限仅由测试显式推进的单调刻度控制。</summary>
    private long _elapsed;
    /// <summary>墙钟偏移不改变单调时钟，专门覆盖校时对已接纳记录的隔离。</summary>
    private TimeSpan _wallOffset;

    /// <summary>使用TimeSpan刻度避免测试侧频率换算误差。</summary>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    /// <summary>返回测试明确推进的经过时间，不读取实际机器时钟。</summary>
    public override long GetTimestamp() => _elapsed;
    /// <summary>事件记录仍携带实际观测墙钟，期限判断沿独立单调刻度。</summary>
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_elapsed).Add(_wallOffset);
    /// <summary>推进真实经过时间，同时自然推进墙钟。</summary>
    internal void Advance(TimeSpan duration) => _elapsed = checked(_elapsed + duration.Ticks);
    /// <summary>模拟系统校时，既有激活期限不应跟随偏移。</summary>
    internal void AdjustWallClock(TimeSpan offset) => _wallOffset += offset;
}
