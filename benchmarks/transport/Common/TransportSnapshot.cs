namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>
/// 同一完整进程的累计分配、托管估计、最近GC的堆与碎片、提交堆、私有字节和CPU计数；内存单位均为字节。
/// </summary>
internal sealed record TransportSnapshot(long AllocatedBytes, long ManagedBytes, long HeapCommittedBytes,
    long PrivateBytes, long WorkingSetBytes, long PeakWorkingSetBytes, long CpuTicks,
    int Gen0Collections, int Gen1Collections, int Gen2Collections, bool DynamicCodeSupported, bool DynamicCodeCompiled,
    bool ServerGarbageCollection, long LastGcIndex, long LastGcHeapSizeBytes, long LastGcFragmentedBytes)
{
    /// <summary>最近一次GC结束时的堆占用扣除碎片；只有明确回收后的快照才用于存活堆比较。</summary>
    public long LastGcLiveBytes => LastGcHeapSizeBytes - LastGcFragmentedBytes;
}
