using System;

namespace TGateway.OpcUa;

/// <summary>验证结果与提交约束；NewVersion必须与实际成功应用后的CurrentVersion一致。</summary>
public sealed record UaConfigurationUpdatePlan
{
    /// <summary>按目标原顺序返回状态，空表示全部Good；任何非Good结果使整个方法返回Uncertain且不应用。</summary>
    public ReadOnlyMemory<uint> TargetResults { get; init; }
    /// <summary>实际更新将中断现有会话时，驱动在成功响应后按RestartDelayTime排期。</summary>
    public bool InterruptsSessions { get; init; }
    /// <summary>验证后的目标版本；不得与当前版本相同，延后应用时先返回此准确版本。</summary>
    public required uint NewVersion { get; init; }
}

/// <summary>持久事务的准确身份、UTC期限及版本；提供者自行持有旧配置、候选和目标。</summary>
public readonly record struct UaPendingConfigurationUpdate(Guid UpdateId, uint PreviousVersion, uint NewVersion,
    DateTime ApplyAtUtc, DateTime? RevertAtUtc, bool IsApplied, bool ResponsePending = false);
