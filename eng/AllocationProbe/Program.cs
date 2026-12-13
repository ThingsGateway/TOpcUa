using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing.Analysis.GC;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

namespace TOpcUa.AllocationProbe;

/// <summary>采集指定业务进程的分配调用栈，或离线分析已有EventPipe文件。</summary>
internal static class Program
{
    /// <summary>跟踪缓冲固定为128MiB，实际业务窗口由父进程的开始和停止握手控制。</summary>
    private const int CircularBufferMegabytes = 128;

    /// <summary>启用GC、分配类型及托管调用栈，CPU采样不用于替代分配事件。</summary>
    private const ClrTraceEventParser.Keywords AllocationKeywords = ClrTraceEventParser.Keywords.GC
        | ClrTraceEventParser.Keywords.GCHeapAndTypeNames | ClrTraceEventParser.Keywords.GCSampledObjectAllocationHigh
        | ClrTraceEventParser.Keywords.Stack;

    /// <summary>采集仅附加到显式进程，离线分析不访问正在运行的业务实例。</summary>
    private static async Task Main(string[] args)
    {
        if (args.Length is 3 or 4 && args[0] == "analyze")
        {
            Analyze(args[1], args[2], args.Length == 4 ? int.Parse(args[3]) : null);
            return;
        }
        if (args.Length != 2)
            throw new ArgumentException("Use <process-id> <output.nettrace> or analyze <trace.nettrace> <report.json> [process-id].");
        var processId = int.Parse(args[0]);
        using var process = Process.GetProcessById(processId);
        if (process.HasExited)
            throw new InvalidOperationException("The selected process has exited.");
        var diagnostics = new DiagnosticsClient(processId);
        using var session = diagnostics.StartEventPipeSession(new EventPipeProvider("Microsoft-Windows-DotNETRuntime",
            EventLevel.Verbose, (long)AllocationKeywords), true, CircularBufferMegabytes);
        await using (var file = File.Create(args[1]))
        {
            var copying = session.EventStream.CopyToAsync(file);
            Console.WriteLine("TransportMeasurement: {\"kind\":\"profiler-ready\"}");
            if (await Console.In.ReadLineAsync() != "stop")
                throw new InvalidOperationException("Missing sampling stop.");
            session.Stop();
            await copying;
        }
        Analyze(args[1], Path.ChangeExtension(args[1], ".json"), processId);
        Console.WriteLine("TransportMeasurement: {\"kind\":\"profiler-complete\"}");
    }

    /// <summary>每个分配事件只计一次，按类型和完整栈聚合，保留对象大小与采样权重的区别。</summary>
    private static void Analyze(string trace, string report, int? processId)
    {
        var etlx = TraceLog.CreateFromEventPipeDataFile(trace);
        using var log = new TraceLog(etlx);
        var samples = new Dictionary<string, AllocationStackSample>(StringComparer.Ordinal);
        var collections = new List<GcStartSample>();
        var heapHistory = new List<GcHeapHistorySample>();
        var heapStatistics = new List<GcHeapStatisticsSample>();
        var globalHistory = new List<GcGlobalHistorySample>();
        var missingStacks = new List<MissingAllocationStack>();
        long allocationSamples = 0;
        long sampledObjectAllocationEvents = 0;
        foreach (var item in log.Events)
        {
            if (processId.HasValue && item.ProcessID != processId.Value) continue;
            if (item is GCStartTraceData collection)
                collections.Add(new(collection.TimeStampRelativeMSec, collection.ProcessID, collection.Count,
                    collection.Depth, collection.Reason.ToString(), collection.Type.ToString()));
            if (item is GCPerHeapHistoryTraceData history) heapHistory.Add(ReadHeapHistory(history));
            if (item is GCHeapStatsTraceData statistics)
                heapStatistics.Add(new(statistics.TimeStampRelativeMSec, statistics.ProcessID, statistics.Depth,
                    new[] { statistics.GenerationSize0, statistics.GenerationSize1, statistics.GenerationSize2,
                        statistics.GenerationSize3, statistics.GenerationSize4 },
                    new[] { statistics.TotalPromotedSize0, statistics.TotalPromotedSize1, statistics.TotalPromotedSize2,
                        statistics.TotalPromotedSize3, statistics.TotalPromotedSize4 },
                    statistics.FinalizationPromotedSize, statistics.FinalizationPromotedCount, statistics.PinnedObjectCount));
            if (item is GCGlobalHeapHistoryTraceData global)
                globalHistory.Add(new(global.TimeStampRelativeMSec, global.ProcessID, global.CondemnedGeneration,
                    global.NumHeaps, global.FinalYoungestDesired, global.Reason.ToString(), global.GlobalMechanisms.ToString(),
                    global.HasPauseMode ? global.PauseMode.ToString() : null, global.HasMemoryPressure ? global.MemoryPressure : null));
            if (item is GCSampledObjectAllocationTraceData) sampledObjectAllocationEvents++;
            if (item is not GCAllocationTickTraceData allocation) continue;
            var frames = new List<string>();
            for (var frame = item.CallStack(); frame != null; frame = frame.Caller)
                frames.Add(frame.CodeAddress.FullMethodName);
            allocationSamples++;
            if (frames.Count == 0)
                missingStacks.Add(new(allocation.TimeStampRelativeMSec, allocation.ThreadID, allocation.TypeName,
                    allocation.ObjectSize, allocation.AllocationAmount64));
            var type = allocation.TypeName;
            var key = type + "\n" + string.Join("\n", frames);
            var large = allocation.AllocationKind == GCAllocationKind.Large;
            var size = allocation.ObjectSize;
            if (samples.TryGetValue(key, out var current))
                samples[key] = current with
                {
                    EstimatedBytes = current.EstimatedBytes + allocation.AllocationAmount64,
                    Samples = current.Samples + 1,
                    SampledObjectBytes = current.SampledObjectBytes + size,
                    MinimumObjectSize = Math.Min(current.MinimumObjectSize, size),
                    MaximumObjectSize = Math.Max(current.MaximumObjectSize, size),
                    EstimatedLargeObjectBytes = current.EstimatedLargeObjectBytes + (large ? allocation.AllocationAmount64 : 0),
                    LargeSamples = current.LargeSamples + (large ? 1 : 0)
                };
            else
                samples.Add(key, new(type, frames.ToArray(), allocation.AllocationAmount64, 1, size, size, size,
                    large ? allocation.AllocationAmount64 : 0, large ? 1 : 0));
        }
        var result = new AllocationTraceReport(processId, Path.GetFullPath(trace), log.EventsLost, log.EventCount,
            allocationSamples, missingStacks.Count, collections.ToArray(),
            samples.Values.OrderByDescending(static item => item.EstimatedBytes).ToArray(),
            sampledObjectAllocationEvents, missingStacks.ToArray(), heapHistory.ToArray(), heapStatistics.ToArray(), globalHistory.ToArray());
        File.WriteAllText(report, JsonSerializer.Serialize(result, AllocationJsonContext.Default.AllocationTraceReport));
    }

    /// <summary>按跟踪库识别的事件版本还原判代原因，未知版本仅保留原位域，不猜测具体原因。</summary>
    private static GcHeapHistorySample ReadHeapHistory(GCPerHeapHistoryTraceData history)
    {
        var reasons = new List<GcCondemnedReason>();
        var generations = new GcGenerationSample[history.VersionRecognized ? history.NumGenerations : 0];
        if (history.VersionRecognized)
        {
            var decoded = new GCCondemnedReasons
            {
                EncodedReasons = new EncodedCondemnedReasons
                {
                    Reasons = history.CondemnReasons0,
                    ReasonsEx = history.HasCondemnReasons1 ? history.CondemnReasons1 : 0
                },
                CondemnedReasonGroups = new byte[(int)CondemnedReasonGroup.Max]
            };
            decoded.Decode(history.Version);
            for (var index = 0; index < decoded.CondemnedReasonGroups.Length; index++)
                if (decoded.CondemnedReasonGroups[index] != 0)
                    reasons.Add(new(((CondemnedReasonGroup)index).ToString(), decoded.CondemnedReasonGroups[index]));
            for (var index = 0; index < generations.Length; index++)
            {
                var generation = (Gens)index;
                var value = history.GenData(generation);
                generations[index] = new(generation.ToString(), value.SizeBefore, value.SizeAfter, value.ObjSizeAfter,
                    value.Fragmentation, value.Budget, value.In, value.Out,
                    value.HasPinnedSurv ? value.PinnedSurv : null, value.HasNonePinnedSurv ? value.NonePinnedSurv : null);
            }
        }
        return new(history.TimeStampRelativeMSec, history.ProcessID, history.HeapIndex, history.Version,
            history.VersionRecognized, history.CondemnReasons0, history.HasCondemnReasons1 ? history.CondemnReasons1 : null,
            reasons.ToArray(), history.CompactMechanisms.ToString(), generations);
    }
}
