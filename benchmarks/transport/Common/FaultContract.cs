using System;

namespace TOpcUa.TransportBenchmarks;

/// <summary>故障入口保留独立身份，客户端必须观察真实请求失败并恢复原会话。</summary>
internal static class FaultContract
{
    /// <summary>一个宿主只执行一个固定合同，标记在安装模型和构造客户端前确定。</summary>
    internal static bool Enabled { get; private set; }

    /// <summary>移除故障前缀供业务模型选型，同时保留故障注入要求。</summary>
    internal static string Configure(string workload)
    {
        Enabled = workload.StartsWith("Fault.", StringComparison.Ordinal);
        return Enabled ? workload["Fault.".Length..] : workload;
    }
}
