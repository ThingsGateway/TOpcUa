using System;

namespace TGateway.OpcUa;

/// <summary>一次原子读取的条件状态，事件身份正文独占复制，历史分支与当前状态明确区分。</summary>
public readonly record struct UaConditionSnapshot(ReadOnlyMemory<byte> EventId, UaNodeId BranchId, bool Enabled, bool Active,
    bool Acked, bool Confirmed, bool Retain, bool Suppressed, bool OutOfService, bool Latched, UaNodeId ShelvingState,
    UaLocalizedText Comment, ushort Severity, uint Quality, UaEvent Event);
