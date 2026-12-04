using System;

namespace TGateway.OpcUa;

/// <summary>同一统计时刻的独立指标值；持续时间以TimeSpan表达，协议节点统一以毫秒读取。</summary>
public readonly record struct UaAlarmMetricsSnapshot(uint AlarmCount, DateTime StartTime, TimeSpan MaximumActiveState,
    TimeSpan MaximumUnAck, double CurrentAlarmRate, double MaximumAlarmRate, uint MaximumReAlarmCount, double AverageAlarmRate, ushort Rate);
