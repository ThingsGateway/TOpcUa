using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>同一汇总代次的掩码、计数及最高严重程度；没有对应状态时最高严重程度为零，待处理历史分支独立计数。</summary>
public readonly record struct UaAlarmSummarySnapshot(AlarmMask State, ushort HighestActiveSeverity, ushort HighestUnackSeverity,
    uint ActiveCount, uint UnacknowledgedCount, uint UnconfirmedCount);

/// <summary>统计值和独占过滤正文一起发布，动态读取不会把新过滤器与旧统计代次混合。</summary>
internal sealed record UaAlarmSummaryView(UaAlarmSummarySnapshot Snapshot, UaExtensionObject Filter);
