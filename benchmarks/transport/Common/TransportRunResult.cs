namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>
/// 保留每次实际操作的Stopwatch原始计数及完整进程快照；失败样本不删除，也不进入成功性能配对。
/// </summary>
internal sealed record TransportRunResult(string Workload, int BatchSize, int RequestedOperations, int AttemptedOperations,
    int SuccessfulOperations, string? Failure, long ElapsedTicks, long TimestampFrequency, long[] LatencyTicks,
    TransportSnapshot Before, TransportSnapshot After, TransportSnapshot AfterCollection);
