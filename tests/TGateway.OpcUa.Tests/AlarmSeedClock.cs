using System;

namespace TGateway.OpcUa.Tests;

/// <summary>种子批次测试可让每次读时钟推进，再冻结时间核对不同分支是否从同一基线计时。</summary>
internal sealed class AlarmSeedClock : TimeProvider
{
    /// <summary>单调时间由测试控制，不依赖机器负载或墙钟校正。</summary>
    private long _ticks;

    /// <summary>读取期间的经过时间用于模拟非零批次遍历成本，零值表示冻结时钟。</summary>
    internal TimeSpan ReadStep { get; set; }

    /// <summary>直接使用时间跨度刻度，保证持续时间断言没有频率换算误差。</summary>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>先返回当前时刻，再推进下一次读取，使同一批次的重复取时具有可观测差异。</summary>
    public override long GetTimestamp()
    {
        var current = _ticks;
        _ticks += ReadStep.Ticks;
        return current;
    }

    /// <summary>业务墙钟读取不会推进单调时钟，事件时间和经过时间保持独立。</summary>
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_ticks);

    /// <summary>批次结束后显式推进经过时间，验证剩余活动分支仍保留原复位基线。</summary>
    internal void Advance(TimeSpan elapsed) => _ticks = checked(_ticks + elapsed.Ticks);
}
