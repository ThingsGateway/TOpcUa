using System;

namespace TGateway.OpcUa;

/// <summary>信任列表最近更新及标准更新频率，实际信任列表读取、变更与评估调度由独立宿主拥有。</summary>
public sealed record UaTrustListAlarmOptions
{
    /// <summary>被监测信任列表对象的真实身份，不在告警评估中创建或修改PKI存储。</summary>
    public required UaNodeId TrustListId { get; init; }
    /// <summary>最近成功更新时间；Local转换为UTC，Unspecified按UTC解释。</summary>
    public required DateTime LastUpdateTime { get; init; }
    /// <summary>标准Duration频率以毫秒读取，零或负值关闭过期判断并使当前输入恢复正常。</summary>
    public TimeSpan UpdateFrequency { get; init; }

    /// <summary>先核对身份再固定UTC元数据，错误更新不能覆盖生效状态。</summary>
    internal UaTrustListAlarmOptions Copy()
    {
        if (TrustListId.IsNull) throw new ArgumentException("A trust list alarm requires a non-null trust list identity.");
        var utc = LastUpdateTime.Kind == DateTimeKind.Local ? LastUpdateTime.ToUniversalTime() : DateTime.SpecifyKind(LastUpdateTime, DateTimeKind.Utc);
        return this with { LastUpdateTime = utc };
    }
}
