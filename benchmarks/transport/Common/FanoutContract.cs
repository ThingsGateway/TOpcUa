using System;
using System.Globalization;

namespace TOpcUa.TransportBenchmarks;

/// <summary>固定多客户端共享模型的合法规模，完整客户端组构成一次业务操作。</summary>
internal static class FanoutContract
{
    /// <summary>地址空间规模在进程启动时固定，两套服务器安装相同变量图。</summary>
    internal static int ModelNodeCount { get; private set; } = TransportContract.VariableCount;

    /// <summary>独立客户端各自拥有物理连接及会话，连接数不折算业务操作数。</summary>
    internal static int ClientCount { get; private set; } = 1;

    /// <summary>共享会话负载同时保留主会话和各分支会话，容量按真实峰值推导。</summary>
    internal static int SessionsPerClient { get; private set; } = 1;

    /// <summary>每条连接同时发出的完整服务分支数，用于服务端并发接纳容量。</summary>
    internal static int RequestsPerClient { get; private set; } = 1;

    /// <summary>解析具名规模并返回原生服务负载，未知或非法维度直接拒绝。</summary>
    internal static string Configure(string workload)
    {
        workload = FaultContract.Configure(workload);
        if (!workload.StartsWith("Fanout.", StringComparison.Ordinal)) return workload;
        var parts = workload.Split('.');
        var service = parts.Length >= 4 ? string.Join('.', parts, 1, parts.Length - 3) : string.Empty;
        if (parts.Length < 4 || !(SecurityContract.IsWorkload(service) || MonitorContract.IsWorkload(service) || ModelContract.IsWorkload(service) || ChannelContract.IsWorkload(service)
                || HostingContract.IsWorkload(service) || LiveAggregateContract.IsWorkload(service) || HistoryContract.IsWorkload(service)
                || service is ("Call" or "Read" or "ReadMixed" or "WriteRead" or "WriteMixed"
                or "SubscriptionLifecycle" or "MonitoredItemLifecycle" or "TransferRetainedOwnership"
                or "SessionLifecycle" or "SessionReactivation" or "SessionExpiration" or "AuthenticationGeneration" or "SessionShared4" or "SessionShared16" or "SessionRecovery" or "ChannelLifecycle" or "ReadDiagnosticsFlag"
                or "DataChange" or "DataChangeRepublish" or "NodeLifecycle" or "Events" or "EventsFiltered"
                or "ConditionLifecycle" or "ConditionBranches" or "ConditionRecovery" or "FileStream" or "FileEmpty" or "FileDirectoryLifecycle" or "EventsRepublish" or "StandardObjects" or "ReadConcurrent4" or "ReadConcurrent16"))
            || !parts[^2].StartsWith('C') || !parts[^1].StartsWith('N')
            || !int.TryParse(parts[^2].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var clients)
            || !int.TryParse(parts[^1].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var nodes)
            || clients is not (1 or 10 or 100 or 500) || nodes is not (10000 or 100000))
            throw new ArgumentException("The fanout workload dimensions are not supported.", nameof(workload));
        ClientCount = clients;
        ModelNodeCount = nodes;
        SessionsPerClient = service switch
        {
            "SessionShared16" => 17,
            "SessionShared4" or "HostingLifecycle" => 5,
            "SessionLifecycle" or "SessionReactivation" or "SessionExpiration" or "AuthenticationGeneration" => 2,
            _ => 1
        };
        RequestsPerClient = service switch
        {
            "SessionShared16" or "ReadConcurrent16" => 16,
            "SessionShared4" or "ReadConcurrent4" or "HostingLifecycle" => 4,
            _ => 1
        };
        return service;
    }

    /// <summary>会改变变量值的客户端使用互不重叠的节点区间，避免其他会话的写入替代本次业务。</summary>
    internal static int NodeOffset(string workload, int clientIndex, int batchSize)
        => MonitorContract.IsWorkload(workload) || workload is "SecurityPermissions" or "WriteRead" or "WriteMixed" or "DataChange" or "DataChangeRepublish" or "RecoveryNotifications" or "HostingMixed" or "HostingRecovery"
            ? checked(clientIndex * batchSize) : 0;

    /// <summary>独立事件源和动态节点采用客户端身份后缀，单客户端保留原有线上身份。</summary>
    internal static string OwnedName(string name, int clientIndex)
        => ClientCount == 1 ? name : name + ".Client." + clientIndex.ToString(CultureInfo.InvariantCulture);
}
