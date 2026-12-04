using System;
using System.Threading;

namespace TGateway.OpcUa.Verification;

/// <summary>
/// 安全期限验收独占的可推进单调时钟，同时提供固定证书有效期内的 UTC 时间。
/// </summary>
internal sealed class HandshakeClock : TimeProvider
{
    /// <summary>
    /// 只有测试主动推进时间，不依赖实际延迟或系统校时。
    /// </summary>
    private long _ticks;

    /// <summary>
    /// 单调刻度直接使用 TimeSpan 的每秒刻度，使精确边界无需浮点换算。
    /// </summary>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>
    /// 并发读取得到同一可观测的本地单调时刻。
    /// </summary>
    public override long GetTimestamp()
    {
        return Interlocked.Read(ref _ticks);
    }

    /// <summary>
    /// 证书、响应时标与单调期限共享同一推进量，但不改变系统时间。
    /// </summary>
    public override DateTimeOffset GetUtcNow()
    {
        return CertificateFixture.Now.AddTicks(GetTimestamp());
    }

    /// <summary>
    /// 显式推进当前夹具的期限，不允许测试倒退单调时钟。
    /// </summary>
    internal void Advance(TimeSpan elapsed)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(elapsed, TimeSpan.Zero);
        Interlocked.Add(ref _ticks, elapsed.Ticks);
    }
}
