using System;
using System.Buffers.Binary;
using System.Globalization;

namespace TOpcUa.TransportBenchmarks;

/// <summary>
/// 两套独立实现共享业务输入合同，不共享协议模型、编解码或服务器实现。
/// </summary>
internal static class TransportContract
{
    /// <summary>模型通过URI定位，客户端须读取实际NamespaceArray，不能猜测服务器索引。</summary>
    internal const string ModelUri = "urn:TOpcUa:TransportBenchmark";

    /// <summary>两个客户端采用相同应用及会话名称，避免名称长度造成不同线载荷。</summary>
    internal const string ClientUri = "urn:TOpcUa:TransportBenchmark:Client";

    /// <summary>双方服务器的应用身份一致，端点地址由父进程分配独占端口。</summary>
    internal const string ServerUri = "urn:TOpcUa:TransportBenchmark:Server";

    /// <summary>独立业务对象只包含变量引用，使完整浏览不受服务器标准图规模差异影响。</summary>
    internal const string ValuesName = "Values";

    /// <summary>方法归属独立对象，不把方法和元数据引用混入变量浏览负载。</summary>
    internal const string CalculatorName = "Calculator";

    /// <summary>双方方法采用相同字符串身份，标准类型身份继续使用各自生成常量。</summary>
    internal const string AddName = "Calculator.Add";

    /// <summary>实时事件使用单独来源，避免历史存储和变量采样进入发布负载。</summary>
    internal const string EventSourceName = "LiveEvents";

    /// <summary>真实方法调用触发整批事件，父进程控制通道不承载业务数据。</summary>
    internal const string RaiseEventsName = "LiveEvents.Raise";

    /// <summary>事件身份包含迭代和批内位置，旧通知不能通过下一轮结果校验。</summary>
    internal const int EventIdentifierLength = 16;

    /// <summary>单个事件监控项的固定业务句柄。</summary>
    internal const uint EventClientHandle = 1;

    /// <summary>过滤负载交替生成低于及高于下界的事件，两侧使用相同严重度。</summary>
    internal const ushort EventLowSeverity = 100, EventThreshold = 500, EventHighSeverity = 700;

    /// <summary>与新运行时默认消息限额一致，完整响应不依赖无限制配置。</summary>
    internal const int MaximumMessageBytes = 64 * 1024 * 1024;

    /// <summary>双方UACP块缓冲均为64KiB，大浏览响应使用实际多块传输。</summary>
    internal const int MaximumChunkBytes = 64 * 1024;

    /// <summary>双方字段长度上限一致，单位为UTF-8字节或ByteString字节。</summary>
    internal const int MaximumFieldBytes = 16 * 1024 * 1024;

    /// <summary>双方数组解码预算一致，不能以关闭配额检查降低测量成本。</summary>
    internal const int MaximumArrayLength = 1_000_000;

    /// <summary>双方编码嵌套预算一致，普通标量负载也保留真实解码检查。</summary>
    internal const int MaximumNestingLevels = 100;

    /// <summary>两个服务端均安装一千个可读写Double变量，业务图的规模不随请求批量改变。</summary>
    internal const int VariableCount = 1000;

    /// <summary>混合读写每组包含成功、缺失节点和非法属性或类型，三项共同组成一个逻辑输入。</summary>
    internal const int MixedResultWidth = 3;

    /// <summary>正常值位于每组首项，后续错误不能回滚或污染已经完成的写入。</summary>
    internal const int MixedValueOffset = 0;

    /// <summary>缺失节点固定在每组中间，响应必须保留对应位置和准确状态。</summary>
    internal const int MixedMissingOffset = 1;

    /// <summary>末项读取不适用属性或写入错误类型，用于区分节点缺失和数据校验失败。</summary>
    internal const int MixedInvalidOffset = 2;

    /// <summary>分页浏览每页一百条，完整一次操作必须消费十页及全部续点。</summary>
    internal const uint BrowsePageSize = 100;

    /// <summary>请求的发布与采样间隔以毫秒计；接受服务器合法修订并记录实际完整服务成本。</summary>
    internal const double PublishingInterval = 10;

    /// <summary>较长生命周期避免未调用 Publish 的配置负载因测量时长被自动删除。</summary>
    internal const uint SubscriptionLifetime = 10000;

    /// <summary>共享会话隔离不发送 Publish 保活，订阅期限覆盖整组排队及资源释放。</summary>
    internal static uint SessionIsolationLifetime => FanoutContract.ClientCount >= 100 ? 180000u : SubscriptionLifetime;

    /// <summary>保活周期小于生命周期三分之一，空通知也走真实发布服务。</summary>
    internal const uint SubscriptionKeepAlive = 10;

    /// <summary>有界处理合法保活和分批通知，不能无限等待掩盖丢失消息。</summary>
    internal const int MaximumPublishResponses = 32;

    /// <summary>两端采用相同重传消息上限，内存比较保留全部已确认和未确认消息成本。</summary>
    internal const int RetransmissionCapacity = 128;

    /// <summary>每项通知队列上限固定为一千零二十四，实际按请求修订。</summary>
    internal const int NotificationQueueCapacity = 1024;

    /// <summary>每会话挂起发布请求上限，避免使用官方默认的较小容量。</summary>
    internal const int PublishRequestCapacity = 64;

    /// <summary>两个服务器整体允许的订阅数量保持相同。</summary>
    internal static int SubscriptionCapacity => Math.Max(1024, FanoutContract.ClientCount * FanoutContract.SessionsPerClient);

    /// <summary>单订阅监控项容量一致，千项批量仍在限额内。</summary>
    internal const int MonitoredItemCapacity = 4096;

    /// <summary>服务器全局监控项容量保持一致。</summary>
    internal const int TotalMonitoredItemCapacity = 65536;

    /// <summary>预热执行完整业务和结果校验；快速检查一次，正式计量六十四次。</summary>
    internal static int WarmupOperations => IsQuickCheck ? 1 : 64;

    /// <summary>显式快速检查仅执行短业务样本，普通分配验收继续要求完整工作量。</summary>
    internal static readonly bool IsQuickCheck = string.Equals(
        Environment.GetEnvironmentVariable("OPCUA_TRANSPORT_QUICK"), "1", StringComparison.Ordinal);

    /// <summary>快速检查允许一次完整操作，正式计量仍至少执行一千次。</summary>
    private static int MinimumOperations => IsQuickCheck ? 1 : 1000;

    /// <summary>匿名会话也使用相同长度的随机挑战，避免两端生命周期输入不同。</summary>
    internal const int SessionNonceLength = 32;

    /// <summary>大规模共享会话覆盖并发请求的排队及清理，显式过期合同仍使用自己的短期限。</summary>
    internal static double SessionTimeout => FanoutContract.ClientCount >= 100 && FanoutContract.SessionsPerClient > 2
        ? 1800000 : FanoutContract.ClientCount >= 100 ? 300000 : 60000;

    /// <summary>双方共享会话的数百至数千并发分支保留相同排队预算，业务量与响应校验保持一致。</summary>
    internal static int OperationTimeout => FanoutContract.ClientCount >= 100 && FanoutContract.SessionsPerClient > 2
        ? 600000 : FanoutContract.ClientCount >= 100 ? 60000 : 10000;

    /// <summary>故障恢复及五百客户端的短会话先覆盖首次激活，随后按服务器修订期限验证自然过期。</summary>
    internal static double ExpiringSessionTimeout => FaultContract.Enabled || FanoutContract.ClientCount >= 500 ? 5000 : 1000;

    /// <summary>五百个客户端同时持有基础及临时会话，双方使用相同全局容量。</summary>
    internal static int SessionCapacity => Math.Max(1024, FanoutContract.ClientCount * (FanoutContract.SessionsPerClient + (FaultContract.Enabled ? 1 : 0)));

    /// <summary>逻辑会话上限之外保留普通重连、引导及恢复连接各一个槽位。</summary>
    internal static int ChannelCapacity => SessionCapacity + 3;

    /// <summary>两端均安装并采集标准诊断节点，完整进程成本包含诊断维护。</summary>
    internal const bool DiagnosticsEnabled = true;

    /// <summary>以业务字符串命名变量，标准NodeId另由双方各自的常量目录提供。</summary>
    internal static string VariableName(int index) => "Value." + index.ToString(CultureInfo.InvariantCulture);

    /// <summary>失败项使用未安装的独立身份，保持正常节点与缺失节点的文本长度可重复。</summary>
    internal static string MissingVariableName(int index) => VariableName(index) + ".Missing";

    /// <summary>确定性写入序列保持Double精确表示，批次中每个位置均具有独立预期值。</summary>
    internal static double Value(int iteration, int index) => (double)iteration * VariableCount + index;

    /// <summary>实时事件按唯一、重复、交替消息及过滤、重传链路保留独立测量身份。</summary>
    internal static bool IsEventWorkload(string workload) => workload is "Events" or "EventsRepeat" or "EventsAlternating"
        or "EventsFiltered" or "EventsRepublish";

    /// <summary>返回固定长度的唯一业务身份，迭代和位置各自保留完整整数。</summary>
    internal static byte[] EventId(int iteration, int index)
    {
        var result = new byte[EventIdentifierLength];
        BinaryPrimitives.WriteInt32LittleEndian(result, iteration);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(sizeof(int)), index);
        return result;
    }

    /// <summary>零填充尾部也参与验证，截断、旧批次、重复位置或正文破坏均拒绝。</summary>
    internal static bool MatchesEventId(ReadOnlySpan<byte> value, int iteration, int index)
        => value.Length == EventIdentifierLength && BinaryPrimitives.ReadInt32LittleEndian(value) == iteration
            && BinaryPrimitives.ReadInt32LittleEndian(value[sizeof(int)..]) == index
            && BinaryPrimitives.ReadInt64LittleEndian(value[(sizeof(int) * 2)..]) == 0;

    /// <summary>事件时刻与唯一身份对应，按最大输入批量为每个迭代保留独立刻度。</summary>
    internal static DateTime EventTime(int iteration, int index)
        => DateTime.UnixEpoch.AddTicks((long)iteration * VariableCount * 2 + index);

    /// <summary>固定、交替及唯一文本分别进入完整发布；客户端在准备阶段固定同一预期，服务端保留每次事件构造。</summary>
    internal static string EventMessage(int index, string workload) => workload switch
    {
        "EventsRepeat" => "Alarm",
        "EventsAlternating" => (index & 1) == 0 ? "Alarm" : "恢复😀",
        _ => "Event." + index.ToString(CultureInfo.InvariantCulture)
    };

    /// <summary>同一逻辑操作的完整读取请求数，串行读取保持一次，固定并发使用独立起点。</summary>
    internal static int ReadConcurrency(string workload) => workload switch
    {
        "ReadConcurrent4" => 4,
        "ReadConcurrent16" => 16,
        _ => 1
    };

    /// <summary>查询负载分别计量首次查询、继续及释放游标的标准拒绝与同会话后继读取。</summary>
    internal static bool IsQueryWorkload(string workload) => workload is "QueryFirst" or "QueryNext" or "QueryNextRelease";

    /// <summary>普通应用服务器对网络发现及 LDS 注册服务返回标准拒绝，随后同会话应仍能读取节点。</summary>
    internal static bool IsDiscoveryRefusal(string workload) => workload is "FindServersOnNetworkRefused" or "RegisterServerRefused" or "RegisterServer2Refused";

    /// <summary>拒绝未实现的负载、非法批量和过小样本，避免静默降级或伪造尾延迟。</summary>
    internal static void Validate(string workload, int batchSize, int operations)
    {
        workload = FanoutContract.Configure(workload);
        if (MonitorContract.IsWorkload(workload))
        {
            if (batchSize is not (1 or 100) || operations < MinimumOperations || operations > 100000
                || (long)FanoutContract.ClientCount * batchSize > TotalMonitoredItemCapacity
                || FanoutContract.NodeOffset(workload, FanoutContract.ClientCount - 1, batchSize) + batchSize > FanoutContract.ModelNodeCount)
                throw new ArgumentOutOfRangeException(nameof(batchSize), "The monitor workload dimensions exceed the shared model or queue capacity.");
            return;
        }
        if (PersistenceContract.IsWorkload(workload))
        {
            if (batchSize != 1 || FanoutContract.ClientCount != 1 || operations < MinimumOperations || operations > 100000)
                throw new ArgumentOutOfRangeException(nameof(batchSize), "Persistence workloads require one client and single complete operations.");
            return;
        }
        if (ModelContract.IsWorkload(workload) || SecurityContract.IsWorkload(workload) || workload == "HostingLifecycle")
        {
            if (batchSize != 1 || operations < MinimumOperations || operations > 100000)
                throw new ArgumentOutOfRangeException(nameof(batchSize), "Model workloads require single complete operations.");
            return;
        }
        if (ChannelContract.IsWorkload(workload))
        {
            if (batchSize != 1 || operations < MinimumOperations || operations > 100000)
                throw new ArgumentOutOfRangeException(nameof(batchSize), "Channel workloads require single complete operations.");
            return;
        }
        if (!HostingContract.IsWorkload(workload) && !ConditionContract.IsWorkload(workload) && !FileSystemContract.IsWorkload(workload) && !LiveAggregateContract.IsWorkload(workload) && !HistoryContract.IsWorkload(workload) && !IsEventWorkload(workload) && !IsQueryWorkload(workload) && !IsDiscoveryRefusal(workload) && workload is not ("Read" or "ReadMixed" or "WriteMixed" or "ReadConcurrent4" or "ReadConcurrent16" or "WriteRead" or "Browse" or "BrowsePaged" or "Translate" or "RegisterRead" or "Call"
            or "FindServers" or "GetEndpoints" or "ReadNamespaceSlice" or "ReadAttributeEncoding" or "ReadDiagnosticsFlag" or "StandardObjects"
            or "SubscriptionLifecycle" or "MonitoredItemLifecycle" or "DataChange" or "DataChangeRepublish"
            or "NodeLifecycle" or "SessionReactivation" or "SessionExpiration" or "AuthenticationGeneration" or "SessionShared4" or "SessionShared16" or "SessionLifecycle" or "SessionRecovery" or "RecoveryNotifications" or "ChannelLifecycle" or "CancelUnmatched" or "TransferRetainedOwnership"))
            throw new ArgumentException("The transport workload is not supported.", nameof(workload));
        if (workload.StartsWith("Aggregate.", StringComparison.Ordinal))
            _ = AggregateInputs.Get(workload.Substring("Aggregate.".Length));
        if (LiveAggregateContract.IsWorkload(workload))
        {
            _ = AggregateInputs.Get(workload.Substring("LiveAggregate.".Length));
            if (batchSize != 1) throw new ArgumentException("Live aggregates require one complete interval per operation.", nameof(batchSize));
        }
        if (batchSize is not (1 or 100 or VariableCount) || operations < MinimumOperations || operations > 100000)
            throw new ArgumentOutOfRangeException(nameof(batchSize), "Use a declared batch size and an operation count within the selected validation mode.");
        if (FanoutContract.NodeOffset(workload, FanoutContract.ClientCount - 1, batchSize) + batchSize > FanoutContract.ModelNodeCount)
            throw new ArgumentException("The model cannot provide a disjoint writable batch for every client.", nameof(batchSize));
        if (workload is "DataChange" or "DataChangeRepublish" or "MonitoredItemLifecycle"
            && (long)FanoutContract.ClientCount * batchSize > TotalMonitoredItemCapacity)
            throw new ArgumentException("The complete client group exceeds the shared monitored item capacity.", nameof(batchSize));
        if ((IsQueryWorkload(workload) || IsDiscoveryRefusal(workload) || workload is "Browse" or "BrowsePaged" or "Call" or "FindServers" or "GetEndpoints"
                or "ReadNamespaceSlice" or "ReadAttributeEncoding" or "ReadDiagnosticsFlag" or "StandardObjects" or "SubscriptionLifecycle" or "SessionLifecycle" or "SessionRecovery" or "ChannelLifecycle"
                or "CancelUnmatched" or "TransferRetainedOwnership" or "SessionReactivation" or "SessionExpiration" or "AuthenticationGeneration" or "SessionShared4" or "SessionShared16") && batchSize != 1)
            throw new ArgumentException($"{workload} requires a batch size of one.", nameof(batchSize));
    }
}
