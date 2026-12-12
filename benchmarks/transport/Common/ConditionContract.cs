namespace TOpcUa.TransportBenchmarks;

/// <summary>条件负载共享线上字段和业务步骤，状态维护仍由两套服务器独立完成。</summary>
internal static class ConditionContract
{
    /// <summary>普通状态机、保留分支和真实断线恢复分别保留业务身份。</summary>
    internal static bool IsWorkload(string workload) => workload is "ConditionLifecycle" or "ConditionBranches" or "ConditionRecovery";

    /// <summary>来源、条件和控制方法按客户端隔离，避免扇出时相互确认告警。</summary>
    internal const string Source = "Conditions", Alarm = "Conditions.Alarm", Change = "Conditions.Change";

    /// <summary>固定投影包含真实EventId和状态，第一列用空路径读取条件实例NodeId。</summary>
    internal static readonly string[] Fields = { "", "EventId", "EventType", "BranchId", "Retain", "ActiveState/Id", "AckedState/Id", "ConfirmedState/Id" };
}

/// <summary>发布结果只归一化业务状态，协议解码和逐字段校验分别由各宿主执行。</summary>
internal sealed record ConditionNotice(byte[] EventId, bool Branch, bool Retain, bool Active, bool Acked, bool Confirmed, int Marker);
