using System;

namespace TGateway.OpcUa;

/// <summary>四个可独立省略的标准阈值，严格比较使等于阈值时保持正常一侧。</summary>
public sealed record UaAlarmLimits
{
    /// <summary>高高限阈值，非互斥告警超过此值时也可能同时激活高限。</summary>
    public double? HighHigh { get; init; }
    /// <summary>高限阈值。</summary>
    public double? High { get; init; }
    /// <summary>低限阈值。</summary>
    public double? Low { get; init; }
    /// <summary>低低限阈值。</summary>
    public double? LowLow { get; init; }

    /// <summary>阈值必须有限且严格递增，避免互斥选择优先级掩盖矛盾配置。</summary>
    internal void Validate()
    {
        double? previous = null;
        foreach (var value in new[] { LowLow, Low, High, HighHigh })
        {
            if (value is not { } current) continue;
            if (!double.IsFinite(current) || previous is { } prior && current <= prior)
                throw new ArgumentException("Alarm thresholds must be finite and strictly increasing.");
            previous = current;
        }
        if (previous == null) throw new ArgumentException("A limit alarm requires at least one threshold.");
    }
}
