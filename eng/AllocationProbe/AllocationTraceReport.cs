namespace TGateway.OpcUa.AllocationProbe;

/// <summary>保存采集器实际观察到的分配和GC，权重总量不表示精确对象数量或业务分配量。</summary>
internal sealed record AllocationTraceReport(int? ProcessId, string Source, int EventsLost, long EventCount,
    long AllocationSamples, long MissingStackSamples, GcStartSample[] Collections, AllocationStackSample[] Samples,
    long SampledObjectAllocationEvents, MissingAllocationStack[] MissingStacks,
    GcHeapHistorySample[] HeapHistory, GcHeapStatisticsSample[] HeapStatistics, GcGlobalHistorySample[] GlobalHistory);

/// <summary>同一分配类型和完整栈的采样统计，实际样本对象大小与推算权重分别保存。</summary>
internal sealed record AllocationStackSample(string Type, string[] Stack, long EstimatedBytes, long Samples,
    long SampledObjectBytes, long MinimumObjectSize, long MaximumObjectSize, long EstimatedLargeObjectBytes,
    long LargeSamples);

/// <summary>GC开始时的代次、原因和类型，时间为跟踪起点后的毫秒数。</summary>
internal readonly record struct GcStartSample(double TimeMilliseconds, int ProcessId, int Count, int Generation,
    string Reason, string Type);

/// <summary>记录原始事件缺少调用栈的时刻和对象信息，保留无法归因的分配而不补造调用关系。</summary>
internal readonly record struct MissingAllocationStack(double TimeMilliseconds, int ThreadId, string Type,
    long ObjectSize, long EstimatedBytes);

/// <summary>单个GC堆的回收前后布局和判代原因，事件版本决定原因位域的解释方式。</summary>
internal sealed record GcHeapHistorySample(double TimeMilliseconds, int ProcessId, int HeapIndex,
    int Version, bool VersionRecognized, int CondemnReasons, int? ExtendedCondemnReasons,
    GcCondemnedReason[] Reasons, string CompactMechanisms, GcGenerationSample[] Generations);

/// <summary>运行时判代原因的已命名非零值，代次编号与布尔原因分别保留原始数值。</summary>
internal readonly record struct GcCondemnedReason(string Name, byte Value);

/// <summary>各代预算、晋升和存活量采用字节，预算不表示该窗口的累计实际分配。</summary>
internal readonly record struct GcGenerationSample(string Name, long SizeBefore, long SizeAfter,
    long LiveAfter, long Fragmentation, long Budget, long PromotedIn, long PromotedOut,
    long? PinnedSurvivors, long? OtherSurvivors);

/// <summary>各代大小和晋升量独立于分配权重；最高晋升代为推算值，实际回收代次以开始事件为准。</summary>
internal sealed record GcHeapStatisticsSample(double TimeMilliseconds, int ProcessId, int HighestPromotedGeneration,
    long[] GenerationSizes, long[] PromotedBytes, long FinalizationPromotedBytes, long FinalizationPromotedCount,
    int PinnedObjectCount);

/// <summary>全局回收策略与内存压力观察，用于解释判代，不将外部负载作为产品泄漏结论。</summary>
internal sealed record GcGlobalHistorySample(double TimeMilliseconds, int ProcessId, int Generation,
    int HeapCount, long YoungestDesiredBytes, string Reason, string Mechanisms, string? PauseMode, int? MemoryPressure);
